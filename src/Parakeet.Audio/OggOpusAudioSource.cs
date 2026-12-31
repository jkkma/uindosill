using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Parakeet.Audio.Integrity;
using Parakeet.Core.Audio;

namespace Parakeet.Audio;

/// <summary>Decodes local Ogg/Opus with the FFmpeg executable bundled with Uindosill.</summary>
internal sealed class OggOpusAudioSource(string path, string ffmpeg, TimeSpan? duration) : IAudioSource
{
    private const int OpusRate = 48_000;
    private const int FramesPerRead = 16_384;
    private readonly string _name = Path.GetFileName(path);
    private bool _consumed;

    public int SampleRate => OpusRate;
    public TimeSpan? Duration { get; private set; } = duration;
    public string? Damage { get; private set; }
    public string? RecordingWarning { get; private set; }

    public static OggOpusAudioSource? TryOpen(string path, string ffmpeg) =>
        OggOpusInput.TryProbe(path, OpusRate, out var duration)
            ? new OggOpusAudioSource(Path.GetFullPath(path), ffmpeg, duration)
            : null;

    public async IAsyncEnumerable<ReadOnlyMemory<float>> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_consumed)
        {
            throw new InvalidOperationException("An OggOpusAudioSource can only be read once. Reopen the file.");
        }

        _consumed = true;
        ct.ThrowIfCancellationRequested();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var process = StartDecoder();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var feed = SendInputAsync(input, process.StandardInput.BaseStream, lifetime.Token);
        var diagnostics = ReadDiagnosticsAsync(process.StandardError, lifetime.Token);
        var bytes = new byte[FramesPerRead * sizeof(float)];
        var samples = new float[FramesPerRead];
        long count = 0;
        var misaligned = false;
        try
        {
            var output = process.StandardOutput.BaseStream;
            while (true)
            {
                var read = await output.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var frames = read / sizeof(float);
                misaligned = read % sizeof(float) != 0;
                if (frames > 0)
                {
                    Buffer.BlockCopy(bytes, 0, samples, 0, frames * sizeof(float));
                    count += frames;
                    yield return samples.AsMemory(0, frames);
                }
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var readIssue = await feed.ConfigureAwait(false);
            var detail = await diagnostics.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Duration = AudioMath.SamplesToTime(count, OpusRate);
            var decoderIssue = process.ExitCode != 0 || misaligned || detail.Length > 0;
            if (count == 0)
            {
                var problem = readIssue ?? (decoderIssue ? "The decoder reported an error." : "The file contains no audio samples.");
                throw new AudioDecodeException($"No audio could be read from '{_name}'. {problem} {detail}".TrimEnd());
            }

            if (readIssue is not null || decoderIssue)
            {
                var reason = readIssue ?? "The Ogg decoder stopped with an error.";
                var stop = string.Create(CultureInfo.InvariantCulture,
                    $"Audio was decoded through {Duration.Value.TotalSeconds:0.###} s.");
                Damage = $"{reason} {stop} {detail}".TrimEnd();
                RecordingWarning = $"Partial transcript. {reason} {stop}";
            }
        }
        finally
        {
            // An early consumer exit can leave both pipes blocked. Kill the process before waiting
            // for the pump and diagnostic reader, even if the caller only stopped enumeration.
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when ((ex is InvalidOperationException or Win32Exception) && process.HasExited)
                {
                    // Exited between the check and the kill.
                }
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Task.WhenAll((Task)feed, diagnostics).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // Closing the pipes on cancellation or early disposal can interrupt either task.
            }
        }
    }

    // Opening the source only probes the container. The enumerator owns all live decoder resources.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Process StartDecoder()
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Both pipes have explicit formats. The demuxer cannot open protocols other than its
        // input pipe, and the media filename is never interpreted by FFmpeg.
        // Clock the raw output by its samples so a chained Opus stream can reset its timestamps.
        string[] arguments =
        [
            "-hide_banner", "-nostdin", "-loglevel", "error", "-xerror",
            "-protocol_whitelist", "pipe", "-err_detect", "explode", "-f", "ogg", "-i", "pipe:0",
            "-map", "0:a:0", "-af", "aresample=rematrix_maxval=1,asetpts=N/SR/TB", "-ac", "1",
            "-ar", OpusRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1",
        ];
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(info) ?? throw new AudioDecodeException("The bundled Ogg decoder did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new AudioDecodeException($"The bundled Ogg decoder could not start for '{_name}'.", ex);
        }
    }

    private static async Task<string?> SendInputAsync(Stream input, Stream pipe, CancellationToken ct)
    {
        try
        {
            return await OggOpusInput.CopyAsync(input, pipe, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return "The Ogg stream stopped before the decoder could read it in full.";
        }
        finally
        {
            pipe.Dispose();
        }
    }

    private static async Task<string> ReadDiagnosticsAsync(StreamReader reader, CancellationToken ct)
    {
        const int MaxDiagnosticChars = 2_048;
        var buffer = new char[512];
        var message = new StringBuilder(MaxDiagnosticChars);
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            message.Append(buffer, 0, Math.Min(read, MaxDiagnosticChars - message.Length));
        }

        return message.ToString().Trim();
    }
}
