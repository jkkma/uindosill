using System.Text.Json;
using Parakeet.Core.Formatting;
using Parakeet.Core.Models;
using Parakeet.Core.Retrieval;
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

        // Multi-depth fallback reports once and applies lexical-fallback across every requested depth.
        h.Out.GetStringBuilder().Clear();
        h.Error.GetStringBuilder().Clear();
        parsed = CommandLineParser.Parse(Commands.Retrieve, [transcript, "-q", "axolotl", "-k", "1,2", "--json"]);
        exit = await RetrieveCommand.RunAsync(h.Context, parsed, TestContext.Current.CancellationToken,
            _ => Path.Combine(h.Directory, "private-model.gguf"));
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Single(h.Error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using (var multiFallback = JsonDocument.Parse(h.Out.ToString()))
        {
            var depths = multiFallback.RootElement.GetProperty("depths").EnumerateArray().ToArray();
            Assert.Equal([1, 2], depths.Select(d => d.GetProperty("top").GetInt32()));
            Assert.All(depths, d => Assert.Equal("lexical-fallback", d.GetProperty("results")[0].GetProperty("retrieval").GetString()));
        }

        // Hybrid multi-depth starts the embedding provider once, embeds each window and question
        // once, disposes the provider, and matches separate single-depth invocations exactly —
        // including when maxWindows alters RRF fusion and contextual expansion.
        var multiTopic = h.WriteTranscript("hybrid-multi.json", new TranscriptDocument
        {
            Segments =
            [
                new() { Start = TimeSpan.FromSeconds(0), End = TimeSpan.FromSeconds(10), Text = "Budget notes opened the meeting." },
                new() { Start = TimeSpan.FromSeconds(60), End = TimeSpan.FromSeconds(70), Text = "It clarified the first milestone." },
                new() { Start = TimeSpan.FromSeconds(120), End = TimeSpan.FromSeconds(130), Text = "Alpha reactor budget proposal details." },
                new() { Start = TimeSpan.FromSeconds(180), End = TimeSpan.FromSeconds(190), Text = "It extended the alpha schedule." },
                new() { Start = TimeSpan.FromSeconds(300), End = TimeSpan.FromSeconds(310), Text = "Beta cooling sensor discussion." },
                new() { Start = TimeSpan.FromSeconds(360), End = TimeSpan.FromSeconds(370), Text = "Gamma backup power array." },
                new() { Start = TimeSpan.FromSeconds(420), End = TimeSpan.FromSeconds(430), Text = "Delta warehouse audit summary." },
                new() { Start = TimeSpan.FromSeconds(480), End = TimeSpan.FromSeconds(490), Text = "Epsilon staffing budget update." },
                new() { Start = TimeSpan.FromSeconds(540), End = TimeSpan.FromSeconds(550), Text = "Zeta closing remarks." },
            ],
        });
        string[] hybridQuestions = ["What about the alpha budget?", "Where is the cooling sensor?"];
        var starts = 0;
        var disposed = 0;
        var windowEmbeds = 0;
        var queryEmbeds = 0;

        Task<IEmbeddingProvider> StartFake(string _, string? __, CancellationToken ___)
        {
            starts++;
            return Task.FromResult<IEmbeddingProvider>(new CountingEmbeddingProvider(
                onEmbed: (_, isQuery) =>
                {
                    if (isQuery)
                    {
                        queryEmbeds++;
                    }
                    else
                    {
                        windowEmbeds++;
                    }
                },
                onDispose: () => disposed++));
        }

        h.Out.GetStringBuilder().Clear();
        h.Error.GetStringBuilder().Clear();
        parsed = CommandLineParser.Parse(Commands.Retrieve,
            [multiTopic, "--json", "-k", "2,4,6", .. hybridQuestions.SelectMany(q => new[] { "-q", q })]);
        exit = await RetrieveCommand.RunAsync(h.Context, parsed, TestContext.Current.CancellationToken,
            key => key == "UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL" ? "fake.gguf" : null, StartFake);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(1, starts);
        Assert.Equal(1, disposed);
        Assert.Equal(9, windowEmbeds);
        Assert.Equal(hybridQuestions.Length, queryEmbeds);

        using var batchedHybrid = JsonDocument.Parse(h.Out.ToString());
        var batchedDepths = batchedHybrid.RootElement.GetProperty("depths").EnumerateArray().ToArray();
        Assert.Equal([2, 4, 6], batchedDepths.Select(d => d.GetProperty("top").GetInt32()));

        for (var d = 0; d < batchedDepths.Length; d++)
        {
            var k = batchedDepths[d].GetProperty("top").GetInt32();
            h.Out.GetStringBuilder().Clear();
            var singleParsed = CommandLineParser.Parse(Commands.Retrieve,
                [multiTopic, "--json", "-k", k.ToString(), .. hybridQuestions.SelectMany(q => new[] { "-q", q })]);
            var singleExit = await RetrieveCommand.RunAsync(h.Context, singleParsed, TestContext.Current.CancellationToken,
                key => key == "UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL" ? "fake.gguf" : null, StartFake);
            Assert.Equal(ExitCodes.Success, singleExit);
            using var singleDoc = JsonDocument.Parse(h.Out.ToString());
            Assert.Equal(
                JsonSerializer.Serialize(singleDoc.RootElement.GetProperty("results")),
                JsonSerializer.Serialize(batchedDepths[d].GetProperty("results")));
        }
    }

    private sealed class CountingEmbeddingProvider(Action<string, bool> onEmbed, Action onDispose)
        : IEmbeddingProvider, IAsyncDisposable
    {
        public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct)
        {
            onEmbed(text, isQuery);
            var lower = text.ToLowerInvariant();
            float a = lower.Contains("alpha") || lower.Contains("budget") ? 1.0f : 0.1f;
            float b = lower.Contains("cooling") || lower.Contains("sensor") ? 1.0f : 0.1f;
            float c = lower.Contains("backup") || lower.Contains("gamma") ? 0.9f : 0.2f;
            float d = lower.Contains("delta") || lower.Contains("epsilon") ? 0.8f : 0.15f;
            return Task.FromResult(new[] { a, b, c, d });
        }

        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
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

        // Multi-depth requests (-k 4,6,8 and repeated -k flags) reuse transcript preparation while
        // evaluating each depth separately, matching individual single-depth invocations exactly.
        var multiWindow = h.WriteTranscript("multi-depth.json", new TranscriptDocument
        {
            Segments = Enumerable.Range(0, 12).Select(i => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(i * 60),
                End = TimeSpan.FromSeconds(i * 60 + 12),
                Text = i switch
                {
                    0 => "Opening budget review for quarter one.",
                    1 => "It added the travel budget cap.",
                    2 => "It also reviewed contractor rates.",
                    4 => "Quarterly budget allocation for engineering.",
                    5 => "It confirmed headcount budget targets.",
                    8 => "Final budget signoff and audit calendar.",
                    9 => "It closed the budget thread.",
                    _ => $"Unrelated operations note number {i + 1}.",
                },
            }).ToArray(),
            AudioDuration = TimeSpan.FromSeconds(740),
        });

        string[] multiQuestions = ["What was decided about the budget?", "What about contractor rates?"];
        foreach (var extra in new[] { Array.Empty<string>(), ["--bm25"] })
        {
            h.Out.GetStringBuilder().Clear();
            var multiExit = await h.RunAsync(
                ["retrieve", multiWindow, "--json", "-k", "4,6,8", .. extra, .. multiQuestions.SelectMany(q => new[] { "-q", q })]);
            Assert.Equal(ExitCodes.Success, multiExit);
            using var batched = JsonDocument.Parse(h.Out.ToString());
            Assert.Equal([4, 6, 8], batched.RootElement.GetProperty("tops").EnumerateArray().Select(e => e.GetInt32()));
            var depths = batched.RootElement.GetProperty("depths").EnumerateArray().ToArray();
            Assert.Equal(3, depths.Length);

            // Repeated -k flags produce identical JSON to comma-separated -k.
            h.Out.GetStringBuilder().Clear();
            var repeatedExit = await h.RunAsync(
                ["retrieve", multiWindow, "--json", "-k", "4", "-k", "6", "-k", "8", .. extra, .. multiQuestions.SelectMany(q => new[] { "-q", q })]);
            Assert.Equal(ExitCodes.Success, repeatedExit);
            Assert.Equal(batched.RootElement.GetRawText(), JsonDocument.Parse(h.Out.ToString()).RootElement.GetRawText());

            for (var d = 0; d < depths.Length; d++)
            {
                var k = depths[d].GetProperty("top").GetInt32();
                h.Out.GetStringBuilder().Clear();
                var singleExit = await h.RunAsync(
                    ["retrieve", multiWindow, "--json", "-k", k.ToString(), .. extra, .. multiQuestions.SelectMany(q => new[] { "-q", q })]);
                Assert.Equal(ExitCodes.Success, singleExit);
                using var single = JsonDocument.Parse(h.Out.ToString());
                Assert.Equal(
                    JsonSerializer.Serialize(single.RootElement.GetProperty("results")),
                    JsonSerializer.Serialize(depths[d].GetProperty("results")));
            }
        }

        // Duplicate single depth collapses to ordinary single-depth JSON schema.
        h.Out.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await h.RunAsync("retrieve", multiWindow, "-q", "budget", "-k", "4,4", "--json"));
        using (var deduped = JsonDocument.Parse(h.Out.ToString()))
        {
            Assert.Equal(4, deduped.RootElement.GetProperty("top").GetInt32());
            Assert.False(deduped.RootElement.TryGetProperty("depths", out _));
        }

        // Multi-depth text output labels each depth and invalid entries are rejected.
        h.Out.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await h.RunAsync("retrieve", multiWindow, "-q", "budget", "-k", "2,4"));
        Assert.Contains("top 2:", h.Out.ToString(), StringComparison.Ordinal);
        Assert.Contains("top 4:", h.Out.ToString(), StringComparison.Ordinal);
        Assert.Equal(ExitCodes.UsageError, await h.RunAsync("retrieve", multiWindow, "-q", "budget", "-k", "4,0", "--json"));
        Assert.Equal(ExitCodes.UsageError, await h.RunAsync("retrieve", multiWindow, "-q", "budget", "-k", "4,,8", "--json"));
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
