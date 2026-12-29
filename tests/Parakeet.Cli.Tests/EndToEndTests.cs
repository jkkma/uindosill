using Parakeet.Audio;
using Parakeet.Core.Licensing;
using Parakeet.Core.Models;

namespace Parakeet.Cli.Tests;

/// <summary>
/// Drives the real entry point end to end against the canned engine: real WAVE parsing, real
/// segmentation, real formatters, real files on disk. The only thing that is not real is the
/// model, which is what makes these runnable in CI.
/// </summary>
public class EndToEndTests
{
    private sealed class Harness : IDisposable
    {
        public Harness(ModelCatalog? catalog = null)
        {
            Directory = TestTemp.NewDirectory("uindosill-cli");
            Out = new StringWriter();
            Error = new StringWriter();
            Context = new CliContext
            {
                Out = Out,
                Error = Error,
                Store = new LocalModelStore(Path.Combine(Directory, "models")),
                Catalog = catalog ?? ModelCatalog.Default,
                Interactive = false,
            };
        }

        public string Directory { get; }

        public StringWriter Out { get; }

        public StringWriter Error { get; }

        public CliContext Context { get; }

        public string WriteWav(string name, params (double Seconds, bool Loud)[] parts)
        {
            var path = Path.Combine(Directory, name);
            var rate = 16_000;
            var samples = new List<float>();
            var random = new Random(11);

            foreach (var (seconds, loud) in parts)
            {
                var count = (int)(seconds * rate);
                for (var i = 0; i < count; i++)
                {
                    samples.Add(loud
                        ? (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / rate))
                        : (float)(random.NextDouble() * 0.001 - 0.0005));
                }
            }

            WavWriter.WriteFile(path, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples), rate);
            return path;
        }

        public Task<int> RunAsync(params string[] args) =>
            CliEntryPoint.RunAsync(args, Context, CancellationToken.None);

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task TranscribeWritesEveryRequestedFormat()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.5, false), (2.5, true), (0.6, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "-f", "txt,srt,vtt,json,md", input);

        Assert.Equal(ExitCodes.Success, exit);
        foreach (var extension in new[] { ".txt", ".srt", ".vtt", ".json", ".md" })
        {
            var path = Path.ChangeExtension(input, extension);
            Assert.True(File.Exists(path), $"{extension} was not written");
            Assert.NotEmpty(await File.ReadAllTextAsync(path));
        }
    }

    [Fact]
    public async Task TwoInputsThatWouldWriteOneFileAreRefusedBeforeEitherIsDecoded()
    {
        // The same name in two folders under -o: both write out/clip.txt, and until 2026-08-22
        // --overwrite made the second silently replace the first after both had been decoded. The
        // `translate` verb has always refused this shape; `transcribe` now does the same, by name.
        using var harness = new Harness();
        Directory.CreateDirectory(Path.Combine(harness.Directory, "a"));
        Directory.CreateDirectory(Path.Combine(harness.Directory, "b"));
        var first = harness.WriteWav(Path.Combine("a", "clip.wav"), (0.3, false), (1, true));
        var second = harness.WriteWav(Path.Combine("b", "clip.wav"), (0.3, false), (1, true));
        var output = Path.Combine(harness.Directory, "out");

        var exit = await harness.RunAsync("transcribe", "--fake", "--overwrite", "-o", output, first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        var error = harness.Error.ToString();
        Assert.Contains(first, error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(output, "clip.txt"), error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output) && Directory.GetFiles(output).Length > 0);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("--overwrite", false)]
    [InlineData("--overwrite", true)]
    [InlineData("--skip-existing", false)]
    [InlineData("--skip-existing", true)]
    public async Task ATidyCollidingWithAnotherInputsTranscriptIsRefusedBeforeAnyWrites(string? policy, bool reverse)
    {
        using var harness = new Harness();
        var unrelated = harness.WriteWav("unrelated.wav", (1, true));
        var first = harness.WriteWav("clip.wav", (1, true));
        var second = harness.WriteWav("clip.tidy.wav", (1, true));
        var output = Path.Combine(harness.Directory, "out");
        Directory.CreateDirectory(output);
        var occupied = Path.Combine(output, "clip.tidy.txt");
        await File.WriteAllTextAsync(occupied, "An earlier transcript must survive the refusal.");
        var arguments = new List<string> { "transcribe", "--fake", "--tidy", "-f", "txt,json", "-o", output };
        if (policy is not null)
        {
            arguments.Add(policy);
        }

        // The unrelated first item must not get decoded/written before the later collision is
        // noticed, and either ordering of the colliding inputs must receive the same refusal.
        arguments.Add(unrelated);
        arguments.AddRange(reverse ? [second, first] : [first, second]);
        var exit = await harness.RunAsync([.. arguments]);

        Assert.Equal(ExitCodes.UsageError, exit);
        var error = harness.Error.ToString();
        Assert.Contains(first, error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);
        Assert.Contains(occupied, error, StringComparison.Ordinal);
        Assert.Contains("tidied transcript", error, StringComparison.Ordinal);
        Assert.Contains("same file", error, StringComparison.Ordinal);
        Assert.Empty(harness.Out.ToString());
        Assert.DoesNotContain("Using the canned engine", error, StringComparison.Ordinal);
        Assert.Equal(occupied, Assert.Single(Directory.GetFiles(output)));
        Assert.Equal("An earlier transcript must survive the refusal.", await File.ReadAllTextAsync(occupied));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OverwriteCannotReplaceAnInputRecognisedByItsAudioContents(bool sameInput, bool alternatePath)
    {
        using var harness = new Harness();
        var disguised = harness.WriteWav("clip.words.vtt", (1, true));
        var original = await File.ReadAllBytesAsync(disguised);
        string[] inputs = sameInput ? [harness.WriteWav("clip.txt", (1, true))] :
        [
            harness.WriteWav("clip.wav", (1, true)), disguised,
        ];
        var protectedInput = sameInput ? inputs[0] : disguised;
        var protectedContents = sameInput ? await File.ReadAllBytesAsync(protectedInput) : original;
        if (alternatePath)
        {
            inputs[1] = OperatingSystem.IsWindows()
                ? @"\\?\" + protectedInput
                : Path.Combine(harness.Directory, ".", Path.GetFileName(protectedInput));
        }

        var exit = await harness.RunAsync(["transcribe", "--fake", "--overwrite", "-f",
            sameInput ? "txt" : "vtt-words", .. inputs]);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("input recording", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(protectedInput), harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Using the canned engine", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(protectedContents, await File.ReadAllBytesAsync(protectedInput));
    }

    [Fact]
    public async Task LaterExportFailureReportsTheTranscriptThatWasAlreadySaved()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (1, true));
        Directory.CreateDirectory(Path.ChangeExtension(input, ".srt"));

        var exit = await harness.RunAsync("transcribe", "--fake", "--overwrite", "-f", "txt,srt", input);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        var written = Path.ChangeExtension(input, ".txt");
        Assert.True(File.Exists(written));
        Assert.Contains(written, harness.Out.ToString(), StringComparison.Ordinal);
        Assert.Contains("Transcript export failed", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATidysWordTimedFileCannotCollideWithAnotherInputsPlainVtt()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("clip.wav", (1, true));
        var second = harness.WriteWav("clip.tidy.words.wav", (1, true));
        var output = Path.Combine(harness.Directory, "out");

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--overwrite",
            "-f", "vtt,vtt-words", "-o", output, first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains(Path.Combine(output, "clip.tidy.words.vtt"), harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("tidied transcript", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task ATranslationFallbackCannotOverwriteAnotherInputsTidy()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("clip.wav", (1, true));
        var second = harness.WriteWav("clip.tidy.wav", (1, true));
        var output = Path.Combine(harness.Directory, "out");

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--translate", "--overwrite",
            "-f", "json", "-o", output, first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains(Path.Combine(output, "clip.tidy.json"), harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("if translation fails", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task TidyDoesNotReserveATurnsOnlyOutputItWillNeverWrite()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("clip.wav", (1, true));
        var second = harness.WriteWav("clip.tidy.wav", (1, true));
        var output = Path.Combine(harness.Directory, "out");

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--speakers",
            "-f", "rttm", "-o", output, first, second);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(new[] { "clip.rttm", "clip.tidy.rttm" },
            Directory.GetFiles(output).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DistinctPrimaryAndTidyDestinationsStillWriteEveryVersion(bool translate)
    {
        using var harness = new Harness();
        var first = harness.WriteWav("clip.wav", (1, true));
        var second = harness.WriteWav("other.wav", (1, true));
        var output = Path.Combine(harness.Directory, "out");
        var arguments = new List<string> { "transcribe", "--fake", "--tidy", "--overwrite", "-f", "json", "-o", output };
        if (translate)
        {
            arguments.Add("--translate");
        }

        arguments.AddRange([first, second]);
        var exit = await harness.RunAsync([.. arguments]);

        Assert.Equal(ExitCodes.Success, exit);
        var primarySuffix = translate ? ".en.json" : ".json";
        var expected = new[] { "clip" + primarySuffix, "clip.tidy.json", "other" + primarySuffix, "other.tidy.json" };
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            Directory.GetFiles(output).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NoWrittenFormatOpensWithAByteOrderMark()
    {
        // One encoding for every format the product writes: UTF-8, no mark. RTTM is the format
        // where a mark is a scoring bug rather than a cosmetic one -- its first field is a
        // record type a scorer compares to the literal SPEAKER -- but no format here wants one,
        // and pinning all of them is what stops the next writer reintroducing it in one.
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.5, false), (2.5, true), (0.6, false));

        var exit = await harness.RunAsync(
            "transcribe", "--fake", "--speakers", "-f", "txt,srt,vtt,vtt-words,json,md,rttm", input);

        Assert.Equal(ExitCodes.Success, exit);

        var written = System.IO.Directory.GetFiles(harness.Directory, "clip*")
            .Where(p => !p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.Equal(7, written.Count);
        foreach (var path in written)
        {
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.NotEmpty(bytes);
            Assert.False(
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                $"{Path.GetFileName(path)} opens with a UTF-8 byte order mark");
        }
    }

    [Fact]
    public async Task SubtitlesContainRealTimecodes()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (3, true), (0.5, false));

        await harness.RunAsync("transcribe", "--fake", "-f", "srt", input);
        var srt = await File.ReadAllTextAsync(Path.ChangeExtension(input, ".srt"));

        Assert.StartsWith("1\n", srt, StringComparison.Ordinal);
        Assert.Contains(" --> ", srt, StringComparison.Ordinal);
        Assert.Matches(@"\d{2}:\d{2}:\d{2},\d{3} --> \d{2}:\d{2}:\d{2},\d{3}", srt);
    }

    [Fact]
    public async Task OutputDirectoryIsHonoured()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (2, true));
        var outputDirectory = Path.Combine(harness.Directory, "transcripts");

        var exit = await harness.RunAsync("transcribe", "--fake", "-o", outputDirectory, input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(File.Exists(Path.Combine(outputDirectory, "clip.txt")));
    }

    [Fact]
    public async Task ExistingOutputIsRenamedRatherThanClobbered()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (2, true));
        await File.WriteAllTextAsync(Path.ChangeExtension(input, ".txt"), "please keep me");

        await harness.RunAsync("transcribe", "--fake", input);

        Assert.Equal("please keep me", await File.ReadAllTextAsync(Path.ChangeExtension(input, ".txt")));
        Assert.True(File.Exists(Path.Combine(harness.Directory, "clip (2).txt")));
    }

    [Fact]
    public async Task OneBadFileDoesNotStopTheRestAndTheExitCodeSaysSo()
    {
        using var harness = new Harness();
        var good = harness.WriteWav("good.wav", (0.4, false), (2, true));
        var missing = Path.Combine(harness.Directory, "not-here.wav");

        var exit = await harness.RunAsync("transcribe", "--fake", missing, good);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.True(File.Exists(Path.ChangeExtension(good, ".txt")));
        Assert.Contains("not-here.wav", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SilentFileIsExplainedRatherThanLeftAsAnEmptyTranscript()
    {
        using var harness = new Harness();
        var path = Path.Combine(harness.Directory, "silent.wav");
        WavWriter.WriteFile(path, new float[16_000 * 3], 16_000);

        var exit = await harness.RunAsync("transcribe", "--fake", path);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("digitally silent", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownFormatIsRejectedBeforeAnyWork()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (1, true));

        var exit = await harness.RunAsync("transcribe", "--fake", "-f", "docx", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("Unknown format", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FakeEngineReportsThatItIgnoresThreads()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (1.5, true));

        await harness.RunAsync("transcribe", "--fake", "--threads", "4", input);

        Assert.Contains("takes no thread count", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContradictoryOverwriteFlagsAreRejected()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (1, true));

        var exit = await harness.RunAsync("transcribe", "--fake", "--overwrite", "--skip-existing", input);

        Assert.Equal(ExitCodes.UsageError, exit);
    }

    [Theory]
    [InlineData("3600")]
    [InlineData("1e300")]
    [InlineData("Infinity")]
    [InlineData("NaN")]
    public async Task InvalidSegmentCapIsRefused(string cap)
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (1, true));

        var exit = await harness.RunAsync("transcribe", "--fake", "--max-segment", cap, input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("--max-segment", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FixedWindowModeStillTranscribesQuietMaterial()
    {
        using var harness = new Harness();

        // Well below the speech threshold: the detector correctly finds nothing, and --no-vad is
        // the documented way to get it transcribed anyway.
        var path = Path.Combine(harness.Directory, "quiet.wav");
        var samples = new float[16_000 * 4];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.0008 * Math.Sin(2 * Math.PI * 180 * i / 16_000.0));
        }

        WavWriter.WriteFile(path, samples, 16_000);

        await harness.RunAsync("transcribe", "--fake", path);
        var withVad = await File.ReadAllTextAsync(Path.ChangeExtension(path, ".txt"));

        await harness.RunAsync("transcribe", "--fake", "--no-vad", "-o", harness.Directory, path);
        var withoutVad = await File.ReadAllTextAsync(Path.Combine(harness.Directory, "quiet (2).txt"));

        Assert.Empty(withVad.Trim());
        Assert.NotEmpty(withoutVad.Trim());
    }

    [Fact]
    public async Task NeuralDetectionWithoutTheModelIsRefusedWithTheDownloadCommand()
    {
        // The answer to --vad neural on a machine without the graph is the command that fetches it,
        // before a byte of audio is read — and before the ASR weights would have been looked for.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--vad", "neural", path);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("silero-vad-v5.1.2", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("models download", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(path, ".txt")));
    }

    [Fact]
    public async Task AnUnknownDetectorNameIsRefusedByName()
    {
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--vad", "whisper", path);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("energy or neural", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("'whisper'", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeuralDetectionAndFixedWindowsContradictEachOtherAndAreRefusedTogether()
    {
        // Refused rather than ranked: a transcript's provenance would otherwise depend on knowing
        // which of two contradicting flags this build let win.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "--vad", "neural", path);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("contradict", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEnergyGateCanBeAskedForByNameAndThenNothingIsSaidAboutIt()
    {
        // --vad energy is the one way to get the gate without a sentence about it: the person asking
        // knows what they asked for, and no model is looked for.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--vad", "energy", "-f", "json,txt", path);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(File.Exists(Path.ChangeExtension(path, ".txt")));
        Assert.DoesNotContain("Speech detection:", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"speechDetector\": \"energy gate\"", await File.ReadAllTextAsync(Path.ChangeExtension(path, ".json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheModelADefaultRunCutsOnTheGateAndSaysSoWithTheDownloadCommand()
    {
        // The default is the detector whenever its model is installed; here it is not, so the gate
        // cuts, the run succeeds, and one line on stderr says which detector ran and how to get the
        // other — because since 2026-08-23 the flags alone no longer say. The transcript's JSON
        // names the cut too, which is what a run report quotes a segment count with.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "-f", "json,txt", path);

        Assert.Equal(ExitCodes.Success, exit);
        var error = harness.Error.ToString();
        Assert.Contains("Speech detection: energy gate", error, StringComparison.Ordinal);
        Assert.Contains("models download silero-vad-v5.1.2", error, StringComparison.Ordinal);
        Assert.Contains("--vad energy", error, StringComparison.Ordinal);
        Assert.Contains("\"speechDetector\": \"energy gate\"", await File.ReadAllTextAsync(Path.ChangeExtension(path, ".json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInstalledModelThatWillNotLoadRefusesTheDefaultRunRatherThanFallingBackToTheGate()
    {
        // A graph on disk that does not open is a sentence naming models verify, under the default
        // as under --vad neural — never a transcript cut by the gate under a default that promised
        // the detector, because that transcript's provenance would be wrong in silence.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));
        var store = new LocalModelStore(Path.Combine(harness.Directory, "models"));
        var model = Assert.Single(ModelCatalog.Default.VoiceActivityModels);
        Directory.CreateDirectory(Path.GetDirectoryName(store.PathFor(model))!);
        await File.WriteAllTextAsync(store.PathFor(model), "not really a graph");

        var exit = await harness.RunAsync("transcribe", "--fake", path);

        Assert.Equal(ExitCodes.RuntimeError, exit);
        var error = harness.Error.ToString();
        Assert.Contains("will not load", error, StringComparison.Ordinal);
        Assert.Contains("models verify silero-vad-v5.1.2", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(path, ".txt")));
    }

    [Fact]
    public async Task AnExplicitNeuralDetectorRequestReportsAmbiguousCatalogueEntries()
    {
        var catalog = ModelCatalog.Parse("""
            { "models": [
                {
                    "id": "vad-a", "task": "voice-activity", "family": "silero-vad",
                    "displayName": "Detector A", "quantisation": "fp32", "fileName": "a.onnx",
                    "url": "https://example.invalid/a.onnx", "license": "MIT", "attributionId": "silero-vad"
                },
                {
                    "id": "vad-b", "task": "voice-activity", "family": "silero-vad",
                    "displayName": "Detector B", "quantisation": "fp32", "fileName": "b.onnx",
                    "url": "https://example.invalid/b.onnx", "license": "MIT", "attributionId": "silero-vad"
                }
            ] }
            """);
        using var harness = new Harness(catalog);
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true));

        var exit = await harness.RunAsync("transcribe", "--fake", "--vad", "neural", path);

        Assert.Equal(ExitCodes.UsageError, exit);
        var error = harness.Error.ToString();
        Assert.Contains("cannot select between them", error, StringComparison.Ordinal);
        Assert.Contains("vad-a, vad-b", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FixedWindowsLoadNoDetectorSayNothingAboutOneAndAreNamedAsTheCut()
    {
        // --no-vad without --vad is not a contradiction: nothing decides where speech is, so no
        // detector is looked for, nothing is said about one, and the JSON says what cut the file.
        using var harness = new Harness();
        var path = harness.WriteWav("talk.wav", (0.5, false), (2, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "-f", "json,txt", path);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.DoesNotContain("Speech detection:", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"speechDetector\": \"fixed windows\"", await File.ReadAllTextAsync(Path.ChangeExtension(path, ".json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelsListShowsTheDirectory()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("models", "list");
        var output = harness.Out.ToString();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Model directory:", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoShippedEntryIsFlaggedAsUnverified()
    {
        // Every shipped entry pins a digest per file. `pyannote/speaker-diarization-community-1`
        // was the exception for one day — a gated repository whose LFS object ids are masked from
        // an unauthenticated reader, so no digest could be recorded from here — and on 2026-08-27
        // an accepted agreement made those ids readable, four of the five digests came straight
        // off them, and the fifth was corroborated against its git blob id. So the listing now
        // carries no warning at all, and **the absence of one is this test passing**.
        //
        // This is deliberately a claim about the DATA. The claim about the FLAG — that it appears
        // when it should — is the test below, against a catalogue built for the purpose, because a
        // flag exercised only by whatever the shipped manifest happens to contain stops being
        // exercised the moment the manifest changes. Between 2026-08-20's two commits this file
        // held the opposite assertion, which is exactly that trap.
        using var harness = new Harness();

        await harness.RunAsync("models", "list");
        var output = harness.Out.ToString();

        // No entry carries either warning. Counted rather than merely searched for, in the same
        // spirit as before: asserting zero occurrences is what catches an entry arriving unpinned,
        // which is the drift this test exists to catch and is now the only direction it can drift.
        Assert.Equal(0, CountOccurrences(output, "unverified catalogue entry"));
        Assert.Equal(0, CountOccurrences(output, "no pinned digest"));

        // Still listed, and now listed clean — the entry that used to carry both warnings is the
        // one worth naming here.
        Assert.Contains("pyannote-speaker-diarization-community-1", output, StringComparison.Ordinal);

        // Still listed — listed without a warning is the point, not listed at all. The id is the
        // durable half of that: the display name was "OPUS-MT Bible-Big multilingual to English -
        // ONNX fp32" until 2026-08-20, when the entries were renamed for the people reading the
        // Models tab, and a listing test has no business pinning a name chosen for readability.
        Assert.Contains("opus-mt-tc-bible-big-mul-en-fp32", output, StringComparison.Ordinal);
        Assert.Contains("English translation", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelsListAndVerifyDistinguishUnpinnedFilesFromMatchesAndMismatches()
    {
        // The shipped catalogue is fully pinned, so the flag can only be exercised against an
        // entry that is not. Asserting it against the shipped data would have made this test a
        // claim about the data rather than about the flag.
        var catalog = ModelCatalog.Parse("""
            {
              "schema": 1,
              "models": [
                {
                  "id": "test-unpinned",
                  "family": "parakeet-tdt-0.6b-v3",
                  "displayName": "Unpinned test entry",
                  "quantisation": "q8_0",
                  "directory": "test-unpinned",
                  "files": [
                    {
                      "fileName": "weights.gguf",
                      "url": "https://example.invalid/weights.gguf",
                      "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                    },
                    {
                      "fileName": "helper.gguf",
                      "url": "https://example.invalid/helper.gguf",
                      "sha256": null
                    }
                  ],
                  "verified": false,
                  "license": "CC-BY-4.0",
                  "attributionId": "cohere-transcribe-2.0",
                  "languages": ["en"]
                }
              ]
            }
            """);

        using var harness = new Harness(catalog);

        var exit = await harness.RunAsync("models", "list");
        var output = harness.Out.ToString();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("unverified catalogue entry", output, StringComparison.Ordinal);
        Assert.Contains("no pinned digest for 1 of 2 files", output, StringComparison.Ordinal);

        var model = Assert.Single(catalog.Models);
        var directory = Directory.CreateDirectory(harness.Context.Store.PathFor(model));
        var weights = Path.Combine(directory.FullName, "weights.gguf");
        await File.WriteAllTextAsync(weights, "abc");
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "helper.gguf"), "helper");

        exit = await harness.RunAsync("models", "verify", model.Id);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.EndsWith("1 of 2 files match, 1 unpinned", harness.Out.ToString().TrimEnd(), StringComparison.Ordinal);

        await File.WriteAllTextAsync(weights, "changed");
        exit = await harness.RunAsync("models", "verify", model.Id);
        Assert.Equal(ExitCodes.RuntimeError, exit);
        Assert.EndsWith("0 of 2 files match, 1 unpinned, 1 MISMATCH", harness.Out.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelsPathPrintsSomewhereOutsideTheInstallDirectory()
    {
        using var harness = new Harness();

        await harness.RunAsync("models", "path");

        var path = harness.Out.ToString().Trim();
        Assert.NotEmpty(path);
        Assert.DoesNotContain(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticeCommandPrintsEverySevenElementRequirement()
    {
        using var harness = new Harness();

        await harness.RunAsync("notice");
        var output = harness.Out.ToString();

        Assert.Contains("Cohere and Cohere Labs", output, StringComparison.Ordinal);
        Assert.Contains("Modified:", output, StringComparison.Ordinal);
        Assert.Contains("without warranties", output, StringComparison.Ordinal);
        Assert.Contains("creativecommons.org/licenses/by/4.0", output, StringComparison.Ordinal);
        Assert.Contains("technological measures", output, StringComparison.Ordinal);
        foreach (var restriction in Attributions.WeightUsageRestrictions)
        {
            Assert.Contains($"  - {restriction}", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FormatsCommandListsEveryFormat()
    {
        using var harness = new Harness();

        await harness.RunAsync("formats");
        var output = harness.Out.ToString();

        foreach (var id in Parakeet.Core.Formatting.TranscriptFormats.Ids)
        {
            Assert.Contains(id, output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UnknownCommandIsAUsageError()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("transcirbe", "file.wav");

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("Unknown command", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoArgumentsPrintsUsageAndFails()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync();

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("Usage: uindosill", harness.Out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpSucceedsAndDoesNotAdvertiseTheInternalProbeCommand()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("--help");
        var output = harness.Out.ToString();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("transcribe", output, StringComparison.Ordinal);
        Assert.Contains("with Cohere Transcribe 2", output, StringComparison.Ordinal);
        Assert.Contains("models download cohere-transcribe-2.0-q8_0", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\n  probe ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestingAModelThatIsNotInstalledSaysHowToInstallIt()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (1, true));

        var exit = await harness.RunAsync("transcribe", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("models download", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BenchNeedsAFileAndSaysWhySyntheticAudioIsNotEnough()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("bench");

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("text-to-speech", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BenchReportsColdLoadSeparatelyFromDecode()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.4, false), (2, true), (0.4, false));

        var exit = await harness.RunAsync("bench", "--fake", "--repeat", "1", input);
        var output = harness.Out.ToString();

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("cold load", output, StringComparison.Ordinal);
        Assert.Contains("RTF", output, StringComparison.Ordinal);
        Assert.Contains("threads:", output, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(output, "Process peak RSS for the whole benchmark"));
    }

    /// <summary>
    /// How many times <paramref name="needle"/> appears in <paramref name="haystack"/>.
    /// </summary>
    /// <remarks>
    /// Counting rather than searching is what makes a listing assertion hold as the catalogue
    /// grows: <c>Assert.Contains</c> on a warning passes just as happily when a second entry has
    /// started carrying the same warning, which is the drift worth catching.
    /// </remarks>
    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal);
             i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
