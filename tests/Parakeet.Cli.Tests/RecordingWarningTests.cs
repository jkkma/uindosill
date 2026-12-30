using System.Text.Json;
using Parakeet.Core.Formatting;

namespace Parakeet.Cli.Tests;

public class RecordingWarningTests
{
    private sealed class Harness() : CliHarness("uindosill-recording-warning");

    [Fact]
    public async Task PartialAndWholeFilesInOneBatchExportTheirOwnWarnings()
    {
        using var harness = new Harness();
        var cut = CliWavFixture.WriteTone(harness.Path_("cut.wav"), 12);
        var whole = CliWavFixture.WriteTone(harness.Path_("whole.wav"), 6);
        using (var file = new FileStream(cut, FileMode.Open))
        {
            file.SetLength(file.Length - 6 * 16_000 * 2);
        }
        var exit = await harness.RunAsync("transcribe", "--fake", "--no-vad", "--speakers",
            "-f", "txt,json,md", cut, whole);
        Assert.Equal(ExitCodes.PartialFailure, exit);
        const string warning = "Partial transcript. The file is incomplete: the last 6.0 s of its audio is missing.";
        var document = JsonTranscriptReader.Read(await File.ReadAllTextAsync(harness.Path_("cut.json")));
        Assert.Equal(warning, document.RecordingWarning);
        Assert.True(document.HasSpeakers);
        Assert.Contains(warning, await File.ReadAllTextAsync(harness.Path_("cut.md")), StringComparison.Ordinal);
        Assert.DoesNotContain("Partial transcript", await File.ReadAllTextAsync(harness.Path_("cut.txt")), StringComparison.Ordinal);
        Assert.DoesNotContain("recordingWarning", await File.ReadAllTextAsync(harness.Path_("whole.json")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("find", "--query", true)]
    [InlineData("retrieve", "--question", true)]
    [InlineData("find", "--query", false)]
    [InlineData("retrieve", "--question", false)]
    public async Task ReopeningWarnsOnceOnStderrAndKeepsStructuredOutputValid(string command, string option, bool unsafeDetail)
    {
        using var harness = new Harness();
        const string damage = "Partial transcript. The file is damaged: about 2.5 s of its audio, from 00:00:10, could not be read. Times after that may be up to 2.5 s early.";
        var path = harness.WriteText("report.json", JsonSerializer.Serialize(new
        {
            recordingWarning = unsafeDetail ? "Partial transcript. C:\\Private\\call.m4a\n\u001b[1m" : damage,
            segments = new[] { new { start = 0, end = 1, text = "budget" } },
        }));
        Assert.Equal(ExitCodes.Success, await harness.RunAsync(command, path, option, "budget", "--json"));
        using var json = JsonDocument.Parse(harness.Out.ToString());
        Assert.DoesNotContain("WARNING", json.RootElement.GetRawText(), StringComparison.Ordinal);
        var expected = unsafeDetail ? "Partial transcript. Some of the recording could not be read." : damage;
        Assert.Equal($"WARNING: {expected}", harness.Error.ToString().Trim());
    }
}
