using System.Globalization;
using Parakeet.Audio;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;
using Parakeet.Core.Tidying;
using Parakeet.Core.Translation;

namespace Parakeet.Cli;

internal static class TranscribeCommand
{
    /// <summary>
    /// What goes between a translated run's file name and its extension. SubRip has no comment
    /// syntax and plain text has no header, so for those two this is the only place the output
    /// can say it is not the language that was spoken; for the rest it is what keeps a
    /// translated run from overwriting a plain one under --overwrite.
    /// </summary>
    private const string TranslatedInfix = "." + TranslationTarget.LanguageTag;

    private static readonly OptInPass TranscriptExport = new("Transcript export", "some requested transcript files");
    private static readonly OptInPass TidyTraceExport = new("Tidy trace export", "the tidy trace");

    private sealed record PlannedOutput(string InputPath, string Version, string Path, bool IsTrace = false);

    public static async Task<int> RunAsync(CliContext context, ParsedCommandLine parsed, CancellationToken ct)
    {
        if (parsed.Positionals.Count == 0)
        {
            context.WriteError("transcribe needs at least one input file.");
            return ExitCodes.UsageError;
        }

        var formats = CommandLineParser.SplitList(parsed.Values("format"));
        if (formats.Count == 0)
        {
            formats = ["txt"];
        }

        foreach (var format in formats)
        {
            if (!TranscriptFormats.TryGet(format, out _))
            {
                context.WriteError(
                    $"Unknown format '{format}'. Known formats: {string.Join(", ", TranscriptFormats.Ids)}.");
                return ExitCodes.UsageError;
            }
        }

        // Canonical from here on, because everything below reads this list and only the writer
        // resolved its aliases: the rttm guard a few lines down and the word-timed refusal in
        // TranslatorFactory compared the typed spelling against a canonical id, so `-f .rttm`
        // wrote the empty .rttm the guard exists to refuse and `-f words --translate` wrote the
        // word-timed file the refusal names — and `-f vtt,webvtt` wrote one file twice, the second
        // as `name (2).vtt`. One spelling per format, once, for every guard, the jobs and the writer.
        formats = TranscriptFormats.Canonical(formats);

        var overwrite = (parsed.HasFlag("overwrite"), parsed.HasFlag("skip-existing")) switch
        {
            (true, true) => throw new CliUsageException("--overwrite and --skip-existing contradict each other."),
            (true, false) => OverwritePolicy.Overwrite,
            (false, true) => OverwritePolicy.Skip,
            _ => OverwritePolicy.Rename,
        };

        var options = BuildOptions(parsed);
        var quiet = parsed.HasFlag("quiet");
        var speakerOptions = BuildSpeakerOptions(parsed);
        var translationOptions = BuildTranslationOptions(parsed);
        var tidyOptions = BuildTidyOptions(parsed);

        if (speakerOptions is null && formats.Contains(TranscriptFormats.Rttm.Id, StringComparer.OrdinalIgnoreCase))
        {
            throw new CliUsageException(
                "-f rttm carries speaker turns, and there are none without --speakers; an empty .rttm would be written. " +
                "Add --speakers or drop the format.");
        }

        var jobs = parsed.Positionals
            .Select(path => new TranscriptionJob
            {
                InputPath = path,
                Formats = formats,
                OutputDirectory = parsed.Value("out"),
                Overwrite = overwrite,

                // What makes a translated run's output its own rather than the transcription run's.
                StemSuffix = translationOptions is null ? string.Empty : TranslatedInfix,
            })
            .ToList();

        // Every destination, including the tidy beside each primary document and the spoken
        // fallback when translation fails. Checking only the primary stems let a.wav's tidy
        // overwrite a.tidy.wav's transcript. Include extensions too: .words.vtt can collide with
        // a plain .vtt from another input even when their stems differ. As with the existing
        // batch collision refusal, this is checked before decoding under every overwrite policy.
        var traces = PlanTraceFiles(jobs, parsed.Value("tidy-trace")).ToList();
        var planned = PlanOutputFiles(jobs, tidyOptions is not null, translationOptions is not null)
            .Concat(traces).ToList();
        var inputPaths = jobs.SelectMany(job => TranscriptOutputPath.ForRead(job.InputPath)
            .Select(path => (Path: path, job.InputPath)))
            .ToLookup(input => input.Path, TranscriptOutputPath.Comparer);

        // A trace replaces an existing file at its explicit destination. A normal export can
        // instead rename or skip when it meets an input, depending on the selected policy.
        if (parsed.Value("tidy-trace") is { Length: > 0 } traceBase
            && inputPaths[TranscriptOutputPath.ForWrite(traceBase)].FirstOrDefault().InputPath is { } traceInput)
        {
            throw new CliUsageException($"The tidy trace path '{traceBase}' is an input recording ('{traceInput}'). Choose a different --tidy-trace path.");
        }

        foreach (var output in planned.Where(output => output.IsTrace || overwrite == OverwritePolicy.Overwrite))
        {
            if (inputPaths[TranscriptOutputPath.ForWrite(output.Path)].FirstOrDefault().InputPath is { } input)
            {
                throw new CliUsageException($"The {output.Version} from '{output.InputPath}' would overwrite the input recording '{input}' at '{output.Path}'. Choose a different output path.");
            }
        }

        foreach (var trace in traces)
        {
            ValidateTraceDestination(trace.Path);
        }

        var outputCollisions = planned
            .GroupBy(output => TranscriptOutputPath.ForWrite(output.Path), TranscriptOutputPath.Comparer)
            .Where(group => group.Count() > 1);
        foreach (var collision in outputCollisions)
        {
            var remedy = collision.Any(output => output.IsTrace)
                ? "Choose a different --tidy-trace path or output directory."
                : "Give the inputs different names, run them separately, or give each its own --out directory.";
            context.WriteError(
                $"{string.Join(" and ", collision.Select(output => $"The {output.Version} from '{output.InputPath}'"))} " +
                $"would be written to the same file: {collision.Key}. {remedy}");
            return ExitCodes.UsageError;
        }

        // A renamed output could reach a later input or trace even when its preferred name was
        // checked above. Reserve those paths for the writer as well.
        var reserved = inputPaths.Select(group => group.Key)
            .Concat(traces.Select(trace => TranscriptOutputPath.ForWrite(trace.Path)))
            .ToHashSet(TranscriptOutputPath.Comparer);
        jobs = jobs.Select(job => job with { ReservedOutputPaths = reserved }).ToList();
        var tracePaths = traces.ToDictionary(trace => trace.InputPath, trace => trace.Path, TranscriptOutputPath.Comparer);

        // The speech detector, resolved before the ASR engine for the reason the diariser is below:
        // "download the speech-detection model" is the answer to --vad neural, and it should arrive
        // before the ASR weights load rather than after. One detector for the whole command —
        // every file opens its own stream on it — disposed with the command.
        using var speechDetector = SpeechDetectorFactory.Create(context, parsed);
        options = options with { SpeechDetector = speechDetector };

        // Resolved before anything else, for the same reason the diariser is: the answer to
        // "--translate, and this build has no translator" is not a message about the ASR weights,
        // and it is not one that arrives after a three-hour decode.
        if (translationOptions is not null)
        {
            TranslatorFactory.Resolve(context, TranslationRequestFrom(context, parsed), formats);
        }

        // And the tidier, for the same reason: "the tidying model is not installed" and "no
        // llama-server drop is vendored" are answers to --tidy, and they arrive before the
        // recogniser's weights load.
        if (tidyOptions is not null)
        {
            TidierFactory.Resolve(context, TidyRequestFrom(parsed, tidyOptions));
        }

        // Resolved before the ASR engine, and only resolved — the labeller itself is built below,
        // after the engine, so the "using the canned X" messages stay in their old order. The point
        // is the message a user gets when the diariser is missing: "download the ASR model you have
        // not got" is the wrong answer to --speakers, and it is the answer they would get if the
        // engine were the first thing to fail.
        var labellerRequest = speakerOptions is null ? null : new LabellerRequest
        {
            Fake = parsed.HasFlag("fake"),
            ModelId = parsed.Value("speaker-model"),
            ModelPath = parsed.Value("speaker-model-path"),
            Threads = ParseThreads(parsed.Value("speaker-threads"), "--speaker-threads"),
            Backend = parsed.Value("speaker-backend"),
            NativeDirectory = parsed.Value("native-dir"),
        };

        var nativeSpeakers = false;
        if (labellerRequest is { Fake: false })
        {
            var (speakerPath, descriptor) = LabellerFactory.ResolveModel(context, labellerRequest);
            nativeSpeakers = LabellerFactory.UsesNemotron(speakerPath, descriptor);
        }
        var requestedBackend = EngineFactory.ParseBackend(parsed.Value("backend"), parsed.Value("native-dir"));
        var disableVulkanBFloat16 = EngineFactory.ParseVulkanBFloat16(
            parsed.HasFlag("vk-disable-bf16"), parsed.HasFlag("vk-bf16"));
        if (nativeSpeakers)
        {
            // The labeller loads first. An explicitly chosen GPU can also serve automatic ASR;
            // when diarisation runs on CPU, let it register the companion ASR GPU without using it.
            if (LabellerFactory.ResolveNemotronBackend(labellerRequest!) == ComputeBackend.Vulkan &&
                parsed.Value("backend") is null)
            {
                requestedBackend = ComputeBackend.Vulkan;
            }
            labellerRequest = labellerRequest! with
            {
                RegistrationBackend = requestedBackend,
                DisableVulkanBFloat16 = disableVulkanBFloat16,
            };
        }

        await using var engine = EngineFactory.Create(context, new EngineRequest
        {
            Fake = parsed.HasFlag("fake"),
            ModelId = parsed.Value("model"),
            ModelPath = parsed.Value("model-path"),
            Backend = requestedBackend,
            NativeDirectory = parsed.Value("native-dir"),
            DisableVulkanBFloat16 = disableVulkanBFloat16,
        });

        if (parsed.HasFlag("fake"))
        {
            context.WriteError("Using the canned engine: the audio pipeline is real, the words are not.");
        }

        await using var labeller = labellerRequest is null
            ? null
            : await LabellerFactory.CreateAsync(context, labellerRequest, speakerOptions!, ct).ConfigureAwait(false);

        // The other opt-in, created after the labeller because it runs after it. Its capabilities
        // are checked against the formats now rather than at write time: refusing a file's fourth
        // output after the first three have been written is not a refusal.
        await using var translator = translationOptions is null
            ? null
            : await TranslatorFactory.CreateAsync(context, TranslationRequestFrom(context, parsed), ct).ConfigureAwait(false);

        if (translator is not null)
        {
            TranslatorFactory.Check(translator, formats);
            TranslatorFactory.ReportIgnoredContext(context, translator, translationOptions!);
            WarnAboutLanguageHint(context, parsed);
        }

        // The tidier, loaded before any file is decoded: its child has to be healthy before the
        // first segment arrives, because the stage feeds it segments as the recogniser produces
        // them rather than after the file is done.
        await using var tidier = tidyOptions is null
            ? null
            : await TidierFactory.CreateAsync(context, TidyRequestFrom(parsed, tidyOptions), ct).ConfigureAwait(false);

        WarnAboutThreads(context, parsed, engine);

        var backendWasNamed = parsed.Value("backend") is { Length: > 0 };
        var ensureEngineLoadedAsync = CreateEngineLoader(
            context, engine, requestedBackend, backendWasNamed, parsed.HasFlag("fake"));

        var runner = new BatchTranscriptionRunner((job, progress, token) => RunOneAsync(
            context, engine, ensureEngineLoadedAsync, labeller, translator, job, options, speakerOptions,
            translationOptions, tidier, tidyOptions, progress, quiet, token, tracePaths.GetValueOrDefault(job.InputPath)));

        var results = await runner.RunAsync(jobs, progress: null, ct).ConfigureAwait(false);

        return Report(context, results, quiet);
    }

    private static IEnumerable<PlannedOutput> PlanOutputFiles(
        IReadOnlyList<TranscriptionJob> jobs, bool tidy, bool translate)
    {
        foreach (var job in jobs)
        {
            var versions = new List<(TranscriptionJob Job, string Name)>
            {
                (job, translate ? "English transcript" : "transcript"),
            };
            if (translate)
            {
                versions.Add((job with { StemSuffix = string.Empty }, "spoken transcript if translation fails"));
            }

            if (tidy)
            {
                // Uses the writer's own version of the job, including its omitted RTTM output.
                versions.Add((job.ForTidiedVersion(), "tidied transcript"));
            }

            foreach (var (version, name) in versions)
            {
                var directory = Path.GetFullPath(
                    version.OutputDirectory ?? Path.GetDirectoryName(Path.GetFullPath(version.InputPath)) ?? ".");
                var stem = Path.GetFileNameWithoutExtension(version.InputPath) + version.StemSuffix;
                foreach (var format in version.Formats)
                {
                    yield return new PlannedOutput(version.InputPath, name,
                        Path.Combine(directory, stem + TranscriptFormats.Get(format).FileExtension));
                }
            }
        }
    }

    private static IEnumerable<PlannedOutput> PlanTraceFiles(IReadOnlyList<TranscriptionJob> jobs, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            yield break;
        }

        path = Path.GetFullPath(path);
        if (jobs.Count == 1)
        {
            yield return new PlannedOutput(jobs[0].InputPath, "tidy trace", path, IsTrace: true);
            yield break;
        }

        var directory = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 0; i < jobs.Count; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{stem} ({i + 1}){extension}");
            yield return new PlannedOutput(jobs[i].InputPath, "tidy trace", Path.Combine(directory, name), IsTrace: true);
        }
    }

    private static void ValidateTraceDestination(string path)
    {
        if (Directory.Exists(path))
        {
            throw new CliUsageException($"The tidy trace destination '{path}' is a directory. Choose a file path for --tidy-trace.");
        }

        for (var directory = Path.GetDirectoryName(path);
            directory is not null && !Directory.Exists(directory);
            directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(directory))
            {
                throw new CliUsageException($"The tidy trace directory '{directory}' is a file. Choose a different --tidy-trace path.");
            }
        }
    }

    private static TranscriptionOptions BuildOptions(ParsedCommandLine parsed)
    {
        var maxSegment = TimeSpan.FromSeconds(30);
        if (parsed.Value("max-segment") is { Length: > 0 } raw)
        {
            if (!CommandLineParser.TryParseDouble(raw, out var seconds) || !double.IsFinite(seconds) || seconds <= 0)
            {
                throw new CliUsageException($"--max-segment needs a finite positive number of seconds, got '{raw}'.");
            }

            if (seconds > TimeSpan.FromMinutes(5).TotalSeconds)
            {
                throw new CliUsageException($"--max-segment supports at most 300 seconds, got '{raw}'.");
            }

            maxSegment = TimeSpan.FromSeconds(seconds);
        }

        int? threads = null;
        if (parsed.Value("threads") is { Length: > 0 } threadText)
        {
            if (!CommandLineParser.TryParseInt(threadText, out var value) || value < 1)
            {
                throw new CliUsageException($"--threads needs a positive integer, got '{threadText}'.");
            }

            threads = value;
        }

        var options = new TranscriptionOptions
        {
            Language = EngineFactory.ParseLanguage(parsed.Value("language")),
            ThreadCount = threads,
            MaxSegmentLength = maxSegment,
            VoiceActivity = parsed.HasFlag("no-vad")
                ? VoiceActivityOptions.Disabled with { MaxSegmentLength = maxSegment }
                : VoiceActivityOptions.Default with { MaxSegmentLength = maxSegment },
        };

        options.Validate();
        return options;
    }

    /// <summary>Null when <c>--speakers</c> was not given: the whole feature is behind that flag.</summary>
    private static SpeakerLabellingOptions? BuildSpeakerOptions(ParsedCommandLine parsed)
    {
        if (!parsed.HasFlag("speakers"))
        {
            if (parsed.Value("speaker-count") is { Length: > 0 })
            {
                throw new CliUsageException("--speaker-count only means something with --speakers.");
            }

            return null;
        }

        int? count = null;
        if (parsed.Value("speaker-count") is { Length: > 0 } countText)
        {
            if (!CommandLineParser.TryParseInt(countText, out var value) || value < 1)
            {
                throw new CliUsageException($"--speaker-count needs a positive integer, got '{countText}'.");
            }

            count = value;
        }

        var options = new SpeakerLabellingOptions { SpeakerCount = count };
        options.Validate();
        return options;
    }

    /// <summary>Which translation model the flags ask for, resolved the same way twice.</summary>
    /// <remarks>
    /// Built in one place because <c>--translate</c> resolves its model twice: once up front so a
    /// missing translator is reported before the ASR weights load, and once for real after.
    /// Two copies of this would be two chances for the pre-flight check to resolve a different
    /// model from the one that runs.
    /// </remarks>
    private static TranslatorRequest TranslationRequestFrom(CliContext context, ParsedCommandLine parsed)
    {
        var (recogniserId, recogniserLanguages) = RecogniserFor(context, parsed);
        return new TranslatorRequest
        {
            Fake = parsed.HasFlag("fake"),
            ModelId = parsed.Value("translate-model"),
            ModelPath = parsed.Value("translate-model-path"),
            Threads = ParseThreads(parsed.Value("translate-threads"), "--translate-threads"),
            Backend = parsed.Value("translate-backend"),
            AllowUnverifiedBackend = parsed.HasFlag("translate-backend-unverified"),
            RecogniserId = recogniserId,
            RecogniserLanguages = EngineFactory.ParseLanguage(parsed.Value("language")) is { } source ? [source] : recogniserLanguages,
        };
    }

    /// <summary>
    /// The recogniser the flags name, as the translator's choice needs it: its id and the languages
    /// it declares. Looked up and not resolved — whether it is installed is the engine's question,
    /// asked where it always was, so the message for a missing recogniser stays the engine's.
    /// </summary>
    /// <remarks>
    /// A model file given by path has no catalogue entry and so declares no languages; the empty
    /// list says that, and the factory refuses to choose for it rather than guessing. The same is
    /// true of <c>--fake</c>, which the factory answers before it ever looks.
    /// </remarks>
    private static (string Id, IReadOnlyList<string> Languages) RecogniserFor(CliContext context, ParsedCommandLine parsed)
    {
        if (parsed.Value("model-path") is { Length: > 0 } path)
        {
            return (Path.GetFileName(path), []);
        }

        if (parsed.Value("model") is { Length: > 0 } id)
        {
            return context.Catalog.TryGet(id, out var named) ? (named.Id, named.Languages) : (id, []);
        }

        return context.Catalog.Recommended is { } recommended
            ? (recommended.Id, recommended.Languages)
            : ("the speech model", []);
    }

    /// <summary>Null when <c>--tidy</c> was not given: the whole stage is behind that flag.</summary>
    private static TidyOptions? BuildTidyOptions(ParsedCommandLine parsed)
    {
        if (!parsed.HasFlag("tidy"))
        {
            foreach (var flag in new[] { "tidy-model-path", "tidy-backend", "tidy-server-root", "tidy-unit", "tidy-shape", "tidy-trace" })
            {
                if (parsed.Value(flag) is { Length: > 0 })
                {
                    throw new CliUsageException($"--{flag} only means something with --tidy.");
                }
            }

            return null;
        }

        var options = TidyOptions.Default with
        {
            Unit = parsed.Value("tidy-unit") switch
            {
                null or "" => TidyOptions.Default.Unit,
                "segment" => TidyUnitKind.Segment,
                "run" => TidyUnitKind.JoinedRun,
                "sentence" => TidyUnitKind.SentenceRun,
                var other => throw new CliUsageException($"--tidy-unit takes segment, run or sentence, not '{other}'."),
            },
            Shape = parsed.Value("tidy-shape") switch
            {
                null or "" or "tandem" => TidyShape.Tandem,
                "pass" => TidyShape.Pass,
                var other => throw new CliUsageException($"--tidy-shape takes tandem or pass, not '{other}'."),
            },
        };
        options.Validate();
        return options;
    }

    /// <summary>Which tidying model the flags ask for, resolved the same way twice — once up front, once for real.</summary>
    private static TidierRequest TidyRequestFrom(ParsedCommandLine parsed, TidyOptions options) => new()
    {
        Fake = parsed.HasFlag("fake"),
        ModelPath = parsed.Value("tidy-model-path"),
        Backend = parsed.Value("tidy-backend") is { Length: > 0 } backend ? EngineFactory.ParseBackend(backend) : null,
        ServerRoot = parsed.Value("tidy-server-root"),
        Concurrency = options.Concurrency,
    };

    /// <summary>Null when <c>--translate</c> was not given: the whole pass is behind that flag.</summary>
    private static TranslationOptions? BuildTranslationOptions(ParsedCommandLine parsed)
    {
        if (!parsed.HasFlag("translate"))
        {
            if (parsed.Value("context-segments") is { Length: > 0 })
            {
                throw new CliUsageException("--context-segments only means something with --translate.");
            }

            return null;
        }

        var contextSegments = 0;
        if (parsed.Value("context-segments") is { Length: > 0 } text)
        {
            if (!CommandLineParser.TryParseInt(text, out var value) || value < 0)
            {
                throw new CliUsageException($"--context-segments needs a non-negative integer, got '{text}'.");
            }

            contextSegments = value;
        }

        var options = new TranslationOptions { ContextSegments = contextSegments };
        options.Validate();
        return options;
    }

    /// <summary>
    /// The spoken language can select a translator. Its target is always English.
    /// </summary>
    private static void WarnAboutLanguageHint(CliContext context, ParsedCommandLine parsed)
    {
        if (parsed.Value("language") is not { Length: > 0 } hint)
        {
            return;
        }

        context.WriteError(
            $"--language {hint} specifies the spoken language, not a translation target. --translate writes English.");
    }

    /// <summary>
    /// Parses a thread count. <paramref name="option"/> is the flag the caller's own command spells
    /// it with — <c>transcribe</c> has <c>--speaker-threads</c> and <c>diarise</c> has
    /// <c>--threads</c>, and a shared message that names one of them tells half its users to fix a
    /// flag their command does not have.
    /// </summary>
    internal static int ParseThreads(string? value, string option)
    {
        if (value is not { Length: > 0 })
        {
            return 0;
        }

        if (!CommandLineParser.TryParseInt(value, out var threads) || threads < 0)
        {
            throw new CliUsageException($"{option} needs a non-negative integer, got '{value}'.");
        }

        return threads;
    }

    /// <summary>
    /// Loads the engine and describes the outcome when the backend that came back is not the
    /// backend that was asked for. Null when they agree, which is every ordinary run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing in this command reported the loaded backend at all until 2026-08-20, which was
    /// survivable while a bare <c>--backend</c> always meant Vulkan: the fallback from there is
    /// CPU, and the user had typed nothing to be contradicted. It stopped being survivable when the
    /// default became "the fastest tier on disk". A machine carrying the CUDA drop with no working
    /// driver behind it now silently resolves to CUDA, fails, and lands on CPU — twelve times
    /// slower than the CUDA it was reaching for and seven times slower than the Vulkan it skipped,
    /// with no line of output to say why a job that used to take four minutes took fifty.
    /// </para>
    /// <para>
    /// It names Vulkan when CUDA falls through because the loader's chain is CUDA then CPU and
    /// never CUDA then Vulkan — deliberately, so that a deliberate CUDA request fails loudly — and
    /// a reader who did not choose CUDA needs telling that the middle tier is still there and how
    /// to ask for it. On stderr, with the other notices, so a piped transcript is unaffected.
    /// </para>
    /// <para>
    /// Cohere reports the backend only after loading the model. Compare it with the
    /// requested backend then, so a GPU fallback is visible to the caller.
    /// </para>
    /// </remarks>
    internal static async ValueTask<string?> LoadAndDescribeBackendAsync(
        ITranscriptionEngine engine, ComputeBackend requested, bool wasNamed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(engine);

        await engine.LoadAsync(ct).ConfigureAwait(false);
        return DescribeBackendFallback(requested, engine.Capabilities.Backend, wasNamed);
    }

    internal static Func<CancellationToken, ValueTask> CreateEngineLoader(
        CliContext context, ITranscriptionEngine engine, ComputeBackend requested, bool wasNamed, bool usingFake)
    {
        // A failed load can be retried on the next file. Only a successful load can tell us the
        // actual backend. The fake intentionally reports CPU regardless of the requested backend.
        var backendChecked = usingFake;
        return async ct =>
        {
            if (backendChecked)
            {
                await engine.LoadAsync(ct).ConfigureAwait(false);
                return;
            }

            var fallback = await LoadAndDescribeBackendAsync(engine, requested, wasNamed, ct).ConfigureAwait(false);
            backendChecked = true;
            if (fallback is not null)
            {
                context.WriteError(fallback);
            }
        };
    }

    /// <summary>
    /// The message, given the two backends and whether the user named one. Split from the load so
    /// that the wording is checkable without a model on disk, which is all CI has.
    /// </summary>
    internal static string? DescribeBackendFallback(
        ComputeBackend requested, ComputeBackend? loaded, bool wasNamed)
    {
        if (loaded == requested)
        {
            return null;
        }

        static string Name(ComputeBackend backend) => backend.ToString().ToLowerInvariant();

        var how = wasNamed
            ? $"{Name(requested)} was requested"
            : $"{Name(requested)} was chosen automatically, because this build carries its binaries,";

        if (loaded is null)
        {
            // Not a fallback — nothing is known either way. The library was found where its backend
            // cannot be read off its path, and until 2026-08-22 the requested one was recorded in
            // its place, which is how a flat CPU build became "vulkan" in a transcript's provenance.
            return $"{how} but the native loader found its library in a directory with no backend name, a flat " +
                   "layout, or the system search path, so which backend is running is not known and the " +
                   "transcript records none.";
        }

        var suggestion = requested == ComputeBackend.Cuda && loaded != ComputeBackend.Vulkan
            ? "  Vulkan is not tried after CUDA; pass --backend vulkan for the other GPU tier."
            : string.Empty;

        return $"{how} but the native loader fell back to {Name(loaded.Value)}.{suggestion}";
    }

    private static void WarnAboutThreads(CliContext context, ParsedCommandLine parsed, ITranscriptionEngine engine)
    {
        if (parsed.Value("threads") is not { Length: > 0 } || engine.Capabilities.SupportsThreadCount)
        {
            return;
        }

        context.WriteError(
            "--threads was given but this engine takes no thread count.");
    }

    internal static async Task<JobResult> RunOneAsync(
        CliContext context,
        ITranscriptionEngine engine,
        Func<CancellationToken, ValueTask> ensureEngineLoaded,
        ISpeakerLabeller? labeller,
        ITranscriptTranslator? translator,
        TranscriptionJob job,
        TranscriptionOptions options,
        SpeakerLabellingOptions? speakerOptions,
        TranslationOptions? translationOptions,
        ITranscriptTidier? tidier,
        TidyOptions? tidyOptions,
        IProgress<TranscriptionProgress>? _,
        bool quiet,
        CancellationToken ct,
        string? tidyTracePath = null)
    {
        var started = DateTimeOffset.UtcNow;

        if (!File.Exists(job.InputPath))
        {
            return new JobResult
            {
                Job = job,
                State = JobState.Failed,
                Error = $"File not found: {job.InputPath}",
            };
        }

        // After the file is known to be there and before its audio is opened: a queue of names that
        // are all typos should not pay for a model load, and a fallback to CPU has to be on screen
        // before the decode it explains rather than after it. Idempotent — only the first file
        // through here loads anything.
        await ensureEngineLoaded(ct).ConfigureAwait(false);

        await using var audio = AudioSources.Open(job.InputPath);

        IProgress<TranscriptionProgress>? progress = null;
        if (!quiet && context.Interactive)
        {
            progress = new Progress<TranscriptionProgress>(p => WriteProgress(context, job, p));
        }

        // The tidy stage, beside the recogniser: every segment goes to it as it is produced, a
        // few are in flight against the model at any time, and the stage is completed after the
        // other passes below — nothing here waits on it before the transcript is whole. Under the
        // pass shape the same stage is fed the finished transcript instead, all at once.
        await using var stage = tidier is not null && tidyOptions is not null
            ? new TidyStage(tidier, tidyOptions, ct: ct)
            : null;
        var tandem = stage is not null && tidyOptions?.Shape == TidyShape.Tandem;

        var document = await TranscriptionRunner.RunAsync(
            engine, audio, options, job.DisplayName, progress, ct,
            onSegment: tandem ? segment => stage!.Enqueue(segment) : null).ConfigureAwait(false);

        // On the stage's clock: when the plain transcript was complete, which is the moment the
        // tidied version's lag behind it is measured from.
        var transcriptCompleteAt = stage?.Elapsed;

        // The segments the stage was fed, before the speaker pass cuts them: the tidied version
        // is assembled against these, then given the speakers.
        var raw = document;

        if (stage is not null && !tandem)
        {
            foreach (var segment in raw.Segments)
            {
                stage.Enqueue(segment);
            }
        }

        // The two opt-in passes below can fail where the transcript did not — a file the sidecar
        // could not read, a segment refused for its length, a child that died — and when one does,
        // the transcript is written without it and this file says so, rather than the finished
        // decode going unwritten. What the pass was for is a decoration of the words; the words are
        // what was waited for. The failure is printed here, when it happens, because in a long
        // batch "file three had no speakers" is worth knowing before file forty has been decoded;
        // Report reads the same list for the exit code and does not print it twice.
        var failures = new List<PassFailure>();

        string? speakerWarning = null;
        if (labeller is not null && speakerOptions is not null)
        {
            async Task<TranscriptDocument> LabelAsync()
            {
                // Both audio sources are single-read, so the second pass opens the file again. That
                // is a second decode of the whole file, and it is a cost only the opt-in pays.
                await using var second = AudioSources.Open(job.InputPath);

                // Before the labeller decodes a sample, and it is the one warning here that is about
                // the file rather than about the request: past where this labeller's output has been
                // established, the speaker labels are a guess and nothing after the run will say so.
                if (SpeakerLabelling.DescribeDurationRisk(labeller.Capabilities, second.Duration) is { } longRun)
                {
                    context.WriteError($"WARNING: {job.InputPath}: {longRun}");
                }

                return await SpeakerLabelling.LabelAsync(
                    document, labeller, second, speakerOptions, progress, ct).ConfigureAwait(false);
            }

            var (labelled, failure) = await OptInPass.Speakers.RunAsync(document, LabelAsync).ConfigureAwait(false);
            document = labelled;

            if (failure is null)
            {
                speakerWarning = SpeakerLabelling.DescribeLimit(labeller, document);

                // A merge the user's own --speaker-count asked for is still a merge, and the seconds
                // beside each one are its evidence: near zero is one voice that drifted onto a second
                // label, a large number is two people the count has just put under one name. Read off
                // the document, which is also where the saved transcript's copy comes from, so the line
                // printed here and the record archived beside it cannot disagree.
                foreach (var merge in document.SpeakerFolds)
                {
                    context.WriteError($"{job.InputPath}: merged {merge.Describe()}.");
                }
            }
            else
            {
                failures.Add(failure);
                context.WriteError($"{job.InputPath}: {failure.Describe()}");
            }
        }

        // Last, and after the speakers on purpose: SpeakerAssignment attributes a speaker per word
        // and cuts segments where the speaker changes, and a translated segment has no words. Run
        // the other way round it would fall back to "whoever talks most across the span" on every
        // segment — a coarser label, arrived at silently.
        //
        // The transcript as the engine wrote it is kept: the anomalies reported below are about
        // what was heard, and translation destroys both signals they rest on — a translated segment
        // has no word confidences, and a stretch the model emitted in another script comes back as
        // English prose. Reading them off the translation would quietly stop reporting either.
        var transcribed = document;
        string? numeralWarning = null;
        if (translator is not null && translationOptions is not null)
        {
            var (english, failure) = await OptInPass.Translation.RunAsync(
                document,
                () => TranscriptTranslation.TranslateAsync(document, translator, translationOptions, progress, ct))
                .ConfigureAwait(false);

            if (failure is null)
            {
                document = english;

                // Dates and figures are what a listener checks a transcript for, and they are where a
                // two-model cascade meets worst. Compared against the transcript as the engine wrote
                // it, which is what `transcribed` is being kept for, so the comparison is against what
                // was heard rather than against a second reading of the English.
                // Against the units the translator was actually given — the sentences — not the
                // segments: the English pairs with those by index, and a segment of three
                // sentences is three English segments now.
                numeralWarning = TranslationNumerals.Describe(TranscriptTranslation.Units(transcribed), document.Segments);
            }
            else
            {
                failures.Add(failure);
                context.WriteError($"{job.InputPath}: {failure.Describe()}");
            }
        }

        // The tidy, last: its stage has been running since the first segment, and completing it
        // here is a wait on whatever backlog the recogniser left it. A failure leaves the
        // transcript whole, on the other passes' terms, and the tidied version is the spoken
        // document's edit with the spoken document's speakers put on it.
        TranscriptDocument? tidied = null;
        string? tidyWarning = null;
        TimeSpan? tidyCompleteAt = null;
        if (stage is not null && tidier is not null)
        {
            TidySummary? summary = null;

            async Task<TranscriptDocument> CompleteTidyAsync()
            {
                var outcomes = await stage.CompleteAsync().ConfigureAwait(false);
                var (assembled, tidySummary) = TranscriptTidy.Assemble(raw, outcomes, tidier.Capabilities);
                summary = tidySummary;
                return TranscriptTidy.WithSpeakersOf(assembled, transcribed, speakerOptions);
            }

            var (result, failure) = await OptInPass.Tidy.RunAsync(raw, CompleteTidyAsync).ConfigureAwait(false);
            if (failure is null)
            {
                tidied = result;
                tidyWarning = summary?.Describe();
                tidyCompleteAt = stage.Elapsed;
            }
            else
            {
                failures.Add(failure);
                context.WriteError($"{job.InputPath}: {failure.Describe()}");
            }

        }

        if (!quiet && context.Interactive)
        {
            context.Error.Write('\r');
            context.Error.Write(new string(' ', 78));
            context.Error.Write('\r');
        }

        // Written as what it is: a transcript the translation failed on is the spoken one and goes
        // under the plain name rather than the .en one that promises English, and one the speaker
        // pass failed on has no turns for an .rttm to carry.
        var files = new List<string>();
        try
        {
            await TranscriptWriter.WriteAsync(document, job.WithoutFailedPasses(failures), ct: ct, onWritten: files.Add)
                .ConfigureAwait(false);

            if (tidied is not null)
            {
                await TranscriptWriter.WriteAsync(tidied, job.ForTidiedVersion(), ct: ct, onWritten: files.Add)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (files.Count > 0 && exception is IOException or UnauthorizedAccessException)
        {
            RecordOutputFailure(TranscriptExport, exception);
        }

        // Save the user's transcripts before optional diagnostics. A trace I/O error is a
        // partial failure and must keep both the files already written and their reporting.
        if (stage is not null && tidyTracePath is { Length: > 0 })
        {
            try
            {
                await TidyTraceWriter.WriteAsync(
                    tidyTracePath, stage, tidyOptions!, raw.Segments.Count, transcriptCompleteAt ?? TimeSpan.Zero,
                    tidyCompleteAt, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RecordOutputFailure(TidyTraceExport, exception);
            }
        }

        void RecordOutputFailure(OptInPass pass, Exception exception)
        {
            var failure = new PassFailure(pass, exception.Message, exception);
            failures.Add(failure);
            context.WriteError($"{job.InputPath}: {failure.Describe()}");
        }

        return new JobResult
        {
            Job = job,
            State = JobState.Completed,
            Document = document,
            TidiedDocument = tidied,
            OutputFiles = files,
            Elapsed = DateTimeOffset.UtcNow - started,
            FailedPasses = failures,
            // Silence wins when both apply: an empty transcript has no segments to flag, and the
            // reason it is empty is the only thing worth saying about it. A labeller at its speaker
            // cap is said after either, because it is about the names and not the words. A number
            // the English lost is said next, because it is about one segment rather than the file.
            // What the tidy refused or replaced is said last: it is about the edited copy, not the
            // transcript.
            Warning = Join(
                Join(
                    Join(
                        Join(
                            DescribeSilence(engine, transcribed) ?? DescribeAnomalies(transcribed, options),
                            DescribeUnsegmented(engine, transcribed)),
                        speakerWarning),
                    numeralWarning),
                tidyWarning),
        };
    }

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first} {second}";

    /// <summary>
    /// Turns "the transcript is empty" into an explanation. An empty file with no message is
    /// indistinguishable from a broken install, and it is the single most common way a local
    /// transcription tool wastes somebody's afternoon.
    /// </summary>
    private static string? DescribeSilence(ITranscriptionEngine engine, TranscriptDocument document)
    {
        if (!document.IsEmpty)
        {
            return null;
        }

        var report = (engine as SegmentingTranscriptionEngine)?.LastSegmentationReport;

        if (report is null)
        {
            return "No speech was transcribed.";
        }

        if (report.IsDigitalSilence)
        {
            return "Every sample in this file is exactly zero: the track is digitally silent. " +
                   "If the recording should have sound, the wrong track or the wrong input device was captured.";
        }

        if (report.LooksLikeMissedSpeech)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"The file contains audio (peak {report.PeakDb:0.#} dBFS, noise floor {report.NoiseFloorDb:0.#} dBFS) " +
                $"but voice-activity detection found nothing to decode. Re-run with --no-vad to transcribe it in " +
                $"fixed windows.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"No speech found. Peak level {report.PeakDb:0.#} dBFS across {report.TotalAudio:hh\\:mm\\:ss} of audio.");
    }

    /// <summary>
    /// Says how much audible material the gate kept out when the transcript is <i>not</i> empty —
    /// the case the sentence above cannot cover, and the one an energy detector is weakest at: it
    /// cannot tell quiet speech from a fan, so it says how much there was of either and leaves the
    /// judgement to the person who knows what was recorded. Until 2026-08-22 a partial loss — the
    /// first phrase under a gate that opened too high — was reported nowhere.
    /// </summary>
    internal static string? DescribeUnsegmented(ITranscriptionEngine engine, TranscriptDocument document)
    {
        if (document.IsEmpty
            || (engine as SegmentingTranscriptionEngine)?.LastSegmentationReport is not { UnsegmentedAudibleIsMaterial: true } report)
        {
            return null;
        }

        // The gate and a detector fail in different directions, and the sentence says which ran: the
        // gate misses quiet speech under noise, while a detector that is working keeps music and
        // ambience out on purpose — so on a recording with a bed the count is usually the bed, not
        // a loss, and telling somebody to decode everything would be telling them to decode the music.
        if (!string.Equals(report.SpeechDetector, StreamingSegmenter.EnergyGateName, StringComparison.Ordinal))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{report.UnsegmentedAudibleAudio.TotalSeconds:0.#} s of audio above {report.AudibleThresholdDb:0} dBFS was " +
                $"judged not to be speech by {report.SpeechDetector} and was not decoded: music, ambience, or speech it " +
                $"missed. Re-run with --vad energy or --no-vad to decode it.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{report.UnsegmentedAudibleAudio.TotalSeconds:0.#} s of audio above {report.AudibleThresholdDb:0} dBFS sat below " +
            $"the voice-activity gate and was not decoded. If this recording is quiet speech over background noise, " +
            $"re-run with --no-vad to decode everything.");
    }

    /// <summary>
    /// Script changes describe the decoded text. They cannot identify the language of the audio.
    /// </summary>
    /// <remarks>
    /// Internal rather than private so a test can hold the property the caller depends on: this
    /// reads the transcript as the engine wrote it, and translation destroys both signals it rests
    /// on. No CLI invocation can reach the difference — the canned engine writes Latin script at
    /// confidences well above the threshold, and the threshold is not a flag — so the two documents
    /// are handed to it directly instead.
    /// </remarks>
    internal static string? DescribeAnomalies(TranscriptDocument document, TranscriptionOptions options)
    {
        var anomalies = TranscriptAnalysis.Analyse(document, options.LowConfidenceThreshold);
        if (anomalies.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();

        var script = anomalies.Where(a => a.Kind is TranscriptAnomalyKind.ScriptDisagreement).ToList();
        if (script.Count > 0)
        {
            var where = string.Join(
                ", ",
                script.Select(a => string.Create(
                    CultureInfo.InvariantCulture, $"{a.Start:hh\\:mm\\:ss} {a.Detail}")));

            parts.Add(
                (script.Count == 1 ? "One segment changed script" : $"{script.Count} segments changed script") +
                $": {where}. That describes the text, not the speech. Check the spoken language if unexpected.");
        }

        var low = anomalies.Count(a => a.Kind is TranscriptAnomalyKind.LowConfidence);
        if (low > 0)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{low} {(low == 1 ? "segment carries" : "segments carry")} a word below " +
                $"{options.LowConfidenceThreshold:0.##}."));
        }

        return string.Join(" ", parts);
    }

    private static void WriteProgress(CliContext context, TranscriptionJob job, TranscriptionProgress progress)
    {
        var fraction = progress.Fraction;
        var percent = fraction is { } f ? $"{f * 100:0}%" : "  ?";
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"\r{job.DisplayName,-32} {progress.Stage,-10} {percent,4} {progress.Processed:hh\\:mm\\:ss}");

        context.Error.Write(line.Length > 78 ? line[..78] : line.PadRight(78));
    }

    /// <summary>
    /// Prints what each file came to and turns the batch into an exit code: success only when every
    /// file was written with everything it asked for; partial failure when some failed or were
    /// cancelled, or when any was written without a pass it asked for; runtime error when no file
    /// finished at all.
    /// </summary>
    /// <remarks>
    /// A cancelled file counts as one that did not finish, which it is. Until 2026-08-22 it counted
    /// as nothing: Ctrl-C during a batch printed "cancelled" per file and exited 0, and a script
    /// that checked the exit code read an interrupted run as a complete one.
    /// </remarks>
    internal static int Report(CliContext context, IReadOnlyList<JobResult> results, bool quiet)
    {
        var failed = 0;
        var cancelled = 0;
        var incomplete = 0;

        foreach (var result in results)
        {
            switch (result.State)
            {
                case JobState.Completed:
                    if (result.FailedPasses.Count > 0)
                    {
                        incomplete++;
                    }

                    if (!quiet)
                    {
                        var rtf = result.Document?.RealTimeFactor;
                        var suffix = rtf is { } value
                            ? string.Create(CultureInfo.InvariantCulture, $" (RTF {value:0.###})")
                            : string.Empty;

                        context.WriteLine($"{result.Job.DisplayName}{suffix}");
                        foreach (var file in result.OutputFiles)
                        {
                            context.WriteLine($"  wrote {file}");
                        }

                        // Nothing written and nothing failed means the existing output was kept;
                        // nothing written after a failed pass means the only format asked for was
                        // one the pass would have fed, and the sentence printed when it failed
                        // already says so.
                        if (result.OutputFiles.Count == 0 && result.FailedPasses.Count == 0)
                        {
                            context.WriteLine("  wrote nothing (existing output kept)");
                        }
                    }

                    if (result.Warning is { } warning)
                    {
                        context.WriteError($"{result.Job.DisplayName}: {warning}");
                    }

                    break;

                case JobState.Failed:
                    failed++;
                    context.WriteError($"{result.Job.DisplayName}: {result.Error}");
                    break;

                case JobState.Cancelled:
                    cancelled++;
                    context.WriteError($"{result.Job.DisplayName}: cancelled");
                    break;

                default:
                    break;
            }
        }

        var unfinished = failed + cancelled;
        if (unfinished == 0 && incomplete == 0)
        {
            return ExitCodes.Success;
        }

        return unfinished == results.Count ? ExitCodes.RuntimeError : ExitCodes.PartialFailure;
    }
}
