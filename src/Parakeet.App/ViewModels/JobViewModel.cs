using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;

namespace Parakeet.App.ViewModels;

/// <summary>One file in the queue.</summary>
public sealed partial class JobViewModel : ObservableObject
{
    private readonly FinishedTranscriptLines _lines = [];
    private readonly FinishedTranscriptLines _translatedLines = [];
    private readonly FinishedTranscriptLines _tidiedLines = [];
    private TimeSpan? _duration;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished))]
    [NotifyPropertyChangedFor(nameof(ProgressLabel))]
    [NotifyPropertyChangedFor(nameof(TranscriptNotice))]
    private JobState _state = JobState.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressLabel))]
    private double _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressLabel))]
    private bool _isIndeterminate;

    [ObservableProperty]
    private string _status = "Waiting";

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string? _warning;

    /// <summary>
    /// Which model and which backend produced this row's speaker labels, or null on a run that did
    /// not label any.
    /// </summary>
    /// <remarks>Speaker provenance reports the backend. Warning text is reserved for issues.</remarks>
    [ObservableProperty]
    private string? _speakerProvenance;

    /// <summary>
    /// Which model and which backend produced this row's English, or null on a run that did not
    /// translate.
    /// </summary>
    /// <remarks>Translation and speaker passes can run and fail independently.</remarks>
    [ObservableProperty]
    private string? _translationProvenance;

    /// <summary>Which model and backend tidied this row's transcript, or null on a run that did not tidy.</summary>
    [ObservableProperty]
    private string? _tidyProvenance;

    [ObservableProperty]
    private string _transcript = string.Empty;

    /// <summary>
    /// The English transcript, when the run was a translated one, and empty when it was not.
    /// </summary>
    /// <remarks>Keeping the spoken text lets readers compare the two panes.</remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslation))]
    private string _translatedTranscript = string.Empty;

    /// <summary>
    /// The tidied transcript, when the run tidied, and empty when it did not. Beside
    /// <see cref="Transcript"/> for the reason the English is: an edited version of the transcript
    /// never replaces it, in the window or in the file names.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTidy))]
    private string _tidiedTranscript = string.Empty;

    /// <summary>
    /// Serialises a progress report against completion. On the UI thread the two cannot interleave
    /// — <c>Progress&lt;T&gt;</c> posts through the synchronisation context — but a host without one
    /// delivers the report on a pool thread, and a report that read "not finished" before
    /// <see cref="Complete"/> ran and wrote its status after it left a done row saying
    /// "Transcribing 00:00:03" under a state of Completed. Seen in the test host, 2026-08-22.
    /// </summary>
    private readonly object _gate = new();

    public JobViewModel(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        DisplayName = FileName;
    }

    public string Path { get; private set; }

    public string FileName { get; private set; }

    /// <summary>
    /// The link this row was fetched from, or null for a file somebody dropped in.
    /// </summary>
    /// <remarks>
    /// Kept because the audio on disk is only half of what a link gives you: the Ask tab streams
    /// the picture from here rather than downloading it, so a three-hour video costs a few
    /// megabytes of audio and nothing else. It is also what the row shows instead of a temporary
    /// file name nobody chose.
    /// </remarks>
    public string? SourceUrl { get; init; }

    /// <summary>Whether this row came from a link rather than from a file.</summary>
    public bool IsFromUrl => SourceUrl is not null;

    /// <summary>
    /// What the queue calls this row: the title the site gave it for a link, the file name
    /// otherwise.
    /// </summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// How long the recording is, read from its header when it was queued, or null when that could
    /// not be answered from the header.
    /// </summary>
    /// <remarks>
    /// A property of the file rather than of a run, which is why <see cref="Reset"/> leaves it
    /// alone: running a file a second time does not change its length. It is what the window's
    /// long-recording warning is computed over, and it has to exist before anything is decoded —
    /// the point of that warning is that it is readable while there is still a decision to make.
    /// </remarks>
    public TimeSpan? Duration
    {
        get => _duration;
        init => _duration = value;
    }

    internal void RestoreLinkAudio(string path, TimeSpan? duration)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        _duration = duration;
        if (State is JobState.Failed or JobState.Cancelled)
        {
            Reset(keepTranscript: true);
        }

        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Duration));
    }

    public List<string> OutputFiles { get; } = [];

    /// <summary>
    /// The transcript as the window draws it: one entry per sentence where a segment's word timings
    /// can tell its sentences apart, otherwise one per segment, each carrying its speaker as a chip
    /// rather than as a prefix on the text.
    /// </summary>
    /// <remarks>
    /// Beside <see cref="Transcript"/> rather than instead of it. That string is what a person
    /// copies out of the window and what the pipeline's own tests pin; this is the view's shape.
    /// The sentence cut is <see cref="TranscriptLineViewModel.LinesFor"/>'s, applied here and on the
    /// pane that fills mid-decode alike; the document's segments are not touched by it.
    /// </remarks>
    public ObservableCollection<TranscriptLineViewModel> Lines => _lines;

    /// <summary>
    /// The English transcript in the same shape, empty on a run that did not translate. Speakers
    /// and their chips are carried across unchanged, because translating a line does not change
    /// whose line it is — an invariant <c>TranscriptTranslation</c> enforces rather than assumes.
    /// </summary>
    public ObservableCollection<TranscriptLineViewModel> TranslatedLines => _translatedLines;

    /// <summary>
    /// The tidied transcript in the same shape, empty on a run that did not tidy. Unlike the
    /// English these lines carry word timings — every kept word maps to the spoken word it came
    /// from — so the Ask tab marks the word being said on this pane too.
    /// </summary>
    public ObservableCollection<TranscriptLineViewModel> TidiedLines => _tidiedLines;

    /// <summary>
    /// The voices in this recording, in the order they are first heard — which is the order their
    /// colours were assigned in, and the order the diariser numbers them in.
    /// </summary>
    /// <remarks>
    /// The same objects the lines of both panes point at, so a name typed here reaches every cue
    /// of that speaker in both panes at once. Empty on a transcript that was never labelled, which
    /// is what the window reads to decide whether to offer any of this at all.
    /// </remarks>
    public System.Collections.ObjectModel.ObservableCollection<SpeakerViewModel> Speakers { get; } = [];

    /// <summary>
    /// The transcript as the engine wrote it, kept so that it can be rendered again later.
    /// </summary>
    /// <remarks>
    /// Muxing uses the spoken document with the current speaker names. Reset can keep the previous transcript during a rerun.
    /// </remarks>
    public TranscriptDocument? Document { get; private set; }

    /// <summary>
    /// The English document, kept when the run translated so the Export button can write English
    /// files after the fact; null when it did not. A rerun may keep this with the source.
    /// </summary>
    public TranscriptDocument? TranslatedDocument { get; private set; }

    /// <summary>The tidied document, kept when the run tidied so Export can write it; null otherwise.</summary>
    public TranscriptDocument? TidiedDocument { get; private set; }

    /// <summary>Whether there is a transcript to put back inside the recording.</summary>
    public bool CanExport => Document is not null;

    // OutputFiles also includes muxes and files left by a failed export. Only a complete
    // transcript export establishes a baseline, and reverting a rename restores it.
    internal string[]? ExportedSpeakerNames { get; set; }

    internal bool HasUnexportedTranscript => Document is not null
        && (ExportedSpeakerNames is null || !Speakers.Select(s => s.Name).SequenceEqual(ExportedSpeakerNames));

    /// <summary>
    /// The retained transcript with the reader's names on it, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Built at the moment it is asked for rather than kept alongside, so it cannot go stale
    /// against a name typed a second ago. Where nobody has renamed anything this is the retained
    /// document itself — <c>WithSpeakerNames</c> returns its argument when the map changes nothing.
    /// </remarks>
    public TranscriptDocument? Named() =>
        Document?.WithSpeakerNames(RenamedVoices());

    /// <summary>The English document under the same names, or null when the run did not translate.</summary>
    public TranscriptDocument? NamedTranslation() =>
        TranslatedDocument?.WithSpeakerNames(RenamedVoices());

    /// <summary>The tidied document under the same names, or null when the run did not tidy.</summary>
    public TranscriptDocument? NamedTidy() =>
        TidiedDocument?.WithSpeakerNames(RenamedVoices());

    /// <summary>
    /// The reader's names for the labelled voices, label → name, renamed rows only. Public since
    /// 2026-08-30 for the Ask panel, which runs its questions over the named document so the
    /// model attributes claims in the reader's own names rather than in labels they renamed away.
    /// </summary>
    public Dictionary<string, string> RenamedVoices() =>
        Speakers
            .Where(voice => voice.IsRenamed)
            .ToDictionary(voice => voice.Label, voice => voice.Name, StringComparer.Ordinal);

    /// <summary>
    /// Whether this row has an English transcript to switch to. What the pane switcher's
    /// visibility hangs on: a run that did not translate gets no switcher rather than a dead
    /// second pill.
    /// </summary>
    public bool HasTranslation => TranslatedTranscript.Length > 0;

    /// <summary>Whether this row has a tidied transcript to switch to.</summary>
    public bool HasTidy => TidiedTranscript.Length > 0;

    public bool IsFinished => State is JobState.Completed or JobState.Failed or JobState.Cancelled;

    /// <summary>
    /// What the transcript area says of this row while the row has no lines to show it.
    /// </summary>
    /// <remarks>
    /// Read only when <see cref="Lines"/> is empty — the view hides it the moment a line lands —
    /// so each sentence has only to be true of a row with no words yet, and says which of the
    /// five reasons for that this is. The finished case is the recording nobody spoke in: a run
    /// that completed with nothing to draw is not an error, and the row's own warning line
    /// carries whatever the pipeline said about it.
    /// </remarks>
    public string TranscriptNotice => State switch
    {
        JobState.Pending => "Waiting for Start. The words appear here as the file is decoded.",
        JobState.Running => "Decoding. The first words appear here as soon as they are recognised.",
        JobState.Failed => "This file could not be transcribed. The row in the queue says why.",
        JobState.Cancelled => "This run was cancelled before any words were recognised.",
        _ => "Nothing was recognised in this file, so there is no transcript to show.",
    };

    /// <summary>
    /// The percentage shown beside the file name while it is being transcribed, or null when there
    /// is no honest number to show.
    /// </summary>
    public string? ProgressLabel =>
        State is JobState.Running && !IsIndeterminate
            ? Progress.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + "%"
            : null;

    public void Apply(TranscriptionProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        lock (_gate)
        {
            ApplyCore(progress);
        }
    }

    private void ApplyCore(TranscriptionProgress progress)
    {
        // Progress<T> posts through the synchronisation context, so a report raised just before
        // the job finished can arrive just after it. Without this guard that late report puts a
        // completed job back into "Running" and it stays there — the file is transcribed, the
        // output is written, and the row says "Transcribing…" for ever.
        if (IsFinished)
        {
            return;
        }

        State = JobState.Running;
        IsIndeterminate = progress.Fraction is null;
        Progress = (progress.Fraction ?? 0) * 100;
        Status = progress.Detail is { Length: > 0 } detail ? detail : progress.Stage switch
        {
            TranscriptionStage.Reading => "Reading",
            TranscriptionStage.Segmenting => "Segmenting",
            TranscriptionStage.Decoding => $"Transcribing {progress.Processed:hh\\:mm\\:ss}",
            TranscriptionStage.Finalising => "Finishing",
            TranscriptionStage.LabellingSpeakers => "Labelling speakers",
            TranscriptionStage.Translating => "Translating",
            TranscriptionStage.Tidying => "Tidying",
            _ => "Working",
        };
    }

    /// <summary>
    /// Puts the row at the start of a second pass: this status, no percentage yet.
    /// </summary>
    /// <remarks>Clear the previous pass percentage when the next pass begins without progress.</remarks>
    public void BeginPass(string status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        lock (_gate)
        {
            if (IsFinished)
            {
                return;
            }

            Status = status;
            Progress = 0;
            IsIndeterminate = true;
        }
    }

    /// <summary>
    /// Puts the row back to waiting, so the file can be run again.
    /// </summary>
    /// <param name="keepTranscript">Keep the last successful result visible until a new one is ready.</param>
    public void Reset(bool keepTranscript = false)
    {
        State = JobState.Pending;
        Progress = 0;
        IsIndeterminate = false;
        Error = null;
        if (keepTranscript && Document is not null)
        {
            Status = "Waiting · previous transcript shown";
            return;
        }

        Status = "Waiting";
        ClearTranscript();
    }

    private void ClearTranscript()
    {
        Warning = null;
        SpeakerProvenance = null;
        TranslationProvenance = null;
        TidyProvenance = null;
        Transcript = string.Empty;
        TranslatedTranscript = string.Empty;
        TidiedTranscript = string.Empty;

        // Documents before lines: clearing the line collections is what the ask panel listens
        // to, and its refresh re-reads the documents — cleared afterwards, it kept the discarded
        // transcript live, its citation chips seeking into a run the row no longer showed
        // (found 2026-08-30).
        Document = null;
        ExportedSpeakerNames = null;
        TranslatedDocument = null;
        TidiedDocument = null;
        Lines.Clear();
        TranslatedLines.Clear();
        TidiedLines.Clear();
        Speakers.Clear();
        OutputFiles.Clear();
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>
    /// Puts a finished run on the row. <paramref name="source"/> is the transcript as the engine
    /// wrote it, given only when the run translated — <see cref="JobResult.Document"/> is the
    /// English one by then, and the window shows both.
    /// </summary>
    /// <remarks>
    /// Optional rather than a second overload because the reconciliation pass at the end of a
    /// batch completes failed and cancelled rows through this same method and has no documents at
    /// all. Null means what it says: one transcript, no translation, no switcher.
    /// </remarks>
    public void Complete(JobResult result, TranscriptDocument? source = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        lock (_gate)
        {
            CompleteCore(result, source);
        }
    }

    private void CompleteCore(JobResult result, TranscriptDocument? source)
    {
        State = result.State;
        IsIndeterminate = false;
        Progress = 100;
        Error = result.Error;
        if (Document is not null)
        {
            if (result.Document is null)
            {
                Status = result.State == JobState.Cancelled
                    ? "Cancelled · previous transcript kept"
                    : "Failed · previous transcript kept";
                return;
            }

            // A successful retry may have different optional passes and speaker identities.
            ClearTranscript();
        }

        OutputFiles.Clear();
        OutputFiles.AddRange(result.OutputFiles);

        // A pass that failed is said twice on purpose, and in two registers: the status names what
        // the row is missing — "Done — 2 files, without speaker labels" — so it reads at a glance
        // beside the rows that have them, and the warning line carries the reason. "Done" alone
        // over a transcript that was asked for speakers and has none would be this window's own
        // silent failure.
        var without = result.FailedPasses.Count == 0
            ? string.Empty
            : ", without " + string.Join(" or ", result.FailedPasses.Select(f => f.Pass.Product).Distinct());

        Warning = result.FailedPasses.Count == 0
            ? result.Warning
            : string.Join(" ", result.FailedPasses.Select(f => f.Describe()).Append(result.Warning).Where(w => w is { Length: > 0 }));

        Status = result.State switch
        {
            JobState.Completed when result.OutputFiles.Count > 0 =>
                $"Done: {result.OutputFiles.Count} file{(result.OutputFiles.Count == 1 ? string.Empty : "s")}{without}",
            JobState.Completed => "Done" + without,
            JobState.Failed => "Failed",
            JobState.Cancelled => "Cancelled",
            _ => "Done",
        };

        if (result.Document is { } document)
        {
            // With a source in hand the result's document is the English one, and the two panes
            // are filled from different documents. Without one there is nothing to switch to and
            // the translated half stays empty, which is what HasTranslation reads.
            var spoken = source ?? document;

            // One chip map, built from the spoken document and used for both panes. Built per pane
            // over each pane's non-empty segments, as it was until 2026-08-22, the two could
            // disagree: a speaker whose first segment came back empty from the translator appeared
            // later in the English pane's walk and took a different chip there.
            var chips = Voices(spoken);

            // Rebuilt rather than merged. A second run over the same audio need not give "Speaker 1"
            // to the same person, so carrying a name across would be this window asserting an
            // identity it cannot check.
            Speakers.Clear();
            foreach (var voice in chips.Values)
            {
                Speakers.Add(voice);
            }

            // The spoken document owns speaker provenance.
            SpeakerProvenance = spoken.SpeakerBackend is { } speakerBackend
                ? $"Speakers: {spoken.SpeakerModelId ?? "unnamed model"} on {speakerBackend.ToString().ToLowerInvariant()}"
                : null;

            // The English document owns translation provenance.
            TranslationProvenance = document.TranslationBackend is { } translationBackend
                ? $"English: {document.TranslationModelId ?? "unnamed model"} on {translationBackend.ToString().ToLowerInvariant()}"
                : null;

            Document = spoken;
            TranslatedDocument = source is not null ? document : null;
            TidiedDocument = result.TidiedDocument;
            OnPropertyChanged(nameof(CanExport));

            Transcript = Render(spoken);
            Relines(spoken, chips, _lines);

            if (source is not null)
            {
                TranslatedTranscript = Render(document);
                Relines(document, chips, _translatedLines);
            }

            // The tidied version, from the result rather than a parameter: it is an edit of the
            // spoken document with the same speakers put on it, so the chips agree with the
            // spoken pane's.
            if (result.TidiedDocument is { } tidied)
            {
                TidyProvenance = tidied.TidyBackend is { } tidyBackend
                    ? $"Tidied: {tidied.TidyModelId ?? "unnamed model"} on {tidyBackend.ToString().ToLowerInvariant()}"
                    : null;
                TidiedTranscript = Render(tidied);
                Relines(tidied, chips, _tidiedLines);
            }
        }
    }

    /// <summary>Rebuilds a finished pane using the speaker map shared by the spoken, English and tidied panes.</summary>
    private static void Relines(
        TranscriptDocument document,
        Dictionary<string, SpeakerViewModel> chips,
        FinishedTranscriptLines target)
    {
        var lines = new List<TranscriptLineViewModel>();
        var unknown = document.UnattributedSpeakerLabel;

        foreach (var segment in document.Segments.Where(s => !s.IsEmpty))
        {
            SpeakerViewModel? voice = null;

            if (segment.Speaker is { } speaker && !chips.TryGetValue(speaker, out voice))
            {
                // Not in the spoken document at all — which the translation contract forbids, since
                // a translator may not change who said a segment — so a backstop rather than a path:
                // the next chip, recorded so the next line of the same speaker agrees with this one.
                voice = new SpeakerViewModel(speaker, chips.Count % 8);
                chips[speaker] = voice;
            }

            // The words come across too, and they are what the Ask tab marks the spoken one from
            // and cuts the segment into sentences by. A translated document carries none —
            // `SidecarTranscriptTranslator` writes an empty list, because translating loses the
            // timing of individual words — so the English pane gets one line per segment with
            // segment times and no word times, which is exactly what it is entitled to.
            lines.AddRange(TranscriptLineViewModel.LinesFor(segment, voice, unknown));
        }

        target.ReplaceWith(lines);
    }

    private sealed class FinishedTranscriptLines : ObservableCollection<TranscriptLineViewModel>
    {
        public void ReplaceWith(List<TranscriptLineViewModel> lines)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var line in lines)
            {
                Items.Add(line);
            }

            // View bindings and Ask search both receive the final collection in one change.
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>
    /// Each speaker's chip, in the order they are first heard in <paramref name="document"/> —
    /// over every segment, empty ones included, so that the map is a property of the recording
    /// and not of which segments happen to carry text.
    /// </summary>
    internal static Dictionary<string, SpeakerViewModel> Voices(TranscriptDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var voices = new Dictionary<string, SpeakerViewModel>(StringComparer.Ordinal);
        foreach (var speaker in document.Segments.Select(s => s.Speaker).OfType<string>())
        {
            if (!voices.ContainsKey(speaker))
            {
                // Numbered by first appearance. More than eight speakers reuse the chip palette.
                voices[speaker] = new SpeakerViewModel(speaker, voices.Count % 8);
            }
        }

        return voices;
    }

    internal static string Render(TranscriptDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var unknown = document.UnattributedSpeakerLabel;
        return string.Join(" ", document.Segments
            .Where(s => !s.IsEmpty)
            .Select(s => (s.Speaker ?? unknown) is { } speaker ? $"{speaker}: {s.Text.Trim()}" : s.Text.Trim()));
    }
}
