using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.Wave;
using Parakeet.Audio.Integrity;
using Parakeet.Core.Audio;

namespace Parakeet.Audio;

/// <summary>
/// Decodes mp3, m4a, aac, mp4 and the other compressed containers through Media Foundation.
/// </summary>
/// <remarks>
/// <para>
/// Media Foundation decodes whatever codecs the machine has, which is why this path is not
/// portable and not exercised in CI. The managed WAVE reader is what the tests cover; this is
/// the Windows-only extension on top.
/// </para>
/// <para>
/// Which containers actually open depends on the installed codecs. Media Foundation on a
/// stock Windows install handles MP3, AAC/M4A and MP4; Matroska, WebM and FLAC depend on
/// codec packs and may fail, so the error is surfaced verbatim rather than swallowed.
/// </para>
/// <para>
/// Media Foundation does not say when a file is damaged: one that is cut short ends like one that
/// is whole, and a hole becomes silence or is skipped. <see cref="Damage"/> comes from reading the
/// file's own structure beside it, once at open for its length and once at the end for its audio.
/// </para>
/// </remarks>
public sealed class MediaFoundationAudioSource : IAudioSource
{
    private const int FramesPerRead = 16384;

    private readonly IDisposable _reader;
    private readonly ISampleProvider _samples;
    private readonly string _name;
    private readonly Func<TimeSpan, CancellationToken, AudioInspection?> _inspect;
    private readonly int _channels;
    private bool _consumed;

    /// <param name="reader">Closed with this source.</param>
    /// <param name="samples">What the decoder produces.</param>
    /// <param name="name">The file's name, for messages.</param>
    /// <param name="duration">The length known before decoding, if any.</param>
    /// <param name="inspect">Reads the whole file's structure, given how much of it was decoded.</param>
    internal MediaFoundationAudioSource(
        IDisposable reader,
        ISampleProvider samples,
        string name,
        TimeSpan? duration,
        Func<TimeSpan, CancellationToken, AudioInspection?> inspect)
    {
        _reader = reader;
        _samples = samples;
        _name = name;
        _inspect = inspect;
        _channels = samples.WaveFormat.Channels;
        SampleRate = samples.WaveFormat.SampleRate;
        Duration = duration;
    }

    public int SampleRate { get; }

    public TimeSpan? Duration { get; private set; }

    public string? Damage { get; private set; }

    public string? RecordingWarning { get; private set; }

    [SupportedOSPlatform("windows")]
    public static MediaFoundationAudioSource Open(string path, AudioFormatDetection detection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(detection);

        var file = MediaInspector.TryInspect(path, detection.Container, scanContent: false);
        MediaFoundationReader? reader = null;
        try
        {
            reader = new MediaFoundationReader(path);
            return new MediaFoundationAudioSource(
                reader,
                reader.ToSampleProvider(),
                Path.GetFileName(path),
                OpeningDuration(reader.TotalTime, file),
                (decoded, ct) => MediaInspector.TryInspect(path, detection.Container, scanContent: true, decoded, ct));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            reader?.Dispose();
            throw ExplainOpenFailure(Path.GetFileName(path), new FileInfo(path).Length, detection.Container, file, ex);
        }
    }

    /// <summary>
    /// How long the file is before any of it is decoded. The decoder repeats the header, which
    /// goes on stating the full length of a file that was cut short, and guesses when there is none.
    /// </summary>
    internal static TimeSpan? OpeningDuration(TimeSpan reported, AudioInspection? file) =>
        file is { Incomplete: true } or { IsFrameStream: true, Unreadable: false } ? file.Held
        : reported > TimeSpan.Zero ? reported
        : file?.Held;

    /// <summary>Tells a damaged file from a missing codec, which Media Foundation reports with the same few codes.</summary>
    internal static AudioDecodeException ExplainOpenFailure(
        string name, long length, AudioContainer container, AudioInspection? file, Exception error)
    {
        if (length == 0)
        {
            return new AudioDecodeException($"'{name}' is empty.", error);
        }

        if (container == AudioContainer.Unknown)
        {
            return new UnsupportedAudioFormatException(
                $"Media Foundation could not open '{name}' ({container}). " +
                $"The file's container was not recognised. Underlying error: {error.Message}",
                error);
        }

        if (file is { HasAudio: false })
        {
            return new AudioDecodeException($"'{name}' has no audio track.", error);
        }

        if (file is { IsDamaged: true })
        {
            var what = file.Incomplete
                ? "The file is incomplete: it ends before the information needed to play it. " +
                  "A download or a recording that stopped early looks like this."
                : "The file is damaged: the information needed to play it is missing or makes no sense.";
            return new AudioDecodeException($"'{name}' could not be opened. {what} Underlying error: {error.Message}", error);
        }

        // The structure is sound, or is one that is not checked here. These codes mean that no
        // handler for the container or no decoder for the codec is installed; the others do not.
        const int UnsupportedByteStream = unchecked((int)0xC00D36C4);
        const int InvalidMediaType = unchecked((int)0xC00D36B4);
        const int NoDecoder = unchecked((int)0xC00D5212);
        return error.HResult is UnsupportedByteStream or InvalidMediaType or NoDecoder
            ? new UnsupportedAudioFormatException(
                $"Media Foundation could not open '{name}' ({container}). " +
                $"The container is recognised but this machine has no decoder for it. Underlying error: {error.Message}",
                error)
            : new AudioDecodeException($"Media Foundation could not open '{name}' ({container}): {error.Message}", error);
    }

    public async IAsyncEnumerable<ReadOnlyMemory<float>> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_consumed)
        {
            throw new InvalidOperationException(
                "A MediaFoundationAudioSource can only be read once. Reopen the file.");
        }

        _consumed = true;

        var interleaved = new float[FramesPerRead * _channels];
        var mono = new float[FramesPerRead];
        var scale = 1f / _channels;
        long framesRead = 0;
        Exception? stopped = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int read;
            try
            {
                // The provider is synchronous; keeping the read off the calling thread stops a slow
                // disk or a network share from stalling whatever is consuming the segments.
                read = await Task.Run(() => _samples.Read(interleaved, 0, interleaved.Length), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
            {
                // What came before this is still the recording. It is kept, and Damage says where
                // it stops; an hour already decoded is not thrown away over the minute after it.
                stopped = ex;
                read = 0;
            }

            if (read == 0)
            {
                break;
            }

            var frames = read / _channels;
            framesRead += frames;
            for (var frame = 0; frame < frames; frame++)
            {
                var sum = 0f;
                var offset = frame * _channels;
                for (var channel = 0; channel < _channels; channel++)
                {
                    var value = interleaved[offset + channel];
                    sum += float.IsFinite(value) ? value : 0f;
                }

                mono[frame] = sum * scale;
            }

            yield return mono.AsMemory(0, frames);
        }

        // Compressed media can advertise an edited or rounded duration while the
        // decoder yields a different sample count. Record the timeline ASR consumed.
        var decoded = AudioMath.SamplesToTime(framesRead, SampleRate);
        Duration = decoded;

        var file = await Task.Run(() => _inspect(decoded, ct), ct).ConfigureAwait(false);
        Damage = AudioInspection.Describe(file, decoded, stopped?.Message);
        if (Damage is not null)
        {
            // A system error can include a private path. Keep the structural findings and the
            // stop time, and reserve the native diagnostic for the local job report.
            var reason = stopped is null ? Damage : AudioInspection.Describe(file, decoded, "the decoder reported an error.");
            RecordingWarning = $"Partial transcript. {reason}";
        }
        if (framesRead == 0 && Damage is not null)
        {
            throw new AudioDecodeException($"No audio could be read from '{_name}'. {Damage}", stopped!);
        }
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        return ValueTask.CompletedTask;
    }
}
