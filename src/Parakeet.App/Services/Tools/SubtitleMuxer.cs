using System.Diagnostics;
using Parakeet.Core.Muxing;

namespace Parakeet.App.Services.Tools;

/// <summary>Thrown when a transcript could not be put inside its recording.</summary>
public sealed class SubtitleMuxException : Exception
{
    public SubtitleMuxException(string message) : base(message)
    {
    }

    public SubtitleMuxException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>Puts a transcript inside the recording it came from.</summary>
public interface ISubtitleMuxer
{
    /// <summary>Whether this build can do it at all.</summary>
    bool IsAvailable { get; }

    /// <summary>Why it cannot, or null when it can.</summary>
    string? DescribeUnavailable();

    /// <summary>
    /// Writes a new file carrying <paramref name="subtitlePath"/> as a track, and returns its path.
    /// </summary>
    Task<string> MuxAsync(
        SubtitleMuxPlan plan,
        string subtitlePath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The real one: the vendored ffmpeg, copying media and converting incompatible timed-text tracks.
/// </summary>
/// <remarks>
/// <para>
/// The work and the reasoning are both in <see cref="SubtitleMux"/> — which container a format
/// needs and what the command line is. What is here is spawning it, reporting what went wrong in
/// words a reader can act on, and never writing over the file it was given.
/// </para>
/// <para>
/// <b>The output is built beside the target and moved into place.</b> A remux rewrites the whole
/// file: for a three-hour recording that is gigabytes of copying, and a cancel or a power cut
/// halfway through a direct write leaves a truncated file wearing a finished name. Writing to a
/// temporary name in the same directory — the same directory, so the move is a rename rather than a
/// second copy — means an interrupted run leaves rubbish nobody will mistake for a result.
/// </para>
/// <para>
/// Nothing in the suite runs this class: it needs the vendored binary and real media. The planner
/// it drives is tested exhaustively, and its argument list was driven against FFmpeg 9.0.1 by hand
/// on 2026-08-23 over five input-and-format pairs. See <c>docs/UNPROVEN.md</c>.
/// </para>
/// </remarks>
public sealed class FfmpegSubtitleMuxer : ISubtitleMuxer
{
    public bool IsAvailable => BundledTools.FfmpegPath is not null;

    public string? DescribeUnavailable() =>
        IsAvailable
            ? null
            // User copy, for the same reason as BundledTools.DescribeUnavailable: this sentence
            // shipped to end users in v1.0.0-rc.3, where it named a script from a clone they have
            // no reason to own.
            : "The subtitle tool is missing. Reinstall Uindosill to restore it, or export separate subtitle files.";

    public async Task<string> MuxAsync(
        SubtitleMuxPlan plan,
        string subtitlePath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(subtitlePath);

        if (BundledTools.FfmpegPath is not { } ffmpeg)
        {
            throw new SubtitleMuxException(DescribeUnavailable()!);
        }

        if (!File.Exists(plan.InputPath))
        {
            throw new SubtitleMuxException($"The recording is no longer at {plan.InputPath}.");
        }

        if (!File.Exists(subtitlePath))
        {
            throw new SubtitleMuxException($"The transcript is no longer at {subtitlePath}.");
        }

        IReadOnlyList<string> subtitleCodecs = [];
        if (plan.Container == MuxContainer.Matroska)
        {
            progress?.Report("Checking existing subtitle tracks");
            var inspected = await RunAsync(ffmpeg,
                ["-nostdin", "-hide_banner", "-loglevel", "info", "-i", plan.InputPath,
                    "-map", "0", "-c", "copy", "-t", "0", "-f", "null", "-"],
                cancellationToken).ConfigureAwait(false);
            RequireSuccess(inspected);
            subtitleCodecs = FfmpegStreamInfo.SubtitleCodecs(inspected.Errors);
        }

        var output = Unique(plan.OutputPath);
        var staging = Path.Combine(
            Path.GetDirectoryName(output) ?? ".",
            "." + Path.GetFileNameWithoutExtension(output) + "-" + Guid.NewGuid().ToString("N")[..8]
                + Path.GetExtension(output));

        progress?.Report("Adding the transcript to the recording");

        try
        {
            var result = await RunAsync(ffmpeg, SubtitleMux.Arguments(plan, subtitlePath, staging, subtitleCodecs),
                cancellationToken).ConfigureAwait(false);
            RequireSuccess(result);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, output);
            return output;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SubtitleMuxException($"Could not save the recording with subtitles: {ex.Message}", ex);
        }
        finally
        {
            Discard(staging);
        }
    }

    private sealed record FfmpegResult(int ExitCode, IReadOnlyList<string> Errors);

    private static async Task<FfmpegResult> RunAsync(
        string ffmpeg, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };

        try
        {
            process.Start();
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await KillAndWaitAsync(process).ConfigureAwait(false);
                throw;
            }
            finally
            {
                await Task.WhenAll(errors, output).ConfigureAwait(false);
            }

            return new FfmpegResult(process.ExitCode,
                (await errors.ConfigureAwait(false)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception ex) when (ex is not (SubtitleMuxException or OperationCanceledException))
        {
            throw new SubtitleMuxException($"ffmpeg could not be run: {ex.Message}", ex);
        }
    }

    private static void RequireSuccess(FfmpegResult result)
    {
        if (result.ExitCode != 0)
        {
            // ffmpeg's last line is the one that says what it refused, and the whole of stderr is
            // a wall nobody will read. Where there is nothing at all, the exit code is all there is.
            var reason = result.Errors.Count > 0 ? result.Errors[^1] : $"ffmpeg exited with {result.ExitCode}.";
            throw new SubtitleMuxException(reason);
        }
    }

    /// <summary>
    /// <paramref name="path"/>, or the next free <c>name (2)</c> beside it.
    /// </summary>
    /// <remarks>
    /// The same answer <see cref="Parakeet.Core.Jobs.OverwritePolicy.Rename"/> gives for a
    /// transcript file, for the same reason: a second run is somebody asking for another one, not
    /// asking for the first to be destroyed.
    /// </remarks>
    private static string Unique(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var n = 2; n < 1000; n++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        // 999: the original plus (2) through (999), which is what the loop above just proved exist.
        throw new SubtitleMuxException($"There are already 999 files called {stem}.");
    }

    private static async Task KillAndWaitAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone between the check and the kill, which is the normal race.
        }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited)
        {
            // Windows can report a failed kill when the process exited in the meantime.
        }

        // A kill is asynchronous: the staging file can still be open until the process exits.
        // The caller's cancellation must not cancel this cleanup wait as well.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static void Discard(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // A half-written file we could not remove is worth leaving rather than failing the
            // error path over — it carries the dot prefix and the guid that say what it is.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
