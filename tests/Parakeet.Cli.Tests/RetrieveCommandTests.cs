using System.Text.Json;
using Parakeet.Core.Formatting;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;

namespace Parakeet.Cli.Tests;

/// <summary>
/// Drives <c>uindosill retrieve</c> through the real entry point against transcript files on
/// disk. The default reproduces Ask's prompt evidence and the historical BM25 modes keep
/// their scores. Both report resolvable citation ids and allow empty results.
/// </summary>
public class RetrieveCommandTests
{
    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Directory = TestTemp.NewDirectory("uindosill-retrieve");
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

        public string WriteTranscript(string name, TranscriptDocument document)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, new JsonTranscriptFormatter().Format(document));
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
                // A straggling handle on Windows is not what any of these tests assert.
            }
        }
    }

    /// <summary>Three one-topic segments a minute apart, so each lands in a window of its own.</summary>
    private static TranscriptDocument ThreeTopics() => new()
    {
        Segments =
        [
            new TranscriptSegment
            {
                Start = TimeSpan.Zero,
                End = TimeSpan.FromSeconds(10),
                Text = "The meeting opened with the quarterly budget review.",
            },
            new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(60),
                End = TimeSpan.FromSeconds(70),
                Text = "Maria presented the axolotl conservation project to the board.",
            },
            new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(120),
                End = TimeSpan.FromSeconds(130),
                Text = "The team agreed to reconvene on Friday afternoon.",
            },
        ],
        AudioDuration = TimeSpan.FromSeconds(130),
    };

    [Fact]
    public async Task TheTopHitIsTheWindowThatCarriesTheTerm()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync("retrieve", transcript, "-q", "what was said about axolotl conservation?", "--bm25", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        var root = parsed.RootElement;
        Assert.Equal(3, root.GetProperty("segments").GetInt32());
        Assert.Equal("bm25", root.GetProperty("selection").GetString());
        Assert.Equal(10, root.GetProperty("top").GetInt32());

        var hits = root.GetProperty("results")[0].GetProperty("hits");
        Assert.True(hits.GetArrayLength() > 0);
        var best = hits[0];
        Assert.Equal(1, best.GetProperty("rank").GetInt32());
        Assert.Equal("S2", best.GetProperty("citation").GetString());
        Assert.Equal(2, best.GetProperty("firstSegment").GetInt32());
        Assert.Equal(2, best.GetProperty("lastSegment").GetInt32());
        Assert.Equal(60, best.GetProperty("startSec").GetDouble());
        Assert.Equal(70, best.GetProperty("endSec").GetDouble());
        Assert.True(best.GetProperty("score").GetDouble() > 0);
    }

    [Fact]
    public async Task DefaultOutputMatchesAsksSparsePassagesInPromptOrder()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("sparse.json", new TranscriptDocument
        {
            AudioDuration = TimeSpan.FromSeconds(610),
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "Budget." },
                new() { Start = TimeSpan.FromSeconds(240), End = TimeSpan.FromSeconds(250), Text = "Budget proposal due tomorrow." },
                new() { Start = TimeSpan.FromSeconds(600), End = TimeSpan.FromSeconds(610), Text = "The meeting ended." },
            ],
        });

        var exit = await h.RunAsync("retrieve", transcript, "-q", "What did they say about the budget?", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        var root = parsed.RootElement;
        Assert.Equal("ask", root.GetProperty("selection").GetString());
        Assert.Equal(8, root.GetProperty("top").GetInt32());
        var hits = root.GetProperty("results")[0].GetProperty("hits").EnumerateArray().ToArray();
        Assert.Equal(["S1", "S2"], hits.Select(hit => hit.GetProperty("citation").GetString()));
        Assert.All(hits, hit => Assert.Equal(JsonValueKind.Null, hit.GetProperty("score").ValueKind));
    }

    [Fact]
    public async Task PromptOrderIsSeparateFromTheHighestRelevanceRank()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("ranked.json", new TranscriptDocument
        {
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(60), Text = "The meeting opened." },
                new() { Start = TimeSpan.FromSeconds(60), End = TimeSpan.FromSeconds(70), Text = "We approved the pilot." },
            ],
        });

        var exit = await h.RunAsync("retrieve", transcript, "-q", "What pilot was approved?", "--json");
        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        var result = parsed.RootElement.GetProperty("results")[0];
        Assert.Equal("lexical", result.GetProperty("retrieval").GetString());
        var hits = result.GetProperty("hits").EnumerateArray().ToArray();
        Assert.Equal(["S1", "S2"], hits.Select(hit => hit.GetProperty("citation").GetString()));
        Assert.Equal([1, 2], hits.Select(hit => hit.GetProperty("rank").GetInt32()));
        Assert.Equal([1, 2], hits.Select(hit => hit.GetProperty("promptOrder").GetInt32()));
        Assert.Equal([2, 1], hits.Select(hit => hit.GetProperty("relevanceRank").GetInt32()));
    }

    [Fact]
    public async Task MissingEmbeddingModelFallsBackExplicitlyAndBaselineNeverLoadsAModel()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("topics.json", ThreeTopics());
        var parsed = CommandLineParser.Parse(Commands.Retrieve, [transcript, "-q", "axolotl", "--json"]);
        var exit = await RetrieveCommand.RunAsync(h.Context, parsed, TestContext.Current.CancellationToken,
            _ => Path.Combine(h.Directory, "private-model.gguf"));
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Using lexical retrieval", h.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-model", h.Error.ToString(), StringComparison.Ordinal);
        using var fallback = JsonDocument.Parse(h.Out.ToString());
        var result = fallback.RootElement.GetProperty("results")[0];
        Assert.Equal("lexical-fallback", result.GetProperty("retrieval").GetString());
        Assert.Equal("S2", result.GetProperty("hits")[0].GetProperty("citation").GetString());

        h.Out.GetStringBuilder().Clear();
        parsed = CommandLineParser.Parse(Commands.Retrieve, [transcript, "-q", "axolotl", "--bm25", "--json"]);
        exit = await RetrieveCommand.RunAsync(h.Context, parsed, TestContext.Current.CancellationToken,
            _ => throw new InvalidOperationException("A BM25 comparison must ignore the experiment."));
        Assert.Equal(ExitCodes.Success, exit);
        using var baseline = JsonDocument.Parse(h.Out.ToString());
        result = baseline.RootElement.GetProperty("results")[0];
        Assert.Equal("bm25", result.GetProperty("retrieval").GetString());
        Assert.Equal(1, result.GetProperty("hits")[0].GetProperty("relevanceRank").GetInt32());
    }

    [Fact]
    public async Task CompareLocalEmbeddingsWithLexicalRetrievalWhenProvided()
    {
        var model = Environment.GetEnvironmentVariable("UINDOSILL_TEST_EMBEDDING_MODEL");
        if (string.IsNullOrEmpty(model))
        {
            Assert.Skip("Set UINDOSILL_TEST_EMBEDDING_MODEL to a local Qwen3-Embedding GGUF to run this experiment.");
        }

        // Tiny diagnostic, not a model-quality gate. The passages are isolated so a
        // neighbouring context window cannot earn accidental recall credit.
        string[] lines =
        [
            "The audio transcript calls it a sence-or array: the backup sensor assembly.",
            "The coach departs at midday.",
            "El presupuesto del hospital es de cinco millones de euros.",
            "試験運用は大阪で行います。",
            "La recepción de visitantes está cerrada por reformas.",
            "A new supplier will deliver our replacement parts in June.",
        ];
        (string Question, string? Gold)[] cases =
        [
            ("Which spare detector was mentioned?", "S1"),
            ("When will the bus leave?", "S2"),
            ("How much funding did the hospital receive?", "S3"),
            ("Which city will host the pilot?", "S4"),
            ("Why can't guests enter the lobby?", "S5"),
            ("What did the speaker say about unicorns?", null),
            ("¿Qué dijeron sobre los volcanes?", null),
            ("銀河系の話はありましたか？", null),
            ("How was the satellite launch delayed?", null),
            ("Who wrote the legal contract?", null),
        ];
        using var h = new Harness();
        var path = h.WriteTranscript("semantic.json", new TranscriptDocument
        {
            Segments = lines.Select((text, i) => new TranscriptSegment
            {
                Start = TimeSpan.FromMinutes(10 * i), End = TimeSpan.FromMinutes(10 * i) + TimeSpan.FromSeconds(10),
                Text = text, Speaker = "Speaker 1",
            }).ToArray(),
        });
        var parsed = CommandLineParser.Parse(Commands.Retrieve,
            [path, "--json", "--top", "4", .. cases.SelectMany(item => new[] { "-q", item.Question })]);
        var server = Environment.GetEnvironmentVariable("UINDOSILL_TEST_EMBEDDING_SERVER");
        foreach (var mode in new[] { "lexical", "hybrid" })
        {
            h.Out.GetStringBuilder().Clear();
            var code = await RetrieveCommand.RunAsync(h.Context, parsed, TestContext.Current.CancellationToken,
                key => mode == "lexical" ? null : key.EndsWith("_SERVER", StringComparison.Ordinal) ? server : model);
            Assert.Equal(ExitCodes.Success, code);
            using var output = JsonDocument.Parse(h.Out.ToString());
            var results = output.RootElement.GetProperty("results").EnumerateArray().ToArray();
            Assert.Equal(cases.Length, results.Length);
            var recall = 0;
            var falseHits = 0;
            for (var i = 0; i < cases.Length; i++)
            {
                Assert.Equal(mode, results[i].GetProperty("retrieval").GetString());
                var ids = results[i].GetProperty("hits").EnumerateArray()
                    .OrderBy(hit => hit.GetProperty("relevanceRank").GetInt32())
                    .Select(hit => hit.GetProperty("citation").GetString()).ToArray();
                if (cases[i].Gold is null && ids.Length > 0)
                {
                    falseHits++;
                }
                else if (cases[i].Gold is not null && ids.Contains(cases[i].Gold))
                {
                    recall++;
                }
                TestContext.Current.TestOutputHelper?.WriteLine($"{mode} {i + 1}: {string.Join(",", ids)}");
            }
            TestContext.Current.TestOutputHelper?.WriteLine($"{mode} recall@4 {recall}/5, negative queries with hits {falseHits}/5");
        }
    }

    [Fact]
    public async Task GenericLabelsProvideNoEvidenceForAnAbsentTopic()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("labels.json", new TranscriptDocument
        {
            Segments = [new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Speaker = "Speaker 1", Text = "Welcome." }],
        });
        Assert.Equal(ExitCodes.Success, await h.RunAsync("retrieve", transcript,
            "-q", "What did the speaker say about unicorns?", "--json"));
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        Assert.Empty(parsed.RootElement.GetProperty("results")[0].GetProperty("hits").EnumerateArray());
    }

    [Fact]
    public async Task AQuestionNothingMatchesReturnsAnEmptyListAndSucceeds()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync("retrieve", transcript, "-q", "zeppelin cartography", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        var hits = parsed.RootElement.GetProperty("results")[0].GetProperty("hits");
        Assert.Equal(0, hits.GetArrayLength());
    }

    [Fact]
    public async Task QuestionsComeBackInTheOrderTheyWereAsked()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync(
            "retrieve", transcript,
            "-q", "when do they meet again?",
            "-q", "what about the budget?",
            "--json");

        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        var results = parsed.RootElement.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("when do they meet again?", results[0].GetProperty("question").GetString());
        Assert.Equal("what about the budget?", results[1].GetProperty("question").GetString());
    }

    [Fact]
    public async Task TheWideVariantIsTheRegistersComparisonShape()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync("retrieve", transcript, "-q", "budget", "--wide", "--json");

        Assert.Equal(ExitCodes.Success, exit);
        using var parsed = JsonDocument.Parse(h.Out.ToString());
        Assert.Equal(120, parsed.RootElement.GetProperty("windowSeconds").GetDouble());
        Assert.Equal(60, parsed.RootElement.GetProperty("strideSeconds").GetDouble());
    }

    [Fact]
    public async Task TheHumanOutputNamesTheCitation()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync("retrieve", transcript, "-q", "axolotl conservation");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("S2", h.Out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItRefusesToRunWithoutAQuestion()
    {
        using var h = new Harness();
        var transcript = h.WriteTranscript("talk.json", ThreeTopics());

        var exit = await h.RunAsync("retrieve", transcript);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("--question", h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingTranscriptIsAUsageError()
    {
        using var h = new Harness();

        var exit = await h.RunAsync("retrieve", Path.Combine(h.Directory, "absent.json"), "-q", "anything");

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("not found", h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMalformedTranscriptIsAUsageErrorThatNamesTheFile()
    {
        using var h = new Harness();
        var path = Path.Combine(h.Directory, "broken.json");
        await File.WriteAllTextAsync(path, "{ this is not a transcript");

        var exit = await h.RunAsync("retrieve", path, "-q", "anything", "--json");

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Contains("broken.json", h.Error.ToString(), StringComparison.Ordinal);
    }
}
