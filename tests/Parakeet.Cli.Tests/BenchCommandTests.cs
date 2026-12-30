namespace Parakeet.Cli.Tests;

public class BenchCommandTests
{
    private sealed class Harness() : CliHarness("uindosill-bench");

    [Theory]
    [InlineData(false, ExitCodes.Success, "4.00s")]
    [InlineData(true, ExitCodes.PartialFailure, "2.00s")]
    public async Task TheMeasurementUsesDecodedAudioAndMarksDamage(bool cut, int expectedExit, string audio)
    {
        using var harness = new Harness();
        var input = CliWavFixture.WriteTone(harness.Path_("call.wav"), 4);
        if (cut)
        {
            using var file = new FileStream(input, FileMode.Open);
            file.SetLength(file.Length - (2 * 16_000 * 2));
        }

        var exit = await harness.RunAsync("bench", "--fake", "--repeat", "1", input);

        Assert.Equal(expectedExit, exit);
        var row = Assert.Single(harness.Out.ToString().Split(Environment.NewLine),
            line => line.TrimStart().StartsWith("4     1", StringComparison.Ordinal));
        Assert.Contains(audio, row, StringComparison.Ordinal);
        if (cut)
        {
            Assert.EndsWith("PARTIAL", row, StringComparison.Ordinal);
            Assert.Contains("The file is incomplete", harness.Error.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("PARTIAL", row, StringComparison.Ordinal);
            Assert.Empty(harness.Error.ToString());
        }
    }

    [Fact]
    public async Task AnUnreadableRecordingProducesNoMeasurement()
    {
        using var harness = new Harness();
        var input = harness.WriteText("broken.wav", "RIFF\0\0\0\0WAVE");

        var exit = await harness.RunAsync("bench", "--fake", "--repeat", "2", input);

        Assert.Equal(ExitCodes.RuntimeError, exit);
        Assert.Contains("batch 4 pass 1 failed", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("batch 4 pass 2 failed", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*4\s+[12]\s", harness.Out.ToString());
    }
}
