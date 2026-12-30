using System.Globalization;
using Parakeet.Core.Diarisation;

namespace Parakeet.Cli.Tests;

/// <summary>
/// Drives <c>uindosill diarise</c> through the real entry point with the canned labeller.
/// </summary>
/// <remarks>
/// The command exists so the diariser can be scored without an ASR pass, which is how the AMI
/// figure in <c>docs/PHASES.md</c> was produced. What is exercised here is everything but the model:
/// the option surface, the naming that lets <c>der</c> pair a hypothesis with its reference, the
/// refusals, and the fact that the RTTM carries the labeller's own speaker labels rather than
/// display names. The model itself is no longer held up by anything in this solution: it runs in the
/// bundled Python as of 2026-08-21, where the pipeline around the graph is NVIDIA's own code, and
/// the fixtures that held the retired C# port are in <c>attic/Parakeet.Engine.Sortformer.Tests</c>,
/// which is unbuilt. What stands in its place is a committed parity fixture the sidecar runs at
/// load, on a machine that has the weights — which CI does not.
/// </remarks>
public class DiariseCommandTests
{
    private sealed class Harness() : CliHarness("uindosill-diarise")
    {
        public string WriteWav(string name, double seconds) =>
            CliWavFixture.WriteTone(PrepareFilePath(name), seconds);
    }

    [Fact]
    public async Task ItWritesRttmBesideTheInputAndTranscribesNothing()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("meeting.wav", 12);

        var exit = await harness.RunAsync("diarise", "--fake", input);

        Assert.Equal(ExitCodes.Success, exit);

        var rttm = Path.ChangeExtension(input, ".rttm");
        Assert.True(File.Exists(rttm));
        Assert.False(File.Exists(Path.ChangeExtension(input, ".txt")));

        var document = RttmFile.Parse(File.ReadAllText(rttm));
        Assert.NotEmpty(document.Turns);
        Assert.Equal("meeting", Assert.Single(document.FileIds));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFailedInputDoesNotStopTheBatch(bool missing, bool failedFirst)
    {
        using var harness = new Harness();
        var failed = missing ? harness.Path_("broken.wav") : harness.WriteText("broken.wav", "RIFF\0\0\0\0WAVE");
        var whole = harness.WriteWav("whole.wav", 4);
        string[] inputs = failedFirst ? [failed, whole] : [whole, failed];

        var exit = await harness.RunAsync(["diarise", "--fake", .. inputs]);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.Contains(failed, harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(failed, ".rttm")));
        var rttm = await File.ReadAllTextAsync(Path.ChangeExtension(whole, ".rttm"));
        Assert.NotEmpty(RttmFile.Parse(rttm).Turns);
        Assert.Contains("1 of 2 files", harness.Out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecoveredRecordingCountsAsOutputWhenAnotherInputIsUnreadable()
    {
        using var harness = new Harness();
        var broken = harness.WriteText("broken.wav", "RIFF\0\0\0\0WAVE");
        var cut = harness.WriteWav("cut.wav", 4);
        using (var file = new FileStream(cut, FileMode.Open))
        {
            file.SetLength(file.Length - (2 * 16_000 * 2));
        }

        var exit = await harness.RunAsync("diarise", "--fake", broken, cut);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.Contains("WARNING: cut: The file is incomplete", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(broken, ".rttm")));
        var rttm = await File.ReadAllTextAsync(Path.ChangeExtension(cut, ".rttm"));
        Assert.Equal(TimeSpan.FromSeconds(2), RttmFile.Parse(rttm).Turns.Max(turn => turn.End));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableInputDoesNotReserveTheHealthyInputsDestination(bool failedFirst)
    {
        using var harness = new Harness();
        var broken = harness.WriteText("bad/call.wav", "RIFF\0\0\0\0WAVE");
        var whole = harness.WriteWav("good/call.wav", 4);
        var output = harness.Path_("output");
        string[] inputs = failedFirst ? [broken, whole] : [whole, broken];

        var exit = await harness.RunAsync(["diarise", "--fake", "-o", output, .. inputs]);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        var rttm = Assert.Single(Directory.GetFiles(output, "*.rttm"));
        Assert.NotEmpty(RttmFile.Parse(await File.ReadAllTextAsync(rttm)).Turns);
        Assert.Contains(broken, harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenEveryInputFailsTheCommandProducesNoOutput()
    {
        using var harness = new Harness();
        var broken = harness.WriteText("broken.wav", "RIFF\0\0\0\0WAVE");
        var missing = harness.Path_("missing.wav");

        var exit = await harness.RunAsync("diarise", "--fake", broken, missing);

        Assert.Equal(ExitCodes.RuntimeError, exit);
        Assert.Contains(broken, harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains(missing, harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(harness.Directory, "*.rttm"));
    }

    [Fact]
    public async Task InvalidGlobalOptionsDoNotStartTheBatch()
    {
        using var harness = new Harness();
        var whole = harness.WriteWav("whole.wav", 4);

        var exit = await harness.RunAsync("diarise", "--fake", "--speaker-count", "0", whole, harness.Path_("missing.wav"));

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("--speaker-count", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(harness.Directory, "*.rttm"));
    }

    [Fact]
    public async Task CancellationDoesNotStartTheBatch()
    {
        using var harness = new Harness();
        var whole = harness.WriteWav("whole.wav", 4);

        var exit = await CliEntryPoint.RunAsync(["diarise", "--fake", whole], harness.Context, new CancellationToken(true));

        Assert.Equal(ExitCodes.RuntimeError, exit);
        Assert.Contains("Cancelled", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(harness.Directory, "*.rttm"));
    }

    [Fact]
    public async Task TheSummaryLineIsInvariantOnACommaDecimalMachine()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("meeting.wav", 12);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-PY");
            Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", input));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }

        var summary = harness.Out.ToString();
        Assert.Matches(@"s of speech over \d+\.\d min, \d+\.\d s", summary);
        Assert.DoesNotMatch(@"\d,\d", summary);
    }

    [Fact]
    public async Task TheRttmOpensWithTheLiteralSpeakerBytesAndNoByteOrderMark()
    {
        // The scorers this file exists to be read by -- md-eval, pyannote -- match field one
        // against the literal SPEAKER, and a byte order mark in front of it is a record type
        // neither knows. Both skip unknown types, so the cost of the mark is not an error but
        // a first turn quietly missing from a figure that still looks healthy.
        //
        // On disk rather than on the formatter's string, because the mark is a property of how
        // the file was written and this command writes its own rather than going through the
        // transcript writer.
        using var harness = new Harness();
        var input = harness.WriteWav("meeting.wav", 12);

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", input));

        var bytes = await File.ReadAllBytesAsync(Path.ChangeExtension(input, ".rttm"));

        Assert.Equal("SPEAKER"u8.ToArray(), bytes[..7]);
    }

    [Fact]
    public async Task TheIdNamesBothTheFileAndTheColumnDerMatchesOn()
    {
        // AMI's audio is ES2004a.Mix-Headset.wav and its reference is ES2004a.rttm, so `der` — which
        // pairs by file stem — cannot find the reference unless the name is settable. This is the
        // whole reason --id exists, so it is asserted on both the file name and the RTTM column.
        using var harness = new Harness();
        var input = harness.WriteWav("ES2004a.Mix-Headset.wav", 9);

        var exit = await harness.RunAsync("diarise", "--fake", "--id", "ES2004a", "-o", harness.Directory, input);

        Assert.Equal(ExitCodes.Success, exit);

        var rttm = Path.Combine(harness.Directory, "ES2004a.rttm");
        Assert.True(File.Exists(rttm));
        Assert.Equal("ES2004a", Assert.Single(RttmFile.Parse(File.ReadAllText(rttm)).FileIds));
    }

    [Fact]
    public async Task TheTurnsCarryTheLabellersOwnSpeakerLabels()
    {
        // Not "Speaker 1". The model's column is what the speaker cache works to keep meaning the
        // same person for a whole recording, and renaming by first appearance would throw that away
        // before a scorer ever saw it.
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 12);

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", input));

        var speakers = SpeakerTurns.Speakers(RttmFile.Parse(File.ReadAllText(Path.ChangeExtension(input, ".rttm"))).Turns);
        Assert.Equal(["SPEAKER_00", "SPEAKER_01"], speakers);
    }

    [Fact]
    public async Task WithoutTheModelInstalledItSaysWhichOneAndHowToGetIt()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 3);

        var exit = await harness.RunAsync("diarise", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("pyannote-speaker-diarization-community-1", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("nemotron-3-diarization-q8_0", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("models download", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(input, ".rttm")));

        var model = Assert.Single(harness.Context.Catalog.DiarisationModels, m => m.Engine == "nemotron3_diar");
        var weights = harness.Context.Store.PathFor(model);
        Directory.CreateDirectory(Path.GetDirectoryName(weights)!);
        await File.WriteAllBytesAsync(weights, []);

        // Both entry points must recognise the native model before trying to load any weights.
        exit = await harness.RunAsync("diarise", "--model", model.Id, "--backend", "dml", input);
        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("Unknown Nemotron diariser backend 'dml' for --backend", harness.Error.ToString(), StringComparison.Ordinal);
        exit = await harness.RunAsync("transcribe", "--speakers", "--speaker-model-path", weights,
            "--speaker-backend", "webgpu", input);
        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("Unknown Nemotron diariser backend 'webgpu' for --speaker-backend",
            harness.Error.ToString(), StringComparison.Ordinal);

        var pyannote = Assert.Single(harness.Context.Catalog.DiarisationModels, m => m.Engine == "pyannote");
        Directory.CreateDirectory(harness.Context.Store.PathFor(pyannote));
        exit = await harness.RunAsync("diarise", input);
        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("name one with --model", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAsrModelIsRefusedAsADiariser()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 3);

        var exit = await harness.RunAsync("diarise", "--model", "cohere-transcribe-2.0-q8_0", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("transcription model, not a diarisation model", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NamingOneOutputForSeveralInputsIsRefusedRatherThanOverwritten()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("a.wav", 3);
        var second = harness.WriteWav("b.wav", 3);

        var exit = await harness.RunAsync("diarise", "--fake", "--id", "both", first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.False(File.Exists(Path.Combine(harness.Directory, "both.rttm")));
    }

    [Fact]
    public async Task TwoInputsThatWouldWriteOneOutputStopRatherThanOverwrite()
    {
        // The shape a corpus takes: same stem, different directories, one -o. Silently overwriting
        // would hand a scorer n-1 files and let it report them as a complete set, which is the
        // failure mode this repository exists to refuse. Overwriting an output from an EARLIER run
        // is ordinary and stays allowed — only a collision within one invocation is refused.
        using var harness = new Harness();
        var first = harness.WriteWav("a/meeting.wav", 4);
        var second = harness.WriteWav("b/meeting.wav", 4);
        var outputs = Path.Combine(harness.Directory, "out");

        var exit = await harness.RunAsync("diarise", "--fake", "-o", outputs, first, second);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("would both be written to", harness.Error.ToString(), StringComparison.Ordinal);

        // The first file was already written before the collision was found, and that is fine: what
        // must not happen is the second one landing on top of it.
        Assert.Single(Directory.GetFiles(outputs, "*.rttm"));
    }

    [Fact]
    public async Task RunningTheSameFileTwiceOverwritesItsOwnOutput()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 4);

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", input));
        var output = Path.ChangeExtension(input, ".rttm");
        var first = await File.ReadAllTextAsync(output);
        Assert.NotEmpty(first);
        await File.WriteAllTextAsync(output, "stale output");

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", input));

        Assert.Equal(first, await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task AFileNameWithSpacesInItIsSanitisedRatherThanRefusedAfterTheWork()
    {
        // RTTM splits on whitespace, so RttmFile.Write refuses an id containing any — and it refuses
        // it at the END, after the diariser has run the whole recording. `transcribe -f rttm` has
        // always underscored the stem; this asserts `diarise` does the same, through the same
        // function, rather than throwing away an hour of inference on a file called "Board Meeting".
        using var harness = new Harness();
        var input = harness.WriteWav("Board Meeting.wav", 5);

        var exit = await harness.RunAsync("diarise", "--fake", input);

        Assert.Equal(ExitCodes.Success, exit);

        var rttm = Path.Combine(harness.Directory, "Board_Meeting.rttm");
        Assert.True(File.Exists(rttm), $"expected {rttm}");
        Assert.Equal("Board_Meeting", Assert.Single(RttmFile.Parse(File.ReadAllText(rttm)).FileIds));
    }

    [Fact]
    public async Task ABadThreadCountNamesTheOptionThisCommandActuallyHas()
    {
        // The parser is shared with `transcribe`, whose flag is --speaker-threads. Telling a
        // `diarise` user to fix a flag their command does not have sends them somewhere that does
        // not exist.
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 3);

        var exit = await harness.RunAsync("diarise", "--fake", "--threads", "auto", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("--threads needs a non-negative integer", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("--speaker-threads", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFixedSpeakerCountTheLabellerSupportsNeedsNoWarning()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("call.wav", 12);

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--fake", "--speaker-count", "3", input));

        Assert.DoesNotContain("estimates the count", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING:", harness.Error.ToString(), StringComparison.Ordinal);
        var turns = RttmFile.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(input, ".rttm"))).Turns;
        Assert.Equal(["SPEAKER_00", "SPEAKER_01", "SPEAKER_02"], SpeakerTurns.Speakers(turns));
    }

    [Fact]
    public async Task AnEstimatedSpeakerCountReportsTheFoldAndTheLabellersCap()
    {
        using var harness = new Harness();
        await using var labeller = await LabellerFactory.CreateAsync(
            harness.Context, new LabellerRequest { Fake = true }, new SpeakerLabellingOptions { SpeakerCount = 3 },
            fakeOptions: new FakeSpeakerLabellerOptions { SupportsFixedSpeakerCount = false, MaxSpeakers = 2 });

        var warning = harness.Error.ToString();
        Assert.Contains("--speaker-count 3: this labeller estimates the count itself", warning, StringComparison.Ordinal);
        Assert.Contains("labels are folded down to 3 afterwards", warning, StringComparison.Ordinal);
        Assert.Contains("WARNING:", warning, StringComparison.Ordinal);
        Assert.Contains("can tell apart at most 2", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItAppearsInTheCommandListAndItsHelp()
    {
        using var harness = new Harness();

        Assert.Equal(ExitCodes.Success, await harness.RunAsync("diarise", "--help"));

        var help = harness.Out.ToString();
        Assert.Contains("--id", help, StringComparison.Ordinal);

        // Each model's speaker limit and backends belong to that model.
        Assert.Contains("pyannote pipeline has no ceiling", help, StringComparison.Ordinal);
        Assert.Contains("Nemotron 3 Diarization can label up to eight speakers", help, StringComparison.Ordinal);
        Assert.Contains("Nemotron: auto, cpu or vulkan", help, StringComparison.Ordinal);
        Assert.Contains("pyannote: auto, cpu or cuda", help, StringComparison.Ordinal);
    }
}
