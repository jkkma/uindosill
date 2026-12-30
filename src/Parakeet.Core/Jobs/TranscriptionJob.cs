using Parakeet.Core.Formatting;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Jobs;

public enum JobState
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>What to do with an output file that already exists.</summary>
public enum OverwritePolicy
{
    /// <summary>Write <c>name (2).srt</c> rather than touching the existing file.</summary>
    Rename,

    Overwrite,

    Skip,
}

public sealed record TranscriptionJob
{
    public required string InputPath { get; init; }

    /// <summary>Formats to write. Empty means the caller only wants the document in memory.</summary>
    public IReadOnlyList<string> Formats { get; init; } = ["txt"];

    /// <summary>Directory for outputs. Null writes beside the input file.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>
    /// Inserted between the input's name and the format's extension, so a run that produces a
    /// different artefact from the same recording writes <c>call.en.srt</c> rather than
    /// <c>call.srt</c>. Empty by default: a plain transcription run's file names are what they
    /// always were.
    /// </summary>
    /// <remarks>
    /// This is what stops a translated run destroying a transcription run's output under
    /// <c>--overwrite</c>, and it is how SubRip carries the marker at all: SRT has no comment
    /// syntax, so the only place to say "this is the English one" is the name.
    /// </remarks>
    public string StemSuffix { get; init; } = string.Empty;

    public OverwritePolicy Overwrite { get; init; } = OverwritePolicy.Rename;

    /// <summary>Other inputs and output destinations reserved by the caller for this batch.</summary>
    public IReadOnlySet<string>? ReservedOutputPaths { get; init; }

    public string DisplayName => Path.GetFileName(InputPath);

    /// <summary>
    /// This job as the tidied version's: the <c>.tidy</c> infix in place of whatever stem suffix
    /// the spoken run carries, and no turns-only format, because the turns are the spoken
    /// document's fact and that file is written once, beside it.
    /// </summary>
    public TranscriptionJob ForTidiedVersion() => this with
    {
        StemSuffix = Tidying.TranscriptTidy.FileInfix,
        Formats = FormatsWithoutRttm(),
    };

    /// <summary>
    /// This job with its outputs reduced to what a transcript written without the passes in
    /// <paramref name="failed"/> can honestly carry. A translation that did not happen means the
    /// plain stem rather than the <c>.en</c> one that promises English; speaker labels that did
    /// not happen mean no turns-only format, because an <c>.rttm</c> with no turns is the empty
    /// file the command line refuses to write when the opt-in is off.
    /// </summary>
    public TranscriptionJob WithoutFailedPasses(IReadOnlyList<PassFailure> failed)
    {
        ArgumentNullException.ThrowIfNull(failed);

        var job = this;

        if (failed.Any(failure => failure.Pass == OptInPass.Translation))
        {
            job = job with { StemSuffix = string.Empty };
        }

        if (failed.Any(failure => failure.Pass == OptInPass.Speakers))
        {
            job = job with { Formats = FormatsWithoutRttm() };
        }

        return job;
    }

    private IReadOnlyList<string> FormatsWithoutRttm() =>
        Formats.Where(id => !TranscriptFormats.TryGet(id, out var format) || !ReferenceEquals(format, TranscriptFormats.Rttm))
            .ToList();
}

public sealed record JobResult
{
    public required TranscriptionJob Job { get; init; }

    public required JobState State { get; init; }

    public TranscriptDocument? Document { get; init; }

    /// <summary>
    /// The tidied version, when the run tidied and the tidy did not fail; null otherwise. Beside
    /// <see cref="Document"/> rather than in its place, because the tidy is an edited version of
    /// the transcript and never replaces it — in the window, in the file names, and here.
    /// </summary>
    public TranscriptDocument? TidiedDocument { get; init; }

    /// <summary>Message shown to the user when <see cref="State"/> is <see cref="JobState.Failed"/>.</summary>
    public string? Error { get; init; }

    public Exception? Exception { get; init; }

    public TimeSpan Elapsed { get; init; }

    public IReadOnlyList<string> OutputFiles { get; init; } = [];

    /// <summary>Set when segmentation found nothing to decode; the caller must say so.</summary>
    public string? Warning { get; init; }

    /// <summary>
    /// The opt-in passes that failed for this file, when the transcript was written without them.
    /// Empty when every pass that was asked for ran. <see cref="State"/> stays
    /// <see cref="JobState.Completed"/> — the words are — and both surfaces read this beside it:
    /// the command line for its exit code and the window for the row's status.
    /// </summary>
    public IReadOnlyList<PassFailure> FailedPasses { get; init; } = [];
}

/// <summary>
/// One of the opt-in passes over a transcript — speaker labels, the English version, the tidied
/// version — and the policy for when it fails: the transcript is handed back as it was, with the
/// reason.
/// </summary>
/// <remarks>
/// <para>
/// The failure is not swallowed. It comes back as a <see cref="PassFailure"/> whose sentence names
/// the pass and the reason; the job carries it in <see cref="JobResult.FailedPasses"/>; and both
/// surfaces say it where they say everything else — the command line on stderr and in its exit
/// code, the window on the row. Cancellation is not a failure and is not caught.
/// </para>
/// </remarks>
public sealed record OptInPass(string Name, string Product)
{
    public static OptInPass Speakers { get; } = new("Speaker labelling", "speaker labels");

    public static OptInPass Translation { get; } = new("Translation", "the English version");

    /// <summary>Preserves the spoken transcript if the tidy stage fails.</summary>
    public static OptInPass Tidy { get; } = new("Tidying", "the tidied version");

    /// <summary>
    /// Reading the recording. Not opt-in, but reported the same way when part of the file is missing
    /// or damaged: the transcript of the rest is kept, and the file does not count as a whole one.
    /// </summary>
    public static OptInPass Recording { get; } = new("Reading the whole recording", "part of the recording");

    /// <summary>
    /// Runs <paramref name="run"/> over <paramref name="document"/> and returns what it produced,
    /// or — when it throws anything but a cancellation — <paramref name="document"/> unchanged and
    /// the failure.
    /// </summary>
    public async Task<(TranscriptDocument Document, PassFailure? Failure)> RunAsync(
        TranscriptDocument document,
        Func<Task<TranscriptDocument>> run)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(run);

        try
        {
            return (await run().ConfigureAwait(false), null);
        }
#pragma warning disable CA1031 // The pass is a decoration; the transcript under it is what the user waited for.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return (document, new PassFailure(this, ex.Message, ex));
        }
    }
}

/// <summary>An opt-in pass that failed for one file, and why.</summary>
public sealed record PassFailure(OptInPass Pass, string Reason, Exception? Exception = null)
{
    /// <summary>The sentence both surfaces print: which pass, that the transcript went out without its product, and the reason.</summary>
    public string Describe() =>
        $"{Pass.Name} failed for this file, so the transcript was written without {Pass.Product}: {Reason}";
}

public sealed record BatchProgress
{
    public required int Completed { get; init; }

    public required int Total { get; init; }

    public required TranscriptionJob Current { get; init; }

    public TranscriptionProgress? JobProgress { get; init; }

    public double Fraction => Total == 0 ? 1d : Math.Clamp(Completed / (double)Total, 0d, 1d);
}

/// <summary>
/// Runs a list of files one after another and keeps going when one of them fails.
/// </summary>
/// <remarks>Failures are collected and reported per file while the queue continues.</remarks>
public sealed class BatchTranscriptionRunner
{
    private readonly Func<TranscriptionJob, IProgress<TranscriptionProgress>?, CancellationToken, Task<JobResult>> _run;

    public BatchTranscriptionRunner(
        Func<TranscriptionJob, IProgress<TranscriptionProgress>?, CancellationToken, Task<JobResult>> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _run = run;
    }

    public async Task<IReadOnlyList<JobResult>> RunAsync(
        IReadOnlyList<TranscriptionJob> jobs,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        var results = new List<JobResult>(jobs.Count);

        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];

            if (ct.IsCancellationRequested)
            {
                // Everything not yet started is reported as cancelled rather than dropped, so a
                // cancelled batch still accounts for every file the user handed it.
                results.Add(new JobResult { Job = job, State = JobState.Cancelled });
                continue;
            }

            var jobProgress = progress is null
                ? null
                : new Progress<TranscriptionProgress>(p => progress.Report(new BatchProgress
                {
                    Completed = results.Count,
                    Total = jobs.Count,
                    Current = job,
                    JobProgress = p,
                }));

            try
            {
                // Each callback must start on the caller's context. The desktop callback updates
                // bound collections and creates its progress reporter there for every recording.
                results.Add(await _run(job, jobProgress, ct).ConfigureAwait(true));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                results.Add(new JobResult { Job = job, State = JobState.Cancelled });
            }
#pragma warning disable CA1031 // One bad file must not take the rest of the queue with it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                results.Add(new JobResult
                {
                    Job = job,
                    State = JobState.Failed,
                    Error = ex.Message,
                    Exception = ex,
                });
            }

            progress?.Report(new BatchProgress
            {
                Completed = results.Count,
                Total = jobs.Count,
                Current = job,
            });
        }

        return results;
    }
}

/// <summary>Writes a finished transcript to disk in the requested formats.</summary>
public static class TranscriptWriter
{
    public static async Task<IReadOnlyList<string>> WriteAsync(
        TranscriptDocument document,
        TranscriptionJob job,
        TranscriptFormatOptions? formatOptions = null,
        CancellationToken ct = default,
        Action<string>? onWritten = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(job);

        if (job.Formats.Count == 0)
        {
            return [];
        }

        var directory = OutputDirectoryFor(job);
        Directory.CreateDirectory(directory);

        var stem = OutputStemFor(job);
        var written = new List<string>(job.Formats.Count);
        var protectedPaths = TranscriptOutputPath.ForRead(job.InputPath).ToHashSet(TranscriptOutputPath.Comparer);
        bool Reserved(string path)
        {
            var destination = TranscriptOutputPath.ForWrite(path);
            return protectedPaths.Contains(destination) || job.ReservedOutputPaths?.Contains(destination) == true;
        }

        foreach (var formatId in job.Formats)
        {
            ct.ThrowIfCancellationRequested();

            var formatter = TranscriptFormats.Get(formatId);
            var path = ResolvePath(directory, stem, formatter.FileExtension, job.Overwrite, Reserved);
            if (path is null)
            {
                continue;
            }

            var content = formatter.Format(document, formatOptions);
            await TextOutput.WriteAtomicallyAsync(path, content, job.Overwrite == OverwritePolicy.Overwrite, ct).ConfigureAwait(false);
            written.Add(path);
            onWritten?.Invoke(path);
        }

        return written;
    }

    /// <summary>
    /// Groups of jobs that would write to the same stem in the same resolved directory, so a caller
    /// can refuse before decoding. This includes directory aliases that lead to one destination.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<TranscriptionJob>> FindOutputCollisions(IEnumerable<TranscriptionJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        // Give every stem the same extension so it is resolved as a file path even when the
        // stem is empty, as with an input named .wav.
        return jobs
            .Where(job => job.Formats.Count > 0)
            .GroupBy(
                job => TranscriptOutputPath.ForWrite(Path.Combine(
                    OutputDirectoryFor(job), OutputStemFor(job) + TranscriptFormats.PlainText.FileExtension)),
                TranscriptOutputPath.Comparer)
            .Where(group => group.Count() > 1)
            .Select(group => (IReadOnlyList<TranscriptionJob>)group.ToList())
            .ToList();
    }

    private static string OutputDirectoryFor(TranscriptionJob job) =>
        job.OutputDirectory ?? Path.GetDirectoryName(Path.GetFullPath(job.InputPath)) ?? ".";

    private static string OutputStemFor(TranscriptionJob job) =>
        Path.GetFileNameWithoutExtension(job.InputPath) + job.StemSuffix;

    internal static string? ResolvePath(
        string directory, string stem, string extension, OverwritePolicy policy, Func<string, bool>? reserved = null)
    {
        var path = Path.Combine(directory, stem + extension);
        var isReserved = reserved?.Invoke(path) == true;
        if (!isReserved && !File.Exists(path))
        {
            return path;
        }

        switch (policy)
        {
            case OverwritePolicy.Overwrite:
                if (isReserved)
                {
                    throw new IOException($"Cannot overwrite the reserved file '{path}'.");
                }

                return path;

            case OverwritePolicy.Skip:
                return null;

            case OverwritePolicy.Rename:
            default:
                for (var i = 2; i < 1000; i++)
                {
                    var candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
                    if (reserved?.Invoke(candidate) != true && !File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                throw new IOException($"Could not find a free output name for '{stem}{extension}' in '{directory}'.");
        }
    }
}
