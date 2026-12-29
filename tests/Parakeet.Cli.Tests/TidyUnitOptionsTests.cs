using System.Text.Json;

namespace Parakeet.Cli.Tests;

/// <summary>
/// The measurement options behind <c>--tidy</c> — the unit a request carries, the shape the tidy
/// runs in, and the trace of what it cost — driven through the real entry point against the
/// canned engine and the canned tidier.
/// </summary>
public class TidyUnitOptionsTests
{
    private sealed class Harness() : CliHarness("uindosill-cli-tidy")
    {
        public string WriteWav(string name, params (double Seconds, bool Loud)[] parts) =>
            CliWavFixture.WriteMultipart(Path_(name), parts);
    }

    [Fact]
    public async Task ThePassShapeOverJoinedRunsWritesTheTidiedVersionAndATrace()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.5, false), (2.5, true), (0.6, false), (2.0, true), (0.5, false));
        var trace = Path.Combine(harness.Directory, "trace", "clip.json");

        var exit = await harness.RunAsync(
            "transcribe", "--fake", "--tidy", "--tidy-unit", "run", "--tidy-shape", "pass", "--tidy-trace", trace,
            "-f", "txt,json", input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(File.Exists(Path.Combine(harness.Directory, "clip.tidy.txt")), harness.Error.ToString());
        Assert.True(File.Exists(trace), "the trace was asked for");

        using var document = JsonDocument.Parse(File.ReadAllText(trace));
        var root = document.RootElement;
        Assert.Equal("pass", root.GetProperty("shape").GetString());
        Assert.Equal("run", root.GetProperty("unit").GetString());
        Assert.Equal(4, root.GetProperty("concurrency").GetInt32());

        var segments = root.GetProperty("segments").GetInt32();
        var units = root.GetProperty("units").GetInt32();
        Assert.True(segments >= 1);
        Assert.True(units >= 1 && units <= segments, $"{units} requests for {segments} segments");

        var transcriptDone = root.GetProperty("transcriptCompleteSec").GetDouble();
        var tidyDone = root.GetProperty("tidyCompleteSec").GetDouble();
        Assert.True(tidyDone >= transcriptDone, "under the pass shape the tidy completes after the transcript");

        var requests = root.GetProperty("requests").EnumerateArray().ToList();
        Assert.Equal(units, requests.Count);
        Assert.All(requests, r =>
        {
            Assert.True(r.GetProperty("enqueuedSec").GetDouble() >= transcriptDone - 0.001);
            Assert.True(r.GetProperty("startedSec").GetDouble() >= transcriptDone - 0.001);
            Assert.True(r.GetProperty("landedSec").GetDouble() >= r.GetProperty("startedSec").GetDouble());
            Assert.True(r.GetProperty("accepted").GetBoolean());
        });
        Assert.Equal(segments, requests.Sum(r => r.GetProperty("pieces").GetInt32()));
    }

    [Fact]
    public async Task TraceCannotReplaceALaterInputInABatch()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("first.wav", (1, true));
        var later = harness.WriteWav("later.wav", (1, true));
        var original = await File.ReadAllBytesAsync(later);

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-trace", later, first, later);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("input recording", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(later));
        Assert.False(File.Exists(Path.ChangeExtension(first, ".txt")));
    }

    [Theory]
    [InlineData("clip.json")]
    [InlineData("clip.tidy.json")]
    public async Task ATraceCannotShareATranscriptDestination(string name)
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (1, true));
        var trace = Path.Combine(harness.Directory, name);

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-trace", trace, "-f", "json", input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("tidy trace", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("same file", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(input, ".json")));
        Assert.False(File.Exists(trace));
    }

    [Fact]
    public async Task BatchTracesAreNumberedInInputOrder()
    {
        using var harness = new Harness();
        var first = harness.WriteWav("first.wav", (2, true));
        var second = harness.WriteWav("second.wav", (2, true), (0.6, false), (2, true));
        var trace = Path.Combine(harness.Directory, "trace.json");

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-trace", trace, first, second);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.False(File.Exists(trace));
        using var one = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(harness.Directory, "trace (1).json")));
        using var two = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(harness.Directory, "trace (2).json")));
        Assert.Equal(1, one.RootElement.GetProperty("segments").GetInt32());
        Assert.Equal(2, two.RootElement.GetProperty("segments").GetInt32());
    }

    [Fact]
    public async Task TranscriptRenameSkipsAReservedTracePath()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (1, true));
        await File.WriteAllTextAsync(Path.ChangeExtension(input, ".json"), "earlier output");
        var trace = Path.Combine(harness.Directory, "clip (2).json");

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-trace", trace, "-f", "json", input);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("earlier output", await File.ReadAllTextAsync(Path.ChangeExtension(input, ".json")));
        using var traceJson = JsonDocument.Parse(await File.ReadAllTextAsync(trace));
        Assert.Equal("tandem", traceJson.RootElement.GetProperty("shape").GetString());
        using var transcript = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(harness.Directory, "clip (3).json")));
        Assert.True(transcript.RootElement.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task AnExistingDirectoryIsRejectedAsATraceBeforeTranscription()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (1, true));
        var trace = Path.Combine(harness.Directory, "trace.json");
        Directory.CreateDirectory(trace);

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-trace", trace, input);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("is a directory", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Using the canned engine", harness.Error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.ChangeExtension(input, ".txt")));
    }

    [Fact]
    public async Task TheMeasurementOptionsMeanNothingWithoutTheTidyAndRefuseWhatTheyDoNotKnow()
    {
        using var harness = new Harness();
        var input = harness.WriteWav("clip.wav", (0.5, false), (1.5, true), (0.5, false));

        var exit = await harness.RunAsync("transcribe", "--fake", "--tidy-unit", "run", input);
        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("--tidy-unit only means something with --tidy", harness.Error.ToString(), StringComparison.Ordinal);

        exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-unit", "paragraph", input);
        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("--tidy-unit takes segment, run or sentence", harness.Error.ToString(), StringComparison.Ordinal);

        exit = await harness.RunAsync("transcribe", "--fake", "--tidy", "--tidy-shape", "sideways", input);
        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("--tidy-shape takes tandem or pass", harness.Error.ToString(), StringComparison.Ordinal);
    }
}
