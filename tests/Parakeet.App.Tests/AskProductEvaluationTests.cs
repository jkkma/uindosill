using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Answers;
using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;
using Parakeet.Engine.LlamaServer;

namespace Parakeet.App.Tests;

public sealed class AskProductEvaluationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public async Task EvaluateAskProductPath()
    {
        var manifest = Environment.GetEnvironmentVariable("UINDOSILL_ASK_EVAL_MANIFEST");
        if (string.IsNullOrEmpty(manifest))
        {
            Assert.Skip("Run scripts/measure-ask-product.py to supply the synthetic lab manifest.");
        }

        var config = JsonSerializer.Deserialize<RunConfig>(await File.ReadAllTextAsync(manifest), Json)!;
        var arms = config.Arms is { Length: > 0 }
            ? config.Arms
            : [new ArmConfig(
                config.ResultsPath ?? throw new InvalidOperationException("Manifest requires resultsPath or arms."),
                config.Mode ?? "Automatic",
                config.Depth)];
        var provider = new RecordingProvider(config);
        var documents = new Dictionary<string, TranscriptDocument>(StringComparer.Ordinal);
        string? copied = null;
        var chat = new AskChatViewModel(provider, null, null, null)
        {
            CopyToClipboard = text =>
            {
                copied = text;
                return Task.CompletedTask;
            },
        };

        try
        {
            foreach (var arm in arms)
            {
                provider.ConfigureArm(arm.Mode, arm.Depth);
                var loadStart = provider.Loads.Count;
                var armClock = Stopwatch.StartNew();
                var conversations = new List<object>();
                foreach (var conversation in config.Conversations)
                {
                    if (!documents.TryGetValue(conversation.TranscriptPath, out var document))
                    {
                        document = JsonTranscriptReader.Read(await File.ReadAllTextAsync(conversation.TranscriptPath));
                        Assert.Equal(conversation.Sha256, document.SegmentsSha256());
                        documents[conversation.TranscriptPath] = document;
                    }

                    // SetRecording has a reference equality guard. Use a new job for each conversation
                    // so there is no history leakage across conversations or arms, while keeping a
                    // compatible loaded model resident.
                    var job = new JobViewModel(Path.ChangeExtension(conversation.TranscriptPath, ".wav"));
                    job.Complete(new JobResult
                    {
                        Job = new TranscriptionJob { InputPath = job.Path },
                        State = JobState.Completed,
                        Document = document,
                    });
                    chat.SetRecording(job);
                    var turns = new List<object>();
                    foreach (var turn in conversation.Turns)
                    {
                        provider.Begin(turn);
                        // This opt-in is absent from the baseline and set per turn in the lab.
                        chat.GetType().GetProperty("AllowIncompleteSummary")?.SetValue(chat, turn.AllowIncomplete);
                        var clock = Stopwatch.StartNew();
                        chat.QuestionText = turn.Question;
                        await chat.AskCommand.ExecuteAsync(null);
                        Assert.NotEmpty(chat.Entries);
                        var entry = chat.Entries[^1];
                        var original = await ObserveAsync(entry, provider, turn, document, clock.Elapsed);
                        object? broader = null;
                        object? continuation = null;
                        if (turn.SearchMore && AvailableCommand(entry, "SearchMoreCommand") is { } command)
                        {
                            provider.Begin(turn, broader: true);
                            clock.Restart();
                            await command.ExecuteAsync(null);
                            broader = await ObserveAsync(chat.Entries[^1], provider, turn, document, clock.Elapsed);
                        }
                        if (turn.ContinueSummary && AvailableCommand(entry, "ContinueSummaryCommand") is { } resume)
                        {
                            var rowCount = chat.Entries.Count;
                            var engineLoadCount = provider.Loads.Count;
                            provider.Calls.Clear();
                            clock.Restart();
                            await resume.ExecuteAsync(null);
                            continuation = new
                            {
                                sameEntry = ReferenceEquals(chat.Entries[^1], entry) && chat.Entries.Count == rowCount,
                                additionalModelLoads = provider.Loads.Count - engineLoadCount,
                                result = await ObserveAsync(entry, provider, turn, document, clock.Elapsed),
                            };
                        }
                        turns.Add(new { result = original, broader, continuation });
                    }
                    conversations.Add(new { conversation.Id, conversation.Recording, conversation.TranscriptPath, turns });
                }

                await File.WriteAllTextAsync(arm.ResultsPath, JsonSerializer.Serialize(new
                {
                    model = new { file = Path.GetFileName(config.ModelPath), backend = config.ModelPath is null ? "scripted" : config.Backend },
                    depth = arm.Depth,
                    mode = arm.Mode,
                    armElapsedSeconds = armClock.Elapsed.TotalSeconds,
                    conversations,
                    engineLoads = provider.Loads.Skip(loadStart).ToArray(),
                }, Json));
            }
        }
        finally
        {
            await chat.ReleaseEngineAsync();
        }
        return;

        async Task<object> ObserveAsync(ChatEntryViewModel entry, RecordingProvider active, Turn item,
            TranscriptDocument transcript, TimeSpan elapsed)
        {
            var final = active.Calls.LastOrDefault();
            var raw = final?.Text.ToString();
            var parsed = raw is null ? null : AnswerParser.Parse(raw, allowLead: true);
            var parsedClaims = parsed is null ? [] : parsed.Lead is { } lead
                ? parsed.Bullets.Prepend(lead).ToArray()
                : parsed.Bullets.ToArray();
            var displayed = entry.Lead is { } displayedLead ? entry.Bullets.Prepend(displayedLead) : entry.Bullets;
            var claims = displayed.Select((bullet, index) => new
            {
                bullet.Text,
                bullet.Label,
                bullet.Quote,
                bullet.QuoteChecked,
                bullet.QuoteVerified,
                bullet.IsUncited,
                bullet.QuoteCaveat,
                citations = bullet.Citations.Select(citation => new { citation.Display, citation.IsResolved, citation.Detail }),
                rawCitations = index < parsedClaims.Length ? parsedClaims[index].Citations.Select(c => c.Raw) : [],
                parsedCitations = index < parsedClaims.Length ? parsedClaims[index].Citations : [],
                syntacticallyResolved = index < parsedClaims.Length
                    ? parsedClaims[index].Citations.Count(c => CitationValidator.Resolve(c, transcript).Check.Resolves)
                    : 0,
                semanticCorrectness = (bool?)null,
                citationSupportsClaim = (bool?)null,
            }).ToArray();
            copied = null;
            if (entry.CopyCommand.CanExecute(null))
            {
                await entry.CopyCommand.ExecuteAsync(null);
            }

            var status = entry.Failure is not null ? "failed"
                : entry.Abstained ? "abstained"
                : claims.Length == 0 ? "empty"
                : claims.All(claim => claim.IsUncited || claim.QuoteCaveat is not null) ? "unverified"
                : "answered";
            return new
            {
                item.Id,
                item.Kind,
                item.Question,
                item.Gold,
                disposition = status,
                entry.Failure,
                entry.ModelLine,
                entry.CanCopy,
                coverageNotice = entry.GetType().GetProperty("CoverageNotice")?.GetValue(entry),
                copied,
                rawAnswer = raw,
                claims,
                previousTurn = final?.Request.PreviousTurn,
                evidence = final?.Request.Evidence.Select(window => new
                {
                    citation = window.CitationId,
                    window.FirstSegment,
                    window.LastSegment,
                    window.Text,
                    startSeconds = window.Start.TotalSeconds,
                    endSeconds = window.End.TotalSeconds,
                }),
                elapsedMilliseconds = elapsed.TotalMilliseconds,
                generationMilliseconds = active.Calls.Sum(call => call.ElapsedMilliseconds),
                firstContentMilliseconds = final?.FirstContentMilliseconds,
                calls = active.Calls.Select(call => new
                {
                    mode = call.Request.Mode.ToString(),
                    stage = call.Request.SummaryStage.ToString(),
                    language = call.Request.Language,
                    evidence = call.Request.Evidence.Select(window => new { window.FirstSegment, window.LastSegment }),
                    call.PromptBytes,
                    call.PromptSha256,
                    call.ElapsedMilliseconds,
                    call.FirstContentMilliseconds,
                    call.Error,
                    correctingNote = call.Request.GetType().GetProperty("CorrectingSummaryNote")?.GetValue(call.Request),
                    omittedRanges = call.Request.GetType().GetProperty("OmittedSummaryRanges")?.GetValue(call.Request),
                    rawAnswer = call.Text.ToString(),
                }).ToArray(),
                human = new
                {
                    factualCompleteness = (double?)null,
                    semanticCorrectness = (bool?)null,
                    citationPrecision = (double?)null,
                    speakerAccuracy = (bool?)null,
                    followupAccuracy = (bool?)null,
                    summaryCoverage = (double?)null,
                    languageAccuracy = (bool?)null,
                    qualificationCorrect = (bool?)null,
                },
            };
        }
    }

    private static IAsyncRelayCommand? AvailableCommand(ChatEntryViewModel entry, string propertyName)
    {
        // The archived baseline has neither recovery command.
        var command = entry.GetType().GetProperty(propertyName)?.GetValue(entry) as IAsyncRelayCommand;
        return command?.CanExecute(null) == true ? command : null;
    }

    private sealed record ArmConfig(string ResultsPath, string Mode, int Depth);
    private sealed record RunConfig(string? ResultsPath, string? ModelPath, string? ServerRoot, string Backend,
        string? Mode, int Depth, bool Think, bool Draft, string ExpertPlacement, Conversation[] Conversations,
        ArmConfig[]? Arms = null);
    private sealed record Conversation(string Id, string Recording, string TranscriptPath, string Sha256, Turn[] Turns);
    private sealed record Turn(string Id, string Kind, string Question, string? Scripted, string? BroaderScripted,
        string? Mode, bool SearchMore, bool BadSection, bool AllowIncomplete, bool ContinueSummary, JsonElement Gold);
    private sealed record EngineLoad(int ContextTokens, double Milliseconds, string? Error);

    private sealed class Call(AskRequest request)
    {
        public AskRequest Request { get; } = request;
        public int PromptBytes { get; set; }
        public string? PromptSha256 { get; set; }
        public StringBuilder Text { get; } = new();
        public double ElapsedMilliseconds { get; set; }
        public double? FirstContentMilliseconds { get; set; }
        public string? Error { get; set; }
    }

    private sealed class RecordingProvider(RunConfig config) : IAnswerEngineProvider
    {
        private string _mode = config.Mode ?? "Automatic";
        private int _depth = config.Depth;
        private Turn? _turn;
        private bool _broader;
        private bool _badSectionServed;
        private string? _injectedSection;
        public List<Call> Calls { get; } = [];
        public List<EngineLoad> Loads { get; } = [];
        public AskModePreference ModePreference => Enum.Parse<AskModePreference>(_mode == "Automatic"
            ? _turn?.Mode ?? _mode : _mode);
        public int EvidenceWindows => _depth;
        public AnswerEngineAvailability Check() => new() { ModelFileName = Path.GetFileName(config.ModelPath) ?? "scripted" };

        public void ConfigureArm(string mode, int depth)
        {
            _mode = mode;
            _depth = depth;
        }

        public void Begin(Turn turn, bool broader = false)
        {
            Calls.Clear();
            _turn = turn;
            _broader = broader;
            _badSectionServed = false;
            _injectedSection = null;
        }

        public AnswerEngineSelection SelectEngine() => new(config.ModelPath ?? "scripted.gguf", config.Think,
            Enum.Parse<MoeExpertPlacement>(config.ExpertPlacement), Enum.Parse<ComputeBackend>(config.Backend),
            config.Draft && config.ModelPath is not null ? DraftModelLocator.FindBeside(config.ModelPath) : null);

        public IAnswerEngine Create(AnswerEngineSelection selection, int contextTokens)
        {
            IAnswerEngine? live = config.ModelPath is null ? null : new LlamaServerAnswerEngine(new LlamaServerOptions
            {
                ModelPath = selection.ModelPath,
                Backend = selection.Backend,
                ServerRoot = config.ServerRoot,
                ContextSize = contextTokens,
                ThinkBeforeAnswer = selection.ThinkBeforeAnswer,
                ExpertPlacement = selection.ExpertPlacement,
                DraftModelPath = selection.DraftModelPath,
            });
            return new RecordingEngine(this, live, contextTokens);
        }

        public string ScriptedReply(AskRequest request)
        {
            var turn = _turn!;
            if (request.SummaryStage == SummaryStage.Section)
            {
                var first = request.Evidence[0].CitationId;
                var sourceIds = LabelledSummaryFacts.Where(fact => request.Evidence.Any(window =>
                    window.FirstSegment <= fact.Segment && fact.Segment <= window.LastSegment)).ToArray();
                // Fail the section containing the middle fact for Continue. This leaves usable
                // earlier notes to preserve and a required fact to lose with the omitted section.
                var firstFault = !_badSectionServed && (!turn.ContinueSummary
                    || sourceIds.Contains(LabelledSummaryFacts[1]));
                var repeatedFault = (turn.AllowIncomplete || turn.ContinueSummary) && first == _injectedSection;
                if (turn.BadSection && (firstFault || repeatedFault))
                {
                    _badSectionServed = true;
                    _injectedSection = first;
                    return "- An invented note. [S9999]";
                }

                return sourceIds.Length > 0
                    ? string.Join('\n', sourceIds.Select(fact => $"- {fact.Text} [S{fact.Segment}]"))
                    : $"- They reviewed routine status items. [{first}]";
            }

            if (request.SummaryStage is SummaryStage.Reduction or SummaryStage.Synthesis)
            {
                return string.Join('\n', LabelledSummaryFacts.Where(fact =>
                    request.Evidence.Any(window => window.FirstSegment <= fact.Segment && fact.Segment <= window.LastSegment))
                    .Select(fact => $"- {fact.Text} [S{fact.Segment}]"));
            }

            return (_broader ? turn.BroaderScripted : turn.Scripted) ?? AnswerParser.AbstainSentinel;
        }

        private static readonly (int Segment, string Text)[] LabelledSummaryFacts =
        [
            (1, "The team opened a community clinic."),
            (41, "The team moved the depot to the waterfront."),
            (80, "The team closed the final safety review."),
        ];
    }

    private sealed class RecordingEngine(RecordingProvider provider, IAnswerEngine? live, int contextTokens)
        : IAnswerEngine
    {
        public AnswerEngineCapabilities Capabilities => live?.Capabilities ?? new()
        {
            ModelId = "scripted",
            EngineName = "scripted-output-fixture",
        };

        public async ValueTask LoadAsync(CancellationToken ct = default)
        {
            var clock = Stopwatch.StartNew();
            string? error = null;
            try
            {
                if (live is not null) { await live.LoadAsync(ct); }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                throw;
            }
            finally
            {
                provider.Loads.Add(new EngineLoad(contextTokens, clock.Elapsed.TotalMilliseconds, error));
            }
        }

        public async IAsyncEnumerable<string> AskAsync(AskRequest request, IProgress<AskProgress>? progress = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var clock = Stopwatch.StartNew();
            var call = new Call(request);
            provider.Calls.Add(call);
            var ordinary = request.SummaryStage is not (SummaryStage.Section or SummaryStage.Reduction);
            var (instruction, body) = AnswerPromptBuilder.BuildMessages(request, allowAbstain: ordinary,
                requireQuote: request.Mode == AnswerMode.Retrieval);
            var prompt = Encoding.UTF8.GetBytes(instruction + "\n" + body);
            call.PromptBytes = prompt.Length;
            call.PromptSha256 = Convert.ToHexString(SHA256.HashData(prompt));

            try
            {
                if (live is null)
                {
                    ct.ThrowIfCancellationRequested();
                    var scripted = request.Evidence.Count == 0 ? AnswerParser.AbstainSentinel : provider.ScriptedReply(request);
                    call.FirstContentMilliseconds = clock.Elapsed.TotalMilliseconds;
                    call.Text.Append(scripted);
                    yield return scripted;
                    yield break;
                }

                await using var chunks = live.AskAsync(request, progress, ct).GetAsyncEnumerator(ct);
                while (await MoveNextAsync())
                {
                    var chunk = chunks.Current;
                    call.FirstContentMilliseconds ??= clock.Elapsed.TotalMilliseconds;
                    call.Text.Append(chunk);
                    yield return chunk;
                }

                async ValueTask<bool> MoveNextAsync()
                {
                    try { return await chunks.MoveNextAsync(); }
                    catch (Exception ex)
                    {
                        call.Error = ex.Message;
                        throw;
                    }
                }
            }
            finally
            {
                call.ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds;
            }
        }

        public ValueTask DisposeAsync() => live?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
