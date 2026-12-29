using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Threading;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Answers;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;
using Parakeet.Engine.LlamaServer;

namespace Parakeet.App.Tests;

/// <summary>
/// The chat half of the Ask tab, against <see cref="FakeAnswerEngine"/>: the whole seam —
/// retrieval, streaming, the parser, the validator, the chips — with no server and no model,
/// which is R12 kept. The real engine behind the same seam is exercised by its own gated
/// integration test; what these prove is everything the window does around it.
/// </summary>
public partial class AskChatTests
{
    internal static JobViewModel Transcribed(string path = "/tmp/a.wav", bool separateEvidence = false)
    {
        var secondStart = TimeSpan.FromSeconds(separateEvidence ? 60 : 10);
        var thirdStart = secondStart * 2;
        var segmentDuration = TimeSpan.FromSeconds(10);
        var job = new JobViewModel(path);
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                SourceName = path,
                ModelId = "parakeet-tdt-0.6b-v3-q8_0",
                Quantisation = "q8_0",
                AudioDuration = thirdStart + segmentDuration,
                Segments =
                [
                    new TranscriptSegment { Start = TimeSpan.Zero, End = segmentDuration, Text = "the meeting opened with the quarterly budget review" },
                    new TranscriptSegment { Start = secondStart, End = secondStart + segmentDuration, Text = "maria presented the axolotl conservation project" },
                    new TranscriptSegment { Start = thirdStart, End = thirdStart + segmentDuration, Text = "the team agreed to meet again on friday" },
                ],
            },
        });

        return job;
    }

    [Fact]
    public void ThinkingProgressShowsTheDotsAndTheFirstAnswerTextHidesThem()
    {
        // The typing indicator's contract: dots while the model reasons and nothing has
        // streamed, gone the moment answer text exists — and never a stale Status line
        // underneath them.
        var entry = new ChatEntryViewModel("q", _ => Task.CompletedTask);

        entry.OnProgress(new AskProgress { PrefillTokens = 5, PrefillTotalTokens = 10 });
        Assert.False(entry.IsThinking);
        Assert.NotNull(entry.Status);

        entry.OnProgress(new AskProgress { PrefillTokens = 10, PrefillTotalTokens = 10, ThinkingTokens = 3 });
        Assert.True(entry.IsThinking);
        Assert.Null(entry.Status);

        entry.OnStreamed("- a claim [S1]");
        Assert.False(entry.IsThinking);

        var failed = new ChatEntryViewModel("q", _ => Task.CompletedTask);
        failed.OnProgress(new AskProgress { ThinkingTokens = 1 });
        failed.Fail("boom");
        Assert.False(failed.IsThinking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProgressReportThatLandsAfterTheEntryFinishesChangesNothing(bool succeeded)
    {
        // Progress<T> posts each report through the synchronisation context, so the last prefill
        // report can arrive behind the completion that cleared the status line — and it wrote
        // "Reading the transcript… 100%" back under a finished answer, where it stayed. A done
        // entry has nothing left to report.
        var entry = new ChatEntryViewModel("q", _ => Task.CompletedTask);
        entry.OnProgress(new AskProgress { PrefillTokens = 5, PrefillTotalTokens = 10 });
        Assert.NotNull(entry.Status);

        if (succeeded)
        {
            var transcript = Transcribed().Document!;
            var answer = AnswerParser.Parse("- The team met [S1]");
            entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript, _ => { });
            Assert.True(entry.CanCopy);
        }
        else
        {
            entry.Fail("boom");
            Assert.Equal("boom", entry.Failure);
        }
        Assert.Null(entry.Status);

        entry.OnProgress(new AskProgress { PrefillTokens = 10, PrefillTotalTokens = 10 });
        Assert.Null(entry.Status);

        entry.OnProgress(new AskProgress { ThinkingTokens = 1 });
        Assert.False(entry.IsThinking);
    }

    private static (AskChatViewModel Chat, FakeAnswerEngineProvider Provider, List<TimeSpan> Seeks) Chat(
        JobViewModel? job = null,
        ModelSession? session = null,
        Func<bool>? transcriptionRunning = null,
        FakeAnswerOptions? options = null)
    {
        var provider = new FakeAnswerEngineProvider(options);
        var seeks = new List<TimeSpan>();
        var chat = new AskChatViewModel(provider, session, transcriptionRunning, seeks.Add);
        chat.SetRecording(job ?? Transcribed());
        return (chat, provider, seeks);
    }

    internal static async Task AskAsync(AskChatViewModel chat, string question)
    {
        chat.QuestionText = question;
        Assert.True(chat.AskCommand.CanExecute(null), chat.PanelNotice ?? "the command refused with no notice");
        await chat.AskCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task AnAnswerArrivesAsBulletsWhoseChipsCarryResolvedTimesAndSeek()
    {
        var (chat, _, seeks) = Chat(Transcribed(separateEvidence: true));

        await AskAsync(chat, "what did maria present about the axolotl?");

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.IsDone);
        Assert.Null(entry.Failure);
        Assert.False(entry.Abstained);
        Assert.True(entry.HasBullets);

        // The fake cites the evidence it was handed, so at least one chip resolved — and its
        // display is a time the application resolved, never the model's own text.
        var chip = entry.Bullets.SelectMany(b => b.Citations).First(c => c.IsResolved);
        Assert.NotEqual("?", chip.Display);

        chip.SeekCommand.Execute(null);
        var seek = Assert.Single(seeks);
        Assert.Equal(TimeSpan.FromSeconds(60), seek);

        // The provenance line is on the answer, and it says the one thing that must never be
        // mistakable: this text was generated, not transcribed.
        Assert.Contains("not transcribed", entry.ModelLine, StringComparison.Ordinal);
        Assert.Contains("fake-answer-model", entry.ModelLine, StringComparison.Ordinal);

        // And the sources expander holds what the model was shown, in rank order.
        Assert.True(entry.HasSources);
        Assert.Equal(1, entry.Sources[0].Rank);
    }

    [Fact]
    public async Task ATranscriptionStartingDuringTheModelLoadStillLeavesTheSentence()
    {
        // The engine field is assigned only after the load returns, and the notice branch used
        // to require it non-null — a transcription starting during the load yielded "Stopped."
        // with no line saying why, which reads as a defect rather than the residency policy.
        var gate = new TaskCompletionSource();
        var (chat, _, _) = Chat(options: new FakeAnswerOptions { LoadGate = gate.Task });

        chat.QuestionText = "what about the axolotl?";
        var asking = chat.AskCommand.ExecuteAsync(null);
        Assert.True(chat.IsAsking);

        await chat.OnTranscriptionStartedAsync();
        await asking;

        var entry = Assert.Single(chat.Entries);
        Assert.Equal("Stopped.", entry.Failure);
        Assert.Contains("unloaded while transcribing", chat.ResidencyNotice, StringComparison.Ordinal);
    }

    private static JobViewModel TranslatedSpanishJob(string? language = null)
    {
        var job = new JobViewModel("/tmp/es.wav");
        var spoken = new TranscriptDocument
        {
            Language = language,
            Segments =
            [
                new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "buenos días a todos los presentes hoy" },
            ],
        };
        job.Complete(
            new JobResult
            {
                Job = new TranscriptionJob { InputPath = job.Path },
                State = JobState.Completed,
                Document = spoken with
                {
                    TranslatedTo = "en",
                    Segments =
                    [
                        new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "good morning to everyone present today" },
                    ],
                },
            },
            source: spoken);

        return job;
    }

    [Fact]
    public async Task TheEnglishIsTheAsksWorldWhenATranslationExists()
    {
        // The maintainer's decision, 2026-08-24: on a translated recording the model sees the
        // English pane. The fake quotes the evidence verbatim, so the quote coming back English
        // is the decision observable from outside.
        // Pinned to retrieval: it is the one mode whose prompt still asks for a quote, and the
        // quote is what makes the decision observable here.
        var (chat, provider, _) = Chat(TranslatedSpanishJob());
        provider.ModePreference = AskModePreference.Retrieval;
        await AskAsync(chat, "good morning everyone");

        var entry = Assert.Single(chat.Entries);
        var quoted = entry.Bullets.First(b => b.Quote is not null).Quote!;
        Assert.Contains("good", quoted, StringComparison.Ordinal);
        Assert.DoesNotContain("buenos", quoted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTranslatedAskCarriesNoSourceLanguageHint()
    {
        // The maintainer's decision, 2026-08-24, closing the review's collision: the hint
        // survives onto the translated document as provenance, but forwarding it into the ask
        // instructed a source-language answer over English evidence — whose grammar-forced
        // quote the verbatim check could then only fail. A translated ask is unlocalised; the
        // transcript as spoken keeps its hint exactly as decided.
        var (chat, provider, _) = Chat(TranslatedSpanishJob(language: "es"));
        await AskAsync(chat, "good morning everyone");
        Assert.Null(provider.LastCreated!.LastRequest!.Language);

        var untranslated = new JobViewModel("/tmp/de.wav");
        untranslated.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = untranslated.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                Language = "de",
                Segments =
                [
                    new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "wir haben das budget zweimal geprüft" },
                ],
            },
        });

        var (spokenChat, spokenProvider, _) = Chat(untranslated);
        await AskAsync(spokenChat, "wurde das budget geprüft?");
        Assert.Equal("de", spokenProvider.LastCreated!.LastRequest!.Language);
    }

    [Fact]
    public async Task TheFirstQuestionUnloadsTheTranscriptionModelAndSaysWhy()
    {
        // R9's decided half, driven end to end: the ASR model is resident, a question arrives,
        // and by the time the answer exists the ASR model is not — with the line that says so,
        // because a model vanishing without a sentence is a defect report waiting to be filed.
        var session = new ModelSession(new FakeEngineProvider());
        await session.LoadAsync(new EngineSelection { Model = ModelCatalog.Default.Recommended });
        Assert.True(session.IsLoaded);

        var (chat, _, _) = Chat(session: session);
        await AskAsync(chat, "what about the budget review?");

        Assert.False(session.IsLoaded);
        Assert.Contains("unloaded", chat.ResidencyNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskingWhileTranscribingRefusesWithASentenceRatherThanLoadingASecondModel()
    {
        var (chat, provider, _) = Chat(transcriptionRunning: () => true);

        chat.QuestionText = "anything?";
        await chat.AskCommand.ExecuteAsync(null);

        Assert.Empty(chat.Entries);
        Assert.Equal(0, provider.Created);
        Assert.Contains("transcription", chat.ResidencyNotice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATranscriptionStartingMidChatTakesTheEngineDownAndTheNextQuestionReloadsIt()
    {
        var (chat, provider, _) = Chat();

        await AskAsync(chat, "what about the axolotl?");
        Assert.Equal(1, provider.Created);

        await chat.OnTranscriptionStartedAsync();
        Assert.Contains("unloaded", chat.ResidencyNotice, StringComparison.Ordinal);

        await AskAsync(chat, "and the budget?");
        Assert.Equal(2, provider.Created);
    }

    [Fact]
    public async Task ATranscriptionStartingDuringTheStaleEngineDisposeDoesNotUnloadTheSessionUnderIt()
    {
        // The stale-engine dispose in EnsureEngineAsync is a real await — the old child is killed
        // and waited for — and it sits between the residency probe and the session unload. A
        // transcription starting inside that window cancels the ask, but a continuation that did
        // not look would unload the session anyway, disposing the engine the batch had just
        // borrowed, mid-decode. This drives the interleaving: the ask must come back "Stopped."
        // and the session must still be loaded.
        var running = false;
        var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new ModelSession(new FakeEngineProvider());
        var (chat, provider, _) = Chat(
            session: session,
            transcriptionRunning: () => running,
            options: new FakeAnswerOptions { DisposeGate = disposeGate.Task });

        // Bypass the window's pre-load handoff to exercise this additional cancellation guard:
        // a standalone session can be handed to a chat without the window wiring its hook.
        await AskAsync(chat, "what about the budget review?");
        await session.LoadAsync(new EngineSelection { Model = ModelCatalog.Default.Recommended });
        Assert.True(session.IsLoaded);

        // The flipped mode is what makes the second question dispose the resident engine rather
        // than reuse it — the same trigger the mode-flip test below drives.
        provider.ThinkingMode = true;
        chat.QuestionText = "and the axolotl?";
        var asking = chat.AskCommand.ExecuteAsync(null);
        Assert.True(chat.IsAsking);

        // The transcription starts while the dispose is still in flight: the window's wiring
        // cancels the ask the moment IsRunning goes true, exactly as MainWindowViewModel does.
        running = true;
        var released = chat.OnTranscriptionStartedAsync();

        disposeGate.SetResult();
        await asking;
        await released;

        Assert.True(session.IsLoaded);
        Assert.Equal("Stopped.", chat.Entries[^1].Failure);
    }

    [Fact]
    public async Task FlippingThinkingModeRebuildsTheEngineAtTheNextQuestion()
    {
        // The mode is a child-process argument, so the Settings toggle can only take effect
        // through a fresh child — and the hint under the toggle promises the next question.
        var (chat, provider, _) = Chat();

        await AskAsync(chat, "what about the axolotl?");
        await AskAsync(chat, "and the budget?");
        Assert.Equal(1, provider.Created);

        provider.ThinkingMode = true;
        await AskAsync(chat, "who presented?");
        Assert.Equal(2, provider.Created);
    }

    [Fact]
    public async Task ChangingTheExpertPlacementRebuildsTheEngineAtTheNextQuestion()
    {
        // The placement is nothing but the child's environment, fixed when the process starts —
        // the most literal case of the rule the thinking toggle follows above. A panel that kept
        // its engine would leave the Settings picker doing nothing until the next transcription,
        // which is a control that silently lies about when it takes effect.
        var (chat, provider, _) = Chat();

        await AskAsync(chat, "what about the axolotl?");
        Assert.Equal(1, provider.Created);

        provider.ExpertPlacement = MoeExpertPlacement.Device;
        await AskAsync(chat, "and the budget?");
        Assert.Equal(2, provider.Created);

        // Unchanged between questions keeps the child, so an ask is not a reload.
        await AskAsync(chat, "who presented?");
        Assert.Equal(2, provider.Created);
    }

    [Fact]
    public async Task ChangingTheAskModelRebuildsTheEngineAtTheNextQuestion()
    {
        // Settings promises the picked model "is used from your next question" — the same
        // promise the thinking and placement controls above make and honour, and the least
        // negotiable of the set: the engine serves one file for its whole life. The comparison
        // skipped the model until 2026-08-30, so a mid-chat pick stayed inert until some
        // unrelated teardown, with only the provenance line telling on it.
        var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (chat, provider, _) = Chat(options: new FakeAnswerOptions { DisposeGate = disposeGate.Task });

        await AskAsync(chat, "what about the axolotl?");
        Assert.Equal(1, provider.Created);

        provider.ModelFileName = "some-other-model.gguf";
        chat.QuestionText = "and the budget?";
        var asking = chat.AskCommand.ExecuteAsync(null);
        Assert.True(chat.IsAsking);
        provider.ModelFileName = "changed-during-dispose.gguf";
        disposeGate.SetResult();
        await asking;
        Assert.Equal(2, provider.Created);
        Assert.Equal("some-other-model.gguf", provider.LastSelection!.ModelPath);

        await AskAsync(chat, "who presented?");
        Assert.Equal(3, provider.Created);
        Assert.Equal("changed-during-dispose.gguf", provider.LastSelection!.ModelPath);

        // Unchanged between questions keeps the child, exactly as the other dials do.
        await AskAsync(chat, "who presented?");
        Assert.Equal(3, provider.Created);
    }

    [Fact]
    public async Task ADirectSessionLoadWithoutTheWindowsHandoffIsStillUnloadedByTheNextAsk()
    {
        // A standalone session has no window to wire its pre-load handoff. Keep the next-ask
        // guard as well; the integrated Models button's immediate eviction has its own tests.
        var session = new ModelSession(new FakeEngineProvider());
        var (chat, provider, _) = Chat(session: session);

        await AskAsync(chat, "what about the budget review?");
        Assert.Equal(1, provider.Created);

        await session.LoadAsync(new EngineSelection { Model = ModelCatalog.Default.Recommended });
        Assert.True(session.IsLoaded);

        await AskAsync(chat, "and the axolotl?");
        Assert.Equal(1, provider.Created);
        Assert.False(session.IsLoaded);
        Assert.Contains("unloaded to make room", chat.ResidencyNotice, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task AReleaseLandingInTheLoadsFinalUnwindStillEvictsTheEngine()
    {
        // The gate is released before the transcription starts, so the load completes without
        // ever observing the cancel — the unwind ordering where ReleaseEngineAsync used to find
        // no engine, dispose nothing, and the load then published a child that sat resident
        // through the very transcription that evicted it (found 2026-08-30). The publish-guard
        // is the only look that can catch it, and the dispatcher makes the ordering real: the
        // release runs before the load's posted continuation does.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (chat, provider, _) = Chat(options: new FakeAnswerOptions { LoadGate = gate.Task });

        chat.QuestionText = "what about the axolotl?";
        var asking = chat.AskCommand.ExecuteAsync(null);
        Assert.True(chat.IsAsking);

        gate.SetResult();
        var released = chat.OnTranscriptionStartedAsync();
        await asking;
        await released;

        Assert.Equal("Stopped.", Assert.Single(chat.Entries).Failure);

        // The proof the engine did not survive the unwind: the next question builds afresh.
        await AskAsync(chat, "and the budget?");
        Assert.Equal(2, provider.Created);
    }

    [Fact]
    public void ResetNullsTheDocumentsBeforeTheLinesAnnounceTheClear()
    {
        // The ask panel hears the line collections clear and re-reads the documents. Nulled
        // after the clear, they left the chat live over — its citation chips seeking into — a
        // transcript the row no longer showed (found 2026-08-30). The ordering is the contract,
        // so the ordering is what this pins.
        var job = Transcribed();
        var spoken = job.Document!;
        var english = spoken with { TranslatedTo = "en" };
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = english,
        }, source: spoken);
        Assert.Same(spoken, job.Document);
        Assert.Same(english, job.TranslatedDocument);

        var documentsAtClear = new List<(TranscriptDocument? Spoken, TranscriptDocument? English)>();
        job.Lines.CollectionChanged += (_, _) => documentsAtClear.Add((job.Document, job.TranslatedDocument));
        job.TranslatedLines.CollectionChanged += (_, _) =>
            documentsAtClear.Add((job.Document, job.TranslatedDocument));

        job.Reset();

        Assert.Equal([(null, null), (null, null)], documentsAtClear);
        Assert.Null(job.Document);
        Assert.Null(job.TranslatedDocument);
    }

    [Fact]
    public async Task WholeTranscriptModeSendsTheRecordingTiledOnceWithNoSourceRows()
    {
        // The opt-in the register's decision 3 names: no retrieval — every question is global to
        // it — and the evidence is the recording tiled once in the non-overlapping cover shape,
        // because the retrieval windows' overlap would send the transcript twice. The Sources
        // expander stays empty (the source is the whole recording, already on screen) and the
        // provenance line claims the coverage the answer really had.
        var (chat, provider, _) = Chat();
        provider.ModePreference = AskModePreference.WholeTranscript;

        await AskAsync(chat, "give me a summary");

        var request = provider.LastCreated!.LastRequest!;
        Assert.Equal(AnswerMode.WholeTranscript, request.Mode);

        var window = Assert.Single(request.Evidence);
        Assert.Equal(1, window.FirstSegment);
        Assert.Equal(3, window.LastSegment);

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.IsDone);
        Assert.True(entry.HasBullets);
        Assert.False(entry.HasSources);
        Assert.Contains("whole transcript", entry.ModelLine, StringComparison.Ordinal);
        Assert.DoesNotContain("retrieved", entry.ModelLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOverviewOpensWithAFramingSentenceThatCarriesItsOwnChips()
    {
        // The shape a summary is read in: a sentence saying what the recording is, above the
        // claims. It is a claim itself, so it resolves and seeks exactly as a bullet does —
        // a lead exempt from the citation rule would be the one paragraph nobody could check.
        var (chat, provider, seeks) = Chat();
        provider.ModePreference = AskModePreference.WholeTranscript;

        await AskAsync(chat, "give me a summary");

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.HasLead);
        Assert.NotNull(entry.Lead);
        Assert.False(entry.Lead!.IsUncited);
        Assert.Null(entry.Lead.Label);

        var chip = entry.Lead.Citations.First(c => c.IsResolved);
        chip.SeekCommand.Execute(null);
        Assert.Single(seeks);

        // And the lead is not also one of the claims below it.
        Assert.DoesNotContain(entry.Bullets, b => b.Text == entry.Lead.Text);

        // A later follow-up must get the later subjects along with their source passages.
        var manyTopics = new JobViewModel("/tmp/topics.wav");
        manyTopics.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = manyTopics.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                AudioDuration = TimeSpan.FromMinutes(51),
                Segments = Enumerable.Range(1, 5).Select(i => new TranscriptSegment
                {
                    Start = TimeSpan.FromMinutes(10 * i),
                    End = TimeSpan.FromMinutes(10 * i) + TimeSpan.FromSeconds(20),
                    Text = $"Supporting explanation for subject {i}.",
                }).ToArray(),
            },
        });
        var script = new SectionAnswerProvider((request, _, _) =>
            Task.FromResult(string.Join('\n', request.Evidence.Select(window =>
                $"- Subject {window.FirstSegment} was discussed. [{window.CitationId}]"))));
        var topicChat = new AskChatViewModel(script, null, null, null);
        topicChat.SetRecording(manyTopics);
        await AskAsync(topicChat, "Give me a summary");
        await AskAsync(topicChat, "Why?");
        var followUp = script.Requests[^1];
        Assert.Equal(AnswerMode.Retrieval, followUp.Mode);
        Assert.Equal(Enumerable.Range(1, 5), followUp.Evidence.Select(window => window.FirstSegment));
        Assert.Contains("Subject 5 was discussed.", followUp.PreviousTurn!.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrievalAnswersOpenWithTheLeadTheirPromptAsksFor()
    {
        // The opening sentence has belonged to both modes since 2026-08-25, and the fake now
        // hands retrieval one too — this panel shape shipped exercised only on the overview
        // path until 2026-08-30. Where a lead was not asked for, stray prose keeps rendering
        // as the uncited claim it is rather than being promoted to unmarked prose.
        var (chat, _, _) = Chat();

        await AskAsync(chat, "what about the axolotl?");

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.HasLead);
        Assert.NotNull(entry.Lead);

        var parsed = AnswerParser.Parse("Here is what I found\n- A claim [S1]\n");
        Assert.Null(parsed.Lead);
        Assert.Equal(2, parsed.Bullets.Count);
        Assert.True(parsed.Bullets[0].IsUncited);
    }

    [Fact]
    public async Task TheCopiedOverviewLeadsWithTheFramingSentenceAndItsTimes()
    {
        var (chat, provider, _) = Chat();
        provider.ModePreference = AskModePreference.WholeTranscript;

        string? copied = null;
        chat.CopyToClipboard = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await AskAsync(chat, "give me a summary");
        var entry = Assert.Single(chat.Entries);
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.NotNull(copied);

        // The marker still comes first; the framing sentence sits above the claims, with the
        // times resolved by the application rather than written by the model.
        Assert.StartsWith("Generated by a language model", copied, StringComparison.Ordinal);
        var lead = copied!.IndexOf(entry.Lead!.Text, StringComparison.Ordinal);
        var firstClaim = copied.IndexOf("- ", StringComparison.Ordinal);
        Assert.True(lead > 0 && lead < firstClaim, "the framing sentence did not lead the claims");
        var leadLine = Assert.Single(copied.Split('\n'), line => line.Contains(entry.Lead.Text, StringComparison.Ordinal));
        Assert.StartsWith("[00:00–00:30] ", leadLine, StringComparison.Ordinal);
        Assert.Contains("whole transcript", copied, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("They said «the budget was rejected» [S1]", false, "the quoted words are not at the time cited")]
    [InlineData("They said «the budget was rejected» and “impostor” [S1]", false, "the quoted words are not at the time cited; other ordinary quoted words could not be verified")]
    [InlineData("They said \"ship Friday\" [S1]", false, "the ordinary quoted words could not be verified")]
    [InlineData("They said «the budget was approved» [?]", false, "quote not checked: no place in the recording to check it against")]
    [InlineData("They said «the budget was approved» [S1]", true, "quote not checked: cited part was not shown to the model")]
    public async Task ALeadsQuoteCaveatTravelsIntoTheCopiedAnswer(string lead, bool unshown, string caveat)
    {
        var transcript = new TranscriptDocument
        {
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment
            {
                Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved",
            }],
        };
        var answer = AnswerParser.Parse(lead + "\n- Budget: an update was discussed [S1]\n", allowLead: true);
        string? copied = null;
        var entry = new ChatEntryViewModel("give me a summary", text =>
        {
            copied = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer,
            CitationValidator.Validate(answer, transcript, shownEvidence: unshown ? [] : null),
            [], transcript, _ => { });

        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Equal(caveat, entry.Lead!.QuoteCaveat);
        Assert.NotNull(copied);
        // Check the lead's own line: a caveat on a later bullet would not warn about this quote.
        var leadLine = Assert.Single(copied.Split('\n'), line => line.Contains(entry.Lead.Text, StringComparison.Ordinal));
        Assert.Contains("[" + caveat + "]", leadLine, StringComparison.Ordinal);
        if (unshown)
        {
            Assert.Contains("[the model cited a part it was not shown]", leadLine, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheQuestionPicksTheModeWhenNobodyHasPickedOne()
    {
        // Automatic is the shipped setting, so this is the default path through the panel: a
        // summary reads the recording, a pointed question retrieves, and neither needed anyone
        // to know that those are different tiers.
        var (chat, provider, _) = Chat();
        Assert.Equal(AskModePreference.Automatic, provider.ModePreference);

        await AskAsync(chat, "give me a summary");
        Assert.Equal(AnswerMode.WholeTranscript, provider.LastCreated!.LastRequest!.Mode);

        await AskAsync(chat, "what did maria present about the axolotl?");
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);

        // Nothing was routed against the person's back: no notice on either, because the
        // answer's own provenance line already says which mode produced it.
        Assert.All(chat.Entries, e => Assert.Null(e.RoutingNotice));
    }

    [Fact]
    public async Task AFixedSettingOverrulesTheQuestion()
    {
        // The two fixed settings exist for someone who would rather decide once, and they are
        // not advisory: a summary asked under "the parts that matched" retrieves.
        var (chat, provider, _) = Chat();

        // "summarise" is a global cue, so Automatic would read the recording; pinned to the
        // matched parts it retrieves, and the axolotl in the question gives it something to
        // match so the difference is visible rather than swallowed by an abstention.
        provider.ModePreference = AskModePreference.Retrieval;
        await AskAsync(chat, "summarise what maria said about the axolotl");
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);

        provider.ModePreference = AskModePreference.WholeTranscript;
        await AskAsync(chat, "what did maria present about the axolotl?");
        Assert.Equal(AnswerMode.WholeTranscript, provider.LastCreated!.LastRequest!.Mode);
    }

    [Theory]
    [InlineData("give me a summary")]
    [InlineData("Summarize the main events across the complete recording.")]
    public async Task ASectionSummaryNamesItsCoverageOnScreenAndInTheCopiedAnswer(string question)
    {
        var (chat, provider) = SectionChat();
        string? copied = null;
        chat.CopyToClipboard = text => { copied = text; return Task.CompletedTask; };
        await AskAsync(chat, question);

        Assert.Equal(AnswerMode.MapReduce, provider.Requests[^1].Mode);

        var entry = Assert.Single(chat.Entries);
        Assert.Null(entry.Failure);
        Assert.Contains("from summaries of every transcript section", entry.ModelLine, StringComparison.Ordinal);
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.NotNull(copied);
        Assert.Contains("from summaries of every transcript section", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("even sample", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("Generated section note", copied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongAutomaticSummaryKeepsItsEngineSelectionAndCitationsThroughAnOverflow()
    {
        SectionAnswerProvider provider = null!;
        var (chat, sectionProvider) = SectionChat((request, call, _) =>
        {
            if (request.SummaryStage == SummaryStage.Section && call == 2)
            {
                provider.ModelFileName = "next-question.gguf";
                provider.ThinkingMode = true;
                provider.ExpertPlacement = MoeExpertPlacement.Device;
                throw new AnswerContextExceededException(16_384, 1_024, 16_384);
            }

            return Task.FromResult(SectionAnswer(request));
        });
        provider = sectionProvider;
        await AskAsync(chat, "give me a summary");

        var entry = Assert.Single(chat.Entries);
        Assert.Null(entry.Failure);
        Assert.False(entry.Abstained);

        var attempted = provider.Requests[1];
        var retried = provider.Requests[2];
        Assert.Equal(attempted.Question, retried.Question);
        Assert.Equal(attempted.Mode, retried.Mode);
        Assert.Equal(attempted.SummaryStage, retried.SummaryStage);
        Assert.Equal(attempted.Language, retried.Language);
        Assert.Equal(attempted.RecordingName, retried.RecordingName);
        Assert.Equal(attempted.Transcript.SegmentsSha256(), retried.Transcript.SegmentsSha256());
        Assert.Equal(attempted.Evidence, retried.Evidence);
        Assert.Equal(attempted.PreviousTurn, retried.PreviousTurn);
        Assert.Equal(attempted.SummaryNotes, retried.SummaryNotes);
        Assert.Equal(attempted.CorrectingSummaryNote, retried.CorrectingSummaryNote);
        Assert.Equal(attempted.OmittedSummaryRanges, retried.OmittedSummaryRanges);
        Assert.Collection(provider.EngineCreations,
            first => Assert.Equal(AnswerContextBudget.Minimum, first.Context),
            retry =>
            {
                Assert.Equal(20_480, retry.Context);
                Assert.Equal(provider.EngineCreations[0].Selection, retry.Selection);
                Assert.Equal("section-test-model.gguf", retry.Selection.ModelPath);
                Assert.False(retry.Selection.ThinkBeforeAnswer);
                Assert.Equal(MoeExpertPlacement.Automatic, retry.Selection.ExpertPlacement);
            });
        Assert.Contains("section-test-model", entry.ModelLine, StringComparison.Ordinal);

        var sections = provider.Requests.Where((request, index) =>
            request.SummaryStage == SummaryStage.Section && index != 2).ToArray();
        Assert.True(sections.Length > 1, "a long transcript must be read in several bounded requests");
        Assert.All(sections, request =>
        {
            Assert.Equal(AnswerMode.MapReduce, request.Mode);
            Assert.True(request.Evidence.Sum(w => w.Text.Length) <= 24_000);
            Assert.True(string.IsNullOrEmpty(request.SummaryNotes));
        });
        var readSegments = sections.SelectMany(r => r.Evidence)
            .SelectMany(w => Enumerable.Range(w.FirstSegment, w.LastSegment - w.FirstSegment + 1));
        Assert.Equal(Enumerable.Range(1, 120), readSegments);

        var synthesis = provider.Requests[^1];
        Assert.Equal(SummaryStage.Synthesis, synthesis.SummaryStage);
        Assert.Contains("Generated section note", synthesis.SummaryNotes, StringComparison.Ordinal);
        Assert.All(synthesis.Evidence, window => Assert.Equal(
            TranscriptWindowBuilder.FromRun(synthesis.Transcript, window.FirstSegment, window.LastSegment),
            window));
        var chips = entry.Bullets.SelectMany(b => b.Citations).ToArray();
        Assert.NotEmpty(chips);
        Assert.All(chips, chip => Assert.True(chip.IsResolved));
        Assert.Equal(
            "This recording is long, so I’m reading it in sections before combining the summary.",
            entry.RoutingNotice);

        // The explicit setting still performs one direct whole-transcript request.
        var requestsBefore = provider.Requests.Count;
        provider.ModePreference = AskModePreference.WholeTranscript;
        await AskAsync(chat, "give me a summary");
        Assert.Equal(requestsBefore + 1, provider.Requests.Count);
        Assert.Equal(AnswerMode.WholeTranscript, provider.Requests[^1].Mode);
        Assert.Null(chat.Entries[^1].RoutingNotice);

        // Force enough notes to require a reduction. Only the final section records a decision.
        const string decisionQuestion = "What did they decide?";
        const string decision = "They agreed to launch on Friday.";
        var (decisionChat, decisionProvider) = SectionChat((request, _, _) =>
        {
            var source = request.Evidence[^1];
            var hasDecision = request.SummaryStage == SummaryStage.Section
                ? source.Text.Contains(decision, StringComparison.Ordinal)
                : request.SummaryNotes?.Contains(decision, StringComparison.Ordinal) == true;
            var text = hasDecision ? decision : "They discussed the quarterly budget.";
            var filler = request.SummaryStage == SummaryStage.Section ? new string('x', 7_000) : string.Empty;
            return Task.FromResult($"- Note: {text} {filler} [{source.CitationId}]");
        }, segmentCount: 200, lastSegmentSuffix: decision);

        await AskAsync(decisionChat, decisionQuestion);
        Assert.Null(Assert.Single(decisionChat.Entries).Failure);
        Assert.Contains(decisionProvider.Requests, request => request.SummaryStage == SummaryStage.Reduction);
        Assert.Equal(SummaryStage.Synthesis, decisionProvider.Requests[^1].SummaryStage);
        Assert.All(decisionProvider.Requests, request =>
        {
            Assert.Equal(decisionQuestion, request.Question);
            var (instruction, prompt) = AnswerPromptBuilder.BuildMessages(request);
            Assert.Contains(decisionQuestion, prompt, StringComparison.Ordinal);
            Assert.Contains("explicitly agreed decisions", instruction, StringComparison.Ordinal);
            if (request.SummaryStage is SummaryStage.Section or SummaryStage.Reduction)
            {
                Assert.Contains("without inferring agreement", instruction, StringComparison.Ordinal);
            }
        });
        Assert.Contains(decision, Assert.Single(decisionChat.Entries[0].Bullets).Text, StringComparison.Ordinal);
        Assert.Equal(
            new AnswerEngineSelection("next-question.gguf", true, MoeExpertPlacement.Device),
            provider.EngineCreations[^1].Selection);
        Assert.Contains("next-question", chat.Entries[^1].ModelLine, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("what about the budget?", false)]
    [InlineData("Summarize the video", false)]
    [InlineData("Summarize the video", true)]
    public async Task StoppingAsTheFinalFrameIsDisplayedDoesNotCompleteTheAnswer(string question, bool longRecording)
    {
        var (chat, provider) = SectionChat();
        if (!longRecording)
        {
            chat.SetRecording(Transcribed());
        }

        var stoppedOnFrame = false;
        chat.Entries.CollectionChanged += (_, change) =>
        {
            foreach (ChatEntryViewModel entry in change.NewItems!)
            {
                entry.PropertyChanged += (_, property) =>
                {
                    if (property.PropertyName == nameof(ChatEntryViewModel.StreamingText)
                        && entry.StreamingText is not null)
                    {
                        stoppedOnFrame = true;
                        chat.StopCommand.Execute(null);
                    }
                };
            }
        };

        // The test engine returns after its final yield without another token check, as a
        // completed response may do. The application must honor Stop before it publishes it.
        await AskAsync(chat, question);

        Assert.True(stoppedOnFrame);
        var stopped = Assert.Single(chat.Entries);
        Assert.Equal("Stopped.", stopped.Failure);
        Assert.False(chat.IsAsking);
        Assert.Null(stopped.StreamingText);
        Assert.Null(stopped.Lead);
        Assert.Empty(stopped.Bullets);
        Assert.Empty(stopped.Sources);
        Assert.False(stopped.CanCopy);
        Assert.Equal(longRecording, provider.Requests.Any(request => request.SummaryStage == SummaryStage.Synthesis));
    }

    private static (AskChatViewModel Chat, SectionAnswerProvider Provider, TaskCompletionSource SecondSection, TaskCompletionSource ReleaseSection)
        BlockSecondSection()
    {
        var secondSection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenSections = 0;
        var (chat, provider) = SectionChat(async (request, _, ct) =>
        {
            if (request.SummaryStage == SummaryStage.Section && ++seenSections == 2)
            {
                secondSection.SetResult();
                await releaseSection.Task.WaitAsync(ct);
            }
            return SectionAnswer(request);
        });

        return (chat, provider, secondSection, releaseSection);
    }

    [Fact]
    public async Task StoppingDuringASecondSectionDoesNotPublishTheFirstSectionsNotes()
    {
        var (chat, provider, secondSection, releaseSection) = BlockSecondSection();

        chat.QuestionText = "Summarize the video";
        var asking = chat.AskCommand.ExecuteAsync(null);
        try
        {
            await secondSection.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var entry = Assert.Single(chat.Entries);
            Assert.False(entry.IsDone);
            Assert.Empty(entry.Bullets);
            Assert.Null(entry.Lead);
            Assert.Null(entry.StreamingText);
            Assert.False(entry.CanCopy);
            chat.StopCommand.Execute(null);
            await asking.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Stopped.", entry.Failure);
            Assert.False(chat.IsAsking);
            Assert.Empty(entry.Bullets);
            Assert.False(entry.CanCopy);
            Assert.DoesNotContain(provider.Requests, r => r.SummaryStage == SummaryStage.Synthesis);
        }
        finally
        {
            releaseSection.TrySetCanceled();
        }
    }

    [Fact]
    public async Task SwitchingRecordingsDuringASectionDiscardsItsNotesAndUsesTheNewTranscript()
    {
        var (chat, provider, secondSection, releaseSection) = BlockSecondSection();

        chat.QuestionText = "Summarize the video";
        var asking = chat.AskCommand.ExecuteAsync(null);
        ChatEntryViewModel previousEntry;
        try
        {
            await secondSection.Task.WaitAsync(TimeSpan.FromSeconds(5));
            previousEntry = Assert.Single(chat.Entries);
            chat.SetRecording(Transcribed("/tmp/new-recording.wav"));
            await asking.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseSection.TrySetCanceled();
        }

        Assert.Empty(chat.Entries);
        Assert.False(previousEntry.CanCopy);
        Assert.DoesNotContain(provider.Requests, r => r.SummaryStage == SummaryStage.Synthesis);
        await AskAsync(chat, "what about the axolotl?");
        var request = provider.Requests[^1];
        Assert.Equal("/tmp/new-recording.wav", request.Transcript.SourceName);
        Assert.Equal(AnswerMode.Retrieval, request.Mode);
        Assert.True(string.IsNullOrEmpty(request.SummaryNotes));
        Assert.Contains(request.Evidence, w => w.Text.Contains("axolotl", StringComparison.Ordinal));
        Assert.Null(Assert.Single(chat.Entries).Failure);
    }

    [Fact]
    public async Task ASynthesisFailureCannotBeCopiedAsACompleteSummaryAndDropsTheEngine()
    {
        var (chat, provider) = SectionChat((request, _, _) => request.SummaryStage == SummaryStage.Synthesis
            ? Task.FromException<string>(new InvalidOperationException("The synthesizer failed."))
            : Task.FromResult(SectionAnswer(request)));

        await AskAsync(chat, "Summarize the video");
        var entry = Assert.Single(chat.Entries);
        Assert.Equal("The synthesizer failed.", entry.Failure);
        Assert.False(entry.Abstained);
        Assert.Empty(entry.Bullets);
        Assert.Null(entry.Lead);
        Assert.False(entry.CanCopy);
        Assert.True(provider.Disposed > 0);

        var createdBefore = provider.Created;
        chat.SetRecording(Transcribed());
        await AskAsync(chat, "what about the axolotl?");
        Assert.Equal(createdBefore + 1, provider.Created);
        Assert.Null(Assert.Single(chat.Entries).Failure);
    }

    [Theory]
    [InlineData("S9999")]
    [InlineData("S120")]
    public async Task ASectionCitationThatIsInventedOrNotShownStopsTheSummary(string citation)
    {
        // S120 exists in this transcript but is outside the first section. Resolving an id in
        // the whole document alone cannot establish that this pass had that evidence.
        var (chat, provider) = SectionChat((request, _, _) => Task.FromResult(
            request.SummaryStage == SummaryStage.Section
                ? $"- Fabricated: a claim the section cannot support [{citation}]\n"
                : SectionAnswer(request)));

        await AskAsync(chat, "Summarize the video");
        var entry = Assert.Single(chat.Entries);
        Assert.NotNull(entry.Failure);
        Assert.False(entry.Abstained);
        Assert.Empty(entry.Bullets);
        Assert.Null(entry.Lead);
        Assert.False(entry.CanCopy);
        Assert.Equal(2, provider.Requests.Count);
        Assert.False(provider.Requests[0].CorrectingSummaryNote);
        Assert.True(provider.Requests[1].CorrectingSummaryNote);
        Assert.Equal(0, provider.Disposed);
        Assert.DoesNotContain(provider.Requests, r => r.SummaryStage == SummaryStage.Synthesis);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SectionNoteRepairReusesTheEngineAndKeepsEarlierValidatedNotes(bool exhaustRetry)
    {
        int? failedSection = null;
        var (chat, provider) = SectionChat((request, ordinal, _) =>
        {
            if (request.SummaryStage == SummaryStage.Section && ordinal == 2)
            {
                failedSection = request.Evidence[0].FirstSegment;
            }

            return Task.FromResult(request.SummaryStage == SummaryStage.Section
                && request.Evidence[0].FirstSegment == failedSection && (!request.CorrectingSummaryNote || exhaustRetry)
                    ? "- Unsupported note [S9999]"
                    : SectionAnswer(request));
        });
        chat.AllowIncompleteSummary = exhaustRetry;
        string? copy = null;
        chat.CopyToClipboard = text => { copy = text; return Task.CompletedTask; };

        await AskAsync(chat, "Summarize the video");

        var entry = Assert.Single(chat.Entries);
        Assert.Null(entry.Failure);
        Assert.Equal(1, provider.Created);
        Assert.Equal(0, provider.Disposed);
        Assert.False(provider.Requests[1].CorrectingSummaryNote);
        Assert.True(provider.Requests[2].CorrectingSummaryNote);
        Assert.Equal(provider.Requests[1].Evidence, provider.Requests[2].Evidence);
        var synthesis = Assert.Single(provider.Requests, request => request.SummaryStage == SummaryStage.Synthesis);
        Assert.Contains(synthesis.Evidence, window => window.FirstSegment == 1);

        await entry.CopyCommand.ExecuteAsync(null);
        if (exhaustRetry)
        {
            var missing = Assert.Single(synthesis.OmittedSummaryRanges);
            Assert.Equal(provider.Requests[1].Evidence[0].Start, missing.Start);
            Assert.Contains("Incomplete summary.", entry.CoverageNotice, StringComparison.Ordinal);
            Assert.Contains("Incomplete summary.", copy, StringComparison.Ordinal);
            Assert.Contains(entry.CoverageNotice!, copy, StringComparison.Ordinal);
            Assert.DoesNotContain("every transcript section", entry.ModelLine, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(synthesis.OmittedSummaryRanges);
            Assert.Null(entry.CoverageNotice);
        }
    }

    [Fact]
    public async Task ContinueIncompleteSummaryResumesTheSameEntryWithoutRereadingCheckedSections()
    {
        AskChatViewModel? active = null;
        int? rejected = null;
        var (chat, provider) = SectionChat((request, ordinal, _) =>
        {
            if (request.SummaryStage == SummaryStage.Section && ordinal == 2)
            {
                rejected = request.Evidence[0].FirstSegment;
            }

            if (request.SummaryStage == SummaryStage.Section && request.Evidence[0].FirstSegment == rejected)
            {
                return Task.FromResult("- Invalid note [S9999]");
            }

            if (request.SummaryStage == SummaryStage.Synthesis)
            {
                Assert.Contains("Incomplete summary.", Assert.Single(active!.Entries).CoverageNotice, StringComparison.Ordinal);
            }

            return Task.FromResult(SectionAnswer(request));
        });
        active = chat;

        await AskAsync(chat, "Summarize the video");
        var entry = Assert.Single(chat.Entries);
        Assert.NotNull(entry.Failure);
        Assert.False(entry.CanCopy);
        Assert.True(entry.ContinueSummaryCommand.CanExecute(null));
        Assert.Equal(3, provider.Requests.Count);

        await entry.ContinueSummaryCommand.ExecuteAsync(null);

        Assert.Same(entry, Assert.Single(chat.Entries));
        Assert.Null(entry.Failure);
        Assert.False(entry.OffersSummaryContinuation);
        Assert.True(entry.CanCopy);
        Assert.Equal(1, provider.Created);
        Assert.Equal(0, provider.Disposed);
        Assert.Single(provider.Requests, request => request.SummaryStage == SummaryStage.Section
            && request.Evidence[0].FirstSegment == 1);
        var synthesis = Assert.Single(provider.Requests, request => request.SummaryStage == SummaryStage.Synthesis);
        Assert.Single(synthesis.OmittedSummaryRanges);
        Assert.Contains(synthesis.Evidence, window => window.FirstSegment == 1);
    }

    [Fact]
    public async Task AValidButUnshownRetrievalCitationIsMarkedAndCannotSeekOrCopyATimestamp()
    {
        var seeks = new List<TimeSpan>();
        var (chat, _) = SectionChat((_, _, _) =>
            Task.FromResult("- Hidden: they discussed «quarterly budget review» [S120]\n"), seeks.Add);
        string? copied = null;
        chat.CopyToClipboard = text => { copied = text; return Task.CompletedTask; };

        await AskAsync(chat, "what about the quarterly budget?");

        var entry = Assert.Single(chat.Entries);
        Assert.Null(entry.Failure);
        var bullet = Assert.Single(entry.Bullets);
        Assert.True(bullet.IsUncited);
        Assert.False(bullet.QuoteVerified);
        var chip = Assert.Single(bullet.Citations);
        Assert.False(chip.IsResolved);
        Assert.Equal("?", chip.Display);
        Assert.Equal("The model cited a part it was not shown.", chip.Detail);
        chip.SeekCommand.Execute(null);
        Assert.Empty(seeks);
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.Contains("[unverified]", copied, StringComparison.Ordinal);
        Assert.Contains("the model cited a part it was not shown", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("19:50", copied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFinalSummaryWithOneBroadenedCitationKeepsTheAnswerAndMarksThatCitation()
    {
        var (chat, _) = SectionChat((request, _, _) => Task.FromResult(
            request.SummaryStage == SummaryStage.Section
                ? $"- Section: a supported note [{request.Evidence[0].CitationId}]\n"
                : $"- Broad: an overly broad reference [S1-S120]\n- Kept: a supported point [{request.Evidence[0].CitationId}]\n"));

        await AskAsync(chat, "Summarize the video");

        var entry = Assert.Single(chat.Entries);
        Assert.Null(entry.Failure);
        Assert.True(entry.IsDone);
        Assert.True(entry.CanCopy);
        Assert.Equal(2, entry.Bullets.Count);
        Assert.True(entry.Bullets[0].IsUncited);
        Assert.Equal("?", Assert.Single(entry.Bullets[0].Citations).Display);
        Assert.False(entry.Bullets[1].IsUncited);
        Assert.True(Assert.Single(entry.Bullets[1].Citations).IsResolved);
    }

    [Fact]
    public async Task ARealAbstentionIsStillAnAbstention()
    {
        // Retrieval came up empty on a specific question, so the app can abstain before loading a model.
        var (chat, provider, _) = Chat();
        await AskAsync(chat, "did they mention reggie?");

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.Abstained);
        Assert.False(entry.HasBullets);
        Assert.Null(entry.Failure);
        Assert.Null(entry.RoutingNotice);
        Assert.Equal(0, provider.Created);
    }

    [Fact]
    public async Task AShortRecordingKeepsItsEngineAcrossTheModeFlip()
    {
        // Unlike thinking, the mode is a per-request fact, not a child-process argument: on a
        // recording whose prompt fits the retrieval-tier context either way, flipping the toggle
        // changes the next request and keeps the engine that is already loaded.
        var (chat, provider, _) = Chat();

        await AskAsync(chat, "what about the axolotl?");
        Assert.Equal(1, provider.Created);
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);

        provider.ModePreference = AskModePreference.WholeTranscript;
        await AskAsync(chat, "give me a summary");
        Assert.Equal(1, provider.Created);
        Assert.Equal(AnswerMode.WholeTranscript, provider.LastCreated!.LastRequest!.Mode);

        provider.ModePreference = AskModePreference.Retrieval;
        await AskAsync(chat, "and the budget?");
        Assert.Equal(1, provider.Created);
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);
    }

    [Fact]
    public async Task ALongRecordingRebuildsTheEngineWhenTheContextItNeedsChanges()
    {
        // The whole-transcript prompt on a long recording outgrows the retrieval-tier context,
        // so entering the mode rebuilds the engine sized to the recording — and leaving it
        // rebuilds again at the floor, because a whole-transcript KV cache kept past its ask is
        // memory held for nothing.
        var segments = new List<TranscriptSegment>();
        for (var i = 0; i < 100; i++)
        {
            segments.Add(new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(i * 10),
                End = TimeSpan.FromSeconds((i * 10) + 10),
                Text = $"filler segment {i} " + new string('x', 480),
            });
        }

        var job = new JobViewModel("/tmp/long.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                SourceName = job.Path,
                AudioDuration = TimeSpan.FromSeconds(1_000),
                Segments = segments,
            },
        });

        var (chat, provider, _) = Chat(job);
        provider.ModePreference = AskModePreference.WholeTranscript;

        await AskAsync(chat, "give me a summary");
        Assert.Equal(1, provider.Created);
        Assert.True(
            provider.LastContextTokens > AnswerContextBudget.Minimum,
            "the whole-transcript prompt was meant to outgrow the retrieval-tier context");

        // The same mode over the same recording needs the same context: no rebuild.
        await AskAsync(chat, "main topics?");
        Assert.Equal(1, provider.Created);

        provider.ModePreference = AskModePreference.Retrieval;
        await AskAsync(chat, "what about filler segment three?");
        Assert.Equal(2, provider.Created);
        Assert.Equal(
            AnswerContextBudget.Minimum, provider.LastContextTokens);
    }

    [Fact]
    public async Task FollowUpsUseGroundedContextUntilTheRecordingChanges()
    {
        const string first = "Who approved the budget?";
        const string stopped = "Can you explain the budget?";
        const string followUp = "What else did she say?";
        const string namedQuestion = "What did Maria say about pricing?";
        const string quotedQuestion = "Who announced lower pricing?";
        const string namedQuotedQuestion = "What did Maria say about lower pricing?";
        const string offTopic = "When is the cutover?";
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new SectionAnswerProvider(async (request, _, ct) =>
        {
            if (request.Question == stopped)
            {
                stopping.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            if (request.Question == offTopic)
            {
                return "The cutover is next month [?]";
            }

            if (request.Question is quotedQuestion or namedQuotedQuestion)
            {
                return "Maria said «I announced lower pricing» [S3-S4]";
            }

            var source = request.Question == followUp
                ? request.Evidence.First(window => window.FirstSegment == 3)
                : request.Evidence[0];
            var answer = source.FirstSegment == 1 ? "Maria approved the budget." : "Maria announced lower pricing.";
            return $"{answer} [{source.CitationId}]\n"
                + $"- Incorrect citation [{source.CitationId}, S99]\n"
                + $"- Unchecked detail [{source.CitationId}, ?]\n"
                + $"- 「架空の発言」 [{source.CitationId}]\n"
                + $"- 『未验证的引语』 [{source.CitationId}]";
        });
        var chat = new AskChatViewModel(provider, null, null, null);
        var document = new TranscriptDocument
        {
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "Maria approved the budget.", Speaker = "Maria" },
                new() { Start = TimeSpan.FromMinutes(10), End = TimeSpan.FromMinutes(11), Text = "June storms caused flooding on Oak Street.", Speaker = "Bob" },
                new() { Start = TimeSpan.FromMinutes(15), End = TimeSpan.FromSeconds(930), Text = "I announced lower pricing.", Speaker = "Maria" },
                new() { Start = TimeSpan.FromSeconds(930), End = TimeSpan.FromMinutes(16), Text = "Bob went home.", Speaker = "Bob" },
                new() { Start = TimeSpan.FromMinutes(21), End = TimeSpan.FromMinutes(22), Text = "The cutover is next month.", Speaker = "Bob" },
            ],
            AudioDuration = TimeSpan.FromMinutes(22),
        };
        chat.SetRecording(Recording("/tmp/a.wav"));

        await AskAsync(chat, first);
        Assert.Single(chat.Entries);
        Assert.Equal("S1", Assert.Single(Assert.Single(provider.Requests).Evidence).CitationId);

        // Neither an unanswered new subject nor stopping a request replaces the prior answer.
        await AskAsync(chat, "What did she say about Jupiter?");
        Assert.True(chat.Entries[^1].Abstained);
        Assert.Single(provider.Requests);
        chat.QuestionText = stopped;
        var pending = chat.AskCommand.ExecuteAsync(null);
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        chat.StopCommand.Execute(null);
        await pending;
        Assert.Equal("Stopped.", chat.Entries[^1].Failure);

        await AskAsync(chat, followUp);
        var continued = provider.Requests[^1];
        Assert.Equal(first, continued.PreviousTurn?.Question);
        Assert.Equal("Maria approved the budget.", continued.PreviousTurn?.Answer);
        Assert.Equal("Maria", continued.PreviousTurn?.Speaker);
        Assert.Equal(["S1", "S3"], continued.Evidence.Select(window => window.CitationId));
        var (instruction, prompt) = AnswerPromptBuilder.BuildMessages(continued);
        Assert.Contains("only to resolve references", instruction, StringComparison.Ordinal);
        Assert.Contains("Earlier answer: Maria approved the budget.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("S99", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Incorrect citation", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Unchecked detail", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("架空の発言", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("未验证的引语", prompt, StringComparison.Ordinal);

        await AskAsync(chat, "And what did she add?");
        Assert.Equal(followUp, provider.Requests[^1].PreviousTurn?.Question);
        Assert.Equal(["S1", "S3"], provider.Requests[^1].Evidence.Select(window => window.CitationId));

        // A pronoun can refer to Maria while a newly named topic supplies its own evidence.
        await AskAsync(chat, "What did she say about pricing?");
        Assert.NotNull(provider.Requests[^1].PreviousTurn);
        Assert.Equal("S3-S4", Assert.Single(provider.Requests[^1].Evidence).CitationId);
        Assert.Empty(provider.Requests[^1].PreviousTurn!.Answer);

        await AskAsync(chat, "And what did they say about pricing?");
        Assert.Null(provider.Requests[^1].PreviousTurn);
        Assert.Equal("S3-S4", Assert.Single(provider.Requests[^1].Evidence).CitationId);

        // Even two queue rows backed by the same document are separate conversations.
        chat.SetRecording(Recording("/tmp/b.wav"));
        Assert.Empty(chat.Entries);
        var requestsBefore = provider.Requests.Count;
        await AskAsync(chat, followUp);
        Assert.True(chat.Entries[^1].Abstained);
        Assert.Equal(requestsBefore, provider.Requests.Count);

        // Two real speakers have the same display name. A citation spanning both cannot
        // establish one speaker or justify following either voice through the recording.
        await AskAsync(chat, "What did they say about pricing?");
        await AskAsync(chat, followUp);
        Assert.Null(provider.Requests[^1].PreviousTurn!.Speaker);
        Assert.Equal("S3-S4", Assert.Single(provider.Requests[^1].Evidence).CitationId);

        // The quote identifies Maria even though both display names are Maria and the citation
        // spans both original voices. Keep that citation and include new speech by the same voice.
        await AskAsync(chat, quotedQuestion);
        await AskAsync(chat, followUp);
        Assert.Equal("Maria", provider.Requests[^1].PreviousTurn!.Speaker);
        Assert.Equal(["S1", "S3-S4"], provider.Requests[^1].Evidence.Select(window => window.CitationId));
        Assert.Contains("I announced lower pricing", provider.Requests[^1].PreviousTurn!.Answer, StringComparison.Ordinal);

        // The explicitly requested original label can also be corroborated by a checked
        // quotation in a mixed citation or by a singly attributed paraphrase.
        await AskAsync(chat, namedQuotedQuestion);
        await AskAsync(chat, followUp);
        Assert.Equal("Maria", provider.Requests[^1].PreviousTurn!.Speaker);
        Assert.Equal(["S1", "S3-S4"], provider.Requests[^1].Evidence.Select(window => window.CitationId));

        await AskAsync(chat, "What did Maria say about the budget?");
        await AskAsync(chat, followUp);
        Assert.Equal("Maria", provider.Requests[^1].PreviousTurn!.Speaker);
        Assert.Equal("Maria approved the budget.", provider.Requests[^1].PreviousTurn!.Answer);
        Assert.Equal(["S1", "S3"], provider.Requests[^1].Evidence.Select(window => window.CitationId));

        chat.SetRecording(Recording("/tmp/named.wav", renameBob: false));
        await AskAsync(chat, namedQuestion);
        await AskAsync(chat, followUp);
        Assert.Equal("Maria", provider.Requests[^1].PreviousTurn!.Speaker);
        Assert.Equal(["S1", "S3-S4"], provider.Requests[^1].Evidence.Select(window => window.CitationId));

        // A completed answer on a new subject supersedes the old conversation even if its
        // claim was unverified. "Why?" must not return to the earlier pricing answer.
        await AskAsync(chat, offTopic);
        Assert.False(chat.Entries[^1].Abstained);
        Assert.Null(chat.Entries[^1].Failure);
        requestsBefore = provider.Requests.Count;
        await AskAsync(chat, "Why?");
        Assert.True(chat.Entries[^1].Abstained);
        Assert.Equal(requestsBefore, provider.Requests.Count);

        JobViewModel Recording(string path, bool renameBob = true)
        {
            var job = new JobViewModel(path);
            job.Complete(new JobResult
            {
                Job = new TranscriptionJob { InputPath = path },
                State = JobState.Completed,
                Document = document,
            });
            if (renameBob)
            {
                job.Speakers.Single(voice => voice.Label == "Bob").Name = "Maria";
            }

            return job;
        }
    }

    [Fact]
    public async Task FollowUpsDistinguishReportedSpeakersAndCurrentNames()
    {
        const string followUp = "What else did she say?";
        const string named = "What did Maria say about the budget?";
        const string selectionLimit = "What did they say about the oversized proposal?";
        const string contradiction = "Why did she present the plans?";
        const string summary = "Give me a summary";
        var document = new TranscriptDocument
        {
            AudioDuration = TimeSpan.FromMinutes(31),
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Speaker = "Bob", Text = "Maria told me she approved the budget." },
                new() { Start = TimeSpan.FromMinutes(10), End = TimeSpan.FromMinutes(11), Speaker = "Maria", Text = "I documented the cutover." },
                new() { Start = TimeSpan.FromMinutes(20), End = TimeSpan.FromMinutes(21), Speaker = "Bob", Text = "I presented the plans." },
                new() { Start = TimeSpan.FromMinutes(30), End = TimeSpan.FromMinutes(31), Text = "An oversized proposal " + new string('x', 25_000) },
            ],
        };
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question switch
        {
            contradiction => "Bob presented the plans. [S3]",
            summary => "The speakers discussed different topics. [S1, S2]\n"
                + "- Budget: Bob reported «Maria told me she approved the budget» [S1]\n"
                + "- Cutover: Maria documented the switch. [S2]",
            _ => "The budget approval was reported [S1].",
        }));
        var chat = new AskChatViewModel(provider, null, null, null);
        chat.SetRecording(Recording("/tmp/reporter.wav"));

        await AskAsync(chat, named);
        Assert.Equal("S1", Assert.Single(provider.Requests[^1].Evidence).CitationId);

        await AskAsync(chat, selectionLimit);
        Assert.Contains("character budget", chat.Entries[^1].Failure, StringComparison.Ordinal);
        Assert.Equal(0, provider.Disposed);
        await AskAsync(chat, "Why?");
        Assert.Equal(named, provider.Requests[^1].PreviousTurn?.Question);
        await CheckFollowUp("Maria", "S1", "S2");
        Assert.Equal(1, provider.Created);
        Assert.Equal("Why?", provider.Requests[^1].PreviousTurn?.Question);

        await AskAsync(chat, "What did Bob say about Maria?");
        await CheckFollowUp("Bob", "S1", "S3");

        await AskAsync(chat, "What did Carol say about the budget?");
        await CheckFollowUp(null, "S1");

        var collision = Recording("/tmp/reporter-aliases.wav");
        Rename(collision, "Bob", "Maria");
        chat.SetRecording(collision);
        await AskAsync(chat, named);
        await CheckFollowUp(null, "S1");

        // Speaker choices shown by the reader take precedence over the old labels, including
        // when the only cited speaker reports the other person's words.
        var swappedNames = document with
        {
            Segments = document.Segments.Select(segment => segment with
            {
                Speaker = segment.Speaker switch { "Bob" => "Maria", "Maria" => "Bob", _ => null },
            }).ToArray(),
        };
        var reassigned = Recording("/tmp/reassigned.wav", swappedNames);
        Rename(reassigned, "Maria", "Alice");
        Rename(reassigned, "Bob", "Maria");
        chat.SetRecording(reassigned);
        await AskAsync(chat, named);
        await CheckFollowUp("Maria", "S1", "S2");

        var absentName = Recording("/tmp/absent-name.wav", swappedNames);
        Rename(absentName, "Maria", "Alice");
        chat.SetRecording(absentName);
        await AskAsync(chat, named);
        await CheckFollowUp(null, "S1");

        chat.SetRecording(Recording("/tmp/discussing-both.wav"));
        await AskAsync(chat, summary);
        Assert.Contains(chat.Entries[^1].Bullets, bullet => bullet.QuoteVerified);
        await CheckFollowUp(null, "S1", "S2");

        await AskAsync(chat, named);
        await AskAsync(chat, "Who approved it?");
        Assert.Null(provider.Requests[^1].PreviousTurn!.Speaker);
        var beforeClarification = provider.Requests.Count;
        await AskAsync(chat, followUp);
        Assert.Equal(beforeClarification, provider.Requests.Count);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);

        await AskAsync(chat, named);
        await AskAsync(chat, contradiction);
        Assert.Contains(provider.Requests[^1].Evidence, window => window.CitationId == "S3");
        await CheckFollowUp("Bob", "S1", "S3");

        async Task CheckFollowUp(string? speaker, params string[] sources)
        {
            await AskAsync(chat, followUp);
            var request = provider.Requests[^1];
            Assert.Equal(followUp, request.Question);
            Assert.Equal(speaker, request.PreviousTurn!.Speaker);
            Assert.Equal(sources, request.Evidence.Select(window => window.CitationId));
        }

        static void Rename(JobViewModel job, string label, string name) =>
            job.Speakers.Single(voice => voice.Label == label).Name = name;

        JobViewModel Recording(string path, TranscriptDocument? source = null)
        {
            var job = new JobViewModel(path);
            job.Complete(new JobResult
            {
                Job = new TranscriptionJob { InputPath = path },
                State = JobState.Completed,
                Document = source ?? document,
            });
            return job;
        }
    }

    [Theory]
    [InlineData("S1, S2", "S1-S2", "Maria")]
    [InlineData("S2, S1", "S1-S2", "Maria")]
    [InlineData("S1-S2, S2-S3", "S1-S3", "Maria")]
    [InlineData("S1-S2", "S1, S2", "Maria")]
    [InlineData("S1-S3", "S2", "Maria")]
    [InlineData("S1, S3", "S1-S3", "Bob")]
    [InlineData("S1, S3", "S1-S3", "Bob", true)]
    [InlineData("S1", "S4", "Bob")]
    [InlineData("S1", "S1-S3", "Maria", true, "Maria", "Maria")]
    [InlineData("S1, S3", "S1-S3", "Maria", true, "Maria", "Maria")]
    [InlineData("S1", "S1-S3", "Maria", true, "Bob", "Maria")]
    public async Task SpeakerContinuationRequiresCoverageOfTheEarlierCitations(
        string first, string second, string expectedSpeaker, bool silentMiddle = false,
        string firstSpeaker = "Bob", string thirdSpeaker = "Bob")
    {
        const string followUp = "What else did she say?";
        var compoundEvidence = silentMiddle || first == "S1, S3" || second == "S4";
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question switch
        {
            "Why?" => $"The report explained the reasons.{(second == "S4" ? " «We needed budget provisions»" : "")} [{second}]",
            followUp => $"There was another remark. [{request.Evidence[^1].CitationId}]",
            _ => $"Maria approved the budget.{(compoundEvidence ? " «The report covered it.»" : "")} [{first}]",
        }));
        var chat = new AskChatViewModel(provider, null, null, null);
        var job = new JobViewModel("/tmp/report-ranges.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                AudioDuration = TimeSpan.FromMinutes(21),
                Segments =
                [
                    Segment(0, firstSpeaker, (firstSpeaker == "Bob" ? "Maria told me she approved the budget." : "I approved the budget.")
                        + (compoundEvidence ? " The report covered it." : "")),
                    Segment(compoundEvidence ? 10 : 60, "Bob", silentMiddle ? "" : "The budget staffing needs would be covered."),
                    Segment(compoundEvidence ? 20 : 120, thirdSpeaker,
                        (thirdSpeaker == "Bob" ? "She also reserved budget funds for procurement." : "I reserved budget funds for procurement.")
                        + (compoundEvidence ? " The report covered it." : "")),
                    Segment(second == "S4" ? 30 : 180, "Bob", "We needed budget provisions for next quarter."),
                    Segment(600, "Maria", "I documented the cutover."),
                    Segment(1200, "Bob", "I presented the plans."),
                ],
            },
        });
        chat.SetRecording(job);
        await AskAsync(chat, "What did Maria say about the budget?");
        await AskAsync(chat, "Why?");
        await AskAsync(chat, followUp);
        Assert.Null(chat.Entries[^1].Failure);
        var request = provider.Requests[^1];
        Assert.Equal(followUp, request.Question);
        Assert.Equal("Why?", request.PreviousTurn!.Question);
        Assert.True(request.PreviousTurn.Speaker == expectedSpeaker,
            $"Expected {expectedSpeaker} for [{first}] followed by [{second}], received {request.PreviousTurn.Speaker}.");
        Assert.Contains(request.Evidence, window => window.CitationId == (expectedSpeaker == "Maria" ? "S5" : "S6"));
        Assert.DoesNotContain(request.Evidence, window => window.CitationId == (expectedSpeaker == "Maria" ? "S6" : "S5"));

        static TranscriptSegment Segment(int from, string speaker, string text) => new()
        {
            Start = TimeSpan.FromSeconds(from),
            End = TimeSpan.FromSeconds(from + 8),
            Speaker = speaker,
            Text = text,
        };
    }

    [Theory]
    [InlineData("S3-S4", null, null)]
    [InlineData("S3, S4", null, null)]
    [InlineData("S1, S4", null, null)]
    [InlineData("S5", null, null)]
    [InlineData("S1, S2", null, "Maria")]
    [InlineData("S1-S4", "I approved the budget", "Maria")]
    [InlineData("S1, S2, S4", "I approved the budget", null)]
    [InlineData("S1, S2-S3", "I approved the budget", "Maria")]
    [InlineData("S1, S4", "Maria told me she approved the budget", null)]
    [InlineData("S1, S5", "Maria told me she approved the budget", null)]
    [InlineData("S1, S3", "Maria told me she approved the budget", "Bob")]
    public async Task FollowUpsUseOnlySpeakersSupportedByFreshCitations(string cites, string? quotedText, string? speaker)
    {
        const string continuation = "And why were the plans delayed?";
        const string followUp = "What else did she say?";
        var document = SpeakerFixture(
            (0, "Bob", "Maria told me she approved the budget."),
            (60, "Maria", "I approved the budget. The plans are going ahead."),
            (120, "Bob", "We reviewed the plans delay."),
            (180, "Carol", "The carrier postponed the plans."),
            (240, null, "A new schedule for the plans was posted."),
            (600, "Maria", "I documented the cutover."),
            (1200, "Bob", "I published the timeline."));
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question switch
        {
            continuation => $"The discussion addressed the issue{(quotedText is { } quote ? $" «{quote}»" : "")}. [{cites}]",
            followUp => $"They made another remark. [{request.Evidence[^1].CitationId}]",
            _ => "Bob reported Maria's approval. [S1]",
        }));
        var chat = OpenFixture(document, provider);
        await AskAsync(chat, "What did Maria say about the budget?");
        await AskAsync(chat, continuation);
        Assert.Null(chat.Entries[^1].Failure);
        await AskAsync(chat, followUp);
        var next = provider.Requests[^1];
        Assert.Equal(continuation, next.PreviousTurn!.Question);
        Assert.Equal(speaker, next.PreviousTurn.Speaker);
        Assert.Equal(speaker == "Maria", next.Evidence.Any(window => window.CitationId == "S6"));
        Assert.Equal(speaker == "Bob", next.Evidence.Any(window => window.CitationId == "S7"));
    }

    [Theory]
    [InlineData("What else did she say?", true, "S3", "S2")]
    [InlineData("What did she also say?", true, "S3", "S2")]
    [InlineData("Why did she not mention it?", true, "S1", "S2")]
    [InlineData("What did she forget to mention?", true, "S1", "S2")]
    [InlineData("What did she have to say?", true, "S1", "S2")]
    [InlineData("What did she have to add?", true, "S3", "S2")]
    [InlineData("What did she want to explain?", true, "S1", "S2")]
    [InlineData("What did she actually say about the cutover?", true, "S3", "S2")]
    [InlineData("What did her manager say?", true, "S2", "S3")]
    [InlineData("What else did her manager say she should change?", true, "S2", "S3")]
    [InlineData("What else did Bob say she should change?", false, "S2", "S3")]
    public async Task DirectAndPossessiveQuestionsUseTheExpectedSubject(
        string question, bool carryContext, string expectedSource, string excludedSource)
    {
        var document = SpeakerFixture(
            (0, "Maria", "We approved the budget."),
            (600, "Bob", "I'm her manager and asked her to change the plans."),
            (1200, "Maria", "I documented the cutover."));
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            $"They answered the question. [{request.Evidence[^1].CitationId}]"));
        var chat = OpenFixture(document, provider);
        await AskAsync(chat, "What did Maria say about the budget?");
        await AskAsync(chat, question);
        var request = provider.Requests[^1];
        Assert.Equal(question, request.Question);
        Assert.Equal(carryContext ? "Maria" : null, request.PreviousTurn?.Speaker);
        Assert.Contains(request.Evidence, window => window.CitationId == expectedSource);
        Assert.DoesNotContain(request.Evidence, window => window.CitationId == excludedSource);
    }

    private static TranscriptDocument SpeakerFixture(params (int Start, string? Speaker, string Speech)[] segments) =>
        new()
        {
            AudioDuration = TimeSpan.FromSeconds(segments[^1].Start + 10),
            Segments = segments.Select(segment => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(segment.Start),
                End = TimeSpan.FromSeconds(segment.Start + 8),
                Speaker = segment.Speaker,
                Text = segment.Speech,
            }).ToArray(),
        };

    private static AskChatViewModel OpenFixture(TranscriptDocument document, IAnswerEngineProvider provider)
    {
        var job = new JobViewModel("/tmp/speaker-follow-ups.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = document,
        });
        var chat = new AskChatViewModel(provider, null, null, null);
        chat.SetRecording(job);
        return chat;
    }

    [Theory]
    [InlineData("What did her manager say?", "S1-S2", "Bob", "S5", "S4")]
    [InlineData("What did her manager say?", "S1,S2", null, "S1", "S5", "S2, S1")]
    [InlineData("What did she actually say about the cutover?", "S3", "Maria", "S4", "S5")]
    [InlineData("What did Maria try to explain about the cutover?", "S3", "Maria", "S4", "S5")]
    [InlineData("What happened with the tooling rollout?", "S5-S6", null, "S5-S6", "S4")]
    public async Task FollowUpsCarryOnlyTheCurrentSubjectAcrossTopicChanges(
        string nextQuestion, string middleSource, string? nextSpeaker, string included, string excluded,
        string managerSources = "S2")
    {
        const string first = "What did Maria say about the budget?";
        const string manager = "What did her manager say?";
        const string topical = "What did she actually say about the cutover?";
        const string namedTopical = "What did Maria try to explain about the cutover?";
        const string unrelated = "What happened with the tooling rollout?";
        const string followUp = "What else did she say?";
        var document = SpeakerFixture(
            (0, "Maria", "We approved the budget."),
            (10, "Bob", "I'm her manager. I asked Maria to change the timeline."),
            (600, "Bob", "Maria told me the cutover is Tuesday."),
            (1200, "Maria", "I met with the project leads."),
            (1800, "Bob", "The tooling rollout was paused."),
            (1810, "Carol", "The tooling rollout resumed Friday."));

        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question switch
        {
            manager => $"Bob said «I asked Maria to change the timeline» [{managerSources}].",
            topical or namedTopical => "Bob reported that Maria scheduled the cutover for Tuesday [S3].",
            unrelated => "The speakers described a pause and a restart [S5-S6].",
            followUp => $"They added another detail. [{request.Evidence[^1].CitationId}]",
            _ => "They discussed approval of the budget and a timeline change. [S1-S2]",
        }));
        // Show both labels independently for the multi-source case so the quote verifies
        // Bob's source while Maria's separately cited source still makes attribution ambiguous.
        var fixture = managerSources == "S2, S1"
            ? document with
            {
                Segments =
                [
                    document.Segments[0],
                    document.Segments[1].Shift(TimeSpan.FromSeconds(50)) with
                    {
                        Text = document.Segments[1].Text + " The budget covers the work.",
                    },
                    .. document.Segments.Skip(2),
                ],
            }
            : document;
        var chat = OpenFixture(fixture, provider);
        await AskAsync(chat, first);
        await AskAsync(chat, nextQuestion);
        var middle = provider.Requests[^1];
        Assert.Equal(middleSource, string.Join(',', middle.Evidence.Select(w => w.CitationId).Order()));
        Assert.Equal(nextQuestion is unrelated or namedTopical ? null : "Maria", middle.PreviousTurn?.Speaker);
        if (nextQuestion == manager)
        {
            Assert.True(chat.Entries[^1].Lead?.QuoteVerified);
        }

        await AskAsync(chat, followUp);
        var next = provider.Requests[^1];
        Assert.Equal(followUp, next.Question);
        Assert.Equal(nextQuestion, next.PreviousTurn!.Question);
        Assert.Equal(nextSpeaker, next.PreviousTurn.Speaker);
        Assert.Contains(next.Evidence, window => window.CitationId == included);
        Assert.DoesNotContain(next.Evidence, window => window.CitationId == excluded);
    }

    [Fact]
    public async Task OverLimitFollowUpsKeepTheirPreviousContext()
    {
        const string summary = "The team postponed the launch.";
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            request.Question == "Why?" ? "Staffing was limited [S1]." : summary + " [S1-S9]"));
        var chat = new AskChatViewModel(provider, null, null, null);
        var job = new JobViewModel("/tmp/wide-citation.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                AudioDuration = TimeSpan.FromMinutes(91),
                Segments = Enumerable.Range(1, 9).Select(i => new TranscriptSegment
                {
                    Start = TimeSpan.FromMinutes(10 * i),
                    End = TimeSpan.FromMinutes(10 * i) + TimeSpan.FromSeconds(20),
                    Text = i == 1 ? "Staffing was limited." : "They discussed the launch timeline.",
                }).ToArray(),
            },
        });
        chat.SetRecording(job);
        await AskAsync(chat, "Give me a summary");
        Assert.Equal(9, provider.Requests[^1].Evidence.Count);
        await AskAsync(chat, "Why?");
        Assert.Null(chat.Entries[^1].Failure);
        Assert.Equal(Enumerable.Range(1, 8), provider.Requests[^1].Evidence.Select(window => window.FirstSegment));
        Assert.Empty(provider.Requests[^1].PreviousTurn!.Answer);
        Assert.DoesNotContain(summary, AnswerPromptBuilder.BuildMessages(provider.Requests[^1]).UserContent,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "a67b63725a5e")]
    [InlineData(true, "d787c4525065")]
    public async Task CopyLeadsWithTheMarkerAndCarriesTimestampsAndBothProvenances(
        bool separateEvidence, string fingerprint)
    {
        var (chat, _, _) = Chat(Transcribed(separateEvidence: separateEvidence));
        string? copied = null;
        chat.CopyToClipboard = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await AskAsync(chat, "what did maria present?");
        var entry = Assert.Single(chat.Entries);

        Assert.True(entry.CanCopy);
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.NotNull(copied);

        // The marker line first, before anything a reader might quote (decision 5).
        Assert.StartsWith("Generated by a language model, not transcribed speech.", copied, StringComparison.Ordinal);

        // Plain timestamps, never clickable references: an email carries neither the app nor
        // the audio.
        Assert.Contains("[0", copied, StringComparison.Ordinal);

        // Both models: the one that generated and the one that transcribed, and the source.
        Assert.Contains("fake-answer-model", copied, StringComparison.Ordinal);
        Assert.Contains("parakeet-tdt-0.6b-v3-q8_0", copied, StringComparison.Ordinal);
        Assert.Contains("/tmp/a.wav", copied, StringComparison.Ordinal);

        // And the transcript pin (decision 5): the segmentation the timestamps resolve against,
        // as segment count and hash prefix — the source name and ASR model alone cannot say
        // which segmentation, and a re-transcription moves every id while looking fine.
        Assert.Contains($"(3 segments, sha256 {fingerprint}…)", copied, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "cited part contains no transcript text")]
    [InlineData(true, "cited part extends past the end of the recording")]
    public async Task FailedCitationWarningsSurviveCopyOnBothLeadsAndBulletsAlongsideValidCitations(
        bool pastDuration, string caveat)
    {
        // An empty middle English segment is retained by the translation contract. These
        // windows expose each label to isolate the silence and duration checks.
        var document = new TranscriptDocument
        {
            SourceName = "/tmp/translated.wav", TranslatedTo = "en",
            TranslationModelId = "translator", AudioDuration = TimeSpan.FromSeconds(pastDuration ? 15 : 30),
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "The budget was approved." },
                new() { Start = TimeSpan.FromSeconds(10), End = TimeSpan.FromSeconds(20), Text = pastDuration ? "Another claim." : string.Empty },
                new() { Start = TimeSpan.FromSeconds(20), End = TimeSpan.FromSeconds(30), Text = "They agreed to meet again." },
            ],
        };
        var shown = Enumerable.Range(1, 3).Select(id => TranscriptWindowBuilder.FromRun(document, id, id)).ToArray();
        var answer = AnswerParser.Parse(
            "They ruled out one option: shipping Friday. [S1, S2, S99, ?]\n"
            + "- Detail: A supporting claim [S1, S2, S99] with an unsupported part [?]\n"
            + "- A wholly unsupported claim [?]", allowLead: true);
        var validation = CitationValidator.Validate(answer, document, shownEvidence: shown);
        var failed = validation.Bullets[0].Citations[1];
        Assert.True(failed.Check.Resolves);
        Assert.True(failed.Check.ShownToModel);
        Assert.Null(failed.Check.QuoteMatches);
        Assert.Equal(pastDuration, failed.Check.NonEmpty);
        Assert.Equal(!pastDuration, failed.Check.WithinDuration);
        string? copied = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copied = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, validation, shown, document, _ => { });

        await entry.CopyCommand.ExecuteAsync(null);

        Assert.NotNull(copied);
        foreach (var claim in new[] { "They ruled out one option: shipping Friday.", "A supporting claim" })
        {
            var line = Assert.Single(copied.Split('\n'), line => line.Contains(claim, StringComparison.Ordinal));
            Assert.Contains("[" + caveat + "]", line, StringComparison.Ordinal);
            Assert.Contains("[a citation could not be resolved]", line, StringComparison.Ordinal);
            Assert.Contains("[the model marked part of this claim as unsupported]", line, StringComparison.Ordinal);
            Assert.Contains("00:00–00:10", line, StringComparison.Ordinal);
        }
        var uncitedLine = Assert.Single(copied.Split('\n'), line => line.Contains("A wholly unsupported claim", StringComparison.Ordinal));
        Assert.Contains(ChatEntryViewModel.UncitedNotice, uncitedLine, StringComparison.Ordinal);
        Assert.DoesNotContain("the model marked part of this claim as unsupported", uncitedLine, StringComparison.Ordinal);
        Assert.DoesNotContain(pastDuration ? "contains no transcript text" : "extends past the end", copied, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePanelSaysWhichPrerequisiteIsMissing()
    {
        // Engine first: a person who cannot ask at all should not first be sent to transcribe.
        var noEngine = new AskChatViewModel(
            new FakeAnswerEngineProvider(whyNot: "no engine here"), null, null, null);
        noEngine.SetRecording(Transcribed());
        Assert.Equal("no engine here", noEngine.PanelNotice);
        Assert.False(noEngine.IsPanelEnabled);

        // Two different nothings, said differently. With no recording chosen at all there is no
        // "this recording" to be sent off and transcribe, so the panel says to choose one — the
        // same distinction AskViewModel.TranscriptNotice draws for the tab's other half.
        var noRecording = new AskChatViewModel(new FakeAnswerEngineProvider(), null, null, null);
        Assert.Contains("Open Recordings", noRecording.PanelNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("this recording first", noRecording.PanelNotice, StringComparison.Ordinal);
        Assert.False(noRecording.IsPanelEnabled);

        // And it survives the selection being cleared, which is how a person gets back here.
        noRecording.SetRecording(Transcribed());
        noRecording.SetRecording(null);
        Assert.Contains("Open Recordings", noRecording.PanelNotice, StringComparison.Ordinal);

        var noTranscript = new AskChatViewModel(new FakeAnswerEngineProvider(), null, null, null);
        noTranscript.SetRecording(new JobViewModel("/tmp/raw.wav"));
        Assert.Contains("Transcribe", noTranscript.PanelNotice, StringComparison.Ordinal);

        var ready = new AskChatViewModel(new FakeAnswerEngineProvider(), null, null, null);
        ready.SetRecording(Transcribed());
        Assert.Null(ready.PanelNotice);
        Assert.True(ready.IsPanelEnabled);
    }

    [Fact]
    public async Task AnAnswerOfNothingIsAFailureNotAnAbstention()
    {
        // "The recording doesn't answer that." is a definite negative claim; a model that
        // produced no output has made no claim at all, and rendering its silence as the
        // abstention sentence fabricates one.
        var (chat, _, _) = Chat(options: new FakeAnswerOptions { ProduceNothing = true });

        await AskAsync(chat, "what about the axolotl?");

        var entry = Assert.Single(chat.Entries);
        Assert.False(entry.Abstained);
        Assert.NotNull(entry.Failure);
        Assert.Contains("no answer", entry.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordingSwitchDuringTheModelLoadDoesNotPoisonTheIndex()
    {
        // The cold load is a seconds-to-minutes await, and the recordings drawer is not gated on
        // IsAsking: a switch during it used to let the in-flight ask refill the retrieval fields
        // from the old document, so every later answer retrieved from the wrong transcript.
        var gate = new TaskCompletionSource();
        var (chat, _, _) = Chat(options: new FakeAnswerOptions { LoadGate = gate.Task });

        chat.QuestionText = "what about the axolotl?";
        var asking = chat.AskCommand.ExecuteAsync(null);
        Assert.True(chat.IsAsking);

        var other = new JobViewModel("/tmp/b.wav");
        other.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = "/tmp/b.wav" },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                SourceName = "/tmp/b.wav",
                Segments =
                [
                    new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the salamander fund was approved unanimously" },
                ],
            },
        });
        chat.SetRecording(other);
        gate.SetResult();
        await asking;

        // The in-flight ask died with the document it was built over — the cleared conversation
        // stays cleared — and the next ask retrieves from the new recording's own index: a
        // question only the new transcript can match comes back cited, not abstained.
        Assert.Empty(chat.Entries);
        await AskAsync(chat, "what happened to the salamander fund?");
        var entry = Assert.Single(chat.Entries);
        Assert.False(entry.Abstained);
        var quoted = entry.Bullets.First(b => b.Quote is not null).Quote!;
        Assert.Contains("salamander", quoted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskingWhileTheTranscriptionModelIsLoadingRefusesTheSameWay()
    {
        // IsRunning is set only after the load await returns, so the residency probe alone reads
        // false for the whole stretch a large model spends loading — the session's busy flag is
        // the half of the probe that covers it, and this drives that stretch for real.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new ObservedTranscriptionEngine
        {
            BeforeLoadAsync = ct =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(ct);
            },
        };
        await using var session = new ModelSession(new ShutdownTests.OrderRecordingProvider(engine));
        var loading = session.LoadAsync(new EngineSelection { Model = ModelCatalog.Default.Recommended });
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.True(session.IsBusy);
            Assert.False(loading.IsCompleted);

            var (chat, provider, _) = Chat(session: session);
            chat.QuestionText = "anything?";
            await chat.AskCommand.ExecuteAsync(null).WaitAsync(timeout);

            Assert.Empty(chat.Entries);
            Assert.Equal(0, provider.Created);
            Assert.Contains("transcription", chat.ResidencyNotice, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            release.TrySetResult();
            await loading.WaitAsync(timeout);
        }
    }

    [Fact]
    public void ACitedQuoteFailsLoudlyButAnUncheckedQuoteIsNotAccusedOfFailing()
    {
        // The [?]-with-quote bullet the real 9B produced: the quote was never checked against
        // anything, and the caveat has to say so rather than claim it was searched for and
        // missing — that claim is reserved for a quote a resolved span really failed to hold.
        var transcript = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved" },
            ],
        };

        var unanchored = AnswerParser.Parse("- Something ungrounded «the budget was approved» [?]\n");
        var unanchoredBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(unanchored, transcript).Bullets[0], _ => { });
        Assert.False(unanchoredBullet.QuoteChecked);
        Assert.NotNull(unanchoredBullet.QuoteCaveat);
        Assert.Contains("not checked", unanchoredBullet.QuoteCaveat, StringComparison.Ordinal);

        var wrongQuote = AnswerParser.Parse("- A wrong quote «entirely different words» [S1]\n");
        var wrongQuoteBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(wrongQuote, transcript).Bullets[0], _ => { });
        Assert.True(wrongQuoteBullet.QuoteChecked);
        Assert.False(wrongQuoteBullet.QuoteVerified);

        // And it says *at the time cited*, not *in the transcript*: the check runs against the
        // span the citation names, and the words are often really in the recording seconds away
        // — a real bullet quoted "Just Ship It mentality" from 09:57 under a citation covering
        // 10:00 onwards (2026-08-25). Calling that absent from the transcript is a claim about
        // the recording that this check never made.
        Assert.Contains("at the time cited", wrongQuoteBullet.QuoteCaveat, StringComparison.Ordinal);
        Assert.DoesNotContain("transcript", wrongQuoteBullet.QuoteCaveat, StringComparison.Ordinal);

        // A failed primary quote keeps that specific warning even when another quoted span was
        // never checked at all. One caveat must not overwrite the other.
        var wrongAndUnchecked = AnswerParser.Parse(
            "- A wrong quote «entirely different words» and another “impostor” [S1]\n");
        var wrongAndUncheckedBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(wrongAndUnchecked, transcript).Bullets[0], _ => { });
        Assert.True(wrongAndUncheckedBullet.HasUncheckedQuotedText);
        Assert.Contains("at the time cited", wrongAndUncheckedBullet.QuoteCaveat, StringComparison.Ordinal);
        Assert.Contains("other ordinary quoted words could not be verified", wrongAndUncheckedBullet.QuoteCaveat, StringComparison.Ordinal);
    }

    [Fact]
    public void OrdinaryQuotesMatchedInTheCitedWordsDoNotClaimVerbatimVerification()
    {
        var transcript = new TranscriptDocument
        {
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved" }],
        };

        var straight = AnswerParser.Parse("- They said \"the budget was approved\" plainly [S1]\n");
        var bullet = new AnswerBulletViewModel(
            CitationValidator.Validate(straight, transcript).Bullets[0], _ => { });

        Assert.Null(bullet.Quote);
        Assert.False(bullet.HasUncheckedQuotedText);
        Assert.False(bullet.QuoteVerified);
        Assert.Null(bullet.QuoteCaveat);

        // A bullet with no quotation of any kind says nothing — the caveat is for quoted words,
        // not for every uncited sentence.
        var plain = AnswerParser.Parse("- They approved the budget [S1]\n");
        var plainBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(plain, transcript).Bullets[0], _ => { });
        Assert.False(plainBullet.HasUncheckedQuotedText);
        Assert.Null(plainBullet.QuoteCaveat);

        // And a bullet that used the convention is checked as before, not merely reported on.
        var proper = AnswerParser.Parse("- They said «the budget was approved» [S1]\n");
        var properBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(proper, transcript).Bullets[0], _ => { });
        Assert.False(properBullet.HasUncheckedQuotedText);
        Assert.True(properBullet.QuoteVerified);
        Assert.Null(properBullet.QuoteCaveat);

        // Only the first guillemet span is checked. A later one is deliberately re-marked as
        // ordinary quoted prose and must retain an explicit unchecked warning beside the verified
        // primary quote. A label and the extra whitespace after it must leave both checks intact.
        var mixed = AnswerParser.Parse(
            "- Topic:   One «the budget was approved» and another “impostor” beside it [S1]\n");
        var mixedBullet = new AnswerBulletViewModel(
            CitationValidator.Validate(mixed, transcript).Bullets[0], _ => { });
        Assert.Equal("Topic", mixedBullet.Label);
        Assert.StartsWith("One ", mixedBullet.Text, StringComparison.Ordinal);
        Assert.True(mixedBullet.QuoteVerified);
        Assert.True(mixedBullet.HasUncheckedQuotedText);
        Assert.Equal("other ordinary quoted words could not be verified", mixedBullet.QuoteCaveat);
    }

    [Fact]
    public async Task TheUncheckedQuoteCaveatTravelsIntoTheEmail()
    {
        // A claim must not read more confident away from the application than inside it, and an
        // email carries no tooltip.
        var chat = OpenFixture(GroundingTranscript("Maria presented the axolotl project."),
            new SectionAnswerProvider((_, _, _) => Task.FromResult("Maria presented \"the bottlenose project\" [S1]")));

        string? copied = null;
        chat.CopyToClipboard = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await AskAsync(chat, "what did maria present about the axolotl?");
        var entry = Assert.Single(chat.Entries);
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.NotNull(copied);
        Assert.Contains("[the ordinary quoted words could not be verified]", copied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondUncheckedQuoteCaveatTravelsBesideAVerifiedQuoteIntoTheEmail()
    {
        var transcript = new TranscriptDocument
        {
            SourceName = "meeting.wav",
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment
            {
                Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "real quote",
            }],
        };
        string? copied = null;
        var entry = new ChatEntryViewModel("q", text =>
        {
            copied = text;
            return Task.CompletedTask;
        });
        var answer = AnswerParser.Parse(
            "- One «real quote» and another “body impostor” beside it [S1]\n"
            + "- “label impostor”:   One «real quote» [S1]\n"
            + "- 『別の発言』:   One «real quote» [S1]\n");

        entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript, _ => { });
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Equal("“label impostor”", entry.Bullets[1].Label);
        Assert.Equal("『別の発言』", entry.Bullets[2].Label);
        Assert.All(entry.Bullets, bullet =>
        {
            Assert.True(bullet.QuoteVerified);
            Assert.Equal("other ordinary quoted words could not be verified", bullet.QuoteCaveat);
        });
        Assert.NotNull(copied);
        foreach (var quote in new[] { "“body impostor”", "“label impostor”", "『別の発言』" })
        {
            var line = Assert.Single(copied.Split('\n'), line => line.Contains(quote, StringComparison.Ordinal));
            Assert.Contains("[other ordinary quoted words could not be verified]", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheUncheckableQuoteCaveatTravelsIntoTheEmailToo()
    {
        // The third of the panel's three quote states — a «quote» whose only citation is [?],
        // so there was no span to check it against — showed its caveat on screen and dropped it
        // from the copy until 2026-08-30, letting the same sentence read more confident away
        // from the application than inside it. The shape is real 9B output, not a hypothetical.
        var transcript = new TranscriptDocument
        {
            SourceName = "meeting.wav",
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved" }],
        };

        string? copied = null;
        var entry = new ChatEntryViewModel("q", text =>
        {
            copied = text;
            return Task.CompletedTask;
        });

        var answer = AnswerParser.Parse("- Something ungrounded «the budget was approved» [?]\n");
        entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript, _ => { });
        entry.CopyCommand.Execute(null);

        Assert.NotNull(copied);
        Assert.Contains("[quote not checked: no place in the recording to check it against]", copied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWhoSaidQuestionQuotesSpeechFromTheCitedRange()
    {
        var path = "/tmp/diarised.wav";
        var job = new JobViewModel(path);
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                SourceName = path,
                AudioDuration = TimeSpan.FromSeconds(20),
                Segments =
                [
                    new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved this morning", Speaker = "Maria" },
                    new TranscriptSegment { Start = TimeSpan.FromSeconds(10), End = TimeSpan.FromSeconds(20), Text = "then everyone adjourned for lunch", Speaker = "SPEAKER_01" },
                ],
            },
        });

        var (chat, provider, _) = Chat(job);
        await AskAsync(chat, "who said the budget was approved?");

        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.HasBullets);
        Assert.Contains(entry.Bullets.SelectMany(b => b.Citations), c => c.IsResolved);
        var quoted = Assert.Single(entry.Bullets, bullet => bullet.Quote is not null);
        Assert.Equal("the budget was approved this morning", quoted.Quote);
        Assert.True(quoted.QuoteVerified);
        Assert.Null(quoted.QuoteCaveat);
        Assert.StartsWith("Maria: ", Assert.Single(provider.LastCreated!.LastRequest!.Evidence).Text, StringComparison.Ordinal);

        var rendered = string.Join('\n',
            entry.Bullets.Select(b => b.Text + " " + b.Quote).Append(entry.Lead?.Text ?? string.Empty));
        Assert.DoesNotContain("Maria", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("SPEAKER", rendered, StringComparison.Ordinal);

        job.Speakers.Single(voice => voice.Label == "SPEAKER_01").Name = "Maria";
        var scripted = new SectionAnswerProvider((_, _, _) =>
            Task.FromResult("- A fabricated quote «morning then everyone» [S1-S2]"))
        {
            ModePreference = AskModePreference.Retrieval,
        };
        var renamed = new AskChatViewModel(scripted, null, null, _ => { });
        renamed.SetRecording(job);
        await AskAsync(renamed, "What happened after the budget?");

        var request = Assert.Single(scripted.Requests);
        Assert.All(request.Transcript.Segments, segment => Assert.Equal("Maria", segment.Speaker));
        var fabricated = Assert.Single(Assert.Single(renamed.Entries).Bullets);
        Assert.True(fabricated.QuoteChecked);
        Assert.False(fabricated.QuoteVerified);

        var spoken = job.Document!;
        const string cleanedText = "the budget was cancelled this morning";
        var tidied = spoken with
        {
            TidyModelId = "test-tidier",
            Segments =
            [
                spoken.Segments[0] with
                {
                    Text = cleanedText,
                    Words = cleanedText.Split(' ').Select(word => new TranscriptWord
                    {
                        Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = word,
                        ReplacedFrom = word == "cancelled" ? "approved" : null,
                    }).ToArray(),
                },
                spoken.Segments[1],
            ],
        };
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = path },
            State = JobState.Completed,
            Document = spoken,
            TidiedDocument = tidied,
        });
        job.Speakers.Single(voice => voice.Label == "Maria").Name = "Reader's name";
        var tidyProvider = new SectionAnswerProvider((_, _, _) =>
            Task.FromResult("- They said «cancelled» [S1]"))
        {
            ModePreference = AskModePreference.Retrieval,
        };
        var tidyChat = new AskChatViewModel(tidyProvider, null, null, _ => { });
        tidyChat.SetRecording(job);
        await AskAsync(tidyChat, "What happened to the budget?");
        var tidyRequest = Assert.Single(tidyProvider.Requests);
        Assert.StartsWith("Reader's name: " + cleanedText, Assert.Single(tidyRequest.Evidence).Text, StringComparison.Ordinal);
        Assert.Equal("approved", tidyRequest.Transcript.Segments[0].Words[3].ReplacedFrom);
        var replaced = Assert.Single(Assert.Single(tidyChat.Entries).Bullets);
        Assert.True(replaced.QuoteChecked);
        Assert.False(replaced.QuoteVerified);
        Assert.Equal("quote unverified because transcript cleanup changed the wording", replaced.QuoteCaveat);
    }

    [Fact]
    public async Task AFailedEngineIsDroppedSoTheNextQuestionStartsFresh()
    {
        var (chat, provider, _) = Chat(options: new FakeAnswerOptions { FailAfterChunks = 0 });

        await AskAsync(chat, "what about the axolotl?");

        var entry = Assert.Single(chat.Entries);
        Assert.NotNull(entry.Failure);
        Assert.False(entry.CanCopy);

        // The next ask does not reuse the dead engine.
        await AskAsync(chat, "again?");
        Assert.Equal(2, provider.Created);
    }

    private static (AskChatViewModel Chat, SectionAnswerProvider Provider) SectionChat(
        Func<AskRequest, int, CancellationToken, Task<string>>? answer = null,
        Action<TimeSpan>? seek = null, int segmentCount = 120, string? lastSegmentSuffix = null)
    {
        var provider = new SectionAnswerProvider(answer);
        var chat = new AskChatViewModel(provider, null, null, seek ?? (_ => { }));
        var path = "/tmp/long.wav";
        var job = new JobViewModel(path);
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                SourceName = path,
                AudioDuration = TimeSpan.FromSeconds(segmentCount * 10),
                Segments = Enumerable.Range(0, segmentCount).Select(i => new TranscriptSegment
                {
                    Start = TimeSpan.FromSeconds(i * 10),
                    End = TimeSpan.FromSeconds((i + 1) * 10),
                    Text = $"segment {i} about the quarterly budget review " + new string('x', 420)
                        + (i == segmentCount - 1 && lastSegmentSuffix is not null ? " " + lastSegmentSuffix : ""),
                }).ToArray(),
            },
        });
        chat.SetRecording(job);
        return (chat, provider);
    }

    private static string SectionAnswer(AskRequest request)
    {
        var text = request.SummaryStage == SummaryStage.Section
            ? "Generated section note" : "Final synthesized topic";
        return string.Join('\n', request.Evidence.Select(window =>
            $"- Topic: {text} [{window.CitationId}]")) + "\n";
    }

    /// <summary>Records every pass and lets a test block or fail at a specific pipeline stage.</summary>
    private sealed class SectionAnswerProvider(
        Func<AskRequest, int, CancellationToken, Task<string>>? answer) : IAnswerEngineProvider
    {
        public List<AskRequest> Requests { get; } = [];
        public List<(AnswerEngineSelection Selection, int Context)> EngineCreations { get; } = [];
        public int Created => EngineCreations.Count;
        public int Disposed { get; private set; }
        public string ModelFileName { get; set; } = "section-test-model.gguf";
        public bool ThinkingMode { get; set; }
        public AskModePreference ModePreference { get; set; } = AskModePreference.Automatic;
        public MoeExpertPlacement ExpertPlacement { get; set; }
        public int EvidenceWindows => 8;
        public AnswerEngineAvailability Check() => new() { ModelFileName = ModelFileName };
        public AnswerEngineSelection SelectEngine() => new(ModelFileName, ThinkingMode, ExpertPlacement);
        public IAnswerEngine Create(AnswerEngineSelection selection, int contextTokens)
        {
            EngineCreations.Add((selection, contextTokens));
            return new SectionAnswerEngine(this, selection, answer);
        }

        private sealed class SectionAnswerEngine(SectionAnswerProvider provider, AnswerEngineSelection selection,
            Func<AskRequest, int, CancellationToken, Task<string>>? answer) : IAnswerEngine
        {
            private bool loaded;
            private bool disposed;
            public AnswerEngineCapabilities Capabilities { get; } = new()
            {
                EngineName = "section-test", ModelId = Path.GetFileNameWithoutExtension(selection.ModelPath), Backend = ComputeBackend.Cpu,
            };

            public ValueTask LoadAsync(CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                loaded = true;
                return ValueTask.CompletedTask;
            }

            public async IAsyncEnumerable<string> AskAsync(AskRequest request,
                IProgress<AskProgress>? progress = null,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                if (!loaded || disposed)
                {
                    throw new InvalidOperationException("The test engine must be loaded and alive.");
                }
                ct.ThrowIfCancellationRequested();
                provider.Requests.Add(request);
                var response = answer is null ? SectionAnswer(request)
                    : await answer(request, provider.Requests.Count, ct);
                ct.ThrowIfCancellationRequested();
                yield return response;
            }

            public ValueTask DisposeAsync()
            {
                if (!disposed)
                {
                    disposed = true;
                    provider.Disposed++;
                }
                return ValueTask.CompletedTask;
            }
        }
    }
}

/// <summary>The arithmetic both halves of the rebuild decision share.</summary>
public class AnswerContextBudgetTests
{
    [Fact]
    public void RetrievalScalePromptsLandOnTheFloor()
    {
        // The retrieval tier's ~2k-token evidence, and anything near it, maps to the default
        // the engine has always run at — the budget only ever grows past it.
        Assert.Equal(AnswerContextBudget.Minimum, AnswerContextBudget.ContextTokensFor(0));
        Assert.Equal(AnswerContextBudget.Minimum, AnswerContextBudget.ContextTokensFor(10_000));
        Assert.Equal(AnswerContextBudget.Minimum, AnswerContextBudget.ContextTokensFor(30_000));
    }

    [Fact]
    public void ALongTranscriptGetsTheEstimateTheMarginAndTheGenerationAllowance()
    {
        // 207,000 chars is the measured three-hour transcript's scale: chars/4 estimates
        // 51,750 tokens, the quarter margin adds 12,937, the flat allowance 4,096, and the sum
        // lands on the next 4,096 boundary. The point pinned is the shape, not the constant.
        Assert.Equal(69_632, AnswerContextBudget.ContextTokensFor(207_000));
    }

    [Fact]
    public void TheResultIsAlwaysAWholeNumberOfPages()
    {
        for (var chars = 0; chars < 400_000; chars += 17_321)
        {
            Assert.Equal(0, AnswerContextBudget.ContextTokensFor(chars) % 4_096);
        }
    }

    [Fact]
    public void DenseTextRaisesTheEstimateAndMeasuredRetriesRoundWithinTheLimit()
    {
        var japanese = string.Concat(Enumerable.Repeat("次の会議は金曜日に開きます。", 2_700));
        Assert.Equal(AnswerContextBudget.Minimum, AnswerContextBudget.ContextTokensFor(japanese.Length));
        Assert.True(AnswerContextBudget.ContextTokensFor(AnswerPromptSize.MeasureText(japanese))
            > AnswerContextBudget.Minimum);
        Assert.Equal(AnswerContextBudget.Minimum, AnswerContextBudget.ContextTokensForCount(16_384));
        Assert.Equal(20_480, AnswerContextBudget.ContextTokensForCount(16_385));
        Assert.Equal(AnswerContextBudget.Maximum, AnswerContextBudget.ContextTokensFor(int.MaxValue));
        Assert.Equal(AnswerContextBudget.Maximum, AnswerContextBudget.ContextTokensForCount(long.MaxValue));
    }

    [Theory]
    [InlineData('ω', 'Ω')]
    [InlineData('я', 'Я')]
    public void CalibratedScriptsUseTheHigherContextEstimateForCapitals(char lower, char upper)
    {
        var lowercaseContext = AnswerContextBudget.ContextTokensFor(AnswerPromptSize.MeasureText(new string(lower, 16_000)));
        var uppercaseContext = AnswerContextBudget.ContextTokensFor(AnswerPromptSize.MeasureText(new string(upper, 16_000)));

        Assert.Equal(AnswerContextBudget.Minimum, lowercaseContext);
        Assert.Equal(24_576, uppercaseContext);
    }
}

/// <summary>The same panel through the real window: layout, bindings, the keyboard.</summary>
public class AskChatWindowTests
{
    private static (MainWindow Window, MainWindowViewModel ViewModel, FakeMediaPlayer Player) Open(
        FakeAnswerOptions? options = null, JobViewModel? job = null, IAnswerEngineProvider? answerEngines = null)
    {
        var player = new FakeMediaPlayer { DurationToReport = TimeSpan.FromMinutes(3) };
        var viewModel = AskWindowFixture.CreateViewModel("uindosill-askchat", player,
            () => answerEngines ?? new FakeAnswerEngineProvider(options));

        viewModel.Transcribe.Jobs.Add(job ?? AskTabTests.Transcribed());
        viewModel.SelectedTab = 4;

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        return (window, viewModel, player);
    }

    [AvaloniaFact]
    public async Task AskingThroughTheWindowRendersBulletsAndAChipClickSeeksThePlayer()
    {
        var (window, viewModel, player) = Open(job: AskChatTests.Transcribed(separateEvidence: true));

        // Live: everything the panel needs exists, so the cover is down and the input takes.
        Assert.Null(viewModel.Ask.Chat.PanelNotice);
        Assert.False(window.FindControl<Border>("AskNotice")!.IsVisible);
        Assert.True(window.FindControl<DockPanel>("AskPanel")!.IsEnabled);

        var input = window.FindControl<TextBox>("AskInput")!;
        input.Focus();
        input.Text = "What did Maria present about the axolotl?";
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await viewModel.Ask.Chat.AskCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var entry = Assert.Single(viewModel.Ask.Chat.Entries);
        Assert.True(entry.IsDone);

        var chip = Assert.Single(entry.Bullets.SelectMany(b => b.Citations), citation => citation.IsResolved);
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), candidate =>
            ReferenceEquals(candidate.DataContext, chip) && candidate.IsEffectivelyVisible);
        Assert.Equal("01:00–01:10", button.Content);
        Click(window, button);

        Assert.True(player.IsPlaying);
        Assert.Equal(TimeSpan.FromSeconds(60), player.Position);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AnUncitedLeadShowsTheSameMarkerOnScreenAndWhenCopied()
    {
        // Observed on the first real overview, 2026-08-25: the 26B wrote a good framing sentence
        // and cited nothing. The panel draws [unverified] on it; the copied form used to print
        // it bare, so the same sentence read MORE confident in an email than in the application
        // — the inverse of the rule the bullet marker exists for.
        var (window, viewModel, _) = Open();
        var transcript = new TranscriptDocument
        {
            SourceName = "/tmp/a.wav",
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "the budget was approved" }],
        };

        var answer = AnswerParser.Parse(
            "This recording is about a budget [?]\n- Budget: it was approved [S1]\n", allowLead: true);
        var entry = new ChatEntryViewModel("give me a summary", _ => Task.CompletedTask);

        string? copied = null;
        var copying = new ChatEntryViewModel("give me a summary", text =>
        {
            copied = text;
            return Task.CompletedTask;
        });

        copying.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript, _ => { });
        Assert.True(copying.Lead!.IsUncited);
        viewModel.Ask.Chat.Entries.Add(copying);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        const string marker = "[not separately checked]";
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), block =>
            ReferenceEquals(block.DataContext, copying.Lead) && block.Text == marker && block.IsEffectivelyVisible);
        await copying.CopyCommand.ExecuteAsync(null);

        Assert.NotNull(copied);

        // In the lead's own words, not a bullet's — the maintainer's decision, 2026-08-25: an
        // opening sentence that cites nothing failed no check, because there was none to fail.
        // The marker stays (a lead can assert more than its bullets support); the wording says
        // what is true of it. Screen and email read from the same constant so they cannot drift.
        Assert.Contains(
            marker + " This recording is about a budget",
            copied,
            StringComparison.Ordinal);
        Assert.DoesNotContain(ChatEntryViewModel.UncitedNotice, copied, StringComparison.Ordinal);
        Assert.DoesNotContain("the model marked part of this claim as unsupported", copied, StringComparison.Ordinal);

        // And a lead that does cite carries its times instead of the marker.
        var cited = AnswerParser.Parse(
            "This recording is about a budget [S1]\n- Budget: it was approved [S1]\n", allowLead: true);
        entry.Complete(cited, CitationValidator.Validate(cited, transcript), [], transcript, _ => { });
        Assert.False(entry.Lead!.IsUncited);
        viewModel.Ask.Chat.Entries.Add(entry);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), block =>
            ReferenceEquals(block.DataContext, entry.Lead) && block.Text == marker && block.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LeadQuoteCaveatsAreVisibleThroughTheWindow()
    {
        var (window, viewModel, _) = Open();
        const string changedQuote = "quote unverified because transcript cleanup changed the wording";
        const string cleanedText = "the budget was approved";
        var transcript = new TranscriptDocument
        {
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [new TranscriptSegment
            {
                Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = cleanedText,
                Words = cleanedText.Split(' ').Select(word => new TranscriptWord
                {
                    Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = word,
                    ReplacedFrom = word == "approved" ? "opposed" : null,
                }).ToArray(),
            }],
        };

        foreach (var (lead, expectedText, expectedCaveat) in new[]
        {
            ("They said «the budget was rejected» [S1]", "They said “the budget was rejected”",
                "the quoted words are not at the time cited"),
            ("They ruled out one option: \"ship Friday\" [S1]", "They ruled out one option: \"ship Friday\"",
                "the ordinary quoted words could not be verified"),
            ("担当者は「計画は中止です」と述べた [S1]。", "担当者は「計画は中止です」と述べた。",
                "the ordinary quoted words could not be verified"),
            ("They said «the budget was approved» [S1]", "They said “the budget was approved”", changedQuote),
        })
        {
            var answer = AnswerParser.Parse(lead + "\n- Budget: they said «approved» [S1]\n", allowLead: true);
            string? copied = null;
            var entry = new ChatEntryViewModel("give me a summary", text =>
            {
                copied = text;
                return Task.CompletedTask;
            });
            entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript, _ => { });
            viewModel.Ask.Chat.Entries.Add(entry);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(expectedCaveat, entry.Lead!.QuoteCaveat);
            Assert.False(entry.Lead.QuoteVerified);
            Assert.True(Assert.Single(entry.Lead.Citations).IsResolved);
            var rendered = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                block => ReferenceEquals(block.DataContext, entry.Lead)
                    && block.Text == entry.Lead.QuoteCaveat);
            Assert.True(rendered.IsVisible);
            Assert.Equal(Avalonia.Media.TextWrapping.Wrap, rendered.TextWrapping);
            Assert.All(rendered.GetVisualAncestors().OfType<Control>(), control => Assert.True(control.IsVisible));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                block => ReferenceEquals(block.DataContext, entry.Lead) && block.Text == expectedText && block.IsVisible);
            var bullet = Assert.Single(entry.Bullets);
            Assert.Equal(changedQuote, bullet.QuoteCaveat);
            Assert.Contains("Transcript cleanup changed the wording", Assert.Single(bullet.Citations).Detail, StringComparison.Ordinal);
            await entry.CopyCommand.ExecuteAsync(null);
            Assert.NotNull(copied);
            var leadLine = Assert.Single(copied.Split('\n'), line => line.Contains(expectedText, StringComparison.Ordinal));
            Assert.Contains("[" + expectedCaveat + "]", leadLine, StringComparison.Ordinal);
            var bulletLine = Assert.Single(copied.Split('\n'), line => line.Contains("Budget: they said", StringComparison.Ordinal));
            Assert.Contains("[" + changedQuote + "]", bulletLine, StringComparison.Ordinal);
        }

        window.Close();
    }

    /// <summary>
    /// The answer's sources fold under a disclosure line of the design's own, and open on it.
    /// </summary>
    /// <remarks>
    /// They were under a Fluent Expander, which drew a bordered box the height of a button with a
    /// chevron out of an icon font the window does not ship — the one control on the Ask tab not
    /// drawn in the design's terms. The list now follows a chrome-less toggle's own checked
    /// state, inside the entry's own name scope, and both halves of that are asserted: shut until
    /// pressed, open after, and no Expander anywhere in the window.
    /// </remarks>
    [AvaloniaFact]
    public async Task TheSourcesFoldUnderADisclosureLineAndOpenWhenItIsPressed()
    {
        var (window, viewModel, _) = Open();

        viewModel.Ask.Chat.QuestionText = "tell me about two";
        await viewModel.Ask.Chat.AskCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var entry = Assert.Single(viewModel.Ask.Chat.Entries);
        Assert.True(entry.HasSources);

        var toggle = window.GetVisualDescendants()
            .OfType<Avalonia.Controls.Primitives.ToggleButton>()
            .Single(t => t.Name == "SourcesToggle");
        var rows = window.GetVisualDescendants().OfType<ItemsControl>()
            .Single(i => i.Name == "SourceRows");

        Assert.Contains("disclosure", toggle.Classes);
        Assert.Equal(false, toggle.IsChecked);
        Assert.False(rows.IsVisible);
        Assert.Empty(window.GetVisualDescendants().OfType<Expander>());

        toggle.IsChecked = true;
        window.UpdateLayout();

        Assert.True(rows.IsVisible);
        Assert.Equal(entry.Sources.Count, rows.ItemCount);
    }

    /// <summary>
    /// A chip that cannot be pressed keeps its ground and dims, rather than losing its shape.
    /// </summary>
    /// <remarks>
    /// The window-wide disabled rule paints a disabled button's presenter white inside a grey
    /// hairline, which on a pill left a bare grey glyph on nothing: the "?" of a claim the model
    /// could not anchor, and every citation chip while the transport is dead. Asserted on the
    /// presenter's rendered brush rather than the style file, because a selector that matches
    /// nothing loads without complaint and changes nothing.
    /// </remarks>
    [AvaloniaFact]
    public void AChipThatCannotBePressedKeepsItsGroundAndDims()
    {
        var (window, _, _) = Open();

        // A suggestion chip, live, then switched off by hand: the state every citation chip takes
        // while nothing can play.
        var chip = window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("chip"));
        var presenter = chip.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .Single(p => p.Name == "PART_ContentPresenter");

        var live = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(presenter.Background).Color;
        Assert.Equal(1.0, chip.Opacity);

        chip.IsEnabled = false;
        window.UpdateLayout();

        var off = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(presenter.Background).Color;
        Assert.Equal(live, off);
        Assert.Equal(0.55, chip.Opacity, 2);
    }

    [AvaloniaFact]
    public void EnterInTheAskBoxAsksTheQuestion()
    {
        var (window, viewModel, _) = Open();

        var input = window.FindControl<TextBox>("AskInput");
        Assert.NotNull(input);

        input!.Focus();
        input.Text = "what was said?";
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();

        Assert.Single(viewModel.Ask.Chat.Entries);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileAnAskRunsTheStopButtonAndEscapeCanCancelIt(bool escape)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (window, viewModel, _) = Open(new FakeAnswerOptions { LoadGate = gate.Task });
        var chat = viewModel.Ask.Chat;
        var timeout = TimeSpan.FromSeconds(5);

        chat.QuestionText = "tell me about two";
        var asking = chat.AskCommand.ExecuteAsync(null);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var send = window.FindControl<Button>("AskSend")!;
            var stop = window.FindControl<Button>("AskStop")!;
            Assert.False(send.IsVisible);
            Assert.True(stop.IsVisible);
            Assert.False(asking.IsCompleted);

            if (escape)
            {
                window.FindControl<TextBox>("AskInput")!.Focus();
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            }
            else
            {
                Click(window, stop);
            }

            Dispatcher.UIThread.RunJobs();
            await asking.WaitAsync(timeout);
            Assert.Equal("Stopped.", Assert.Single(chat.Entries).Failure);
            Assert.False(chat.IsAsking);

            window.UpdateLayout();
            Assert.True(send.IsVisible);
            Assert.False(stop.IsVisible);
        }
        finally
        {
            gate.TrySetResult();
            await asking.WaitAsync(timeout);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void OpeningTheAskTabLooksAgainAtWhatThePanelNeeds()
    {
        const string unavailable = "Install an answer model to continue.";
        var provider = new AvailabilityProvider { WhyNot = unavailable };
        var (window, viewModel, _) = Open(answerEngines: provider);
        var notice = window.FindControl<Border>("AskNotice")!;
        var panel = window.FindControl<DockPanel>("AskPanel")!;
        Assert.True(notice.IsVisible);
        Assert.False(panel.IsEnabled);

        viewModel.SelectedTab = 0;
        provider.WhyNot = null;
        var checksBefore = provider.Checks;
        var refreshed = new List<string?>();
        viewModel.Ask.Chat.PropertyChanged += (_, e) => refreshed.Add(e.PropertyName);

        viewModel.SelectedTab = 4;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Assert.Contains(nameof(AskChatViewModel.PanelNotice), refreshed);
        Assert.Contains(nameof(AskChatViewModel.IsPanelEnabled), refreshed);
        Assert.True(provider.Checks > checksBefore);
        Assert.Null(viewModel.Ask.Chat.PanelNotice);
        Assert.False(notice.IsVisible);
        Assert.True(panel.IsEnabled);
        window.Close();
    }

    private sealed class AvailabilityProvider : IAnswerEngineProvider
    {
        private readonly FakeAnswerEngineProvider _inner = new();

        public string? WhyNot { get; set; }

        public int Checks { get; private set; }

        public AskModePreference ModePreference => _inner.ModePreference;

        public int EvidenceWindows => _inner.EvidenceWindows;

        public AnswerEngineAvailability Check()
        {
            Checks++;
            return WhyNot is null ? _inner.Check() : new AnswerEngineAvailability { WhyNot = WhyNot };
        }

        public AnswerEngineSelection SelectEngine() => _inner.SelectEngine();

        public IAnswerEngine Create(AnswerEngineSelection selection, int contextTokens) =>
            _inner.Create(selection, contextTokens);
    }

    [AvaloniaFact]
    public async Task ASuggestionChipAsksItsQuestion()
    {
        var (window, viewModel, _) = Open();
        window.UpdateLayout();

        var job = new JobViewModel("/tmp/decision.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                Segments =
                [
                    new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "We decided to ship on Friday." },
                ],
            },
        });
        viewModel.Ask.Chat.SetRecording(job);

        const string suggestion = "What did they decide?";
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var chip = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
            Equals(button.Content, suggestion) && button.IsEffectivelyVisible);
        Assert.Equal(suggestion, chip.CommandParameter);
        Click(window, chip);
        await viewModel.Ask.Chat.AskSuggestionCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));

        var entry = Assert.Single(viewModel.Ask.Chat.Entries);
        Assert.Equal(suggestion, entry.Question);
        Assert.Null(entry.Failure);
        Assert.False(entry.Abstained);
        Assert.True(entry.CanCopy);
        window.Close();
    }

    private static void Click(MainWindow window, Button button)
    {
        Assert.True(button.IsEffectivelyEnabled);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
    }
}
