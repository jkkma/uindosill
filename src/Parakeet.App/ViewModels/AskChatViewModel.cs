using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parakeet.App.Services;
using Parakeet.Core.Answers;
using Parakeet.Core.Formatting;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;
using Parakeet.Engine.LlamaServer;

namespace Parakeet.App.ViewModels;

/// <summary>
/// The chat half of the Ask tab: questions in, streamed answers out, every claim carrying a
/// citation that resolves to a time in the recording or renders as unresolved — never as a
/// number a reader might trust. The transcript half of the tab worked for a day short of the
/// model arriving; this is the model arriving.
/// </summary>
/// <remarks>
/// <para>
/// <b>The ask's world is one document.</b> The reader can choose the original transcript.
/// The default prefers translation, then tidied speech, then original speech. Retrieval,
/// evidence, the grammar's ids, quote checks and validation all run over the same
/// <see cref="TranscriptDocument"/>, and a change of recording clears the conversation, because
/// its ids are meaningless against any other transcript. A chat is transient by design
/// (decision 5): nothing here is persisted, and copying an answer is the export.
/// </para>
/// <para>
/// <b>Residency is the policy, not a heuristic (R9).</b> Asking the first question unloads the
/// transcription model before the language model loads, and the panel says so; a transcription
/// starting mid-chat kills the language model's child process the same way — the symmetric
/// reading the maintainer ratified on 2026-08-24 (docs/V2-ASK-THE-TRANSCRIPT.md, decision 4),
/// because the alternative is both resident, the one arrangement the register rules out.
/// </para>
/// </remarks>
public sealed partial class AskChatViewModel : ObservableObject
{
    /// <summary>Windows handed to the model per question: ~2k tokens of evidence at the
    /// default window length, well inside the engine's context.</summary>

    private readonly IAnswerEngineProvider? _provider;
    private readonly ModelSession? _session;
    private readonly Func<bool> _transcriptionRunning;
    private readonly Action<TimeSpan> _seekAndPlay;

    private IAnswerEngine? _engine;
    private AnswerEngineSelection? _engineSelection;
    private AnswerEngineSelection? _pendingEngineSelection;
    private bool _engineReady;
    private int _engineContextTokens;
    private JobViewModel? _recording;
    private TranscriptDocument? _document;
    private IReadOnlyList<TranscriptWindow>? _coverWindows;
    private QuestionRoutingVocabulary? _routingVocabulary;
    private ConversationTurn? _previousTurn;

    private readonly record struct SourceRange(int First, int Last);

    private sealed record ConversationClaim(string Text, IReadOnlyList<SourceRange> Sources, bool IsLead);

    private sealed record ConversationTurn(string Question, IReadOnlyList<ConversationClaim> Claims,
        (string Label, string Name)? Speaker, bool ActorUnresolved);

    private sealed record BroaderSearch(ConversationTurn? Reference, IReadOnlyDictionary<string, string>? Names);

    private sealed class SummaryProgress(IReadOnlyList<IReadOnlyList<TranscriptWindow>> sections)
    {
        public List<IReadOnlyList<TranscriptWindow>> Sections { get; } = sections.ToList();
        public List<TranscriptSummaryNote> Notes { get; } = [];
        public List<OmittedSummaryRange> Omitted { get; } = [];
        public int NextSection { get; set; }
    }

    private sealed record SectionRecovery(AskRequest Request, AnswerEngineSelection Selection,
        int ContextTokens, SummaryProgress Progress);

    private sealed class SummaryCoverageException(SectionRecovery recovery, string message) : Exception(message)
    {
        public SectionRecovery Recovery { get; } = recovery;
    }

    private sealed record SummaryContinuation(ChatEntryViewModel Entry, SectionRecovery Recovery);

    /// <summary>The rename map the evidence caches above were built under; see AskCore.</summary>
    private IReadOnlyDictionary<string, string>? _windowNames;
    private CancellationTokenSource? _asking;
    private TaskCompletionSource? _askFinished;
    private Task? _releaseTask;
    private bool _isReleasingEngine;

    internal event EventHandler? AnswerModelChanged;

    internal AnswerEngineSelection? AnswerModelInUse => _engineSelection ?? _pendingEngineSelection;
    internal bool IsAnswerModelLoaded => _engineReady;
    internal bool IsAnswerModelReleasing => _isReleasingEngine;

    internal IEnumerable<AnswerEngineSelection> ProtectedAnswerModels
    {
        get
        {
            if (_engineSelection is { } current)
            {
                yield return current;
            }

            if (_pendingEngineSelection is { } pending && pending != _engineSelection)
            {
                yield return pending;
            }
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AskCommand))]
    private string? _questionText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AskCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isAsking;

    /// <summary>
    /// The one line under the input that explains what just happened to the models — the R9
    /// unload, or the language model making way for a transcription. Null while there is nothing
    /// to explain.
    /// </summary>
    [ObservableProperty]
    private string? _residencyNotice;

    [ObservableProperty]
    private string? _conversationNotice;

    [ObservableProperty]
    private bool _allowIncompleteSummary;

    [ObservableProperty]
    private bool _useOriginalTranscript;

    public AskChatViewModel(
        IAnswerEngineProvider? provider,
        ModelSession? session,
        Func<bool>? transcriptionRunning,
        Action<TimeSpan>? seekAndPlay)
    {
        _provider = provider;
        _session = session;
        _transcriptionRunning = transcriptionRunning ?? (static () => false);
        _seekAndPlay = seekAndPlay ?? (static _ => { });
    }

    /// <summary>The window sets this once it exists; copying an answer goes through it.</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    public ObservableCollection<ChatEntryViewModel> Entries { get; } = [];

    public bool HasEntries => Entries.Count > 0;

    /// <summary>
    /// Why the panel is covered, or null when it is live. Unavailability of the engine outranks
    /// the missing transcript: a person who cannot ask at all should not first be sent off to
    /// transcribe something.
    /// </summary>
    /// <remarks>
    /// The missing transcript is two different nothings and they are said differently, the same
    /// distinction <see cref="AskViewModel.TranscriptNotice"/> draws for the tab's other half: no
    /// recording chosen, and one chosen that has not been transcribed. Both were "Transcribe this
    /// recording first" until this was fixed, which pointed at a recording that was not there.
    /// </remarks>
    public string? PanelNotice
    {
        get
        {
            if (_provider is null)
            {
                return "This build does not include the engine needed to answer questions.";
            }

            if (_provider.Check() is { IsAvailable: false } unavailable)
            {
                return unavailable.WhyNot;
            }

            if (_recording is null)
            {
                return "Open Recordings and select a transcribed recording to ask about it.";
            }

            return _document is null
                ? "Transcribe this recording first, then ask questions about its transcript."
                : null;
        }
    }

    public bool IsPanelEnabled => PanelNotice is null;

    public bool CanChooseEvidence => _recording?.Document is not null
        && (_recording.TranslatedDocument is not null || _recording.TidiedDocument is not null);

    public string EvidenceNotice => _document is { } document
        ? $"Search uses the {ChatEntryViewModel.EvidenceVersion(document)}. " + (document.IsTranslated
            ? "Ask in English or choose the original transcript."
            : "Use words you expect to hear in this recording.")
        : string.Empty;

    partial void OnUseOriginalTranscriptChanged(bool value) => RefreshDocument();

    partial void OnIsAskingChanged(bool value) => NotifySearchMoreAvailability();

    internal void RefreshTranscriptionAvailability()
    {
        NotifySearchMoreAvailability();
        AskCommand.NotifyCanExecuteChanged();
    }

    private void NotifySearchMoreAvailability()
    {
        foreach (var entry in Entries)
        {
            entry.SearchMoreCommand.NotifyCanExecuteChanged();
            entry.ContinueSummaryCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// Moves the chat onto another recording. The conversation clears: its citations were ids
    /// into the transcript that is no longer open, and a chip that seeks the wrong recording is
    /// worse than an empty panel.
    /// </summary>
    /// <summary>
    /// Each section and each set of generated notes stays within the ordinary answer context.
    /// Every source window is read; the budget divides the work rather than dropping passages.
    /// </summary>
    private const int SummaryBudgetChars = TranscriptSummaryBuilder.DefaultBudgetChars;

    public void SetRecording(JobViewModel? recording)
    {
        var recordingChanged = !ReferenceEquals(recording, _recording);
        _recording = recording;
        RefreshDocument(recordingChanged);
    }

    /// <summary>
    /// Re-reads which document the ask runs over — the English when the recording has one, the
    /// transcript as spoken otherwise. Called when the selection changes and when a transcript
    /// or a translation arrives on the open recording.
    /// </summary>
    public void RefreshDocument() => RefreshDocument(recordingChanged: false);

    private void RefreshDocument(bool recordingChanged)
    {
        // The English when the recording has one, the tidied version when it has that, the
        // transcript as spoken otherwise — the maintainer's decisions of 2026-08-24 and 2026-09-01.
        // Under the tidy's contract a tidied quote is still spoken words in spoken order; the one
        // place a quoted word may not be what was said is a low-confidence replacement, and the
        // tidied document marks those.
        var document = UseOriginalTranscript ? _recording?.Document
            : _recording?.TranslatedDocument ?? _recording?.TidiedDocument ?? _recording?.Document;
        if (recordingChanged || !ReferenceEquals(document, _document))
        {
            // An in-flight ask was built over the document being replaced: its evidence, grammar
            // ids and validation are meaningless against the new one, and letting it finish would
            // refill the index fields below from the old transcript.
            _asking?.Cancel();

            ConversationNotice = Entries.Count == 0 ? null : recordingChanged
                ? "Chat cleared after switching recordings."
                : "Chat cleared because the evidence transcript changed.";

            _document = document;
            _coverWindows = null;
            _routingVocabulary = null;
            _windowNames = null;
            _previousTurn = null;
            Entries.Clear();
            OnPropertyChanged(nameof(HasEntries));
        }

        OnPropertyChanged(nameof(PanelNotice));
        OnPropertyChanged(nameof(IsPanelEnabled));
        OnPropertyChanged(nameof(CanChooseEvidence));
        OnPropertyChanged(nameof(EvidenceNotice));
        AskCommand.NotifyCanExecuteChanged();
    }

    private bool CanAsk => IsPanelEnabled && !IsAsking && !_isReleasingEngine
        && !string.IsNullOrWhiteSpace(QuestionText);

    [RelayCommand(CanExecute = nameof(CanAsk))]
    private Task Ask() => AskCore(QuestionText!);

    /// <summary>A suggestion chip is a question somebody else typed: it fills the box and asks.</summary>
    [RelayCommand]
    private Task AskSuggestion(string question)
    {
        QuestionText = question;
        return CanAsk ? AskCore(question) : Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(IsAsking))]
    private void Stop() => _asking?.Cancel();

    private async Task AskCore(string question, BroaderSearch? broaderSearch = null, SummaryContinuation? resumeSummary = null)
    {
        if (_document is not { } document || _provider is not { } provider)
        {
            return;
        }

        // Both entrances to the recogniser: a running batch and a manual Models-tab load. The
        // session becomes busy before releasing this model, covering the whole handoff and load.
        if (_isReleasingEngine || _transcriptionRunning() || _session is { IsBusy: true })
        {
            ResidencyNotice = "Wait for the transcription to finish: the transcriber and the "
                + "ask model cannot be loaded at the same time.";
            return;
        }

        var entry = resumeSummary?.Entry ?? new ChatEntryViewModel(question.Trim(), CopyAsync);
        if (resumeSummary is null)
        {
            Entries.Add(entry);
            OnPropertyChanged(nameof(HasEntries));
        }
        else
        {
            entry.ResumeSummary();
        }
        ConversationNotice = null;
        QuestionText = null;

        using var cancellation = new CancellationTokenSource();
        _asking = cancellation;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _askFinished = finished;
        IsAsking = true;
        var startedAnswer = false;
        var allowIncompleteSummary = AllowIncompleteSummary;
        var originalDocument = document;
        var names = _recording?.RenamedVoices();

        try
        {
            // The evidence costs milliseconds and the model load can cost minutes, in that order
            // on purpose: a question the evidence cannot anchor abstains right here, before the
            // transcriber is unloaded or a byte of the language model is read. Routing sits in
            // the same window and for the same reason — it decides the context the child is
            // started with, so it has to happen before anything is started.
            entry.Status = "Searching the transcript…";

            // The ask runs over the named document, so a voice the reader renamed to "Ada" is
            // "Ada" in the window text and in what the model attributes to it — the same map the
            // exports use, applied fresh per question exactly as they apply it. The evidence
            // caches are keyed on it: a rename between questions rebuilds the windows rather
            // than answering over labels the reader no longer uses. Naming changes no citation
            // id, no time and no transcript pin, so nothing a chip resolves moves.
            if (!NamesMatch(_windowNames, names))
            {
                _coverWindows = null;
                _routingVocabulary = null;
                RefreshConversationNames(names);
            }

            _windowNames = names;
            // Two speaker labels may share the same display name. Keep actual turn boundaries
            // for quote checks while the prompt uses the names the reader chose.
            var citationTranscript = document;
            document = document.WithSpeakerNames(names);

            if (resumeSummary is { } saved)
            {
                startedAnswer = true;
                var (finishedRequest, reply) = await AnswerAsync(saved.Recovery.Request, citationTranscript, names, entry,
                    provider.ModePreference, allowIncompleteSummary: true, cancellation.Token, saved.Recovery).ConfigureAwait(true);
                CompleteAnswer(entry, finishedRequest, reply, citationTranscript, names);
                return;
            }

            var requestedSpeaker = QuestionRouter.RequestedSpeaker(question)
                ?? NamedSubjectBeforePronoun(question, _recording?.Speakers);
            var asksWho = QuestionRouter.AsksWho(question);
            var asksForIdentityBeyondSpeech = asksWho && !QuestionRouter.AsksWhoSpoke(question);
            var speakerReference = QuestionRouter.SpeakerReference(question);
            var requiresContext = requestedSpeaker is null && QuestionRouter.NeedsConversationContext(question);
            var prior = broaderSearch is { } broader
                ? NamesMatch(broader.Names, names) ? broader.Reference : WithCurrentNames(broader.Reference, names)
                : _previousTurn;
            var previousTurn = requiresContext ? prior : null;
            if (asksForIdentityBeyondSpeech)
            {
                // The earlier topic can resolve "Who approved it?", but its speaker cannot answer
                // that question. Failed and stopped identity questions must not revive that speaker.
                _previousTurn = null;
            }
            else if (requestedSpeaker is not null && _previousTurn is { } unresolved
                && (unresolved.Speaker is not { } earlier || SearchTokenizer.Normalize(earlier.Name) != requestedSpeaker))
            {
                // Naming a different person changes the conversation even if this request is
                // stopped, fails, or abstains. Its pronouns must not return to the old person.
                _previousTurn = null;
            }

            var coverWindows = _coverWindows ??= TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover);
            bool WholeTranscriptIsAffordable() =>
                AnswerContextBudget.ContextTokensFor(PromptChars(question, coverWindows)) <= AnswerContextBudget.Minimum;

            var modePreference = provider.ModePreference;
            var whole = modePreference == AskModePreference.WholeTranscript;
            var mapReduce = false;
            RoutingDecision? routed = null;
            if (broaderSearch is not null)
            {
                whole = WholeTranscriptIsAffordable();
                mapReduce = !whole;
                entry.RoutingNotice = "Searching beyond the matching passages.";
            }
            else if (modePreference == AskModePreference.Automatic && previousTurn is null)
            {
                // A recording that does not fit this context is read in sections. This bounds
                // each request's memory; it does not promise the whole summary is quick.
                routed = QuestionRouter.Route(question, query =>
                {
                    // Keep the overlapping windows' frequency rule without retaining their
                    // text and BM25 postings beside the non-overlapping evidence cover.
                    _routingVocabulary ??= new QuestionRoutingVocabulary(TranscriptWindowBuilder.Build(document));
                    return _routingVocabulary.EveryTermIsUbiquitous(query);
                }, WholeTranscriptIsAffordable);
                whole = routed.Mode == AnswerMode.WholeTranscript;

                mapReduce = routed.Mode == AnswerMode.MapReduce;
                entry.RoutingNotice = routed.Notice;
            }

            var mode = whole ? AnswerMode.WholeTranscript
                : mapReduce ? AnswerMode.MapReduce
                : AnswerMode.Retrieval;

            if (requiresContext && (previousTurn is null || previousTurn.ActorUnresolved)
                && speakerReference != FollowUpSpeakerReference.None)
            {
                entry.AbstainWithoutAsking("Who are you asking about? Include the speaker’s name or label in the question.");
                return;
            }

            if (previousTurn is not null)
            {
                entry.ReferenceNotice = previousTurn.Speaker is { } inherited && !asksWho
                    ? $"Using {inherited.Name} from the earlier answer."
                    : speakerReference == FollowUpSpeakerReference.SameSpeaker
                        ? "No single speaker was identified earlier. Include their name or label to ask about one person."
                        : $"Using the earlier question “{Excerpt(previousTurn.Question, 120)}”.";
            }

            var changesSubject = requestedSpeaker is not null
                ? _previousTurn?.Speaker is not { } known || SearchTokenizer.Normalize(known.Name) != requestedSpeaker
                : previousTurn is null && mode == AnswerMode.Retrieval;
            // Whole and sectioned summaries use the recording tiled once. Topic retrieval keeps
            // these fine citation windows while adding the surrounding discussion within budget.
            // Naming a new topic calls for new source passages. A speaker reference such as
            // "she" can still use the earlier exchange to identify who the user is asking about.
            var keepPreviousTopic = previousTurn is not null && !QuestionRouter.NamesFollowUpTopic(question);
            // A direct pronoun selects the earlier person even if they are being quoted
            // indirectly on a new topic. For "her manager" the earlier speaker clarifies the
            // relation, and this answer must establish the new subject from its own citations.
            var directSubject = !asksWho && speakerReference == FollowUpSpeakerReference.SameSpeaker
                ? previousTurn?.Speaker : null;
            var inferFromPrevious = !asksWho && keepPreviousTopic && speakerReference != FollowUpSpeakerReference.RelatedPerson
                ? previousTurn : null;
            IReadOnlyList<TranscriptWindow> candidateWindows = coverWindows;
            IReadOnlyList<IReadOnlyList<TranscriptWindow>>? referenceGroups = null;
            IReadOnlyList<TranscriptWindow>? additionalSpeakerWindows = null;
            if (mode == AnswerMode.Retrieval && keepPreviousTopic && previousTurn is { } continuation)
            {
                if (!asksWho && QuestionRouter.AsksForMoreFromSpeaker(question)
                    && (continuation.Speaker is not null || speakerReference == FollowUpSpeakerReference.PreviousSpeakers))
                {
                    var sources = continuation.Claims.SelectMany(claim => claim.Sources).Distinct().ToArray();
                    var (references, additional) =
                        SpeakerWindows(citationTranscript, document, coverWindows, sources, continuation.Speaker?.Label);
                    referenceGroups = ReferenceGroups(continuation, references);
                    additionalSpeakerWindows = additional;
                    candidateWindows = [.. references, .. additionalSpeakerWindows];
                }
                else
                {
                    referenceGroups = ReferenceGroups(continuation, coverWindows);
                }
            }

            Func<TranscriptWindow, int>? speakerRelevance = directSubject is { } subject && !keepPreviousTopic
                ? window => SpeakerRelevance(window, citationTranscript, subject.Label, subject.Name)
                : null;
            var evidence = whole || mapReduce
                ? coverWindows
                : AskEvidenceSelector.Select(candidateWindows, question, provider.EvidenceWindows,
                    referenceGroups, additionalSpeakerWindows, speakerRelevance);

            if (mode == AnswerMode.Retrieval && evidence.Count < coverWindows.Count)
            {
                var selectedReference = new BroaderSearch(previousTurn, names);
                entry.OfferBroaderSearch(() => AskCore(question, selectedReference), () => CanUseEarlierEntry(entry));
            }

            if (evidence.Count == 0)
            {
                // The abstention is a claim about the recording — "it doesn't answer that" — and
                // it is only honest when the tier that came up empty was the right one for the
                // question. Where the router already judged retrieval the wrong tool and fell
                // back to it on cost alone, its empty result says nothing about the recording,
                // so the panel explains the situation instead of asserting a falsehood about it.
                if (routed is { Basis: RoutingBasis.GlobalButTooLong })
                {
                    entry.Fail(
                        "This looks like a question about the whole recording, but there is "
                        + "nothing in this transcript to answer from.");
                }
                else
                {
                    entry.AbstainWithoutAsking(_coverWindows.Count == 0
                        ? "This version of the transcript contains no searchable speech."
                        : document.IsTranslated
                        ? "No words matched in the English translation. Try an English question, choose the original transcript, or search the whole transcript."
                        : "No matching passages were found by the local search. Try different wording or search the whole transcript.");
                }

                if (changesSubject)
                {
                    _previousTurn = null;
                }
                return;
            }

            // The English pane's ask drops the source hint — the maintainer's decision,
            // 2026-08-24, closing the review's collision: the hint survives onto the translated
            // document as provenance, but forwarding it here instructed source-language answers
            // over English evidence, whose grammar-forced quotes the verbatim check could only
            // fail. A translated ask is unlocalised; the transcript as spoken keeps its hint.
            var language = document.IsTranslated ? null : document.Language;

            var request = new AskRequest
            {
                Question = question,
                PreviousTurn = previousTurn is null ? null : ContextForEvidence(previousTurn, evidence, includeSpeaker: !asksWho),
                RecordingName = _recording?.SourceUrl is not null ? _recording.DisplayName : null,
                Transcript = document,
                Mode = mode,
                Evidence = evidence,
                Language = language,
            };

            startedAnswer = true;
            var (finalRequest, text) = await AnswerAsync(request, citationTranscript, names, entry,
                broaderSearch is not null ? AskModePreference.Automatic : modePreference, allowIncompleteSummary, cancellation.Token)
                .ConfigureAwait(true);

            if (CompleteAnswer(entry, finalRequest, text, citationTranscript, names) is { } validation)
            {
                if (!entry.Abstained && finalRequest.OmittedSummaryRanges.Count == 0 && !cancellation.IsCancellationRequested)
                {
                    RememberTurn(entry, question, validation, citationTranscript, document, names, requestedSpeaker,
                        directSubject, inferFromPrevious, asksForIdentityBeyondSpeech);
                }
                else if (entry.Abstained && changesSubject)
                {
                    _previousTurn = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            entry.Fail("Stopped.");
            if (!_engineReady)
            {
                await DisposeAfterFailureAsync().ConfigureAwait(true);
            }
        }
        catch (SummaryCoverageException paused)
        {
            entry.OfferSummaryContinuation(() => AskCore(question, resumeSummary: new SummaryContinuation(entry, paused.Recovery)),
                () => CanUseEarlierEntry(entry) && ReferenceEquals(originalDocument, _document)
                    && NamesMatch(names, _recording?.RenamedVoices()));
            entry.Fail(paused.Message);
        }
        catch (SummaryNoteValidationException exception)
        {
            // The model finished normally. A bad note does not make the loaded engine unhealthy.
            entry.Fail(exception.Message);
        }
        catch (Exception exception)
        {
            entry.Fail(exception.Message);

            // A dead child cannot answer the next question either; drop it so the next ask
            // starts fresh rather than failing the same way twice.
            if (startedAnswer && _engine is not null)
            {
                await DisposeAfterFailureAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            _asking = null;
            _askFinished = null;
            IsAsking = false;
            _pendingEngineSelection = null;
            AnswerModelChanged?.Invoke(this, EventArgs.Empty);
            finished.TrySetResult();
        }
    }

    private AnswerValidation? CompleteAnswer(ChatEntryViewModel entry, AskRequest request, string text,
        TranscriptDocument original, IReadOnlyDictionary<string, string>? names)
    {
        var answer = AnswerParser.Parse(text, allowLead: true) with
        {
            ModelId = _engine!.Capabilities.ModelId,
            Quantisation = _engine.Capabilities.Quantisation,
            Backend = _engine.Capabilities.Backend,
            Mode = request.Mode,
            Language = request.Language,
        };
        if (answer.IsEmpty)
        {
            entry.Fail("The model produced no answer. Ask again, or ask differently.");
            return null;
        }

        var validation = CitationValidator.Validate(answer, original, shownEvidence: request.Evidence,
            summaryNotesOnly: request.SummaryStage == SummaryStage.Synthesis, speakerNames: names);
        entry.Complete(answer, validation, request.Mode == AnswerMode.Retrieval ? request.Evidence : [],
            request.Transcript, _seekAndPlay, request.OmittedSummaryRanges);
        return validation;
    }

    private bool CanUseEarlierEntry(ChatEntryViewModel entry) =>
        !IsAsking && !_isReleasingEngine && !_transcriptionRunning()
        && _session is not { IsBusy: true } && Entries.Contains(entry);

    private static string? NamedSubjectBeforePronoun(string question, IEnumerable<SpeakerViewModel>? voices)
    {
        if (voices is null)
        {
            return null;
        }

        var tokens = SearchTokenizer.Tokenize(question);
        var prefix = string.Join(' ', tokens.TakeWhile(token => token is not ("he" or "she" or "him" or "her" or "his")));
        if (prefix == string.Join(' ', tokens))
        {
            return null;
        }

        return voices.Select(voice => SearchTokenizer.Normalize(voice.Name)).Distinct(StringComparer.Ordinal)
            .Where(name => SearchTokenizer.ContainsNormalized(prefix, name))
            .OrderByDescending(name => name.Length)
            .FirstOrDefault();
    }

    private void RefreshConversationNames(IReadOnlyDictionary<string, string>? names) =>
        _previousTurn = WithCurrentNames(_previousTurn, names);

    private static ConversationTurn? WithCurrentNames(ConversationTurn? turn, IReadOnlyDictionary<string, string>? names)
    {
        if (turn is null)
        {
            return null;
        }

        (string Label, string Name)? renamed = turn.Speaker is { } speaker
            ? (speaker.Label, names?.GetValueOrDefault(speaker.Label) ?? speaker.Label)
            : null;
        // The ranges still refer to the same transcript. Regenerate wording under the current
        // names instead of showing old display names as if they still identified those voices.
        return turn with
        {
            Question = renamed is { } subject ? $"Earlier discussion with {subject.Name}" : "Earlier discussion",
            Speaker = renamed,
            Claims = turn.Claims.Select(claim => claim with { Text = string.Empty }).ToArray(),
        };
    }

    private void RememberTurn(ChatEntryViewModel entry, string question, AnswerValidation validation,
        TranscriptDocument original, TranscriptDocument displayed, IReadOnlyDictionary<string, string>? names,
        string? requestedSpeaker, (string Label, string Name)? directSubject,
        ConversationTurn? continuation, bool asksForIdentityBeyondSpeech)
    {
        // Keep complete claims together with their checked source ranges. Recent details and
        // the opening answer can both matter, so consider the lead first and newer bullets next.
        var candidates = validation.Bullets.Select((claim, order) => (Claim: claim, Order: order)).Reverse();
        if (validation.Lead is { } lead)
        {
            candidates = candidates.Prepend((lead, -1));
        }

        var claims = new List<(ConversationClaim Claim, int Order, ResolvedBullet Resolved)>();
        var remainingText = 1_024;
        var remainingRanges = 24;
        foreach (var (claim, order) in candidates)
        {
            if (claim.HasSupportCaveat || claim.HasUnverifiedOrdinaryQuote || claim.HasUnverifiedTime
                || (claim.Bullet.Quote is not null && claim.QuoteFound != true)
                || claim.Citations.Count == 0 || claim.Citations.Any(citation =>
                    !citation.Check.CanAnchor || citation.Check.ShownToModel != true))
            {
                continue;
            }

            var text = claim.Bullet.Label is { } label ? $"{label}: {claim.Bullet.Text}" : claim.Bullet.Text;
            var sources = claim.Citations.Select(citation =>
                new SourceRange(citation.Citation.StartSegment!.Value, citation.Citation.EndSegment!.Value))
                .Distinct().ToArray();
            if (string.IsNullOrWhiteSpace(text) || text.Length + 1 > remainingText || sources.Length > remainingRanges)
            {
                continue;
            }

            claims.Add((new ConversationClaim(Excerpt(text, text.Length), sources, order < 0), order, claim));
            remainingText -= text.Length + 1;
            remainingRanges -= sources.Length;
            if (claims.Count == 8)
            {
                break;
            }
        }

        var actor = asksForIdentityBeyondSpeech
            ? AnswerActor.Resolve(question, original, names, claims.Select(item => item.Resolved).ToArray(), validation.Lead)
            : null;
        var actorUnresolved = asksForIdentityBeyondSpeech ? actor is null : continuation?.ActorUnresolved == true;
        if (actorUnresolved)
        {
            entry.ReferenceNotice = "For a follow-up about one person, include their name or speaker label.";
        }

        if (claims.Count > 0)
        {
            var speaker = asksForIdentityBeyondSpeech || actorUnresolved ? actor
                : ResolveConversationSpeaker(original, displayed, requestedSpeaker,
                claims.Select(item => (item.Claim, item.Resolved)), continuation);
            if (directSubject is { } subject
                && SourcesReferToSpeaker(original, claims.SelectMany(item => item.Claim.Sources), subject.Label, subject.Name))
            {
                speaker = subject;
            }

            _previousTurn = new ConversationTurn(Excerpt(question, 512),
                claims.OrderBy(item => item.Order).Select(item => item.Claim).ToArray(), speaker, actorUnresolved);
        }
        else if (continuation is null)
        {
            // An answered question establishes a new subject even when its answer has no
            // checked claim to carry forward. Later follow-ups should not revive the old one.
            _previousTurn = null;
        }
    }

    private static IReadOnlyList<IReadOnlyList<TranscriptWindow>> ReferenceGroups(
        ConversationTurn turn, IReadOnlyList<TranscriptWindow> cover)
    {
        var bySegment = cover.OrderBy(window => window.FirstSegment).ToArray();
        var groups = new List<IReadOnlyList<TranscriptWindow>>();
        foreach (var claim in turn.Claims.Reverse().OrderByDescending(claim => claim.IsLead))
        {
            var support = new HashSet<TranscriptWindow>();
            if (claim.Sources.All(range => CoversRange(range, bySegment, WindowRange, support)))
            {
                groups.Add(support.ToArray());
            }
        }

        return groups;
    }

    private static AskConversationTurn ContextForEvidence(
        ConversationTurn turn, IReadOnlyList<TranscriptWindow> evidence, bool includeSpeaker)
    {
        var bySegment = evidence.OrderBy(window => window.FirstSegment).ToArray();
        var answer = string.Join(' ', turn.Claims.Where(claim => claim.Text.Length > 0
                && claim.Sources.All(range => CoversRange(range, bySegment, WindowRange)))
            .Select(claim => claim.Text));
        return new AskConversationTurn(turn.Question, answer, includeSpeaker ? turn.Speaker?.Name : null);
    }

    private static SourceRange WindowRange(TranscriptWindow window) => new(window.FirstSegment, window.LastSegment);

    /// <summary>Checks continuous segment coverage from intervals sorted by first segment.</summary>
    private static bool CoversRange<T>(SourceRange range, IReadOnlyList<T> bySegment,
        Func<T, SourceRange> bounds, HashSet<T>? support = null)
    {
        var next = range.First;
        foreach (var item in bySegment)
        {
            var span = bounds(item);
            if (span.Last < next)
            {
                continue;
            }

            if (span.First > next)
            {
                return false;
            }

            support?.Add(item);
            if (span.Last >= range.Last)
            {
                return true;
            }

            next = span.Last + 1;
        }

        return false;
    }

    private static (string Label, string Name)? ResolveConversationSpeaker(
        TranscriptDocument original, TranscriptDocument displayed, string? requestedSpeaker,
        IEnumerable<(ConversationClaim Claim, ResolvedBullet Resolved)> claims, ConversationTurn? continuation)
    {
        var attributions = claims.Select(item =>
        {
            var quoteSpeaker = CitationValidator.FindQuoteSpeaker(item.Resolved, original);
            return (item.Claim.Sources, item.Resolved, QuoteSpeaker: quoteSpeaker,
                Speaker: ClaimSpeaker(item.Claim, item.Resolved, quoteSpeaker));
        }).ToArray();
        var observed = attributions.Select(item => item.Speaker).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var agreed = observed is [string singleSpeaker] ? singleSpeaker : null;

        if (requestedSpeaker is not null)
        {
            // The question selects the current display name even when another voice reports
            // their words. Use the original label only to disambiguate a current-name collision.
            var matching = original.Segments.SelectMany(SegmentSpeakers)
                .OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(label => SearchTokenizer.Normalize(DisplayName(label)) == requestedSpeaker)
                .ToArray();
            if (matching.Length == 1)
            {
                var label = matching[0];
                return SourcesReferToSpeaker(original, attributions.SelectMany(item => item.Sources), label, DisplayName(label))
                    ? Identity(label) : null;
            }

            var originals = matching.Where(label => SearchTokenizer.Normalize(label) == requestedSpeaker)
                .Take(2).ToArray();
            return originals is [var exact] && exact == agreed ? Identity(exact) : null;
        }

        if (continuation?.Speaker is { } subject)
        {
            // Reusing the prior evidence leaves the subject in place. Every new cited
            // interval must support that same voice, even when the whole claim was mixed.
            var earlier = continuation.Claims.SelectMany(claim => claim.Sources).OrderBy(range => range.First).ToArray();
            if (attributions.All(item => item.Sources.All(source =>
                SupportsSubject(source, earlier, subject.Label, item.QuoteSpeaker == subject.Label ? item.Resolved : null))))
            {
                return subject;
            }

            // A quote already supported by older evidence cannot restore a subject that
            // separately cited new speech failed to support.
            if (agreed == subject.Label)
            {
                return null;
            }
        }

        return agreed is null ? null : Identity(agreed);

        (string Label, string Name) Identity(string label) => (label, Excerpt(DisplayName(label), 120));

        bool SupportsSubject(SourceRange source, IReadOnlyList<SourceRange> earlier, string label, ResolvedBullet? quoted)
        {
            if (CoversRange(source, earlier, static range => range) || SingleSpeaker(SourceSpeakers(source)) == label)
            {
                return true;
            }

            for (var id = source.First; id <= source.Last;)
            {
                if (WasCited(id))
                {
                    id++;
                    continue;
                }

                var first = id;
                do
                {
                    id++;
                }
                while (id <= source.Last && !WasCited(id));

                // A verified quote may identify the subject within a mixed window. Check its
                // fresh portion so separate new speech cannot borrow that attribution.
                if (SingleSpeaker(SourceSpeakers(new SourceRange(first, id - 1))) != label
                    && !QuoteInNewSpeech(first, id - 1, label, quoted))
                {
                    return false;
                }
            }

            return true;

            bool WasCited(int id) => CoversRange(new SourceRange(id, id), earlier, static range => range);
        }

        bool QuoteInNewSpeech(int first, int last, string label, ResolvedBullet? quoted)
        {
            if (quoted is null || quoted.Bullet.Quote is not { } quote)
            {
                return false;
            }

            var citation = CitationValidator.Resolve(new Citation
            {
                Raw = FormattableString.Invariant($"S{first}-S{last}"),
                StartSegment = first,
                EndSegment = last,
            }, original, quote);
            return citation.Check.QuoteMatches == true
                && CitationValidator.FindQuoteSpeaker(quoted with { Citations = [citation] }, original) == label;
        }

        string? ClaimSpeaker(ConversationClaim claim, ResolvedBullet resolved, string? quoteSpeaker)
        {
            if (resolved.Bullet.Quote is not null)
            {
                // A quote can resolve the attribution within its own citation. Separately
                // cited remarks must establish that same voice on their own.
                return quoteSpeaker is not null && resolved.Citations.Where(citation => citation.Check.QuoteMatches != true)
                    .All(citation => SingleSpeaker(SourceSpeakers(new SourceRange(citation.Citation.StartSegment!.Value,
                        citation.Citation.EndSegment!.Value))) == quoteSpeaker) ? quoteSpeaker : null;
            }

            return SingleSpeaker(claim.Sources.SelectMany(SourceSpeakers));
        }

        IEnumerable<string?> SourceSpeakers(SourceRange source) => original.Segments
            .Skip(source.First - 1).Take(source.Last - source.First + 1)
            .Where(segment => !segment.IsEmpty).SelectMany(SegmentSpeakers);

        static string? SingleSpeaker(IEnumerable<string?> speakers)
        {
            // A silent segment contributes no speaker. An uncovered run still requires
            // some known speech, and unlabelled speech leaves its attribution ambiguous.
            var labels = speakers.Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return labels is [string speaker] ? speaker : null;
        }

        string DisplayName(string label)
        {
            for (var i = 0; i < original.Segments.Count; i++)
            {
                var segment = original.Segments[i];
                if (segment.Speaker == label)
                {
                    return displayed.Segments[i].Speaker ?? label;
                }

                for (var word = 0; word < segment.Words.Count; word++)
                {
                    if (segment.Words[word].Speaker == label)
                    {
                        return displayed.Segments[i].Words[word].Speaker ?? label;
                    }
                }
            }

            return label;
        }
    }

    private static IEnumerable<string?> SegmentSpeakers(TranscriptSegment segment)
    {
        var labels = segment.Words.Select(word => KnownLabel(word.Speaker))
            .Distinct(StringComparer.Ordinal).ToArray();
        return labels.Any(label => label is not null) ? labels : [KnownLabel(segment.Speaker)];

        static string? KnownLabel(string? label) => string.IsNullOrWhiteSpace(label) ? null : label;
    }

    private static bool SourcesReferToSpeaker(TranscriptDocument original, IEnumerable<SourceRange> sources,
        string label, string name) =>
        sources.Distinct().SelectMany(source => original.Segments.Skip(source.First - 1)
            .Take(source.Last - source.First + 1)).Any(segment => !segment.IsEmpty
            && (SegmentSpeakers(segment).Contains(label, StringComparer.Ordinal)
                || SearchTokenizer.ContainsNormalized(segment.Text, name)));

    private static int SpeakerRelevance(
        TranscriptWindow window, TranscriptDocument original, string label, string name)
    {
        for (var id = window.FirstSegment; id <= window.LastSegment; id++)
        {
            var segment = original.Segments[id - 1];
            if (!segment.IsEmpty && SegmentSpeakers(segment).Contains(label, StringComparer.Ordinal))
            {
                return 2;
            }
        }

        return SearchTokenizer.ContainsNormalized(window.Text, name) ? 1 : 0;
    }

    private static (IReadOnlyList<TranscriptWindow> References, IReadOnlyList<TranscriptWindow> Additional) SpeakerWindows(
        TranscriptDocument original, TranscriptDocument displayed, IReadOnlyList<TranscriptWindow> cover,
        IReadOnlyList<SourceRange> sources, string? speaker)
    {
        var references = new List<TranscriptWindow>();
        var additional = new List<TranscriptWindow>();
        foreach (var window in cover)
        {
            for (var id = window.FirstSegment; id <= window.LastSegment;)
            {
                if (WasCited(id))
                {
                    // Keep every segment that supports a claim, including incidental speakers.
                    // New source runs are disjoint from these cited portions of the cover.
                    var start = id++;
                    while (id <= window.LastSegment && WasCited(id))
                    {
                        id++;
                    }

                    references.Add(TranscriptWindowBuilder.FromRun(displayed, start, id - 1));
                    continue;
                }

                if (!IsSpeaker(id))
                {
                    id++;
                    continue;
                }

                var first = id++;
                while (id <= window.LastSegment && !WasCited(id) && IsSpeaker(id))
                {
                    id++;
                }

                additional.Add(TranscriptWindowBuilder.FromRun(displayed, first, id - 1));
            }
        }

        var latestReference = references.Count == 0 ? TimeSpan.Zero : references.Max(window => window.End);
        // Without one identified voice, keep the uncited remarks near the previous answer.
        var nearest = additional.Where(window => speaker is not null || Distance(window) <= TimeSpan.FromMinutes(1))
            .OrderBy(Distance)
            .ThenByDescending(window => window.Start).ToArray();
        return (references, nearest);

        TimeSpan Distance(TranscriptWindow window) => window.Start > latestReference ? window.Start - latestReference
            : window.End < latestReference ? latestReference - window.End : TimeSpan.Zero;
        bool IsSpeaker(int id) => original.Segments[id - 1] is { IsEmpty: false } segment
            && (speaker is null || SegmentSpeakers(segment).All(label => label == speaker));
        bool WasCited(int id) => sources.Any(range => range.First <= id && range.Last >= id);
    }

    private static string Excerpt(string text, int maxLength)
    {
        var length = Math.Min(text.Length, maxLength);
        if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length].Replace('\r', ' ').Replace('\n', ' ').Replace('[', '(').Replace(']', ')').Trim();
    }

    /// <summary>
    /// Whether two rename maps name every voice the same. Null and empty are one state — nobody
    /// has renamed anything — so a panel that never sees a rename never rebuilds its caches.
    /// </summary>
    private static bool NamesMatch(
        IReadOnlyDictionary<string, string>? built, IReadOnlyDictionary<string, string>? current)
    {
        var builtCount = built?.Count ?? 0;
        var currentCount = current?.Count ?? 0;
        if (builtCount != currentCount)
        {
            return false;
        }

        if (builtCount == 0)
        {
            return true;
        }

        foreach (var (label, name) in built!)
        {
            if (!current!.TryGetValue(label, out var other) || !string.Equals(name, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static int PromptChars(
        string question, IReadOnlyList<TranscriptWindow> evidence, AskConversationTurn? previous = null,
        string? recordingName = null, bool sectioned = false)
    {
        long chars = 4_096L + AnswerPromptSize.MeasureText(question);
        if (previous is not null)
        {
            chars += (long)AnswerPromptSize.MeasureText(previous.Question)
                + AnswerPromptSize.MeasureText(previous.Answer);
            if (previous.Speaker is { } speaker)
            {
                chars += AnswerPromptSize.MeasureText(speaker);
            }
        }

        if (recordingName is not null)
        {
            chars += AnswerPromptSize.MeasureText(recordingName);
        }

        if (sectioned)
        {
            chars += SummaryBudgetChars;
        }
        else
        {
            foreach (var window in evidence)
            {
                chars += (long)AnswerPromptSize.MeasureText(window.Text) + window.CitationId.Length + 4;
            }
        }

        return (int)Math.Min(chars, int.MaxValue);
    }

    private async Task<(AskRequest Request, string Text)> AnswerAsync(
        AskRequest request, TranscriptDocument citationTranscript, IReadOnlyDictionary<string, string>? names,
        ChatEntryViewModel entry, AskModePreference preference, bool allowIncompleteSummary, CancellationToken ct,
        SectionRecovery? recovery = null)
    {
        // A retry can create a new child after other passes have already generated text.
        // Every pass uses this selection. Settings changes apply to the next question.
        var selection = recovery?.Selection ?? _provider!.SelectEngine();
        _pendingEngineSelection = selection;
        AnswerModelChanged?.Invoke(this, EventArgs.Empty);
        while (true)
        {
            var sectioned = request.Mode == AnswerMode.MapReduce;
            var automaticWhole = request.Mode == AnswerMode.WholeTranscript && preference == AskModePreference.Automatic;
            var estimate = PromptChars(
                request.Question, request.Evidence, request.PreviousTurn, request.RecordingName, sectioned);
            var estimatedContext = AnswerContextBudget.ContextTokensFor(estimate);
            var contextLimit = request.Mode == AnswerMode.WholeTranscript
                ? AnswerContextBudget.Maximum
                : AnswerContextBudget.MaximumRetrievalAndSummaryContext;
            var context = automaticWhole ? AnswerContextBudget.Minimum : Math.Min(estimatedContext, contextLimit);
            if (recovery is not null)
            {
                context = Math.Max(context, recovery.ContextTokens);
            }

            await EnsureEngineAsync(entry, selection, context, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();

            if (sectioned)
            {
                var progress = recovery?.Progress
                    ?? new SummaryProgress(TranscriptSummaryBuilder.Partition(request.Evidence, SummaryBudgetChars));
                request = await PrepareSummaryAsync(request, citationTranscript, names, entry, selection,
                    progress, allowIncompleteSummary, ct)
                    .ConfigureAwait(true);
            }

            entry.SetSummaryCoverage(request.OmittedSummaryRanges);
            entry.Status = request.Mode switch
            {
                AnswerMode.WholeTranscript => "Reading the whole transcript…",
                AnswerMode.MapReduce => "Writing the summary…",
                _ => "Answering…",
            };
            try
            {
                var text = await ReadAnswerTextAsync(request, entry, selection, ct, stream: true, allowGrowth: !automaticWhole)
                    .ConfigureAwait(true);
                return (request, text);
            }
            catch (AnswerContextExceededException) when (automaticWhole && entry.StreamingText is null)
            {
                // A compact estimate can still miss the way a particular model tokenizes.
                // Restart the plan over the same evidence. The engine preflight ran before generation.
                ct.ThrowIfCancellationRequested();
                entry.RoutingNotice = "The transcript exceeds the model's context, so I’m reading it in sections.";
                request = request with { Mode = AnswerMode.MapReduce };
            }
        }
    }

    private async Task<string> ReadAnswerTextAsync(
        AskRequest request, ChatEntryViewModel entry, AnswerEngineSelection selection, CancellationToken ct,
        bool stream, bool allowGrowth = true)
    {
        // The progress callback captures the UI context. Intermediate text remains private.
        var progress = stream ? new Progress<AskProgress>(entry.OnProgress) : null;
        var text = new StringBuilder();
        var contextLimit = request.Mode == AnswerMode.WholeTranscript
            ? AnswerContextBudget.Maximum
            : AnswerContextBudget.MaximumRetrievalAndSummaryContext;
        var status = entry.Status;
        while (true)
        {
            try
            {
                await foreach (var chunk in _engine!.AskAsync(request, progress, ct).ConfigureAwait(true))
                {
                    text.Append(chunk);
                    if (stream)
                    {
                        entry.OnStreamed(text.ToString());
                    }
                }

                // Stop may arrive during the last update, after the engine's last check.
                ct.ThrowIfCancellationRequested();
                return text.ToString();
            }
            catch (AnswerContextExceededException overflow) when (allowGrowth && text.Length == 0
                && overflow.RequiredTokens <= contextLimit
                && AnswerContextBudget.ContextTokensForCount(overflow.RequiredTokens) > _engineContextTokens
                && overflow.AvailableTokens >= _engineContextTokens)
            {
                // Retry once with the measured allocation. A slot smaller than what we asked
                // for suggests a model or native server limit, so allocating more could be wasted.
                allowGrowth = false;
                ct.ThrowIfCancellationRequested();
                await EnsureEngineAsync(entry, selection, AnswerContextBudget.ContextTokensForCount(overflow.RequiredTokens), ct)
                    .ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                entry.Status = status;
            }
        }
    }

    private async Task<AskRequest> PrepareSummaryAsync(
        AskRequest request, TranscriptDocument citationTranscript, IReadOnlyDictionary<string, string>? names,
        ChatEntryViewModel entry, AnswerEngineSelection selection, SummaryProgress progress, bool allowIncomplete,
        CancellationToken ct)
    {
        var sections = progress.Sections;
        while (progress.NextSection < sections.Count)
        {
            ct.ThrowIfCancellationRequested();
            var i = progress.NextSection;
            entry.Status = $"Reading section {i + 1} of {sections.Count}…";
            var section = request with
            {
                PreviousTurn = null,
                Evidence = sections[i],
                SummaryStage = SummaryStage.Section,
            };
            try
            {
                progress.Notes.Add(await ReadSummaryNoteWithCorrectionAsync(section, citationTranscript, names, entry, selection, ct)
                    .ConfigureAwait(true));
                progress.NextSection++;
            }
            catch (AnswerContextExceededException) when (sections.Count < TranscriptSummaryBuilder.MaximumBatches
                && sections[i].Count > 1)
            {
                var split = sections[i].Count / 2;
                var remaining = sections[i].Skip(split).ToArray();
                sections[i] = sections[i].Take(split).ToArray();
                sections.Insert(i + 1, remaining);
            }
            catch (SummaryNoteValidationException)
            {
                var range = new OmittedSummaryRange(sections[i].Min(window => window.Start), sections[i].Max(window => window.End));
                progress.Omitted.Add(range);
                progress.NextSection++;
                if (!allowIncomplete)
                {
                    if (progress.Notes.Count == 0 && progress.NextSection == sections.Count)
                    {
                        throw new SummaryNoteValidationException("No sections produced verifiable notes after a retry.");
                    }

                    throw new SummaryCoverageException(new SectionRecovery(request, selection, _engineContextTokens, progress),
                        $"Could not verify notes for {FormatOmittedRange(range)} after a retry. You can continue without that interval.");
                }
            }
        }

        IReadOnlyList<TranscriptSummaryNote> notes = progress.Notes;
        if (notes.Count == 0)
        {
            throw new SummaryNoteValidationException("No sections produced verifiable notes after a retry.");
        }

        var groups = TranscriptSummaryBuilder.GroupNotes(notes, SummaryBudgetChars);
        var round = 0;
        while (groups.Count > 1)
        {
            var reduced = new List<TranscriptSummaryNote>();
            for (var i = 0; i < groups.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                entry.Status = $"Combining notes {i + 1} of {groups.Count}…";
                reduced.Add(await ReadSummaryNoteWithCorrectionAsync(request with
                {
                    PreviousTurn = null,
                    Evidence = groups[i].Evidence,
                    SummaryNotes = groups[i].Text,
                    SummaryStage = SummaryStage.Reduction,
                }, citationTranscript, names, entry, selection, ct).ConfigureAwait(true));
            }

            TranscriptSummaryBuilder.EnsureReductionProgress(notes, reduced, ++round);
            notes = reduced;
            groups = TranscriptSummaryBuilder.GroupNotes(notes, SummaryBudgetChars);
        }

        ct.ThrowIfCancellationRequested();
        return request with
        {
            Evidence = groups[0].Evidence,
            SummaryNotes = groups[0].Text,
            SummaryStage = SummaryStage.Synthesis,
            OmittedSummaryRanges = progress.Omitted.ToArray(),
        };
    }

    private static string FormatOmittedRange(OmittedSummaryRange range) =>
        $"{Timecode.Format(range.Start)}–{Timecode.Format(range.End)}";

    private async Task<TranscriptSummaryNote> ReadSummaryNoteWithCorrectionAsync(
        AskRequest request, TranscriptDocument citationTranscript, IReadOnlyDictionary<string, string>? names,
        ChatEntryViewModel entry, AnswerEngineSelection selection, CancellationToken ct)
    {
        try
        {
            return await ReadSummaryNoteAsync(request, citationTranscript, names, entry, selection, ct).ConfigureAwait(true);
        }
        catch (SummaryNoteValidationException)
        {
            ct.ThrowIfCancellationRequested();
            var previousStatus = entry.Status;
            entry.Status = "Retrying notes with stricter citation instructions…";
            try
            {
                return await ReadSummaryNoteAsync(request with { CorrectingSummaryNote = true }, citationTranscript, names, entry, selection, ct)
                    .ConfigureAwait(true);
            }
            finally
            {
                entry.Status = previousStatus;
            }
        }
    }

    private async Task<TranscriptSummaryNote> ReadSummaryNoteAsync(
        AskRequest request, TranscriptDocument citationTranscript, IReadOnlyDictionary<string, string>? names,
        ChatEntryViewModel entry, AnswerEngineSelection selection, CancellationToken ct)
    {
        // Intermediate prose stays out of the chat: it is not the user's answer, and a failed
        // or cancelled section must never leave a partial overview looking complete.
        var text = await ReadAnswerTextAsync(request, entry, selection, ct, stream: false).ConfigureAwait(true);
        return TranscriptSummaryBuilder.CreateNote(
            text, request.Transcript, request.Evidence, citationTranscript: citationTranscript,
            summaryNotesOnly: request.SummaryStage == SummaryStage.Reduction, speakerNames: names);
    }

    private async Task EnsureEngineAsync(
        ChatEntryViewModel entry, AnswerEngineSelection selection, int contextTokens, CancellationToken ct)
    {
        // The model, thinking mode, expert placement and context are fixed at child startup.
        if (_engine is not null
            && (!_engineReady || _engineSelection != selection || _engineContextTokens != contextTokens))
        {
            await DisposeAnswerEngineAsync().ConfigureAwait(true);
        }

        // The dispose above is a real await — it kills the old child and waits for it — and it is
        // the window a transcription start can slip through: Start on the Transcribe tab cancels
        // this ask the moment IsRunning goes true, but a continuation that did not look would
        // carry on to the unload below and tear the transcriber out from under the batch that
        // just borrowed it, mid-decode. The same re-check AskCore makes after the load, for the
        // same reason: a cancel that lands during an await is only as good as the first look
        // taken after it.
        ct.ThrowIfCancellationRequested();

        // R9, the decided half: the transcription model is always unloaded when the chat opens.
        // Always — not per model, not behind arithmetic about what would fit beside what, and
        // not only when the engine is cold: this sat below the reuse return until 2026-08-30,
        // so a Models-tab load between questions put the transcriber back beside the resident
        // child and every later ask sailed past the rule it exists to keep.
        if (_session is { IsLoaded: true })
        {
            await _session.UnloadAsync().ConfigureAwait(true);
            ResidencyNotice = "The transcription model was unloaded to make room for the ask "
                + "model. Transcribing again reloads it.";
        }

        ct.ThrowIfCancellationRequested();

        if (_engine is not null)
        {
            return;
        }

        entry.Status = "Loading the answering model…";
        _engine = _provider!.Create(selection, contextTokens);
        _engineSelection = selection;
        _engineContextTokens = contextTokens;
        await _engine.LoadAsync(ct).ConfigureAwait(true);

        // A release may arrive while loading, even if the loader never observes cancellation.
        // Check before the model can answer. AskCore disposes the cancelled cold load.
        ct.ThrowIfCancellationRequested();
        _engineReady = true;
        AnswerModelChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task DisposeAfterFailureAsync()
    {
        try
        {
            await DisposeAnswerEngineAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ResidencyNotice = $"The answering model could not be unloaded. {exception.Message}";
        }
    }

    private async Task DisposeAnswerEngineAsync()
    {
        if (_engine is not { } engine)
        {
            return;
        }

        _engineReady = false;
        AnswerModelChanged?.Invoke(this, EventArgs.Empty);
        await engine.DisposeAsync().ConfigureAwait(true);
        _engine = null;
        _engineSelection = null;
        AnswerModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Lets go of the language model — the child process is killed, which is the one unload that
    /// cannot leak. Waits for an active request's cleanup, including a cold load whose engine is
    /// not yet published. Called before recogniser loads, at batch start and when the window closes.
    /// </summary>
    public Task ReleaseEngineAsync(string? reason = null)
    {
        // An ask still inside its cold load has no engine yet, but taking it down deserves the
        // same sentence — "Stopped." with no explanation reads as a defect, not a policy.
        var hadModelWork = _engine is not null || _asking is not null;
        if (reason is not null && hadModelWork)
        {
            ResidencyNotice = reason;
        }

        // A transcription start and its model load can both request the same eviction. Every
        // caller must await the actual release, rather than a second DisposeAsync that returns
        // early while the first one is still unloading the child.
        if (_releaseTask is { IsCompleted: false } releasing)
        {
            return releasing;
        }

        _releaseTask = ReleaseEngineCoreAsync();
        return _releaseTask;
    }

    private async Task ReleaseEngineCoreAsync()
    {
        _isReleasingEngine = true;
        NotifySearchMoreAvailability();
        AskCommand.NotifyCanExecuteChanged();
        AnswerModelChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            _asking?.Cancel();

            // Cancelling a cold load does not unload its engine. Wait for the active ask's
            // cleanup before disposing any remaining child.
            await (_askFinished?.Task ?? Task.CompletedTask).ConfigureAwait(true);
            await DisposeAnswerEngineAsync().ConfigureAwait(true);
        }
        finally
        {
            _isReleasingEngine = false;
            NotifySearchMoreAvailability();
            AskCommand.NotifyCanExecuteChanged();
            AnswerModelChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The wiring's half of the symmetric residency rule: a transcription starting
    /// mid-chat takes the language model down with a line saying so.</summary>
    public Task OnTranscriptionStartedAsync() =>
        ReleaseEngineAsync("The ask model was unloaded while transcribing: your next question reloads it.");

    /// <summary>Manual loads and batch autoloads both release the ask model before loading.</summary>
    public Task OnTranscriptionModelLoadingAsync() =>
        ReleaseEngineAsync("The ask model was unloaded for the transcriber. Your next question reloads it.");

    private Task CopyAsync(string text) => CopyToClipboard?.Invoke(text)
        ?? Task.FromException(new InvalidOperationException("The clipboard is unavailable."));
}

/// <summary>One question and whatever became of it: a stream, then bullets or an abstention or a
/// failure — exactly one of the three, and the raw stream is never left looking like an answer.</summary>
public sealed partial class ChatEntryViewModel : ObservableObject
{
    /// <summary>
    /// What an uncited claim wears, on screen and in an email alike — the two must agree, or the
    /// same sentence reads more confident in one than the other.
    /// </summary>
    public const string UncitedNotice = "[unverified]";

    /// <summary>
    /// What an uncited *opening* sentence wears instead. The maintainer's decision, 2026-08-25:
    /// a lead is a topic sentence over claims that do carry times, so "[unverified]" reports on
    /// the wrong thing — nothing failed a check, there was simply no citation to check. The
    /// marker stays because a lead can still assert more than its bullets support; only the
    /// wording changes, to what is actually true of it.
    /// </summary>
    public const string LeadUncitedNotice = "[not separately checked]";

    private readonly Func<string, Task> _copy;
    private readonly DateTimeOffset _askedAt = DateTimeOffset.Now;
    private string? _copyText;
    private Func<Task>? _broaderSearch;
    private Func<bool>? _canBroadenSearch;
    private Func<Task>? _continueSummary;
    private Func<bool>? _canContinueSummary;

    [ObservableProperty]
    private string? _status;

    /// <summary>
    /// The model is reasoning and no answer text exists yet — the stretch the typing-indicator
    /// dots cover, because a silent panel over a thinking model reads as a hang.
    /// </summary>
    [ObservableProperty]
    private bool _isThinking;

    /// <summary>
    /// Set when the router answered a whole-recording question from retrieval anyway, so a thin
    /// answer is not read as the recording being thin. Null otherwise — the provenance line
    /// already says which mode ran, and a notice on every question teaches nobody anything.
    /// </summary>
    [ObservableProperty]
    private string? _routingNotice;

    [ObservableProperty]
    private string? _referenceNotice;

    [ObservableProperty]
    private string? _coverageNotice;

    [ObservableProperty]
    private string? _streamingText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OffersBroaderSearch))]
    [NotifyPropertyChangedFor(nameof(OffersSummaryContinuation))]
    [NotifyCanExecuteChangedFor(nameof(SearchMoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(ContinueSummaryCommand))]
    private bool _isDone;

    [ObservableProperty]
    private bool _abstained;

    [ObservableProperty]
    private string? _failure;

    [ObservableProperty]
    private string? _copyFailure;

    [ObservableProperty]
    private string? _modelLine;

    public ChatEntryViewModel(string question, Func<string, Task> copy)
    {
        Question = question;
        _copy = copy;
    }

    public string Question { get; }

    public ObservableCollection<AnswerBulletViewModel> Bullets { get; } = [];

    public ObservableCollection<SourceRowViewModel> Sources { get; } = [];

    /// <summary>The overview's framing sentence, chips and all, or null when there was none.</summary>
    [ObservableProperty]
    private AnswerBulletViewModel? _lead;

    public bool HasLead => Lead is not null;

    public bool HasBullets => Bullets.Count > 0;

    public bool HasSources => Sources.Count > 0;

    public bool CanCopy => IsDone && Failure is null && _copyText is not null;

    public bool OffersBroaderSearch => IsDone && _broaderSearch is not null;

    public bool CanSearchMore => OffersBroaderSearch && _canBroadenSearch?.Invoke() == true;

    internal void OfferBroaderSearch(Func<Task> search, Func<bool> canSearch)
    {
        _broaderSearch = search;
        _canBroadenSearch = canSearch;
    }

    [RelayCommand(CanExecute = nameof(CanSearchMore))]
    private Task SearchMore() => CanSearchMore && _broaderSearch is { } search ? search() : Task.CompletedTask;

    public bool OffersSummaryContinuation => IsDone && _continueSummary is not null;

    public bool CanContinueSummary => OffersSummaryContinuation && _canContinueSummary?.Invoke() == true;

    internal void OfferSummaryContinuation(Func<Task> resume, Func<bool> canResume)
    {
        _continueSummary = resume;
        _canContinueSummary = canResume;
    }

    [RelayCommand(CanExecute = nameof(CanContinueSummary))]
    private Task ContinueSummary() => CanContinueSummary && _continueSummary is { } resume ? resume() : Task.CompletedTask;

    internal void ResumeSummary()
    {
        Failure = null;
        IsDone = false;
        _continueSummary = null;
        _canContinueSummary = null;
    }

    internal void SetSummaryCoverage(IReadOnlyList<OmittedSummaryRange>? omitted)
    {
        if (omitted is not { Count: > 0 })
        {
            return;
        }

        CoverageNotice = "Incomplete summary. Omitted transcript intervals: "
            + string.Join(", ", omitted.Select(range => $"{Timecode.Format(range.Start)}–{Timecode.Format(range.End)}"))
            + ".";
    }

    /// <summary>What the abstention says. One sentence, no apology, no invention.</summary>
    public string AbstainedText { get; private set; } =
        "No answer was found in the transcript passages checked. Try rephrasing your question.";

    public void OnProgress(AskProgress progress)
    {
        // A report that arrives after the answer has: Progress<T> posts each one through the
        // synchronisation context, so the last prefill report can land behind the completion
        // that already cleared the status line, and it wrote "Reading the transcript… 100%"
        // back under a finished answer, where it stayed. The same race the queue row guards
        // against with a lock; here the answer is simply that a done entry has nothing left to
        // report.
        if (IsDone)
        {
            return;
        }

        if (progress.GeneratedTokens > 0)
        {
            // Answer text is arriving; the stream itself is the indicator now.
            IsThinking = false;
            return;
        }

        if (progress.ThinkingTokens > 0)
        {
            IsThinking = true;
            Status = null;
            return;
        }

        if (progress.PrefillFraction is { } fraction)
        {
            Status = string.Create(
                CultureInfo.InvariantCulture, $"Reading the transcript… {fraction * 100:F0}%");
        }
    }

    public void OnStreamed(string textSoFar)
    {
        Status = null;
        IsThinking = false;
        StreamingText = textSoFar;
    }

    public void Complete(
        AnswerDocument answer,
        AnswerValidation validation,
        IReadOnlyList<TranscriptWindow> evidence,
        TranscriptDocument document,
        Action<TimeSpan> seekAndPlay,
        IReadOnlyList<OmittedSummaryRange>? omitted = null)
    {
        StreamingText = null;
        Status = null;
        IsThinking = false;
        Abstained = answer.Abstained;

        if (validation.Lead is { } lead)
        {
            Lead = new AnswerBulletViewModel(lead, seekAndPlay);
        }

        foreach (var bullet in validation.Bullets)
        {
            Bullets.Add(new AnswerBulletViewModel(bullet, seekAndPlay));
        }

        foreach (var (window, rank) in evidence.Select((window, index) => (window, index + 1)))
        {
            var citation = CitationValidator.Resolve(new Citation
            {
                Raw = window.CitationId,
                StartSegment = window.FirstSegment,
                EndSegment = window.LastSegment,
            }, document);
            Sources.Add(new SourceRowViewModel(window, rank, citation.Check.CanAnchor, seekAndPlay));
        }

        SetSummaryCoverage(omitted);

        ModelLine = BuildModelLine(answer, document, CoverageNotice is not null);
        _copyText = BuildCopyText(answer, validation, document);
        IsDone = true;

        OnPropertyChanged(nameof(HasLead));
        OnPropertyChanged(nameof(HasBullets));
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(CanCopy));
        CopyCommand.NotifyCanExecuteChanged();
    }

    public void Fail(string message)
    {
        StreamingText = null;
        Status = null;
        IsThinking = false;
        Failure = message;
        IsDone = true;
        OnPropertyChanged(nameof(CanCopy));
        CopyCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Empty retrieval's outcome: the abstention, reached without loading any model — and with
    /// no model line or copy, because nothing generated anything.
    /// </summary>
    public void AbstainWithoutAsking(string? message = null)
    {
        StreamingText = null;
        Status = null;
        IsThinking = false;
        if (message is not null)
        {
            AbstainedText = message;
            OnPropertyChanged(nameof(AbstainedText));
        }
        Abstained = true;
        IsDone = true;
        OnPropertyChanged(nameof(CanCopy));
        CopyCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private async Task Copy()
    {
        if (!CanCopy || _copyText is not { } text)
        {
            return;
        }

        CopyFailure = null;
        try
        {
            await _copy(text).ConfigureAwait(true);
        }
        catch (Exception)
        {
            CopyFailure = "Couldn’t copy the answer to the clipboard. Try again.";
        }
    }

    private static string BuildModelLine(AnswerDocument answer, TranscriptDocument document, bool incomplete)
    {
        var name = answer.ModelId ?? "a language model";
        var backend = answer.Backend switch
        {
            ComputeBackend.Vulkan => "vulkan build (offload unverified)",
            ComputeBackend.Cuda => "cuda build (offload unverified)",
            _ => answer.Backend?.ToString().ToLowerInvariant(),
        };
        var parts = string.Join(", ", new[] { answer.Quantisation, backend }.Where(p => !string.IsNullOrEmpty(p)));
        var model = parts.Length > 0 ? $"{name} ({parts})" : name;

        // How much of the recording the answer could have seen is provenance, not decoration:
        // these are three different claims about coverage, and a survey is neither of the other
        // two — it read a little of all of it, where retrieval reads all of a little.
        var scope = answer.Mode switch
        {
            AnswerMode.WholeTranscript => "from the whole transcript",
            AnswerMode.MapReduce => incomplete ? "from summaries of the included transcript sections"
                : "from summaries of every transcript section",
            AnswerMode.Survey => "from an even sample across the whole recording",
            _ => "from retrieved parts of the transcript",
        };
        return $"Generated by {model} {scope}. Evidence came from the {EvidenceVersion(document)}. "
            + "The answer is not transcribed speech.";
    }

    internal static string EvidenceVersion(TranscriptDocument document)
    {
        if (document.IsTranslated)
        {
            return document.TranslationModelId is { } translator ? $"English translation by {translator}" : "English translation";
        }

        return document.TidyModelId is { } tidier ? $"tidied transcript by {tidier}" : "original transcript";
    }

    /// <summary>
    /// The rendered form an email gets (decision 5): the generated-not-transcribed line first,
    /// then each claim with a plain timestamp and — only where the check verified it — the
    /// verbatim quote, then the provenance of both models and the date. Never a clickable
    /// reference, and never unverified text dressed as transcript.
    /// </summary>
    private string BuildCopyText(AnswerDocument answer, AnswerValidation validation, TranscriptDocument document)
    {
        var text = new StringBuilder();
        text.AppendLine("Generated by a language model, not transcribed speech.");
        text.AppendLine();
        text.Append("Q: ").AppendLine(Question);
        text.AppendLine();

        if (CoverageNotice is not null)
        {
            text.AppendLine(CoverageNotice);
            text.AppendLine();
        }

        if (Abstained)
        {
            text.AppendLine(AbstainedText);
        }

        // The opening sentence keeps its place at the top and its times with it: an email that
        // opened with the claims would lose what the answer actually said. Marked when it
        // anchors nothing — in the lead's own words, not a bullet's — because an email that
        // quietly dropped the marker would make the same sentence read more confident away from
        // the application than inside it.
        if (validation.Lead is { } lead)
        {
            var leadTimes = lead.Citations.Where(c => c.Check.CanAnchor).ToList();
            text.Append(leadTimes.Count > 0
                ? "[" + string.Join("; ", leadTimes.Select(c => Range(c.Start!.Value, c.End!.Value))) + "] "
                : LeadUncitedNotice + " ");

            text.Append(lead.Text);
            AppendCopyCaveats(text, lead, hasTimestamp: leadTimes.Count > 0);

            text.AppendLine();
            text.AppendLine();
        }

        foreach (var bullet in validation.Bullets)
        {
            text.Append("- ");

            var resolved = bullet.Citations.Where(c => c.Check.CanAnchor).ToList();
            if (resolved.Count > 0)
            {
                text.Append('[')
                    .Append(string.Join("; ", resolved.Select(c => Range(c.Start!.Value, c.End!.Value))))
                    .Append("] ");
            }
            else
            {
                text.Append(UncitedNotice).Append(' ');
            }

            if (bullet.Label is { } label)
            {
                text.Append(label).Append(": ");
            }

            // The quote is inside this text, in quotation marks, where the model wrote it — so
            // appending it again would print it twice. What the copied form still owes a reader
            // is the caveat when the check did not pass, since an email carries no tooltip.
            text.Append(bullet.Text);
            AppendCopyCaveats(text, bullet, hasTimestamp: resolved.Count > 0);

            text.AppendLine();
        }

        text.AppendLine();
        text.Append(ModelLine).AppendLine();

        // The transcript pin, from decision 5: source name and ASR provenance alone cannot say
        // *which segmentation* the timestamps above resolve against — transcribe the same audio
        // again with another model and the same ids point at different words while looking
        // perfectly fine. The segment count and hash prefix are what distinguish them, in the
        // lab pin's own rendering (12 hex chars, `scripts/measure-answers.ps1`). Absent from
        // this line until 2026-08-30, in the one export the feature has.
        var askedOf = document.SourceName ?? "the open recording";
        var transcriber = document.ModelId is { } asr
            ? $"{asr}{(document.Quantisation is { } q ? $" ({q})" : string.Empty)}"
            : "an unknown model";
        text.Append("Asked of ").Append(askedOf)
            .Append(" (").Append(document.Segments.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" segments, sha256 ").Append(document.SegmentsSha256().AsSpan(0, 12)).Append("…)")
            .Append(", in its ").Append(EvidenceVersion(document))
            .Append(", transcribed by ")
            .Append(transcriber)
            .Append(". Question asked on ")
            .Append(_askedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .AppendLine();

        return text.ToString();
    }

    private static void AppendCopyCaveats(StringBuilder text, ResolvedBullet bullet, bool hasTimestamp)
    {
        // Leads and bullets carry the same checks. Preserve every caveat when copied so a
        // sentence cannot read more confident away from the application than inside it.
        if (hasTimestamp && bullet.Citations.Any(c => c.Citation.IsUncitedMarker))
        {
            text.Append(" [the model marked part of this claim as unsupported]");
        }

        if (bullet.Citations.Any(c => !c.Citation.IsUncitedMarker && !c.Check.Resolves))
        {
            text.Append(" [a citation could not be resolved]");
        }

        if (bullet.Citations.Any(c => c.Check.ShownToModel == false))
        {
            text.Append(" [the model cited a part it was not shown]");
        }

        if (bullet.Citations.Any(c => c.Check.ShownToModel == true && !c.Check.MatchesEvidenceLabel
            && c.Check.NonEmpty && c.Check.WithinDuration && c.Check.OrderedTime))
        {
            text.Append(" [a citation used an unsupported part of a source label]");
        }

        foreach (var passage in bullet.Citations.Select(c => c.FullPassage).OfType<(TimeSpan Start, TimeSpan End)>().Distinct())
        {
            text.Append(" [full source passage ").Append(Range(passage.Start, passage.End)).Append(']');
        }

        if (bullet.Citations.Any(c => c.Check.Resolves && c.Check.ShownToModel != false && !c.Check.NonEmpty))
        {
            text.Append(" [cited part contains no transcript text]");
        }

        if (bullet.Citations.Any(c => c.Check.Resolves && c.Check.ShownToModel != false && !c.Check.WithinDuration))
        {
            text.Append(" [cited part extends past the end of the recording]");
        }

        if (bullet.Citations.Any(c => c.Check.Resolves && c.Check.ShownToModel != false && !c.Check.OrderedTime))
        {
            text.Append(" [cited part has invalid timestamps]");
        }

        if (AnswerBulletViewModel.QuoteCaveatFor(bullet) is { } quoteCaveat)
        {
            text.Append(" [").Append(quoteCaveat).Append(']');
        }
    }

    private static string Range(TimeSpan start, TimeSpan end) =>
        end - start > TimeSpan.FromSeconds(1)
            ? $"{Timecode.Format(start)}–{Timecode.Format(end)}"
            : Timecode.Format(start);
}

/// <summary>One claim: its text, its verified-or-not quote, and the chips that seek.</summary>
public sealed class AnswerBulletViewModel
{
    public AnswerBulletViewModel(ResolvedBullet bullet, Action<TimeSpan> seekAndPlay)
    {
        Label = bullet.Label;
        Text = bullet.Text;
        Quote = bullet.Bullet.Quote;
        QuoteVerified = bullet.QuoteFound == true;
        QuoteChecked = bullet.QuoteFound is not null;
        Citations = [.. bullet.Citations.Select(c => new CitationChipViewModel(c, seekAndPlay))];
        IsUncited = bullet.Bullet.IsUncited || bullet.Citations.All(c => !c.Check.CanAnchor);

        HasUncheckedQuotedText = bullet.HasUnverifiedOrdinaryQuote;
        QuoteCaveat = QuoteCaveatFor(bullet);
    }

    public string? Label { get; }

    public string Text { get; }

    public string? Quote { get; }

    /// <summary>True when the quote was found verbatim in the cited span. An unverified quote is
    /// still shown — it is what the model said — but marked, never silently trusted.</summary>
    public bool QuoteVerified { get; }

    /// <summary>Whether any citation resolved to a span the quote could be checked against. A
    /// claim citing only <c>[?]</c> was never checked, which is not the same as failing.</summary>
    public bool QuoteChecked { get; }

    public IReadOnlyList<CitationChipViewModel> Citations { get; }

    /// <summary>Nothing on this claim resolves; it renders with the unresolved marker.</summary>
    public bool IsUncited { get; }

    public bool HasLabel => Label is not null;

    public bool HasQuote => Quote is not null;

    /// <summary>
    /// The bullet has ordinary quotation marks that could not be tied to its cited text.
    /// </summary>
    public bool HasUncheckedQuotedText { get; }

    /// <summary>
    /// What the quote check found, when it did not pass. The failing case says *cited time*
    /// rather than *transcript*, because that is what was searched: the check runs against the
    /// span the citation names, and the words are often really in the recording a few seconds
    /// away — observed 2026-08-25, a real bullet quoting "Just Ship It mentality" from 09:57
    /// under a citation covering 10:00 onwards. "Not in the transcript" would be a claim about
    /// the recording that nothing here established. The last case is quoted words that arrived
    /// outside the convention and so were never checked at all — an absence, stated as one.
    /// </summary>
    public string? QuoteCaveat { get; }

    internal static string? QuoteCaveatFor(ResolvedBullet bullet)
    {
        string? primary = bullet.Bullet.Quote is null || bullet.QuoteFound == true
            ? null
            : bullet.QuoteDependsOnTidyReplacement
                ? "quote unverified because transcript cleanup changed the wording"
                : bullet.QuoteFound == false
                    ? "the quoted words are not at the time cited"
                    : bullet.Citations.Any(c => c.Check.ShownToModel == false)
                        ? "quote not checked: cited part was not shown to the model"
                        : "quote not checked: no place in the recording to check it against";
        var uncheckedText = !bullet.HasUnverifiedOrdinaryQuote
            ? null
            : bullet.Bullet.Quote is null
                ? "the ordinary quoted words could not be verified"
                : "other ordinary quoted words could not be verified";

        var uncheckedTime = bullet.HasUnverifiedTime ? "a time written by the model was not verified" : null;
        var caveats = new[] { primary, uncheckedText, uncheckedTime, bullet.SupportCaveat }.OfType<string>().ToArray();
        return caveats.Length == 0 ? null : string.Join("; ", caveats);
    }
}

/// <summary>One citation as a chip: a time that seeks, or the unresolved marker that does not.</summary>
public sealed partial class CitationChipViewModel
{
    private readonly Action<TimeSpan> _seekAndPlay;
    private readonly TimeSpan? _start;

    public CitationChipViewModel(ResolvedCitation citation, Action<TimeSpan> seekAndPlay)
    {
        _seekAndPlay = seekAndPlay;
        IsResolved = citation.Check.CanAnchor || citation.FullPassage is not null;
        _start = citation.Check.CanAnchor ? citation.Start : citation.FullPassage?.Start;

        Display = citation.FullPassage is { } passage
            ? $"Full passage {Timecode.Format(passage.Start)}–{Timecode.Format(passage.End)}"
            : citation.Check.CanAnchor
            ? citation.End!.Value - citation.Start!.Value > TimeSpan.FromSeconds(1)
                ? $"{Timecode.Format(citation.Start.Value)}–{Timecode.Format(citation.End.Value)}"
                : Timecode.Format(citation.Start.Value)
            : "?";

        Detail = citation.Check.ShownToModel == false
            ? "The model cited a part it was not shown."
            : !citation.Check.Resolves ? "The model gave no place in the recording for this."
            : !citation.Check.NonEmpty ? "Points at silence."
            : !citation.Check.OrderedTime ? "The cited part has invalid timestamps."
            : !citation.Check.WithinDuration ? "Points past the end of the recording."
            : citation.FullPassage is not null ? "The model gave an unsupported narrower citation. Click to hear the full passage."
            : !citation.Check.MatchesEvidenceLabel ? "The citation used an unsupported part of a source label."
            : citation.Check.QuoteUsesTidyReplacement ? "Transcript cleanup changed the wording of this quote."
            : citation.Check.QuoteMatches == false ? "The quoted words are not at this place."
            : "Click to listen from here.";
    }

    /// <summary>The rendered time — resolved by the application from the cited segments, exactly
    /// as the rule requires. The model's own output never reaches this string.</summary>
    public string Display { get; }

    public string Detail { get; }

    public bool IsResolved { get; }

    [RelayCommand(CanExecute = nameof(IsResolved))]
    private void Seek()
    {
        if (_start is { } start)
        {
            _seekAndPlay(start);
        }
    }
}

/// <summary>One row of the Sources expander: what the model was shown, in rank order.</summary>
public sealed partial class SourceRowViewModel
{
    private readonly Action<TimeSpan> _seekAndPlay;
    private readonly TimeSpan _start;

    public SourceRowViewModel(TranscriptWindow window, int rank, bool canSeek, Action<TimeSpan> seekAndPlay)
    {
        _seekAndPlay = seekAndPlay;
        _start = window.Start;
        Rank = rank;
        CanSeek = canSeek;
        TimeRange = canSeek ? $"{Timecode.Format(window.Start)}–{Timecode.Format(window.End)}" : "Time unavailable";
        Snippet = window.Preview(120);
    }

    public int Rank { get; }

    public string TimeRange { get; }

    public string Snippet { get; }

    public bool CanSeek { get; }

    [RelayCommand(CanExecute = nameof(CanSeek))]
    private void Seek()
    {
        if (CanSeek)
        {
            _seekAndPlay(_start);
        }
    }
}
