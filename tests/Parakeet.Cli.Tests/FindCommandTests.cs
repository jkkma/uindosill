using System.Text.Json;
using System.Text.RegularExpressions;
using Parakeet.Core.Formatting;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;

namespace Parakeet.Cli.Tests;

/// <summary>
/// Drives <c>uindosill find</c> through the real entry point against synthetic transcript files
/// on disk. The verb is an offline literal search over a transcript's segments, and what these
/// tests hold is that contract: one timestamped result per matching segment in source order,
/// the JSON shape and zero-based source indices, optional speakers and original UTF-8 text,
/// case-insensitive literal matching with canonical accent equivalence, whitespace and
/// apostrophe folding, empty results, invalid inputs and help.
/// </summary>
public partial class FindCommandTests
{
    private sealed record SegmentSpec(double Start, double End, string Text, string? Speaker = null);

    private sealed record JsonMatch(
        int Index,
        double Start,
        double End,
        JsonValueKind SpeakerKind,
        string? Speaker,
        string Text);

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Directory = TestTemp.NewDirectory("uindosill-find");
            Out = new StringWriter();
            Error = new StringWriter();
            Context = new CliContext
            {
                Out = Out,
                Error = Error,
                Store = new LocalModelStore(Path.Combine(Directory, "models")),
                Catalog = ModelCatalog.Default,
                Interactive = false,
            };
        }

        public string Directory { get; }

        public StringWriter Out { get; }

        public StringWriter Error { get; }

        public CliContext Context { get; }

        public string Write(string name, string content)
        {
            var path = Path.Combine(Directory, name);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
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

    [GeneratedRegex(@"\[[0-9]{2,}:[0-5][0-9]:[0-5][0-9]\]")]
    private static partial Regex ClockPattern();

    private static string Transcript(params SegmentSpec[] segments) =>
        new JsonTranscriptFormatter().Format(new TranscriptDocument
        {
            Segments = segments.Select(s => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(s.Start),
                End = TimeSpan.FromSeconds(s.End),
                Text = s.Text,
                Speaker = s.Speaker,
            }).ToList(),
        });

    private static string[] ResultLines(string output) =>
        output.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => ClockPattern().IsMatch(line))
            .ToArray();

    private static List<JsonMatch> ParseMatches(string stdout)
    {
        using var document = JsonDocument.Parse(stdout);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("matches", out var array), "The JSON output has no 'matches' property.");
        Assert.Equal(JsonValueKind.Array, array.ValueKind);

        var matches = new List<JsonMatch>();
        foreach (var item in array.EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Object, item.ValueKind);
            Assert.True(item.TryGetProperty("index", out var index), "A match has no 'index' property.");
            Assert.True(item.TryGetProperty("start", out var start), "A match has no 'start' property.");
            Assert.True(item.TryGetProperty("end", out var end), "A match has no 'end' property.");
            Assert.True(item.TryGetProperty("speaker", out var speaker), "A match has no 'speaker' property.");
            Assert.True(item.TryGetProperty("text", out var text), "A match has no 'text' property.");
            Assert.True(
                speaker.ValueKind is JsonValueKind.Null or JsonValueKind.String,
                $"'speaker' is {speaker.ValueKind}, not a string or null.");

            matches.Add(new JsonMatch(
                index.GetInt32(),
                start.GetDouble(),
                end.GetDouble(),
                speaker.ValueKind,
                speaker.ValueKind == JsonValueKind.Null ? null : speaker.GetString(),
                text.GetString()!));
        }

        return matches;
    }

    private static async Task<int[]> JsonMatchIndicesAsync(string transcriptJson, string query)
    {
        using var harness = new Harness();
        var path = harness.Write("transcript.json", transcriptJson);
        var exit = await harness.RunAsync("find", path, "--query", query, "--json");

        Assert.True(
            exit == ExitCodes.Success,
            $"find --query '{query}' exited {exit}. stderr: {harness.Error}");
        return ParseMatches(harness.Out.ToString()).Select(m => m.Index).ToArray();
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    public async Task RootHelpListsTheFindCommand(string flag)
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync(flag);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, harness.Error.ToString());
        var lines = harness.Out.ToString().ReplaceLineEndings("\n").Split('\n');
        Assert.Contains(lines, line => line.TrimStart().StartsWith("find ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FindHelpDescribesTheCommandAndItsOptions()
    {
        using var harness = new Harness();

        var exit = await harness.RunAsync("find", "--help");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, harness.Error.ToString());
        var help = harness.Out.ToString();
        Assert.Contains("uindosill find", help, StringComparison.Ordinal);
        Assert.Contains("<transcript.json>", help, StringComparison.Ordinal);
        Assert.Contains("--query", help, StringComparison.Ordinal);
        Assert.Contains("--json", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextOutputPrintsOneTimestampedResultPerMatchingSegmentInSourceOrder()
    {
        using var harness = new Harness();
        var transcript = harness.Write("call.json", Transcript(
            new(0, 2, "Open the pod bay doors."),
            new(1.25, 2.5, "I'm afraid I can't do that.", "Alice"),
            new(60, 65, "The pod is sealed.", "Bob"),
            new(70, 71, "Please, no interruptions."),
            new(125, 130, "Another pod signal.", "Alice")));

        var exit = await harness.RunAsync("find", transcript, "--query", "POD");

        Assert.Equal(ExitCodes.Success, exit);
        var output = harness.Out.ToString();
        var lines = ResultLines(output);
        Assert.Equal(3, lines.Length);

        Assert.Contains("[00:00:00]", lines[0], StringComparison.Ordinal);
        Assert.Contains("Open the pod bay doors.", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Bob", lines[0], StringComparison.Ordinal);

        Assert.Contains("[00:01:00]", lines[1], StringComparison.Ordinal);
        Assert.Contains("The pod is sealed.", lines[1], StringComparison.Ordinal);
        Assert.Contains("Bob", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", lines[1], StringComparison.Ordinal);

        Assert.Contains("[00:02:05]", lines[2], StringComparison.Ordinal);
        Assert.Contains("Another pod signal.", lines[2], StringComparison.Ordinal);
        Assert.Contains("Alice", lines[2], StringComparison.Ordinal);

        Assert.DoesNotContain("I'm afraid", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Please, no interruptions.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextOutputUsesTheProjectClockAndSpeakerOnlyWhenPresent()
    {
        using var harness = new Harness();
        var transcript = harness.Write("timed.json", Transcript(
            new(1.25, 2.5, "The signal fires at dawn."),
            new(3723.5, 3724.75, "The signal fades at dusk.", "Speaker 2")));

        var exit = await harness.RunAsync("find", transcript, "--query", "signal");

        Assert.Equal(ExitCodes.Success, exit);
        var lines = ResultLines(harness.Out.ToString());
        Assert.Equal(2, lines.Length);

        Assert.Contains("[00:00:01]", lines[0], StringComparison.Ordinal);
        Assert.Contains("The signal fires at dawn.", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Speaker 2", lines[0], StringComparison.Ordinal);

        Assert.Contains("[01:02:03]", lines[1], StringComparison.Ordinal);
        Assert.Contains("The signal fades at dusk.", lines[1], StringComparison.Ordinal);
        Assert.Contains("Speaker 2", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonOutputCarriesZeroBasedIndexesSecondsSpeakerAndOriginalText()
    {
        using var harness = new Harness();
        var transcript = harness.Write("timed.json", Transcript(
            new(1.25, 2.5, "The \"signal\" fires at dawn."),
            new(3723.5, 3724.75, "The SIGNAL fades at dusk.", "Speaker 2"),
            new(4000, 4005, "Nothing to see here.", "Speaker 3")));

        var exit = await harness.RunAsync("find", transcript, "--query", "SiGnAl", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        var matches = ParseMatches(harness.Out.ToString());
        Assert.Equal(2, matches.Count);

        var first = matches[0];
        Assert.Equal(0, first.Index);
        Assert.Equal(1.25, first.Start, 6);
        Assert.Equal(2.5, first.End, 6);
        Assert.Equal(JsonValueKind.Null, first.SpeakerKind);
        Assert.Null(first.Speaker);
        Assert.Equal("The \"signal\" fires at dawn.", first.Text);

        var second = matches[1];
        Assert.Equal(1, second.Index);
        Assert.Equal(3723.5, second.Start, 6);
        Assert.Equal(3724.75, second.End, 6);
        Assert.Equal(JsonValueKind.String, second.SpeakerKind);
        Assert.Equal("Speaker 2", second.Speaker);
        Assert.Equal("The SIGNAL fades at dusk.", second.Text);
    }

    [Fact]
    public async Task MatchesAreZeroBasedIndexesIntoTheSourceSegmentsArray()
    {
        using var harness = new Harness();
        var transcript = harness.Write("source.json", Transcript(
            new(0, 1, "Unrelated opening.", "Speaker 1"),
            new(10, 11, "First needle appears."),
            new(20, 21, "Unrelated middle.", "Speaker 2"),
            new(30, 31, "Second needle appears.", "Speaker 1"),
            new(40, 41, "Unrelated closing.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "needle", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        var matches = ParseMatches(harness.Out.ToString());
        Assert.Equal(new[] { 1, 3 }, matches.Select(m => m.Index).ToArray());
        Assert.Equal(10, matches[0].Start, 6);
        Assert.Equal("First needle appears.", matches[0].Text);
        Assert.Equal(JsonValueKind.Null, matches[0].SpeakerKind);
        Assert.Equal(30, matches[1].Start, 6);
        Assert.Equal("Second needle appears.", matches[1].Text);
        Assert.Equal("Speaker 1", matches[1].Speaker);
    }

    [Fact]
    public async Task JsonResultsFollowSourceSegmentOrderRatherThanTimestampOrder()
    {
        using var harness = new Harness();
        var transcript = harness.Write("order.json", Transcript(
            new(100, 105, "Needle at one hundred."),
            new(10, 15, "Unrelated at ten."),
            new(50, 55, "Needle at fifty.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "needle", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        var matches = ParseMatches(harness.Out.ToString());
        Assert.Equal(new[] { 0, 2 }, matches.Select(m => m.Index).ToArray());
        Assert.Equal(new[] { 100, 50 }, matches.Select(m => (int)m.Start).ToArray());
        Assert.Equal("Needle at one hundred.", matches[0].Text);
        Assert.Equal("Needle at fifty.", matches[1].Text);
    }

    [Fact]
    public async Task TextResultsFollowSourceSegmentOrderRatherThanTimestampOrder()
    {
        using var harness = new Harness();
        var transcript = harness.Write("order.json", Transcript(
            new(100, 105, "Needle at one hundred."),
            new(10, 15, "Unrelated at ten."),
            new(50, 55, "Needle at fifty.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "needle");

        Assert.Equal(ExitCodes.Success, exit);
        var lines = ResultLines(harness.Out.ToString());
        Assert.Equal(2, lines.Length);
        Assert.Contains("[00:01:40]", lines[0], StringComparison.Ordinal);
        Assert.Contains("Needle at one hundred.", lines[0], StringComparison.Ordinal);
        Assert.Contains("[00:00:50]", lines[1], StringComparison.Ordinal);
        Assert.Contains("Needle at fifty.", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchingIsCaseInsensitiveAndLiteral()
    {
        var transcript = Transcript(
            new(0, 1, "The Quick Brown Fox."),
            new(1, 2, "THE QUICK BROWN FOX."),
            new(2, 3, "the quick brown fox."),
            new(3, 4, "quick, brown"));

        Assert.Equal(new[] { 0, 1, 2 }, await JsonMatchIndicesAsync(transcript, "qUiCk BrOwN"));
        Assert.Equal(new[] { 0, 1, 2 }, await JsonMatchIndicesAsync(transcript, "QUICK BROWN"));
    }

    [Theory]
    [InlineData("3.14", 0)]
    [InlineData("c++", 2)]
    [InlineData("a.b", 3)]
    [InlineData("(unclosed", 5)]
    [InlineData("*", 7)]
    public async Task RegexMetacharactersAreMatchedLiterally(string query, int expectedIndex)
    {
        var transcript = Transcript(
            new(0, 1, "The value is 3.14 today."),
            new(1, 2, "The value is 314 today."),
            new(2, 3, "Use c++ for speed."),
            new(3, 4, "Pattern a.b is here."),
            new(4, 5, "Pattern axb is here."),
            new(5, 6, "An (unclosed group here."),
            new(6, 7, "A plain unclosed group here."),
            new(7, 8, "Star * here."));

        Assert.Equal(new[] { expectedIndex }, await JsonMatchIndicesAsync(transcript, query));
    }

    [Fact]
    public async Task AccentsAreSignificantButCanonicallyEquivalent()
    {
        var transcript = Transcript(
            new(0, 1, "café"),
            new(1, 2, "cafe\u0301"),
            new(2, 3, "cafe"),
            new(3, 4, "CAFÉ"));

        using (var harness = new Harness())
        {
            var path = harness.Write("accents.json", transcript);
            var exit = await harness.RunAsync("find", path, "--query", "café", "--json");

            Assert.Equal(ExitCodes.Success, exit);
            var matches = ParseMatches(harness.Out.ToString());
            Assert.Equal(new[] { 0, 1, 3 }, matches.Select(m => m.Index).ToArray());
            Assert.Equal("café", matches[0].Text);
            Assert.Equal("cafe\u0301", matches[1].Text);
            Assert.Equal("CAFÉ", matches[2].Text);
        }

        Assert.Equal(new[] { 0, 1, 3 }, await JsonMatchIndicesAsync(transcript, "cafe\u0301"));
        Assert.Equal(new[] { 0, 1, 3 }, await JsonMatchIndicesAsync(transcript, "CAFÉ"));
        // The unaccented query matches only the unaccented segment: accents are not folded away,
        // including on the decomposed source segment.
        Assert.Equal(new[] { 2 }, await JsonMatchIndicesAsync(transcript, "cafe"));
    }

    [Fact]
    public async Task FlexibleWhitespaceAndTrimmedQueriesMatch()
    {
        var transcript = Transcript(
            new(0, 1, "alpha    beta"),
            new(1, 2, "alpha\tbeta"),
            new(2, 3, "alpha\nbeta"),
            new(3, 4, "alpha beta"),
            new(4, 5, "alphabeta"),
            new(5, 6, "alpha, beta"));

        using var harness = new Harness();
        var path = harness.Write("whitespace.json", transcript);
        var exit = await harness.RunAsync("find", path, "--query", "  alpha   beta  ", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        var matches = ParseMatches(harness.Out.ToString());
        Assert.Equal(new[] { 0, 1, 2, 3 }, matches.Select(m => m.Index).ToArray());
        Assert.Equal("alpha    beta", matches[0].Text);
        Assert.Equal("alpha\tbeta", matches[1].Text);
        Assert.Equal("alpha\nbeta", matches[2].Text);
        Assert.Equal("alpha beta", matches[3].Text);
    }

    [Fact]
    public async Task TextOutputFindsAcrossWhitespaceVariantsAndTrimmedQueries()
    {
        var transcript = Transcript(
            new(0, 1, "alpha    beta"),
            new(1, 2, "alpha\tbeta"),
            new(2, 3, "alpha\nbeta"),
            new(3, 4, "alpha beta"),
            new(4, 5, "alphabeta"),
            new(5, 6, "alpha, beta"));

        using var harness = new Harness();
        var path = harness.Write("whitespace.json", transcript);
        var exit = await harness.RunAsync("find", path, "--query", "  alpha\tbeta  ");

        Assert.Equal(ExitCodes.Success, exit);
        var output = harness.Out.ToString();
        var lines = ResultLines(output);
        Assert.Equal(4, lines.Length);
        Assert.Contains("[00:00:00]", lines[0], StringComparison.Ordinal);
        Assert.Contains("alpha    beta", lines[0], StringComparison.Ordinal);
        Assert.Contains("alpha\tbeta", lines[1], StringComparison.Ordinal);
        Assert.Contains("[00:00:03]", lines[3], StringComparison.Ordinal);
        Assert.DoesNotContain("[00:00:04]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[00:00:05]", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StraightAndCurlyApostrophesAreEquivalent()
    {
        var transcript = Transcript(
            new(0, 1, "I don't know."),
            new(1, 2, "I don’t know."),
            new(2, 3, "I dont know."));

        Assert.Equal(new[] { 0, 1 }, await JsonMatchIndicesAsync(transcript, "don't"));
        Assert.Equal(new[] { 0, 1 }, await JsonMatchIndicesAsync(transcript, "don’t"));
        Assert.Equal(new[] { 0, 1 }, await JsonMatchIndicesAsync(transcript, "DON’T"));
        // The apostrophe-less query matches only the segment that has no apostrophe at all.
        Assert.Equal(new[] { 2 }, await JsonMatchIndicesAsync(transcript, "dont"));

        using var harness = new Harness();
        var path = harness.Write("apostrophes.json", transcript);
        var exit = await harness.RunAsync("find", path, "--query", "don't");

        Assert.Equal(ExitCodes.Success, exit);
        var lines = ResultLines(harness.Out.ToString());
        Assert.Equal(2, lines.Length);
        Assert.Contains("I don't know.", lines[0], StringComparison.Ordinal);
        Assert.Contains("I don’t know.", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultipleOccurrencesInOneSegmentProduceOneJsonMatch()
    {
        using var harness = new Harness();
        var transcript = harness.Write("wolves.json", Transcript(
            new(5, 10, "The wolf howled. Another wolf answered. A third wolf listened."),
            new(10, 11, "No animal here.", "Narrator"),
            new(12, 14, "Wolf, wolf, and one more wolf.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "wolf", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        var matches = ParseMatches(harness.Out.ToString());
        Assert.Equal(2, matches.Count);
        Assert.Equal(new[] { 0, 2 }, matches.Select(m => m.Index).ToArray());
        Assert.Equal(5, matches[0].Start, 6);
        Assert.Equal(10, matches[0].End, 6);
        Assert.Equal("The wolf howled. Another wolf answered. A third wolf listened.", matches[0].Text);
        Assert.Equal(12, matches[1].Start, 6);
        Assert.Equal(14, matches[1].End, 6);
        Assert.Equal("Wolf, wolf, and one more wolf.", matches[1].Text);
    }

    [Fact]
    public async Task MultipleOccurrencesInOneSegmentProduceOneTextResult()
    {
        using var harness = new Harness();
        var transcript = harness.Write("wolves.json", Transcript(
            new(5, 10, "The wolf howled. Another wolf answered. A third wolf listened."),
            new(10, 11, "No animal here.", "Narrator"),
            new(12, 14, "Wolf, wolf, and one more wolf.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "wolf");

        Assert.Equal(ExitCodes.Success, exit);
        var lines = ResultLines(harness.Out.ToString());
        Assert.Equal(2, lines.Length);
        Assert.Contains("[00:00:05]", lines[0], StringComparison.Ordinal);
        Assert.Contains("The wolf howled. Another wolf answered. A third wolf listened.", lines[0], StringComparison.Ordinal);
        Assert.Contains("[00:00:12]", lines[1], StringComparison.Ordinal);
        Assert.Contains("Wolf, wolf, and one more wolf.", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoMatchSucceedsWithAnEmptyJsonMatchesArray()
    {
        using var harness = new Harness();
        var transcript = harness.Write("call.json", Transcript(
            new(0, 2, "First segment."),
            new(2, 4, "Second segment.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "zeppelin", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(ParseMatches(harness.Out.ToString()));
    }

    [Fact]
    public async Task NoMatchSucceedsWithNoTextResults()
    {
        using var harness = new Harness();
        var transcript = harness.Write("call.json", Transcript(
            new(0, 2, "First segment."),
            new(2, 4, "Second segment.")));

        var exit = await harness.RunAsync("find", transcript, "--query", "zeppelin");

        Assert.Equal(ExitCodes.Success, exit);
        var output = harness.Out.ToString();
        Assert.Empty(ResultLines(output));
        Assert.DoesNotContain("First segment.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Second segment.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyTranscriptSucceedsWithNoMatches()
    {
        var transcript = Transcript();

        using (var jsonHarness = new Harness())
        {
            var path = jsonHarness.Write("empty.json", transcript);
            var exit = await jsonHarness.RunAsync("find", path, "--query", "anything", "--json");

            Assert.Equal(ExitCodes.Success, exit);
            Assert.Empty(ParseMatches(jsonHarness.Out.ToString()));
        }

        using (var textHarness = new Harness())
        {
            var path = textHarness.Write("empty.json", transcript);
            var exit = await textHarness.RunAsync("find", path, "--query", "anything");

            Assert.Equal(ExitCodes.Success, exit);
            Assert.Empty(ResultLines(textHarness.Out.ToString()));
        }
    }

    [Fact]
    public async Task MixedScriptQueriesPreserveOriginalUtf8TextInJson()
    {
        var segments = MixedScriptSegments();
        (string Query, int[] Expected)[] cases =
        [
            ("世界", [1, 2]),
            ("Привет", [0]),
            ("ПРИВЕТ", [0]),
            ("بالعالم", [3]),
            ("🎉", [4]),
            ("¿Qué", [5]),
        ];

        foreach (var (query, expected) in cases)
        {
            using var harness = new Harness();
            var path = harness.Write("mixed.json", Transcript(segments));
            var exit = await harness.RunAsync("find", path, "--query", query, "--json");

            Assert.True(exit == ExitCodes.Success, $"find --query '{query}' exited {exit}: {harness.Error}");
            var matches = ParseMatches(harness.Out.ToString());
            Assert.Equal(expected, matches.Select(m => m.Index).ToArray());
            foreach (var match in matches)
            {
                var source = segments[match.Index];
                Assert.Equal(source.Text, match.Text);
                if (source.Speaker is null)
                {
                    Assert.Equal(JsonValueKind.Null, match.SpeakerKind);
                }
                else
                {
                    Assert.Equal(source.Speaker, match.Speaker);
                }
            }
        }
    }

    [Fact]
    public async Task MixedScriptQueriesPreserveOriginalUtf8TextInTextOutput()
    {
        var segments = MixedScriptSegments();
        (string Query, int[] Expected)[] cases =
        [
            ("世界", [1, 2]),
            ("Привет", [0]),
            ("ПРИВЕТ", [0]),
            ("بالعالم", [3]),
            ("🎉", [4]),
            ("¿Qué", [5]),
        ];

        foreach (var (query, expected) in cases)
        {
            using var harness = new Harness();
            var path = harness.Write("mixed.json", Transcript(segments));
            var exit = await harness.RunAsync("find", path, "--query", query);

            Assert.True(exit == ExitCodes.Success, $"find --query '{query}' exited {exit}: {harness.Error}");
            var lines = ResultLines(harness.Out.ToString());
            Assert.Equal(expected.Length, lines.Length);
            for (var i = 0; i < expected.Length; i++)
            {
                var source = segments[expected[i]];
                Assert.Contains(source.Text, lines[i], StringComparison.Ordinal);
                if (source.Speaker is not null)
                {
                    Assert.Contains(source.Speaker, lines[i], StringComparison.Ordinal);
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMissingTranscriptIsReportedWithNonzeroExit(bool json)
    {
        using var harness = new Harness();
        var missing = Path.Combine(harness.Directory, "absent.json");
        var args = new List<string> { "find", missing, "--query", "hello" };
        if (json)
        {
            args.Add("--json");
        }

        var exit = await harness.RunAsync(args.ToArray());

        Assert.NotEqual(ExitCodes.Success, exit);
        var error = harness.Error.ToString();
        Assert.False(string.IsNullOrWhiteSpace(error), "A missing transcript must be reported on stderr.");
        Assert.Contains("absent.json", error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("\"matches\"", harness.Out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingOrBlankQueriesAreReportedWithNonzeroExit()
    {
        string[][] cases =
        [
            [],
            ["--json"],
            ["--query", ""],
            ["--query", "   "],
            ["--query", "\t\n "],
            ["--query"],
            ["--query", "   ", "--json"],
        ];

        foreach (var extra in cases)
        {
            using var harness = new Harness();
            var transcript = harness.Write("call.json", Transcript(new SegmentSpec(0, 1, "Something said.")));
            var args = new List<string> { "find", transcript };
            args.AddRange(extra);

            var exit = await harness.RunAsync(args.ToArray());

            var label = string.Join(' ', extra);
            Assert.True(exit != ExitCodes.Success, $"Missing or blank query '{label}' exited {exit}.");
            var error = harness.Error.ToString();
            Assert.False(string.IsNullOrWhiteSpace(error), $"Missing or blank query '{label}' wrote no error.");
            Assert.Contains("query", error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("   at ", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MissingTranscriptArgumentIsReportedWithNonzeroExit()
    {
        string[][] cases =
        [
            ["find"],
            ["find", "--query", "hello"],
            ["find", "--json"],
            ["find", "--query", "hello", "--json"],
        ];

        foreach (var args in cases)
        {
            using var harness = new Harness();

            var exit = await harness.RunAsync(args);

            var label = string.Join(' ', args);
            Assert.True(exit != ExitCodes.Success, $"'{label}' exited {exit}.");
            var error = harness.Error.ToString();
            Assert.False(string.IsNullOrWhiteSpace(error), $"'{label}' wrote no error.");
            Assert.True(
                error.Contains("transcript", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("file", StringComparison.OrdinalIgnoreCase),
                $"'{label}' did not name the missing transcript argument: {error}");
            Assert.DoesNotContain("   at ", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MalformedTranscriptsAreReportedWithNonzeroExit()
    {
        string[] malformed =
        [
            "{ this is not a transcript",
            "",
            "[]",
            "{\"text\":\"hello\"}",
            "{\"segments\":{}}",
            "{\"segments\":[{\"start\":0,\"end\":1}]}",
            "{\"segments\":[{\"start\":\"zero\",\"end\":1,\"text\":\"hi\"}]}",
            "{\"segments\":[{\"start\":-1,\"end\":1,\"text\":\"hello\"}]}",
        ];

        foreach (var content in malformed)
        {
            foreach (var json in new[] { false, true })
            {
                using var harness = new Harness();
                var path = harness.Write("broken.json", content);
                var args = new List<string> { "find", path, "--query", "hello" };
                if (json)
                {
                    args.Add("--json");
                }

                var exit = await harness.RunAsync(args.ToArray());

                var mode = json ? "json" : "text";
                Assert.True(
                    exit != ExitCodes.Success,
                    $"Malformed transcript ({mode}) exited {exit}. content: {content}");
                var error = harness.Error.ToString();
                Assert.False(
                    string.IsNullOrWhiteSpace(error),
                    $"Malformed transcript ({mode}) wrote no error. content: {content}");
                Assert.Contains("broken.json", error, StringComparison.Ordinal);
                Assert.DoesNotContain("   at ", error, StringComparison.Ordinal);
                Assert.DoesNotContain("\"matches\"", harness.Out.ToString(), StringComparison.Ordinal);
            }
        }
    }

    private static SegmentSpec[] MixedScriptSegments() =>
    [
        new(0, 2, "Привет, мир! Добро пожаловать на встречу.", "Анна"),
        new(2, 4, "你好，世界！欢迎来到会议。"),
        new(4, 6, "こんにちは、世界。会議へようこそ。"),
        new(6, 8, "مرحباً بالعالم! أهلاً بكم في الاجتماع.", "Speaker 2"),
        new(8, 10, "Hello, world! Welcome to the meeting. 🎉"),
        new(10, 12, "Café — naïve façade; ¿Qué tal? ¡Hola!"),
    ];
}
