using System.Diagnostics;
using System.Globalization;
using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;
using Parakeet.Engine.Python;

namespace Parakeet.Cli;

/// <summary>
/// English, and nothing else: text in, text out, no audio and no ASR.
/// </summary>
/// <remarks>
/// <para>
/// Text-corpus scoring uses the same translator as <c>transcribe --translate</c> without ASR.
/// </para>
/// <para>
/// <b>One line in, one line out, in order.</b> A blank line comes back blank rather than being
/// dropped, for the same reason the translation contract yields an empty segment rather than
/// skipping it: a file whose line numbers no longer line up is a file nothing can be scored
/// against, and the misalignment is invisible until somebody reads the two side by side.
/// </para>
/// <para>
/// There is deliberately no beam, context or length option. Those are the degrees of freedom that
/// decide what English comes out, every published figure for this model was produced at one setting
/// of them, and a flag would make it easy to produce a number that describes nothing.
/// </para>
/// </remarks>
internal static class TranslateCommand
{
    public static async Task<int> RunAsync(CliContext context, ParsedCommandLine parsed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parsed);

        if (!CliInputs.TryResolveFileInputs(context, parsed, "translate needs at least one text file.", out var id))
        {
            return ExitCodes.UsageError;
        }

        var outputDirectory = parsed.Value("out");
        var files = PlanFiles(parsed.Positionals, outputDirectory, id, ct);

        var language = ParseSourceLanguage(context, parsed.Value("language"));
        var request = new TranslatorRequest
        {
            Fake = parsed.HasFlag("fake"),
            ModelId = parsed.Value("model"),
            ModelPath = parsed.Value("model-path"),
            Threads = TranscribeCommand.ParseThreads(parsed.Value("threads"), "--threads"),
            Backend = parsed.Value("backend"),
            AllowUnverifiedBackend = parsed.HasFlag("backend-unverified"),
            BackendOption = "--backend",
            RecogniserLanguages = language is null ? null : [language],
        };
        if (!request.Fake || request.HasEnglishSource)
        {
            TranslatorFactory.ValidateOptions(context, request);
        }

        var translator = new Lazy<Task<ITranscriptTranslator>>(() => CreateReportedTranslatorAsync(context, request, ct));
        try
        {
            return await TranslateFilesAsync(
                context, () => translator.Value, files, outputDirectory,
                request.HasEnglishSource, language is null && !request.Fake, ct).ConfigureAwait(false);
        }
        finally
        {
            if (translator.IsValueCreated && translator.Value.IsCompletedSuccessfully)
            {
                var loaded = await translator.Value.ConfigureAwait(false);
                await loaded.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string? ParseSourceLanguage(CliContext context, string? value)
    {
        var language = value?.Trim().ToLowerInvariant();
        if (language is null or "auto")
        {
            return null;
        }

        var supported = context.Catalog.TranslationModels.SelectMany(model => model.Languages)
            .Append(TranslationTarget.LanguageTag).Distinct(StringComparer.Ordinal).Order().ToArray();
        return supported.Contains(language, StringComparer.Ordinal)
            ? language
            : throw new CliUsageException($"Unsupported --language '{value}'. Choose auto or {string.Join(", ", supported)}.");
    }

    private static async Task<ITranscriptTranslator> CreateReportedTranslatorAsync(
        CliContext context, TranslatorRequest request, CancellationToken ct)
    {
        var translator = await TranslatorFactory.CreateAsync(context, request, ct).ConfigureAwait(false);
        try
        {
            TranslatorFactory.CheckSourceLanguage(translator);

            var capabilities = translator.Capabilities;
            context.WriteError(
                $"{capabilities.ModelId ?? capabilities.EngineName}: into {TranslationTarget.LanguageTag} only, " +
                $"{capabilities.Backend.ToString().ToLowerInvariant()}, no word timings" +
                $"{(capabilities.MaxSourceTokens is { } cap ? $", sources over {cap} tokens refused" : string.Empty)}.");
            if (capabilities.DecodeDescription is { } decode)
            {
                context.WriteError($"Decode: {decode}.");
            }

            return translator;
        }
        catch
        {
            await translator.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal readonly record struct TranslationFile(string Input, string Destination, string Stem);

    internal static IReadOnlyList<TranslationFile> PlanFiles(
        IReadOnlyList<string> inputs, string? outputDirectory, string? id, CancellationToken ct)
    {
        if (id is not null && (string.IsNullOrWhiteSpace(id) || id is "." or ".." ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new CliUsageException("--id must be a file name without a directory.");
        }

        // Reserve both an input's directory entry and its resolved target. Replacing an output
        // directory entry atomically leaves an existing file link's target and hard links intact.
        var inputPaths = inputs.SelectMany(input => TranscriptOutputPath.ForRead(input)
                .Select(path => (Path: path, Input: input)))
            .ToLookup(input => input.Path, TranscriptOutputPath.Comparer);
        var destinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<TranslationFile>(inputs.Count);

        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            var stem = id is { Length: > 0 } ? id : Path.GetFileNameWithoutExtension(input);
            var destination = Path.Combine(
                outputDirectory is { Length: > 0 } ? outputDirectory : Path.GetDirectoryName(input) ?? ".",
                stem + ".en.txt");

            var outputPath = TranscriptOutputPath.ForWrite(destination);
            if (destinations.TryGetValue(outputPath, out var earlier))
            {
                throw new CliUsageException(
                    $"{input} and {earlier} would both be written to {destination}. Give them different names, " +
                    "run them separately, or use --id on one file at a time.");
            }

            if (inputPaths[outputPath].FirstOrDefault().Input is { } clobbered)
            {
                throw new CliUsageException(
                    $"{input} would be written to {destination}, which is also an input ({clobbered}). " +
                    "Rename it, leave it out, or use --id or --out to put the output somewhere else.");
            }

            destinations.Add(outputPath, input);
            files.Add(new TranslationFile(input, destination, stem));
        }

        return files;
    }

    /// <summary>
    /// The verb's work once the translator exists: one output per input, line for line.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="RunAsync"/> so that a test can hand it a translator with a token
    /// limit, which the <c>--fake</c> one has no flag for — and a flag whose only purpose is to make
    /// a fake refuse would be a flag in the product for the tests' sake.
    /// </remarks>
    internal static Task<int> TranslateFilesAsync(
        CliContext context,
        ITranscriptTranslator translator,
        IReadOnlyList<TranslationFile> files,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(translator);
        return TranslateFilesAsync(context, () => Task.FromResult(translator), files, null,
            englishSource: false, detectEnglish: false, ct);
    }

    private static async Task<int> TranslateFilesAsync(
        CliContext context,
        Func<Task<ITranscriptTranslator>> getTranslator,
        IReadOnlyList<TranslationFile> files,
        string? outputDirectory,
        bool englishSource,
        bool detectEnglish,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(files);

        var copiedFiles = 0;
        var totalLines = 0;
        var totalElapsed = TimeSpan.Zero;

        foreach (var (path, destination, stem) in files)
        {
            ct.ThrowIfCancellationRequested();

            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous);
            var lines = englishSource ? [] : await ReadLinesAsync(input, ct).ConfigureAwait(false);
            if (englishSource || (detectEnglish && WindowsEnglishDetection.IsEnglish(lines, ct)))
            {
                EnsureOutputDirectory(outputDirectory);
                input.Position = 0;
                await TextOutput.CopyAtomicallyAsync(destination, input, overwrite: true, ct).ConfigureAwait(false);
                copiedFiles++;
                context.WriteLine($"{stem}: copied English unchanged -> {destination}");
                continue;
            }

            var translator = await getTranslator().ConfigureAwait(false);
            EnsureOutputDirectory(outputDirectory);
            var segments = ToSegments(lines);

            var started = Stopwatch.GetTimestamp();
            var english = new List<string>(lines.Length);

            try
            {
                await foreach (var segment in translator
                    .TranslateAsync(segments, TranslationOptions.Default, progress: null, ct)
                    .ConfigureAwait(false))
                {
                    if (english.Count < segments.Count)
                    {
                        var source = segments[english.Count];
                        if (segment.SourceSegmentIndex != source.SourceSegmentIndex
                            || segment.Start != source.Start || segment.End != source.End)
                        {
                            throw new InvalidOperationException(
                                $"The translator changed the line order or identity at line {english.Count + 1}. " +
                                "Nothing was written for this file.");
                        }
                    }

                    english.Add(segment.Text);
                }
            }
            catch (SegmentTooLongException refused)
            {
                // The refusal the help promises, by line number — counted from one, because a line
                // number is what the user has in front of them, where the exception counts segments
                // from zero for the transcript case. Until 2026-08-22 this was a stack trace.
                var detail = refused.Limit > 0
                    ? $"line {refused.SegmentIndex + 1} is {refused.Tokens} tokens, past this translator's limit of {refused.Limit}"
                    : $"line {refused.SegmentIndex + 1}: {refused.Message}";
                context.WriteError(
                    $"{path}: {detail}. It is refused rather than truncated: a shortened source comes back as fluent " +
                    "English with no sign that anything was dropped, so split the line and run again. Nothing was " +
                    "written for this file.");
                return ExitCodes.RuntimeError;
            }
            catch (InvalidOperationException broken)
            {
                // The translator broke its own contract — a defect to report in its own words, not
                // a trace to decode.
                context.WriteError($"{path}: {broken.Message}");
                return ExitCodes.RuntimeError;
            }

            var elapsed = Stopwatch.GetElapsedTime(started);

            if (english.Count != lines.Length)
            {
                // The driver enforces this for a transcript; this command builds its own segments,
                // so it checks its own counts rather than trusting them.
                context.WriteError(
                    $"{path}: {lines.Length} lines in and {english.Count} out. A pass that loses lines loses text.");
                return ExitCodes.RuntimeError;
            }

            var text = english.Count == 0 ? string.Empty : string.Join(Environment.NewLine, english) + Environment.NewLine;
            await TextOutput.WriteAtomicallyAsync(destination, text, overwrite: true, ct).ConfigureAwait(false);

            // The same flag `transcribe --translate` carries, because the failure it points at is a
            // property of the translation and not of where the text came from. Reported per line
            // rather than through TranslationNumerals.Describe: that names segments by timestamp,
            // and this command's segments are one synthetic second apiece, so "[00:03]" would be a
            // time that never existed where a line number is what the user has in front of them.
            var lostNumbers = new List<string>();
            for (var i = 0; i < english.Count; i++)
            {
                var missing = TranslationNumerals.Missing(lines[i], english[i]);
                if (missing.Count > 0)
                {
                    lostNumbers.Add($"line {i + 1} ({string.Join(", ", missing)})");
                }
            }

            if (lostNumbers.Count > 0)
            {
                context.WriteError(
                    $"{stem}: {lostNumbers.Count} of {lines.Length} lines carry a number the English does not, " +
                    string.Join("; ", lostNumbers.Take(5)) +
                    (lostNumbers.Count > 5 ? $"; and {lostNumbers.Count - 5} more" : string.Empty) +
                    ". A date or a quantity that changed in translation reads as confidently as one that did not.");
            }

            totalLines += lines.Length;
            totalElapsed += elapsed;

            context.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{stem}: {lines.Length} lines in {elapsed.TotalSeconds:F1} s " +
                $"({elapsed.TotalSeconds / Math.Max(1, lines.Length):F3} s/line) -> {destination}"));
        }

        var translatedFiles = files.Count - copiedFiles;
        if (translatedFiles > 1)
        {
            context.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{translatedFiles} files: {totalLines} lines in {totalElapsed.TotalMinutes:F1} min = " +
                $"{totalElapsed.TotalSeconds / Math.Max(1, totalLines):F3} s/line"));
        }

        return ExitCodes.Success;
    }

    private static void EnsureOutputDirectory(string? outputDirectory)
    {
        if (outputDirectory is { Length: > 0 })
        {
            Directory.CreateDirectory(outputDirectory);
        }
    }

    private static async Task<string[]> ReadLinesAsync(Stream input, CancellationToken ct)
    {
        using var reader = new StreamReader(input, leaveOpen: true);
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lines.Add(line);
        }

        return lines.ToArray();
    }

    /// <summary>One segment per input line, ordered by index with synthetic times.</summary>
    private static IReadOnlyList<TranscriptSegment> ToSegments(IReadOnlyList<string> lines)
    {
        var segments = new List<TranscriptSegment>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            segments.Add(new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(i),
                End = TimeSpan.FromSeconds(i + 1),
                Text = lines[i],
                SourceSegmentIndex = i,
            });
        }

        return segments;
    }
}
