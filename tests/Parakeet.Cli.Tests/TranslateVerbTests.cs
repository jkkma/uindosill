using System.Runtime.CompilerServices;
using System.Text;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;

namespace Parakeet.Cli.Tests;

/// <summary>
/// <c>uindosill translate</c>: text in, English out, no audio.
/// </summary>
/// <remarks>
/// The sibling of <c>uindosill diarise</c> and it exists for the same reason. The translator can be
/// reached through <c>transcribe --translate</c>, but only behind an ASR pass that costs orders of
/// magnitude more and contributes nothing to a translation — and the corpus the decode loop is held
/// to is a set of written sentences with no audio at all. A component that can only be run through
/// a three-hour transcription is a component nobody scores.
/// </remarks>
public sealed class TranslateVerbTests
{
    private sealed class Harness() : CliHarness("uindosill-translate-verb")
    {
        public string Write(string name, params string[] lines)
        {
            var path = PrepareFilePath(name);
            File.WriteAllLines(path, lines);
            return path;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlphabetExcerptsAreCopiedVerbatimWithoutWeights(bool sourceHint)
    {
        using var harness = new Harness();
        var q2 = harness.Write("q2-en.txt",
            "Consolidated revenues were 119.8 billion dollars, up 24%, or 23% in constant currency.",
            "",
            "We had negative free cash flow of 5.9 billion dollars in the second quarter, driven by our investments in CapEx.",
            "",
            "Cloud revenues were up 82% to $24.8 billion, driven primarily by GCP, which grew faster than cloud overall.");
        var q3 = harness.Write("q3-en.txt",
            "We had a strong third quarter, delivering our thirteenth consecutive quarter of double-digit revenue growth. Consolidated revenues were 127.6 billion dollars, up 25% in both reported and constant currency.",
            "",
            "We had negative free cash flow of 9.1 billion dollars in the third quarter, driven by our investments in CapEx.",
            "",
            "The Google Cloud segment delivered record growth in the third quarter. Cloud revenues were up 103% to 30.7 billion dollars, driven by strong growth in GCP with strength in AI, including both AI infrastructure and AI solutions, and core GCP");

        string[] args = sourceHint ? ["--language", "en"] : [];
        var exit = await harness.RunAsync(["translate", "--backend", "cpu", "--threads", "1",
            "--model", "opus-mt-tc-bible-big-mul-en-fp32", .. args, q2, q3]);

        if (!sourceHint && !OperatingSystem.IsWindows())
        {
            Assert.Equal(ExitCodes.UsageError, exit);
            Assert.Contains("is not installed", harness.Error.ToString(), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(harness.Error.ToString());
        Assert.Equal(File.ReadAllBytes(q2), File.ReadAllBytes(harness.Path_("q2-en.en.txt")));
        Assert.Equal(File.ReadAllBytes(q3), File.ReadAllBytes(harness.Path_("q3-en.en.txt")));
    }

    [Fact]
    public async Task ExplicitEnglishPreservesEncodingLineEndingsAndWhitespace()
    {
        using var harness = new Harness();
        var input = harness.Path_("encoded.txt");
        File.WriteAllText(input, "\t“English”    £12.10\r\n \rFirst\n\nlast  ", Encoding.BigEndianUnicode);

        var exit = await harness.RunAsync("translate", "--language", "en", "--model-path", harness.Path_("absent"), input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(harness.Path_("encoded.en.txt")));
    }

    [Theory]
    [InlineData("The quick brown fox jumps over the lazy dog. El presidente anunció que todos volveríamos mañana.", null)]
    [InlineData("The quick brown fox jumps over the lazy dog.", "Oui.")]
    [InlineData("Welcome", null)]
    [InlineData("El presidente anunció que todos volveríamos mañana.", null)]
    [InlineData("私たちは来月、新しい研究について話し合います。", null)]
    [InlineData("We are going to talk about our new research next month 私たちは来月、新しい研究について話し合います。", null)]
    [InlineData("This quarter we reported strong revenue growth across all our businesses, pero todavia quedan dudas sobre los resultados futuros.", null)]
    [InlineData("In the attached document we include the consolidated results from the previous quarter for public review: El trimestre anterior fue un desastre.", null)]
    public async Task AutoLeavesMixedForeignAndShortTextOnTheModelPath(string first, string? second)
    {
        using var harness = new Harness();
        var input = harness.Write("text.txt", second is null ? [first] : [first, second]);

        var exit = await harness.RunAsync("translate", "--model", "opus-mt-tc-bible-big-mul-en-fp32", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("is not installed", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("text.en.txt")));
    }

    [Fact]
    public async Task AnExplicitForeignSourceOverridesEnglishDetection()
    {
        using var harness = new Harness();
        var input = harness.Write("text.txt", "The quick brown fox jumps over the lazy dog.");

        var exit = await harness.RunAsync("translate", "--language", "es", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("is not installed", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("text.en.txt")));
    }

    [Theory]
    [InlineData("--backend", "invalid", "Unknown translator backend")]
    [InlineData("--threads", "-1", "--threads")]
    [InlineData("--model", "invalid", "Unknown model")]
    [InlineData("--id", "../outside", "--id must be a file name")]
    public async Task EnglishPassThroughStillRejectsInvalidArguments(string option, string value, string error)
    {
        using var harness = new Harness();
        var input = harness.Write("text.txt", "Welcome.");

        var exit = await harness.RunAsync("translate", "--language", "en", option, value, input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains(error, harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("text.en.txt")));
    }

    [Fact]
    public async Task OneLineInIsOneLineOutInOrderWithTheBlanksKept()
    {
        // The canned translator, so this needs nothing installed. What is being checked is the
        // command's own contract rather than the model's: the line count, the order, and that a
        // blank line survives as a blank line. A file whose line numbers no longer line up is a
        // file nothing can be scored against, and the misalignment is invisible until somebody
        // reads the two side by side.
        using var harness = new Harness();
        var input = harness.Write("es.txt", "Caracas es la capital.", string.Empty, "Buenos días.");

        var exit = await harness.RunAsync("translate", "--fake", input);

        Assert.Equal(ExitCodes.Success, exit);

        var english = File.ReadAllLines(harness.Path_("es.en.txt"));
        Assert.Equal(3, english.Length);
        Assert.Equal("[en] Caracas es la capital.", english[0]);
        Assert.Equal(string.Empty, english[1]);
        Assert.Equal("[en] Buenos días.", english[2]);
    }

    [Fact]
    public async Task ALinePastTheTokenLimitIsRefusedByLineNumberRatherThanWithAStackTrace()
    {
        // The help promises a refusal that names itself. Until 2026-08-22 the refusal was a
        // SegmentTooLongException nothing caught, and the user got a stack trace with a 0-based
        // segment index in it. Driven through the verb's own loop with a translator that has a
        // limit, because the canned --fake one has none and a flag to give it one would be a flag
        // in the product for the tests' sake.
        using var harness = new Harness();
        var input = harness.Write("long.txt", "one two", "one two three four five six");
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { MaxSourceTokens = 4 });

        var files = TranslateCommand.PlanFiles([input], outputDirectory: null, id: null, CancellationToken.None);
        var exit = await TranslateCommand.TranslateFilesAsync(harness.Context, translator, files, CancellationToken.None);

        Assert.Equal(ExitCodes.RuntimeError, exit);
        var error = harness.Error.ToString();
        Assert.Contains("line 2", error, StringComparison.Ordinal);
        Assert.Contains("limit of 4", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Segment 1", error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", error, StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("long.en.txt")));
    }

    [Fact]
    public async Task TheLostNumbersOverflowNamesTheRealRemainderNotALiteralFive()
    {
        // The tail read `{lostNumbers.Count: 5}` until 2026-08-29 — a format specifier where a
        // subtraction was meant — and .NET renders a custom format with no digit placeholder as
        // its literal text, so the warning said "and  5 more" whatever the count really was.
        // Driven with a translator told to lose its digits, because an echoing fake never can.
        using var harness = new Harness();
        var lines = Enumerable.Range(1, 12).Select(i => $"Zeile mit Nummer {i}00.").ToArray();
        var input = harness.Write("de.txt", lines);
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { DropDigits = true });

        var files = TranslateCommand.PlanFiles([input], outputDirectory: null, id: null, CancellationToken.None);
        var exit = await TranslateCommand.TranslateFilesAsync(harness.Context, translator, files, CancellationToken.None);

        Assert.Equal(ExitCodes.Success, exit);
        var error = harness.Error.ToString();
        Assert.Contains("12 of 12 lines carry a number", error, StringComparison.Ordinal);
        Assert.Contains("and 7 more", error, StringComparison.Ordinal);

        // The warning is a warning: the English is still written, digits and all lost.
        Assert.True(File.Exists(harness.Path_("de.en.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADestinationThatIsAlsoAnInputIsRefusedBeforeItIsOverwritten(bool englishSource)
    {
        // `translate a.txt a.en.txt`: the second input is the first one's output name, so it was
        // overwritten with the first file's English before it was read — silently, until
        // 2026-08-22, because only a second destination was checked against and never an input.
        using var harness = new Harness();
        var first = harness.Write("a.txt", "Hola.");
        var second = harness.Write("a.en.txt", "Adiós.");

        string[] args = englishSource ? ["--language", "en"] : ["--fake"];
        var exit = await harness.RunAsync(["translate", .. args, first, second]);

        Assert.Equal(ExitCodes.UsageError, exit);
        var error = harness.Error.ToString();
        Assert.Contains("also an input", error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);
        Assert.Equal("Adiós.", File.ReadAllText(second).Trim());
    }

    [Fact]
    public async Task TheOutputIsNamedForTheInputAndCanBeRenamedAndRedirected()
    {
        using var harness = new Harness();
        var input = harness.Write("sources.txt", "Hola.");

        var exit = await harness.RunAsync("translate", "--fake", "--id", "es", "-o", harness.Path_("out"), input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(File.Exists(harness.Path_("out/es.en.txt")));
        Assert.False(File.Exists(harness.Path_("sources.en.txt")));
    }

    [Fact]
    public async Task TwoInputsThatWouldWriteOneOutputAreRefusedBeforeEitherIsWritten()
    {
        // The shape a corpus takes: a/es.txt and b/es.txt with -o. Silently overwriting the first
        // leaves a scorer reporting n-1 files as a complete set.
        using var harness = new Harness();
        var first = harness.Write("a/es.txt", "Hola.");
        var second = harness.Write("b/es.txt", "Adiós.");

        var exit = await harness.RunAsync("translate", "--fake", "-o", harness.Path_("out"), first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("would both be written to", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("out/es.en.txt")));
    }

    [Theory]
    [InlineData("actual/target")]
    [InlineData("aliasparent/target")]
    [InlineData("aliaschild/../target")]
    public async Task OutputThroughAnAliasedDirectoryCannotReplaceALaterInput(string linkTarget)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating Windows symbolic links can require elevated privileges.");
        using var harness = new Harness();
        var unrelated = harness.Write("early.txt", "Unrelated.");
        var first = harness.Write("a.txt", "Hola.");
        var later = harness.Write("actual/target/a.en.txt", "Adiós.");
        var alias = harness.Path_("out");
        Directory.CreateDirectory(harness.Path_("actual/child"));
        Directory.CreateSymbolicLink(harness.Path_("aliasparent"), "actual");
        Directory.CreateSymbolicLink(harness.Path_("aliaschild"), "actual/child");
        Directory.CreateSymbolicLink(alias, linkTarget);

        var exit = await harness.RunAsync("translate", "--fake", "--out", alias, unrelated, first, later);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("also an input", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("Adiós.", Assert.Single(File.ReadAllLines(later)));
        Assert.False(File.Exists(harness.Path_("actual/target/early.en.txt")));
    }

    [Fact]
    public async Task ATranslationCannotReplaceTheTargetOfALaterInputLink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating Windows symbolic links can require elevated privileges.");
        using var harness = new Harness();
        var first = harness.Write("a.txt", "Hola.");
        var target = harness.Write("a.en.txt", "Adiós.");
        var later = harness.Path_("b.txt");
        File.CreateSymbolicLink(later, target);

        var exit = await harness.RunAsync("translate", "--fake", first, later);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("also an input", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("Adiós.", Assert.Single(File.ReadAllLines(target)));
    }

    [Fact]
    public async Task ReplacingAnExistingOutputLinkLeavesItsTargetIntact()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating Windows symbolic links can require elevated privileges.");
        using var harness = new Harness();
        var first = harness.Write("a.txt", "Hola.");
        var later = harness.Write("b.txt", "Adiós.");
        var output = harness.Path_("a.en.txt");
        File.CreateSymbolicLink(output, later);

        var exit = await harness.RunAsync("translate", "--fake", first, later);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("Adiós.", Assert.Single(File.ReadAllLines(later)));
        Assert.Equal("[en] Hola.", Assert.Single(File.ReadAllLines(output)));
        Assert.Equal("[en] Adiós.", Assert.Single(File.ReadAllLines(harness.Path_("b.en.txt"))));
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    public async Task ReplacingAnExistingTranslationPreservesItsUnixPermissions(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file permissions are unavailable on Windows.");
            return;
        }

        using var harness = new Harness();
        var input = harness.Write("a.txt", "Hola.");
        var output = harness.Write("a.en.txt", "Previous translation.");
        File.SetUnixFileMode(output, mode);

        var exit = await harness.RunAsync("translate", "--fake", input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("[en] Hola.", Assert.Single(File.ReadAllLines(output)));
        Assert.Equal(mode, File.GetUnixFileMode(output));
    }

    [Fact]
    public async Task ATranslatorThatReturnsTheSameNumberOfLinesInReverseOrderIsRefused()
    {
        using var harness = new Harness();
        var input = harness.Write("a.txt", "Hola.", "Adiós.");
        await using var translator = new ReversedTranslator();
        var files = TranslateCommand.PlanFiles([input], outputDirectory: null, id: null, CancellationToken.None);

        var exit = await TranslateCommand.TranslateFilesAsync(harness.Context, translator, files, CancellationToken.None);

        Assert.Equal(ExitCodes.RuntimeError, exit);
        Assert.Contains("line order or identity at line 1", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("a.en.txt")));
    }

    [Fact]
    public async Task IdNamesOneOutputSoItTakesOneInput()
    {
        using var harness = new Harness();
        var first = harness.Write("a.txt", "Hola.");
        var second = harness.Write("b.txt", "Adiós.");

        var exit = await harness.RunAsync("translate", "--fake", "--id", "both", first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("--id names one output", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingInputIsNamedRatherThanSkipped()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("translate", "--fake", harness.Path_("absent.txt"));

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("File not found", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheModelItSaysWhichModelAndHowToGetIt()
    {
        using var harness = new Harness();
        var input = harness.Write("es.txt", "Hola.");

        var exit = await harness.RunAsync("translate", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("is not installed", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("opus-mt-tc-bible-big-mul-en-fp32", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(harness.Path_("es.en.txt")));
    }

    [Fact]
    public async Task AHalfPresentCheckpointIsRefusedByNameRatherThanFailingInsideOnnxRuntime()
    {
        // The route is nine files and a partial set loads until it does not. Naming the missing
        // ones is the difference between a fixable message and a stack trace from a native library.
        using var harness = new Harness();
        var input = harness.Write("es.txt", "Hola.");
        harness.Write("checkpoint/vocab.json", "{}");

        var exit = await harness.RunAsync("translate", "--model-path", harness.Path_("checkpoint"), input);

        Assert.Equal(ExitCodes.UsageError, exit);

        var error = harness.Error.ToString();
        Assert.Contains("not a complete translation checkpoint", error, StringComparison.Ordinal);
        Assert.Contains("encoder_model.onnx", error, StringComparison.Ordinal);
        Assert.Contains("source.spm", error, StringComparison.Ordinal);

        // The sidecar's list is the authority and it names eight files; until 2026-08-22 the host
        // named seven, without generation_config.json, and a checkpoint missing only that loaded
        // here and was refused there.
        Assert.Contains("generation_config.json", error, StringComparison.Ordinal);

        // The file that IS there is not in the list. Checked against vocab.json rather than
        // config.json, whose name is a substring of tokenizer_config.json — which is missing, so
        // the obvious assertion passes for the wrong reason.
        Assert.DoesNotContain("vocab.json", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADirectoryThatIsNotThereSaysItWantsADirectory()
    {
        using var harness = new Harness();
        var input = harness.Write("es.txt", "Hola.");

        var exit = await harness.RunAsync("translate", "--model-path", harness.Path_("nope"), input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("directory not found", harness.Error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ItIsInTheHelpAndSaysWhatItIsFor()
    {
        using var harness = new Harness();

        await harness.RunAsync("--help");
        Assert.Contains("translate", harness.Out.ToString(), StringComparison.Ordinal);

        harness.Out.GetStringBuilder().Clear();
        await harness.RunAsync("translate", "--help");

        var help = harness.Out.ToString();
        Assert.Contains("no audio and no ASR", help, StringComparison.Ordinal);

        // The absence is deliberate and worth asserting: beam width and context are the degrees of
        // freedom that decide what English comes out, every published figure was produced at one
        // setting of them, and a flag would make it easy to produce a number describing nothing.
        Assert.DoesNotContain("--beams", help, StringComparison.Ordinal);
        Assert.DoesNotContain("--context", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("2147483647")]
    public async Task ContextIsReportedAsIgnoredRatherThanSilentlyDoingNothing(string contextSegments)
    {
        // --context-segments has shipped since the seam landed, and no translator this product can
        // ship reads it. Saying so is the same shape as the diariser being told a speaker count it
        // cannot use: a lever that silently does nothing is worse than no lever.
        using var harness = new Harness();

        // Disable VAD so the fake engine sends a segment to the translator even for silence.
        var wav = Path.Combine(harness.Directory, "call.wav");
        Parakeet.Audio.WavWriter.WriteFile(wav, new float[16_000 * 2], 16_000);

        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "--translate", "--context-segments", contextSegments, wav);

        Assert.Equal(ExitCodes.Success, exit);

        var error = harness.Error.ToString();
        Assert.Contains($"--context-segments {contextSegments}", error, StringComparison.Ordinal);
        Assert.Contains("is ignored", error, StringComparison.Ordinal);
    }

    private sealed class ReversedTranslator : ITranscriptTranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new() { EngineName = "reversed", TargetToken = null };

        public ValueTask LoadAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<TranscriptSegment> TranslateAsync(
            IReadOnlyList<TranscriptSegment> segments, TranslationOptions options,
            IProgress<TranscriptionProgress>? progress = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            for (var i = segments.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                yield return segments[i];
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
