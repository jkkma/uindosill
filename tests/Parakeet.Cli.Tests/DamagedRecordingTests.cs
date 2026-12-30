namespace Parakeet.Cli.Tests;

/// <summary>
/// A recording that is only partly there: what can be read is written, and neither the messages nor
/// the exit code let it pass for the whole.
/// </summary>
public class DamagedRecordingTests
{
    private const string Missing = "The file is incomplete: it holds 00:01:00 of a 00:02:00 recording.";

    private sealed class Harness() : CliHarness("uindosill-damaged")
    {
        public string WriteWhole(string name) => CliWavFixture.WriteTone(Path_(name), 120);

        /// <summary>Two minutes by its header, one by its content: a copy or a download that stopped.</summary>
        public string WriteCut(string name)
        {
            var path = WriteWhole(name);
            using var file = new FileStream(path, FileMode.Open);
            file.SetLength(file.Length - (60 * 16_000 * 2));
            return path;
        }
    }

    [Fact]
    public async Task TranscribeWritesWhatItCouldReadAndExitsWithPartialFailure()
    {
        using var harness = new Harness();
        var input = harness.WriteCut("call.wav");

        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "-f", "txt,json", input);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.NotEmpty(await File.ReadAllTextAsync(Path.ChangeExtension(input, ".txt")));

        var error = harness.Error.ToString();
        Assert.Contains(Missing, error, StringComparison.Ordinal);
        Assert.Contains("written without part of the recording", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneDamagedFileInABatchDoesNotStopOrTaintTheOthers()
    {
        using var harness = new Harness();
        var cut = harness.WriteCut("cut.wav");
        var whole = harness.WriteWhole("whole.wav");

        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "-f", "txt", cut, whole);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.True(File.Exists(Path.ChangeExtension(cut, ".txt")));
        Assert.True(File.Exists(Path.ChangeExtension(whole, ".txt")));
        Assert.Contains(cut + ":", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(whole + ":", harness.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiariseLabelsWhatItCouldReadAndExitsWithPartialFailure()
    {
        using var harness = new Harness();
        var input = harness.WriteCut("call.wav");

        var exit = await harness.RunAsync("diarise", "--fake", input);

        Assert.Equal(ExitCodes.PartialFailure, exit);
        Assert.True(File.Exists(Path.ChangeExtension(input, ".rttm")));
        Assert.Contains("WARNING: call: " + Missing, harness.Error.ToString(), StringComparison.Ordinal);

        // The minute that was labelled, not the two the header still states.
        Assert.Contains("of speech over 1.0 min", harness.Out.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("transcribe")]
    [InlineData("diarise")]
    public async Task AWholeRecordingIsAPlainSuccess(string command)
    {
        using var harness = new Harness();

        Assert.Equal(ExitCodes.Success, await harness.RunAsync(command, "--fake", harness.WriteWhole("call.wav")));
        Assert.DoesNotContain("incomplete", harness.Error.ToString(), StringComparison.Ordinal);
    }
}
