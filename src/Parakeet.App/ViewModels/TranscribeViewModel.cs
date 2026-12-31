using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parakeet.App.Services;
using Parakeet.App.Services.Tools;
using Parakeet.Audio;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Muxing;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;
using Parakeet.Core.Tidying;
using Parakeet.Core.Translation;

namespace Parakeet.App.ViewModels;

public sealed partial class OutputFormatViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    public OutputFormatViewModel(ITranscriptFormatter formatter, bool selected)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        Id = formatter.Id;
        DisplayName = $"{formatter.DisplayName} ({formatter.FileExtension})";
        _isSelected = selected;
    }

    public string Id { get; }

    public string DisplayName { get; }
}

public sealed record SpokenLanguageChoice(string? Code)
{
    public override string ToString() => Code switch
    {
        null => "Detect automatically",
        "zh" => "Mandarin Chinese",
        _ => CultureInfo.GetCultureInfo(Code).EnglishName,
    };
}

internal enum TranscriptAction { Close, Clear, RunAgain, Retry, Restart }

public sealed partial class TranscribeViewModel : ObservableObject
{
    /// <summary>
    /// How often the growing transcript is pushed to the window while a file decodes. Fast enough
    /// to read along with, slow enough that a three-hour file does not spend its time copying
    /// strings and re-laying-out a text block.
    /// </summary>
    private const int TranscriptRefreshMilliseconds = 250;

    /// <summary>
    /// What goes between a translated run's file name and its extension, so its output is its own
    /// rather than the transcription run's.
    /// </summary>
    private const string TranslatedInfix = "." + TranslationTarget.LanguageTag;

    private readonly IEngineProvider _engines;
    private readonly Func<EngineSelection> _selection;
    private readonly ModelSession? _session;
    private readonly Parakeet.App.Services.Tools.IMediaUrlFetcher _fetcher;
    private readonly Parakeet.App.Services.Tools.ISubtitleMuxer _muxer;
    private readonly Func<TranscriptDocument, TranscriptionJob, CancellationToken, Task<IReadOnlyList<string>>>? _writeTranscript;
    private string? _addToRecordingResult;
    private readonly string _downloadRoot;
    private CancellationTokenSource? _cancellation;
    private TaskCompletionSource? _runFinished;
    private TaskCompletionSource? _fetchFinished;
    private bool _isShuttingDown;

    internal Func<TranscriptAction, Task<bool>>? ConfirmDiscardAsync { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanRunAgain))]
    [NotifyPropertyChangedFor(nameof(StartHint))]
    [NotifyPropertyChangedFor(nameof(DropHint))]
    [NotifyPropertyChangedFor(nameof(CanFetchUrl))]
    [NotifyPropertyChangedFor(nameof(CanAddToRecording))]
    [NotifyPropertyChangedFor(nameof(AddToRecordingNotice))]
    [NotifyPropertyChangedFor(nameof(CanExportFiles))]
    [NotifyPropertyChangedFor(nameof(ExportNotice))]
    [NotifyCanExecuteChangedFor(nameof(FetchUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddToRecordingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportFilesCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportNotice))]
    [NotifyPropertyChangedFor(nameof(CanExportFiles))]
    [NotifyCanExecuteChangedFor(nameof(ExportFilesCommand))]
    private string? _outputDirectory;

    partial void OnOutputDirectoryChanging(string? value) => _exportResult = null;

    /// <summary>The link in the box, as it is typed or pasted.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFetchUrl))]
    [NotifyCanExecuteChangedFor(nameof(FetchUrlCommand))]
    private string? _url;

    /// <summary>Whether a fetch is in flight, which is what shuts the box while it runs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanRunAgain))]
    [NotifyPropertyChangedFor(nameof(CanFetchUrl))]
    [NotifyCanExecuteChangedFor(nameof(FetchUrlCommand))]
    private bool _isFetchingUrl;

    /// <summary>What the fetch is doing, or why it failed. Null when there is nothing to say.</summary>
    [ObservableProperty]
    private string? _urlStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleLines))]
    [NotifyPropertyChangedFor(nameof(CanShowTranslation))]
    [NotifyPropertyChangedFor(nameof(CanShowPanes))]
    [NotifyPropertyChangedFor(nameof(CanShowTidy))]
    [NotifyPropertyChangedFor(nameof(CanAddToRecording))]
    [NotifyPropertyChangedFor(nameof(AddToRecordingNotice))]
    [NotifyPropertyChangedFor(nameof(CanExportFiles))]
    [NotifyPropertyChangedFor(nameof(ExportNotice))]
    [NotifyPropertyChangedFor(nameof(OutputDirectoryPlaceholder))]
    [NotifyPropertyChangedFor(nameof(Speakers))]
    [NotifyPropertyChangedFor(nameof(HasSpeakers))]
    [NotifyPropertyChangedFor(nameof(RenameNotice))]
    [NotifyCanExecuteChangedFor(nameof(AddToRecordingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportFilesCommand))]
    private JobViewModel? _selectedJob;

    /// <summary>The voices in the selected recording, or null where it was never labelled.</summary>
    /// <remarks>
    /// <para>
    /// <b>The recording's own objects, not copies</b> — the same pass-through the Ask tab makes, to
    /// the same <see cref="JobViewModel.Speakers"/>. A name typed on either tab is therefore the
    /// same name, with nothing forwarding it: two views of one list.
    /// </para>
    /// <para>
    /// <b>Added 2026-08-28, because the tab that writes the files could not name the speakers.</b>
    /// Renaming was reachable from the Ask tab alone, while <see cref="ExportFilesCommand"/> has
    /// always written <see cref="JobViewModel.Named"/> — so the names did reach the files, and the
    /// only way to discover that was to visit a tab about asking questions before pressing Export.
    /// The control existed, worked, and was one tab away from the button it changes the output of.
    /// </para>
    /// </remarks>
    public System.Collections.ObjectModel.ObservableCollection<SpeakerViewModel>? Speakers =>
        SelectedJob?.Speakers;

    /// <summary>Whether there is anything to rename.</summary>
    public bool HasSpeakers => Speakers is { Count: > 0 };

    /// <summary>
    /// What a name typed here does to what Export writes, said once somebody has typed one.
    /// </summary>
    /// <remarks>
    /// Deliberately not the Ask tab's sentence. That one leads with names being "for reading here",
    /// the right emphasis where it stands; over this button the export path is the point, so this
    /// one leads with the names going into the files. What both have to say is that files already
    /// on disk keep the labels they were written with, and a new run starts over — a name is not
    /// stored against the recording.
    /// </remarks>
    public string? RenameNotice =>
        Speakers is { } voices && voices.Any(v => v.IsRenamed)
            ? "Names apply to future exports. Existing files keep their labels; transcribing again resets names."
            : null;

    /// <summary>A tick under Output formats changes what Export writes and what would go inside the recording.</summary>
    private void OnFormatChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ExportableFormat));
        OnPropertyChanged(nameof(CanAddToRecording));
        OnPropertyChanged(nameof(AddToRecordingNotice));
        OnPropertyChanged(nameof(CanExportFiles));
        OnPropertyChanged(nameof(ExportNotice));
        AddToRecordingCommand.NotifyCanExecuteChanged();
        ExportFilesCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedJobChanged(JobViewModel? value)
    {
        // The results of the last presses belonged to the row they ran on. Left standing under a
        // different recording they read as claims about this one.
        _addToRecordingResult = null;
        _exportResult = null;
        OnPropertyChanged(nameof(AddToRecordingNotice));
        OnPropertyChanged(nameof(ExportNotice));
        RefreshSpeakers();

        // The transcript area's stand-in follows the row it stands in for — see TranscriptNotice
        // — so the row is listened to for as long as it is the chosen one, and the previous row
        // is let go of first, on the discipline the voices below already keep.
        if (_watchedJob is not null)
        {
            _watchedJob.PropertyChanged -= OnSelectedJobPropertyChanged;
        }

        _watchedJob = value;
        if (_watchedJob is not null)
        {
            _watchedJob.PropertyChanged += OnSelectedJobPropertyChanged;
        }

        OnPropertyChanged(nameof(TranscriptNotice));
    }

    /// <summary>The row <see cref="TranscriptNotice"/> is currently following, so it can stop.</summary>
    private JobViewModel? _watchedJob;

    private void OnSelectedJobPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(JobViewModel.TranscriptNotice))
        {
            OnPropertyChanged(nameof(TranscriptNotice));
        }

        if (e.PropertyName is nameof(JobViewModel.CanExport) or nameof(JobViewModel.Path))
        {
            // Resetting this same row starts a different run without changing SelectedJob.
            _addToRecordingResult = null;
            _exportResult = null;
            OnPropertyChanged(nameof(CanAddToRecording));
            OnPropertyChanged(nameof(AddToRecordingNotice));
            OnPropertyChanged(nameof(CanExportFiles));
            OnPropertyChanged(nameof(ExportNotice));
            AddToRecordingCommand.NotifyCanExecuteChanged();
            ExportFilesCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>The voices this view model is currently listening to, so it can stop listening.</summary>
    private readonly List<SpeakerViewModel> _watchedVoices = [];

    /// <summary>
    /// Re-asks what the voice strip should show, and listens to the voices it is showing.
    /// </summary>
    /// <remarks>
    /// Two moments need it and they are different: selecting another row, and the selected row
    /// finishing underneath. A run populates <see cref="JobViewModel.Speakers"/> at the end, so a
    /// file transcribed while already selected would otherwise show no voices at all until the user
    /// clicked another row and back — the same defect <see cref="RefreshTranscriptPane"/> exists
    /// for, one collection over.
    /// </remarks>
    private void RefreshSpeakers()
    {
        foreach (var voice in _watchedVoices)
        {
            voice.PropertyChanged -= OnVoiceChanged;
        }

        _watchedVoices.Clear();

        if (Speakers is { } voices)
        {
            foreach (var voice in voices)
            {
                voice.PropertyChanged += OnVoiceChanged;
                _watchedVoices.Add(voice);
            }
        }

        OnPropertyChanged(nameof(Speakers));
        OnPropertyChanged(nameof(HasSpeakers));
        OnPropertyChanged(nameof(RenameNotice));
    }

    private void OnVoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpeakerViewModel.IsRenamed))
        {
            OnPropertyChanged(nameof(RenameNotice));
        }
    }

    [ObservableProperty]
    private string _liveTranscript = string.Empty;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _useFixedWindows;

    /// <summary>
    /// Cut the audio on a neural speech detector rather than the loudness gate. <b>On by default</b>
    /// — the maintainer's call, later on 2026-08-23, on the documentary that raised it — and unlike
    /// the two sidecar opt-ins, which stay off: a detector that hears pauses under music is what a
    /// person with a recording wants, and the command line took the same default later that day,
    /// with every transcript's JSON naming what cut it so a figure keeps its method. The box follows
    /// the model: <see cref="RefreshSpeechDetectionAvailability"/> unticks it when the model is not
    /// there and ticks it when the model arrives, unless the user has answered the box themselves.
    /// </summary>
    [ObservableProperty]
    private bool _useNeuralSpeechDetection = true;

    /// <summary>
    /// The user's own answer to the detection box, or null while it is still the default. Kept
    /// apart from the property because this window also writes the property when the model comes
    /// or goes, and a choice the user made should survive that: untick it, remove the model from
    /// the Models tab, install it again, and it comes back unticked. Set from the property's change
    /// hook, so the window's own writes are fenced off by <see cref="_settingSpeechDetection"/>.
    /// </summary>
    private bool? _speechDetectionChoice;

    private bool _settingSpeechDetection;

    [ObservableProperty]
    private double _maxSegmentSeconds = 30;

    /// <summary>
    /// The speaker opt-in. Off by default and off every time the window opens: it reads each file
    /// a second time and runs a second model, and it is not what most transcriptions want.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetSpeakerCount))]
    [NotifyPropertyChangedFor(nameof(SpeakerCountHint))]
    [NotifyPropertyChangedFor(nameof(SpeakerDurationWarning))]
    private bool _labelSpeakers;

    /// <summary>Optional speaker count. Blank uses the model estimate.</summary>
    /// <remarks>A supplied count may merge extra labels. Guessing too low can merge different people.</remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeakerCountHint))]
    private int? _speakerCount;

    /// <summary>
    /// The English opt-in. Off by default and off every time the window opens, on the same terms
    /// as the speaker one: it runs a second model over every segment, and most transcriptions are
    /// already in the language somebody wanted.
    /// </summary>
    [ObservableProperty]
    private bool _translateToEnglish;

    /// <summary>
    /// The tidy opt-in — "Clean up the transcript". Off by default and off every time the window
    /// opens, on the same terms as the other two: it loads a second model beside the recogniser
    /// and costs the transcription some speed for the company.
    /// </summary>
    [ObservableProperty]
    private bool _tidyUpTranscript;

    /// <summary>
    /// Which pane the transcript area is showing: 0 the transcript, 1 the English, 2 the tidied.
    /// </summary>
    /// <remarks>
    /// On the view model rather than on the row, so switching files keeps the pane a person chose
    /// rather than snapping back to the source every time they click down the queue. A row with no
    /// translation hides the switcher entirely and <see cref="VisibleLines"/> falls back to the
    /// transcript, so the index cannot strand anybody on an empty pane.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleLines))]
    private int _transcriptPane;

    public TranscribeViewModel(
        IEngineProvider engines,
        Func<EngineSelection> selection,
        ModelSession? session = null,
        Parakeet.App.Services.Tools.IMediaUrlFetcher? fetcher = null,
        string? downloadRoot = null,
        Parakeet.App.Services.Tools.ISubtitleMuxer? muxer = null,
        Func<TranscriptDocument, TranscriptionJob, CancellationToken, Task<IReadOnlyList<string>>>? writeTranscript = null)
    {
        ArgumentNullException.ThrowIfNull(engines);
        ArgumentNullException.ThrowIfNull(selection);

        _engines = engines;
        _selection = selection;
        _session = session;
        _fetcher = fetcher ?? new Parakeet.App.Services.Tools.YtDlpMediaUrlFetcher();
        _muxer = muxer ?? new Parakeet.App.Services.Tools.FfmpegSubtitleMuxer();
        _writeTranscript = writeTranscript;

        // Under the user's temp directory rather than beside the application: these are working
        // copies of somebody else's media, they can be large, and nothing downstream keeps them.
        _downloadRoot = downloadRoot ?? Path.Combine(Path.GetTempPath(), "Uindosill", "links");

        if (_session is not null)
        {
            _session.Changed += (_, _) =>
            {
                OnPropertyChanged(nameof(IsModelLoaded));
                OnPropertyChanged(nameof(CanStart));
                OnPropertyChanged(nameof(CanRunAgain));
                OnPropertyChanged(nameof(StartHint));

                // A load changes which recogniser is resident, and since 2026-09-04 that decides
                // which translator the English opt-in would run and whether it is installed.
                RefreshTranslationAvailability();
            };
        }

        Formats = [.. TranscriptFormats.All
            .Where(f => f.Id != TranscriptFormats.Rttm.Id)
            .Select(f => new OutputFormatViewModel(f, f.Id is "srt"))];

        // Which format goes inside the recording is read off these ticks, so the button beside them
        // has to hear one change. RTTM comes and goes with the diariser, so the collection is
        // followed as well as its current contents.
        Formats.CollectionChanged += (_, e) =>
        {
            foreach (var format in e.NewItems?.OfType<OutputFormatViewModel>() ?? [])
            {
                format.PropertyChanged += OnFormatChanged;
            }

            foreach (var format in e.OldItems?.OfType<OutputFormatViewModel>() ?? [])
            {
                format.PropertyChanged -= OnFormatChanged;
            }

            OnFormatChanged(null, new System.ComponentModel.PropertyChangedEventArgs(null));
        };

        foreach (var format in Formats)
        {
            format.PropertyChanged += OnFormatChanged;
        }

        RefreshSpeakerAvailability();
        RefreshTranslationAvailability();
        RefreshTidyAvailability();
        RefreshSpeechDetectionAvailability();
    }

    public ObservableCollection<JobViewModel> Jobs { get; } = [];

    /// <summary>
    /// The output formats on offer. Observable, and RTTM comes and goes with the diariser.
    /// </summary>
    /// <remarks>
    /// RTTM is the speaker opt-in's output and nothing else's, so it is offered only where the
    /// opt-in can be turned on: without a labeller it could only ever write an empty file, which is
    /// the same trap <c>transcribe</c> refuses on the command line. It has to be a live collection
    /// rather than a snapshot because the answer changes while the window is open — the diariser is
    /// a separate download, and a list fixed at construction would tell a user to install a model
    /// and then not notice that they had.
    /// </remarks>
    public ObservableCollection<OutputFormatViewModel> Formats { get; }

    /// <summary>
    /// What the drop zone says. It stops taking files while a batch runs, so while it is shut it
    /// says so rather than inviting a gesture <see cref="AddFiles"/> would refuse.
    /// </summary>
    public string DropHint => IsRunning
        ? "Batch running. Cancel or wait before adding recordings."
        : "Drop audio or video files here";

    /// <summary>Extensions this build can actually open, for the file picker and the drop hint.</summary>
    public string SupportedExtensionsHint => string.Join("  ", AudioSources.SupportedExtensions);

    /// <summary>
    /// Whether the checkbox for the speaker opt-in does anything. When it does not, the box is
    /// disabled and <see cref="SpeakerHint"/> says why, rather than a setting that silently does
    /// nothing.
    /// </summary>
    public bool CanLabelSpeakers => _engines.SupportsSpeakerLabelling;

    /// <summary>
    /// Re-asks the engine provider whether a diariser is available, and brings the checkbox, the
    /// hint and the RTTM format into line with the answer.
    /// </summary>
    /// <remarks>
    /// Called at construction and whenever a model is installed or removed. Without it the hint
    /// reads "install it from the Models tab" for the rest of the session after the user has done
    /// exactly that — a dead end, and the one this window's own convention about disabled controls
    /// exists to avoid. It also turns the opt-in <em>off</em> when the model goes away, so a batch
    /// cannot start with the box ticked, no labeller behind it, and an empty .rttm as the result.
    /// </remarks>
    public void RefreshSpeakerAvailability()
    {
        var available = _engines.SupportsSpeakerLabelling;

        if (!available && LabelSpeakers)
        {
            LabelSpeakers = false;
        }

        var rttm = Formats.FirstOrDefault(f => f.Id == TranscriptFormats.Rttm.Id);
        if (available && rttm is null)
        {
            // Inserted where it belongs rather than appended: the list is rendered in order, and a
            // format that jumps to the end when a model is installed reads as a different list.
            var position = Math.Min(
                TranscriptFormats.All.ToList().FindIndex(f => f.Id == TranscriptFormats.Rttm.Id),
                Formats.Count);
            Formats.Insert(Math.Max(0, position), new OutputFormatViewModel(TranscriptFormats.Rttm, selected: false));
        }
        else if (!available && rttm is not null)
        {
            Formats.Remove(rttm);
        }

        OnPropertyChanged(nameof(CanLabelSpeakers));
        OnPropertyChanged(nameof(SpeakerHint));
        OnPropertyChanged(nameof(CanSetSpeakerCount));
        OnPropertyChanged(nameof(SpeakerCountHint));
        OnPropertyChanged(nameof(SpeakerDurationWarning));
    }

    /// <summary>
    /// Why the opt-in is off, when it is. Asked of the provider rather than stated here: since the
    /// diariser moved into the bundled Python there are two reasons it can be unavailable and only
    /// the provider can tell which one applies.
    /// </summary>
    public string? SpeakerHint => CanLabelSpeakers ? null : _engines.DescribeUnavailable(ModelTask.Diarisation);

    /// <summary>
    /// Whether the checkbox for the neural speech-detection opt-in does anything, on the same terms
    /// as the speaker one: disabled with <see cref="SpeechDetectionHint"/> beside it when it would
    /// silently do nothing.
    /// </summary>
    public bool CanUseNeuralSpeechDetection => _engines.SupportsNeuralSpeechDetection;

    /// <summary>
    /// Why the detection opt-in is off or inert, or null when it is live. Two cases: the model is
    /// not installed, which the provider says; or fixed windows are on, which this window knows —
    /// a detector decides nothing under fixed windows, and a ticked box that changes nothing is the
    /// silently-inert setting this window refuses to draw.
    /// </summary>
    public string? SpeechDetectionHint =>
        !CanUseNeuralSpeechDetection ? _engines.DescribeUnavailable(ModelTask.VoiceActivity)
        : UseFixedWindows ? "Fixed windows bypass speech detection. Turn them off to split at pauses."
        : null;

    /// <summary>
    /// Re-asks whether a speech detector is available and brings the checkbox and its hint into
    /// line — the third of these, called from the same places as the other two and for the reason
    /// spelled out on <see cref="RefreshSpeakerAvailability"/>. The box follows the model: off when
    /// it is not there, so a batch cannot start with the box ticked and nothing behind it; on when
    /// it is, because that is the default — unless the user has answered the box themselves, in
    /// which case their answer is restored rather than the default.
    /// </summary>
    public void RefreshSpeechDetectionAvailability()
    {
        _settingSpeechDetection = true;
        try
        {
            UseNeuralSpeechDetection = _engines.SupportsNeuralSpeechDetection && (_speechDetectionChoice ?? true);
        }
        finally
        {
            _settingSpeechDetection = false;
        }

        OnPropertyChanged(nameof(CanUseNeuralSpeechDetection));
        OnPropertyChanged(nameof(SpeechDetectionHint));
    }

    // A write that did not come from RefreshSpeechDetectionAvailability is the user's answer.
    partial void OnUseNeuralSpeechDetectionChanged(bool value)
    {
        if (!_settingSpeechDetection)
        {
            _speechDetectionChoice = value;
        }
    }

    // The hint reads the fixed-windows box, so it moves when that box does.
    partial void OnUseFixedWindowsChanged(bool value) => OnPropertyChanged(nameof(SpeechDetectionHint));

    /// <summary>
    /// Whether the speaker-count field is live. Only with the opt-in on: a count with nothing to
    /// count is the silently-inert setting this window refuses to draw.
    /// </summary>
    public bool CanSetSpeakerCount => CanLabelSpeakers && LabelSpeakers;

    /// <summary>
    /// What the count will actually do, said before it is acted on — including when it cannot be
    /// done at all.
    /// </summary>
    /// <remarks>
    /// The window's version of what <c>LabellerFactory</c> prints on the command line, and it says
    /// the same two things for the same reasons. A count the labeller cannot be told is honoured by
    /// folding afterwards, and a user is owed that distinction rather than left to assume the model
    /// was steered. A count <em>above the cap</em> is a different fact and the one that changes what
    /// somebody does next: it was never reachable, the fold has nothing to fold, and afterwards the
    /// only sentence left is "4 speakers were labelled", which reads as a fact about the recording
    /// rather than about the tool.
    /// </remarks>
    public string? SpeakerCountHint
    {
        get
        {
            if (!CanSetSpeakerCount || _engines.SpeakerLimits is not { } limits)
            {
                return null;
            }

            if (SpeakerCount is not { } count)
            {
                if (limits.SupportsCapacityRecheck)
                {
                    return $"Leave blank to check for additional voices on long recordings. Set a count of {limits.MaxSpeakers} or fewer to use one speaker pass.";
                }
                return "Leave this blank to estimate the speaker count. A number only merges extra labels; "
                    + "too low combines different people.";
            }

            if (SpeakerLabelling.DescribeUnreachableCount(limits, count) is { } unreachable)
            {
                return unreachable;
            }

            return limits.SupportsFixedSpeakerCount
                ? null
                : $"Labels are folded down to {count} afterwards. The model's estimate is unchanged; "
                  + "if no extra labels are found, none are merged.";
        }
    }

    /// <summary>
    /// The long-recording warning, in front of the person who can still act on it. Null when the
    /// opt-in is off, when the labeller has no such bound, or when everything queued is inside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The half that was missing. The command line fires this before the labeller decodes a sample;
    /// the window had only <see cref="SpeakerLabelling.DescribeLimit"/>, which is an
    /// <em>afterwards</em> sentence and a differently-shaped one — it reports what happened, where
    /// this reports what is not known to work. So a two-hour recording labelled through this window
    /// came back with speaker names and nothing saying they were past where the evidence stops.
    /// </para>
    /// <para>
    /// Drawn from the durations read when the files were queued, so it is on screen while the count
    /// beside it can still be set and before any of the twenty minutes are spent. The longest file
    /// carries the sentence, because it is the worst case and the one that names a real number.
    /// </para>
    /// </remarks>
    public string? SpeakerDurationWarning
    {
        get
        {
            if (!CanSetSpeakerCount || _engines.SpeakerLimits is not { } limits)
            {
                return null;
            }

            var over = Jobs.Where(job => SpeakerLabelling.DescribeDurationRisk(limits, job.Duration) is not null).ToList();
            if (over.Count == 0)
            {
                return null;
            }

            var longest = over.MaxBy(job => job.Duration!.Value)!;
            var sentence = SpeakerLabelling.DescribeDurationRisk(limits, longest.Duration);

            return over.Count == 1
                ? $"{longest.FileName}: {sentence}"
                : $"{over.Count} of the files queued are longer than that. The longest, {longest.FileName}: {sentence}";
        }
    }

    /// <summary>
    /// Whether the English opt-in does anything. Disabled with a reason when it does not, on the
    /// same terms as the speaker one.
    /// </summary>
    public bool CanTranslate => _engines.SupportsTranslation(TranslationRecogniser);

    /// <summary>The twin of <see cref="SpeakerHint"/>, and for the same two reasons.</summary>
    public string? TranslationHint => CanTranslate ? null : _engines.DescribeUnavailableTranslation(TranslationRecogniser);

    public static IReadOnlyList<SpokenLanguageChoice> SpokenLanguages { get; } =
    [
        new(null),
        .. ModelCatalog.Default.Recommended!.Languages
            .Select(code => new SpokenLanguageChoice(code))
            .OrderBy(choice => choice.ToString(), StringComparer.Ordinal),
    ];

    [ObservableProperty]
    private SpokenLanguageChoice _spokenLanguage = SpokenLanguages[0];

    partial void OnSpokenLanguageChanged(SpokenLanguageChoice value) => RefreshTranslationAvailability();

    // The model's automatic prompt emits no language label. Narrow the set the translator
    // must cover only when an explicit source language will also reach the recogniser.
    private ModelDescriptor? TranslationRecogniser
    {
        get
        {
            var model = _session is { IsLoaded: true, Model: { } loaded } ? loaded : _selection().Model;
            model ??= ModelCatalog.Default.Recommended;
            return model is not null && SpokenLanguage.Code is { } code
                ? model with { Languages = [code] }
                : model;
        }
    }

    /// <summary>
    /// Re-asks whether there are weights for Start to load, after the Models tab has installed or
    /// removed the transcription entry.
    /// </summary>
    /// <remarks>
    /// The third of these, and it exists for the same reason as the other two: this view model is
    /// built once for the life of the window, so anything it answers from disk goes stale the
    /// moment the tab next door changes what is on it. Without it Start stays dark after a
    /// download finishes, which reads as a broken button beside a model the tab says is installed.
    /// </remarks>
    public void RefreshModelAvailability()
    {
        OnPropertyChanged(nameof(IsModelInstalled));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanRunAgain));
        OnPropertyChanged(nameof(StartHint));
    }

    /// <summary>
    /// Re-asks whether a translator is available and brings the checkbox and its hint into line.
    /// </summary>
    /// <remarks>Refresh after model changes. A missing model clears the opt-in; Export handles format compatibility.</remarks>
    public void RefreshTranslationAvailability()
    {
        if (!_engines.SupportsTranslation(TranslationRecogniser) && TranslateToEnglish)
        {
            TranslateToEnglish = false;
        }

        OnPropertyChanged(nameof(CanTranslate));
        OnPropertyChanged(nameof(TranslationHint));
    }

    /// <summary>
    /// Whether the selected row has an English transcript to switch to, which is what decides
    /// whether the English pill is drawn.
    /// </summary>
    public bool CanShowTranslation => SelectedJob?.HasTranslation ?? false;

    /// <summary>Whether the selected row has a tidied transcript to switch to: the Tidied pill.</summary>
    public bool CanShowTidy => SelectedJob?.HasTidy ?? false;

    /// <summary>Whether there is anything to switch to at all, which is what draws the switcher.</summary>
    public bool CanShowPanes => CanShowTranslation || CanShowTidy;

    /// <summary>
    /// Whether the tidy opt-in does anything. Disabled with a reason when it does not, on the
    /// same terms as the other two.
    /// </summary>
    public bool CanTidy => _engines.SupportsTidying;

    /// <summary>Why the tidy opt-in is off, when it is; null when it is available.</summary>
    public string? TidyHint => CanTidy ? null : _engines.DescribeUnavailable(ModelTask.Tidying);

    /// <summary>
    /// Re-asks whether a tidier is available and brings the checkbox and its hint into line, on
    /// the terms of <see cref="RefreshTranslationAvailability"/>: the view model outlives the
    /// Models tab's installs and removals, and the box goes off when the entry goes away.
    /// </summary>
    public void RefreshTidyAvailability()
    {
        if (!_engines.SupportsTidying && TidyUpTranscript)
        {
            TidyUpTranscript = false;
        }

        OnPropertyChanged(nameof(CanTidy));
        OnPropertyChanged(nameof(TidyHint));
    }

    /// <summary>
    /// Which format would go inside the recording, or null when none of the selected ones can.
    /// </summary>
    /// <remarks>
    /// Read off the formats already chosen rather than asked for again — somebody who ticked
    /// "WebVTT (words)" has said what they want their transcript to be, and asking a second time at
    /// the moment they press a button is asking them to say it twice.
    ///
    /// Richest first, then cheapest container. A word-timed WebVTT carries everything a plain one
    /// does and the word times as well, so where it is selected it is the one worth putting in —
    /// even though it is also the one that forces Matroska, which is why
    /// <see cref="AddToRecordingNotice"/> says so before anything is written. Between a plain
    /// WebVTT and an SRT there is nothing to choose on content, so the tie goes to SRT: it keeps
    /// the file an MP4, and a plain WebVTT would force Matroska for no gain at all.
    /// </remarks>
    public string? ExportableFormat =>
        new[] { "vtt-words", "srt", "vtt" }
            .FirstOrDefault(id => Formats.Any(f => f.IsSelected && f.Id == id));

    /// <summary>Whether the transcript of the open recording can be put inside it.</summary>
    public bool CanAddToRecording =>
        !_isShuttingDown && !IsRunning
        && SelectedJob is { CanExport: true } job
        && !job.IsFromUrl
        && ExportableFormat is not null
        && _muxer.IsAvailable
        && SubtitleMux.TryPlan(job.Path, ExportableFormat, out _, out _);

    /// <summary>
    /// What pressing it will do, or why it cannot be pressed. Never null while a row is selected:
    /// a disabled control with no reason beside it is the defect this window keeps finding.
    /// </summary>
    public string? AddToRecordingNotice
    {
        get
        {
            if (_addToRecordingResult is { } result)
            {
                return result;
            }

            // Not null any more, and the move to the Export tab is why. This notice used to sit
            // under a button on the same screen as the queue, so "nothing is selected" explained
            // itself — the empty list was right there. On a page of its own the button is simply
            // dark with nothing beside it, which is the shape of every interface defect this
            // window has shipped.
            if (SelectedJob is not { } job)
            {
                return "Select a recording in the Transcribe queue to add its subtitles to a new recording.";
            }

            if (_muxer.DescribeUnavailable() is { } unavailable)
            {
                return unavailable;
            }

            if (!job.CanExport)
            {
                return "Transcribe this recording first.";
            }

            if (job.IsFromUrl)
            {
                return "Linked recordings use temporary audio files. Use Export above to save their transcripts.";
            }

            if (ExportableFormat is not { } format)
            {
                return "Select SRT or WebVTT above to add a subtitle track.";
            }

            if (!SubtitleMux.TryPlan(job.Path, format, out var plan, out var refusal))
            {
                return refusal;
            }

            var name = Path.GetFileName(plan.OutputPath);

            return plan.Note is { } note
                ? $"Writes {name}. {note}"
                : $"Writes {name} beside the original, which is left alone.";
        }
    }

    /// <summary>
    /// Puts the transcript inside the recording, as a subtitle track, in a new file beside it.
    /// </summary>
    /// <remarks>Render the spoken transcript at mux time so the file uses the current speaker names.</remarks>
    [RelayCommand(CanExecute = nameof(CanAddToRecording))]
    private async Task AddToRecordingAsync(CancellationToken cancellationToken)
    {
        if (_isShuttingDown || SelectedJob is not { } job
            || ExportableFormat is not { } formatId
            || job.Named() is not { } document
            || !SubtitleMux.TryPlan(job.Path, formatId, out var plan, out _))
        {
            return;
        }

        var source = job.Document;
        _addToRecordingResult = null;
        OnPropertyChanged(nameof(AddToRecordingNotice));

        // Stage the subtitle in the temporary directory and discard it after muxing.
        var scratch = Path.Combine(
            Path.GetTempPath(), "uindosill-mux-" + Guid.NewGuid().ToString("N")[..12]
                + TranscriptFormats.Get(formatId).FileExtension);

        try
        {
            await File.WriteAllTextAsync(
                scratch, TranscriptFormats.Get(formatId).Format(document, null), cancellationToken)
                .ConfigureAwait(true);

            var written = await _muxer
                .MuxAsync(plan, scratch, null, cancellationToken)
                .ConfigureAwait(true);

            if (IsCurrentRun(job, source))
            {
                job.OutputFiles.Add(written);
                if (ReferenceEquals(SelectedJob, job))
                {
                    _addToRecordingResult = $"Added the transcript to {Path.GetFileName(written)}.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(job, source) && ReferenceEquals(SelectedJob, job))
            {
                _addToRecordingResult = null;
            }
        }
        catch (Exception ex) when (ex is Parakeet.App.Services.Tools.SubtitleMuxException or IOException or UnauthorizedAccessException)
        {
            if (IsCurrentRun(job, source) && ReferenceEquals(SelectedJob, job))
            {
                _addToRecordingResult = ex.Message;
            }
        }
        finally
        {
            try
            {
                if (File.Exists(scratch))
                {
                    File.Delete(scratch);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            OnPropertyChanged(nameof(AddToRecordingNotice));
        }
    }

    /// <summary>What the last press of Export did, cleared when the selection moves on.</summary>
    private string? _exportResult;

    /// <summary>Whether Export is live: a finished recording is selected and a format is ticked.</summary>
    public bool CanExportFiles =>
        !_isShuttingDown && !IsRunning
        && SelectedJob is { CanExport: true } job
        && (!job.IsFromUrl || !string.IsNullOrWhiteSpace(OutputDirectory))
        && Formats.Any(f => f.IsSelected);

    public string OutputDirectoryPlaceholder => SelectedJob?.IsFromUrl == true
        ? "Choose an output folder"
        : "Beside the selected recording";

    /// <summary>
    /// What pressing Export will do, why it cannot be pressed, or what it just did. Never null:
    /// a disabled control with no reason beside it is the defect this window keeps finding.
    /// </summary>
    public string ExportNotice
    {
        get
        {
            if (IsRunning)
            {
                return "Wait for the batch to finish or cancel it on the Transcribe tab before exporting.";
            }

            if (_exportResult is { } result)
            {
                return result;
            }

            if (SelectedJob is not { } job)
            {
                return "Select a recording in the Transcribe queue to export its transcript.";
            }

            if (!job.CanExport)
            {
                return "Transcribe this recording first.";
            }

            var ticked = Formats.Count(f => f.IsSelected);
            if (ticked == 0)
            {
                return "Select at least one output format.";
            }

            if (job.IsFromUrl && string.IsNullOrWhiteSpace(OutputDirectory))
            {
                return "Choose an output folder to save transcripts from this link.";
            }

            var where = string.IsNullOrWhiteSpace(OutputDirectory)
                ? "beside the recording"
                : $"in {OutputDirectory}";
            var english = job.TranslatedDocument is not null
                ? $"; English files use {TranslatedInfix}"
                : string.Empty;
            var tidy = job.TidiedDocument is not null
                ? $"; cleaned files use {TranscriptTidy.FileInfix}"
                : string.Empty;

            return $"Saves {ticked} format{(ticked == 1 ? string.Empty : "s")} for {job.DisplayName} {where}{english}{tidy}.";
        }
    }

    /// <summary>
    /// Writes the ticked formats for the selected recording — the spoken transcript under its
    /// current speaker names, and the English beside it when the run translated.
    /// </summary>
    /// <remarks>
    /// Transcribing writes nothing since later on 2026-08-23; this button is the one place files
    /// come from. The refusals Start used to make are skips with reasons here, because the
    /// finished document answers what Start could only predict: a turns-only format over a
    /// transcript with no turns writes nothing and says why, and the English version gets
    /// a word-timed file only if it has timings aligned with its text.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanExportFiles))]
    private async Task ExportFilesAsync(CancellationToken cancellationToken)
    {
        if (_isShuttingDown || SelectedJob is not { } job || job.Named() is not { } document)
        {
            return;
        }

        // Keep every version and its names from the same run. The user can start another run or
        // clear the queue while a slow disk is writing the first file.
        var source = job.Document;
        var english = job.NamedTranslation();
        var tidied = job.NamedTidy();
        var speakerNames = job.Speakers.Select(s => s.Name).ToArray();

        // The command guards itself as well as its CanExecute, because ExecuteAsync runs from a
        // shortcut or a test whether or not the button is lit.
        var ticked = Formats.Where(f => f.IsSelected).Select(f => f.Id).ToList();
        if (ticked.Count == 0)
        {
            return;
        }

        _exportResult = null;
        OnPropertyChanged(nameof(ExportNotice));

        var outputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory;
        if (job.IsFromUrl && outputDirectory is null)
        {
            return;
        }

        var written = new List<string>();
        var complete = true;

        async Task WriteAsync(TranscriptDocument version, TranscriptionJob export)
        {
            var before = written.Count;
            if (_writeTranscript is { } write)
            {
                written.AddRange(await write(version, export, cancellationToken).ConfigureAwait(true));
            }
            else
            {
                await TranscriptWriter.WriteAsync(version, export, ct: cancellationToken, onWritten: written.Add)
                    .ConfigureAwait(true);
            }

            // RTTM contains only speaker turns. Every version needs a transcript file.
            complete &= written.Count - before == export.Formats.Count
                && export.Formats.Any(id => id != TranscriptFormats.Rttm.Id);
        }

        try
        {
            var skipped = new List<string>();

            var spokenFormats = ticked;
            if (ticked.Contains(TranscriptFormats.Rttm.Id, StringComparer.Ordinal)
                && document.SpeakerTurns is not { Count: > 0 })
            {
                spokenFormats = ticked.Where(id => id != TranscriptFormats.Rttm.Id).ToList();
                skipped.Add("no RTTM, because this transcript has no speaker turns and the file would be empty");
            }

            await WriteAsync(document, new TranscriptionJob
            {
                InputPath = job.Path,
                Formats = spokenFormats,
                OutputDirectory = outputDirectory,
            }).ConfigureAwait(true);

            if (english is not null)
            {
                // No second RTTM either: the turns are the spoken document's fact and that file
                // is already written above.
                var wordTimed = TranscriptFormats.WordTimedVtt.Id;
                var englishFormats = ticked.Where(id => id != TranscriptFormats.Rttm.Id).ToList();

                if (englishFormats.Contains(wordTimed, StringComparer.Ordinal)
                    && !WordTimedVttFormatter.HasUsableWordTimings(english))
                {
                    englishFormats.Remove(wordTimed);
                    skipped.Add("no word-timed English, because the English version has no aligned word timings");
                }

                await WriteAsync(english, new TranscriptionJob
                {
                    InputPath = job.Path,
                    Formats = englishFormats,
                    OutputDirectory = outputDirectory,
                    StemSuffix = TranslatedInfix,
                }).ConfigureAwait(true);
            }

            if (tidied is not null)
            {
                // Every format but the turns-only one: the tidied words carry the spoken words'
                // timings, so the word-timed file is written for it too, and the turns are the
                // spoken document's fact, written once above.
                await WriteAsync(tidied, new TranscriptionJob
                {
                    InputPath = job.Path,
                    Formats = ticked.Where(id => id != TranscriptFormats.Rttm.Id).ToList(),
                    OutputDirectory = outputDirectory,
                    StemSuffix = TranscriptTidy.FileInfix,
                }).ConfigureAwait(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (complete && IsCurrentRun(job, source))
            {
                job.ExportedSpeakerNames = speakerNames;
            }

            if (IsCurrentRun(job, source) && ReferenceEquals(SelectedJob, job))
            {
                var where = outputDirectory is null ? "beside the recording" : $"in {outputDirectory}";
                _exportResult = $"Wrote {written.Count} file{(written.Count == 1 ? string.Empty : "s")} {where}"
                    + (skipped.Count > 0 ? $", {string.Join("; ", skipped)}." : ".");
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(job, source) && ReferenceEquals(SelectedJob, job))
            {
                _exportResult = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsCurrentRun(job, source) && ReferenceEquals(SelectedJob, job))
            {
                _exportResult = written.Count == 0 ? ex.Message
                    : $"Wrote {written.Count} file{(written.Count == 1 ? string.Empty : "s")} before export failed. {ex.Message}";
            }
        }
        finally
        {
            if (written.Count > 0 && IsCurrentRun(job, source))
            {
                job.OutputFiles.AddRange(written);
            }

            OnPropertyChanged(nameof(ExportNotice));
        }
    }

    // A completed write belongs to the run it started from, even if that row has since been
    // reset for another transcription. Selection alone cannot distinguish those two runs.
    private bool IsCurrentRun(JobViewModel job, TranscriptDocument? source) =>
        Jobs.Contains(job) && ReferenceEquals(job.Document, source);

    /// <summary>Lines from the selected pane, falling back to the spoken transcript when that pane is absent.</summary>
    public IEnumerable<TranscriptLineViewModel>? VisibleLines =>
        SelectedJob is not { } job ? null
        : TranscriptPane == 1 && job.HasTranslation ? job.TranslatedLines
        : TranscriptPane == 2 && job.HasTidy ? job.TidiedLines
        : job.Lines;

    /// <summary>
    /// What stands in the transcript area while it has no lines to draw, on the terms of
    /// <see cref="AskViewModel.TranscriptNotice"/>: a different nothing said differently.
    /// </summary>
    /// <remarks>
    /// Whether it shows is the view's decision, made off the drawn list's own count, so the text
    /// here has only to be true of an empty area. Two of the nothings are this queue's — no
    /// recording at all, and rows with none of them chosen — and the rest are the chosen row's,
    /// which is why it defers to <see cref="JobViewModel.TranscriptNotice"/> the moment there is
    /// one: a row that starts decoding or fails before its first line changes what the area
    /// should say, and the row is the one that knows.
    /// </remarks>
    public string TranscriptNotice =>
        SelectedJob is { } job ? job.TranscriptNotice
        : HasJobs ? "Select a recording in the queue to read its transcript."
        : "Add a recording or link, then press Start to see its transcript here.";

    /// <summary>
    /// Re-asks what the transcript area should be showing, after the selected row's content
    /// changes underneath it.
    /// </summary>
    /// <remarks>
    /// Selecting a different row notifies through <see cref="SelectedJob"/>, but a row that
    /// finishes while it is already selected does not — the switcher would stay hidden on the
    /// transcript that had just been translated until the user clicked another file and back.
    /// Reset and Clear go the other way and are the same problem in reverse: a switcher still
    /// offering an English pane whose lines have just been thrown away.
    /// </remarks>
    private void RefreshTranscriptPane()
    {
        OnPropertyChanged(nameof(CanShowTranslation));
        OnPropertyChanged(nameof(CanShowTidy));
        OnPropertyChanged(nameof(CanShowPanes));
        OnPropertyChanged(nameof(VisibleLines));
        RefreshSpeakers();
    }

    public bool HasJobs => Jobs.Count > 0;

    /// <summary>
    /// True when some row in the queue has not been transcribed yet — which is what Start runs.
    /// </summary>
    /// <remarks>Start includes failed and cancelled rows so the user can retry them.</remarks>
    public bool HasWorkToDo => Jobs.Any(job => job.State != JobState.Completed);

    /// <summary>
    /// Whether there is a finished run to ask for a second time. See <see cref="RunAgainAsync"/>
    /// for why that is a button of its own rather than something Start decides.
    /// </summary>
    public bool CanRunAgain => !_isShuttingDown && !IsRunning && !IsFetchingUrl && _session?.IsBusy != true
        && Jobs.Any(job => job.State == JobState.Completed) && (IsModelLoaded || IsModelInstalled);

    /// <summary>
    /// True when there is an engine to run with: a session holding a model, or the sessionless
    /// construction that builds its own engine per batch.
    /// </summary>
    public bool IsModelLoaded => _session?.IsLoaded ?? true;

    /// <summary>
    /// Whether there are weights on disk for Start to load if none are resident.
    /// </summary>
    /// <remarks>
    /// Asked of the store through the provider on every evaluation rather than cached, on the same
    /// terms as the two opt-ins: the Models tab can install or remove an entry while this tab is
    /// open, and the answer is a file's existence rather than anything expensive.
    /// </remarks>
    public bool IsModelInstalled => _engines.IsModelAvailable(_selection());

    /// <summary>An enabled Start button with an empty queue does nothing when pressed, which reads
    /// as a broken button rather than an empty queue. The same is true of a Start with every file
    /// already transcribed, and of a Start with no weights anywhere to run, so all three are
    /// disabled here rather than failing at the press.</summary>
    /// <remarks>
    /// A model that is installed but not <em>loaded</em> no longer disables this. Start loads it —
    /// see <see cref="StartAsync"/> — because requiring a visit to another tab to press a second
    /// button before the obvious one works is a step that exists for the implementation's benefit
    /// rather than the user's. It is deliberately here and not at launch: loading fixes the compute
    /// backend for the rest of the process, so doing it on startup would take the backend choice
    /// away from somebody who had not asked for anything yet.
    /// </remarks>
    public bool CanStart => !_isShuttingDown && !IsRunning && !IsFetchingUrl && _session?.IsBusy != true
        && HasWorkToDo && (IsModelLoaded || IsModelInstalled);

    /// <summary>
    /// Says why Start is off when the reason is not simply an empty queue. A disabled button with
    /// no explanation is the same dead end as a button that does nothing — and "everything here is
    /// already transcribed" is the reason a person is least likely to guess, because the queue in
    /// front of them is full.
    /// </summary>
    public string? StartHint =>
        _session?.IsBusy == true && !IsRunning ? "Wait for the model to finish loading."
        : !IsModelLoaded && !IsModelInstalled ? MissingModelHint(_selection())
        : HasJobs && !HasWorkToDo ? "Every file here is transcribed. 'Run again' runs them a second time; Clear empties the queue."
        : null;

    private static string MissingModelHint(EngineSelection selection)
    {
        if (selection.ModelPath is { Length: > 0 })
        {
            return "The selected speech model file is unavailable. Check its path or download a speech model in Models.";
        }

        var model = selection.Model ?? ModelCatalog.Default.Recommended;
        return model is { TotalSizeBytes: { } bytes }
            ? $"Open Models and download {model.DisplayName} ({ByteSize.Describe(bytes)}) to transcribe."
            : "Open Models and download a speech model to transcribe.";
    }

    /// <summary>
    /// Re-asks the questions the buttons and their hints are computed from, all of which move
    /// together whenever the queue changes or a batch ends.
    /// </summary>
    private void RefreshQueueState()
    {
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasWorkToDo));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanRunAgain));
        OnPropertyChanged(nameof(StartHint));
        OnPropertyChanged(nameof(TranscriptNotice));

        OnPropertyChanged(nameof(SpeakerDurationWarning));
    }

    /// <summary>
    /// Queues files, and refuses to while a batch is running.
    /// </summary>
    /// <remarks>
    /// Refused the way <see cref="ClearAsync"/> is refused, and for a sharper reason than symmetry:
    /// <see cref="StartAsync"/> takes its work from a snapshot of the queue made before the first
    /// file is opened, so a row added after that is in neither the snapshot nor the results, and
    /// the reconciliation at the end of the batch has nothing to match it against. It sat blank at
    /// "Waiting" for ever beside "Finished 1 file." — the silent dead row that reconciliation
    /// exists to prevent, arriving by the one door it does not cover. The drop zone shuts at the
    /// same time (<see cref="DropHint"/>), so a drag is turned away by the cursor before it gets
    /// this far; this is the guard behind it, for the paths that do not go through the zone.
    /// </remarks>
    public void AddFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (_isShuttingDown)
        {
            return;
        }

        if (IsRunning)
        {
            StatusMessage = "A batch is running: press Cancel, or wait for it to finish, before adding files.";
            return;
        }

        var added = 0;
        var rejected = new List<string>();

        foreach (var path in paths)
        {
            if (Jobs.Any(j => string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!File.Exists(path))
            {
                rejected.Add($"{Path.GetFileName(path)}: not found");
                continue;
            }

            Jobs.Add(new JobViewModel(path) { Duration = ProbeDuration(path) });
            added++;
        }

        RefreshQueueState();

        StatusMessage = rejected.Count == 0
            ? added == 0 ? "Those files are already in the queue." : $"Added {added} file{(added == 1 ? string.Empty : "s")}."
            : string.Join("; ", rejected);
    }

    // ── Adding a link ─────────────────────────────────────────────────────────────────────────
    //
    // Paste a link and the audio track is downloaded and queued like a file. Audio alone, because
    // the transcript is made from sound: a three-hour video costs a few megabytes here rather than
    // a few gigabytes, and the Ask tab streams the picture from the link on demand instead of
    // keeping a copy of it.

    /// <summary>Whether this build can fetch links at all.</summary>
    public bool CanAddUrl => _fetcher.IsAvailable;

    /// <summary>Why it cannot, or null when it can.</summary>
    public string? UrlHint => _fetcher.DescribeUnavailable();

    /// <summary>Whether the button is live: something pasted, not already fetching, not running.</summary>
    public bool CanFetchUrl =>
        !_isShuttingDown && CanAddUrl && !IsFetchingUrl && !IsRunning && !string.IsNullOrWhiteSpace(Url);

    /// <summary>
    /// Fetches the pasted link's audio and queues it.
    /// </summary>
    /// <remarks>
    /// The row is added only once the download has finished. A row that appeared first and filled
    /// in afterwards would be a queue entry whose file does not exist yet, and every other thing
    /// that reads the queue — the duration probe, the Ask tab's player, Start — would have to learn
    /// about a state that exists for no other row.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanFetchUrl), IncludeCancelCommand = true)]
    private async Task FetchUrlAsync(CancellationToken cancellationToken)
    {
        var submittedText = Url;
        var url = submittedText?.Trim();

        if (!CanFetchUrl || string.IsNullOrEmpty(url))
        {
            return;
        }

        const string alreadyQueued = "That link is already in the queue.";
        if (Jobs.Any(job => IsQueuedLink(job, url) && HasDownloadedAudio(job.Path)))
        {
            UrlStatus = alreadyQueued;
            return;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fetchFinished = finished;
        IsFetchingUrl = true;
        UrlStatus = "Reading the link";

        // Progress<T> posts its callbacks through the ambient synchronisation context, so a report
        // raised just before the fetch finished can arrive just after it — and would repaint the
        // terminal status ("That link is already in the queue.", a refusal, "Cancelled.") as
        // "Downloaded: 100%". The application's dispatcher happens to process the posts in the
        // order they were made; that ordering belongs to the dispatcher, not to this method, and a
        // context that runs posts concurrently reorders them. The same guard as JobViewModel.Apply,
        // for the same reason: once the fetch has settled, a late report describes work that is
        // over and says nothing.
        var statusGate = new object();
        var settled = false;

        void Settle(string? status)
        {
            lock (statusGate)
            {
                settled = true;
                UrlStatus = status;
            }
        }

        try
        {
            Directory.CreateDirectory(_downloadRoot);

            var progress = new Progress<Parakeet.App.Services.Tools.UrlFetchProgress>(report =>
            {
                lock (statusGate)
                {
                    if (settled)
                    {
                        return;
                    }

                    UrlStatus = report.Fraction is { } fraction
                        ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"{report.Stage}: {fraction * 100:F0}%")
                        : report.Stage;
                }
            });

            var fetched = await _fetcher
                .FetchAudioAsync(url, _downloadRoot, progress, cancellationToken)
                .ConfigureAwait(true);

            if (cancellationToken.IsCancellationRequested)
            {
                RemoveUnusedDownload(fetched.Path);
                cancellationToken.ThrowIfCancellationRequested();
            }

            // The queue may have changed during the await. Use the returned source here so a
            // restored file can only replace the audio of the row it actually belongs to.
            var matchingJobs = Jobs.Where(job => IsQueuedLink(job, fetched.SourceUrl));
            if (matchingJobs.Any(job => HasDownloadedAudio(job.Path)))
            {
                RemoveUnusedDownload(fetched.Path);
                Settle(alreadyQueued);
                return;
            }

            if (!HasDownloadedAudio(fetched.Path))
            {
                RemoveUnusedDownload(fetched.Path);
                Settle("The downloaded audio file is missing or empty. Try the link again.");
                return;
            }

            var duration = ProbeDuration(fetched.Path);
            if (matchingJobs.FirstOrDefault() is { } staleJob)
            {
                var stalePath = staleJob.Path;
                staleJob.RestoreLinkAudio(fetched.Path, duration);
                RemoveUnusedDownload(stalePath, recursive: false);
                StatusMessage = $"Restored the downloaded audio for “{staleJob.DisplayName}”.";
            }
            else
            {
                Jobs.Add(new JobViewModel(fetched.Path)
                {
                    Duration = duration,
                    SourceUrl = fetched.SourceUrl,
                    DisplayName = fetched.Title,
                });
                StatusMessage = $"Added “{fetched.Title}” from the link.";
            }

            // Fetching can take minutes. Do not erase the next link if it was pasted while this
            // one was in flight; clear only the exact field value that started this request.
            if (string.Equals(Url, submittedText, StringComparison.Ordinal))
            {
                Url = string.Empty;
            }
            Settle(null);
            RefreshQueueState();
        }
        catch (OperationCanceledException)
        {
            Settle("Cancelled.");
        }
        catch (Exception ex) when (ex is Parakeet.App.Services.Tools.MediaFetchException or IOException or UnauthorizedAccessException)
        {
            Settle(ex.Message);
        }
        finally
        {
            IsFetchingUrl = false;
            finished.TrySetResult();
        }
    }

    private static bool IsQueuedLink(JobViewModel job, string url) =>
        job.SourceUrl is { } source && MediaLinkIdentity.Matches(source, url);

    private static bool HasDownloadedAudio(string path)
    {
        try
        {
            return new FileInfo(path).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RemoveUnusedDownload(string path, bool recursive = true)
    {
        try
        {
            var directory = new FileInfo(path).Directory;
            if (directory?.Parent is not { } parent
                || !SameFilePath(parent.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(_downloadRoot)))
                || Jobs.Any(job => SameFilePath(new FileInfo(job.Path).DirectoryName, directory.FullName)))
            {
                return;
            }

            Directory.Delete(directory.FullName, recursive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool SameFilePath(string? left, string? right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// How long a queued file is, or null when that cannot be answered from its header.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Opening a container reads its header and not its audio, which is the same thing
    /// <c>diarise</c> relies on to warn before it decodes a sample. What it buys here is the
    /// long-recording warning appearing when the file is dropped rather than twenty minutes into a
    /// batch, which is the difference between a warning somebody can act on and a note beside a
    /// finished transcript.
    /// </para>
    /// <para>
    /// A file that will not open is queued anyway with no duration. Being unreadable is a real
    /// result and the run reports it properly, per file, with the row marked failed and the rest of
    /// the batch untouched; refusing it here would turn one broken header into a file the user
    /// cannot even queue, and swallowing the error is right because this is advisory and nothing
    /// downstream depends on the answer.
    /// </para>
    /// </remarks>
    private static TimeSpan? ProbeDuration(string path)
    {
        try
        {
            var source = AudioSources.Open(path);
            try
            {
                return source.Duration;
            }
            finally
            {
                // Sources are IAsyncDisposable and this runs on the UI thread, so the wait is
                // guarded rather than taken: what is open here is a file handle over a header that
                // has already been read, and both readers complete their close synchronously. The
                // branch is the contract's, not this path's.
                var closing = source.DisposeAsync();
                if (!closing.IsCompleted)
                {
                    closing.AsTask().GetAwaiter().GetResult();
                }
            }
        }
#pragma warning disable CA1031 // A header that will not read is not a reason to refuse the file.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (IsRunning || _isShuttingDown
            || (ConfirmDiscardAsync is { } confirm && !await confirm(TranscriptAction.Clear).ConfigureAwait(true)))
        {
            return;
        }

        Jobs.Clear();
        SelectedJob = null;
        LiveTranscript = string.Empty;
        StatusMessage = null;
        RefreshQueueState();
        RefreshTranscriptPane();
    }

    /// <summary>
    /// Runs the whole queue again, keeping each transcript until its replacement is ready.
    /// </summary>
    /// <remarks>Run again also includes completed rows, for example after changing an opt-in.</remarks>
    [RelayCommand]
    private Task RunAgainAsync() => RunAsync(rerun: true);

    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();

    /// <summary>Stops accepting work, cancels active operations, and waits for their cleanup.</summary>
    public async Task StopAsync()
    {
        _isShuttingDown = true;
        RefreshQueueState();
        OnPropertyChanged(nameof(CanFetchUrl));
        FetchUrlCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExportFiles));
        ExportFilesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddToRecording));
        AddToRecordingCommand.NotifyCanExecuteChanged();

        Cancel();
        FetchUrlCommand.Cancel();
        ExportFilesCommand.Cancel();
        AddToRecordingCommand.Cancel();
        await Task.WhenAll(
            _runFinished?.Task ?? Task.CompletedTask,
            _fetchFinished?.Task ?? Task.CompletedTask,
            ExportFilesCommand.ExecutionTask ?? Task.CompletedTask,
            AddToRecordingCommand.ExecutionTask ?? Task.CompletedTask).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task StartAsync() => RunAsync(rerun: false);

    private async Task RunAsync(bool rerun)
    {
        if (_isShuttingDown || IsRunning || IsFetchingUrl || _session?.IsBusy == true || Jobs.Count == 0)
        {
            return;
        }

        if (!rerun && !HasWorkToDo)
        {
            StatusMessage = "Every file here is transcribed already: press 'Run again' to run them a second time.";
            return;
        }

        // A cancelled or failed rerun can leave an exportable result even on a row Start retries.
        if (ConfirmDiscardAsync is { } confirm
            && !await confirm(rerun ? TranscriptAction.RunAgain : TranscriptAction.Retry).ConfigureAwait(true))
        {
            return;
        }

        // Loading belongs to the run: Cancel and shutdown must cover it before the first load await.
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runFinished = finished;
        // Lock only the old chips in rows this run can replace. Other recordings and the
        // new chips created by a successful result remain editable throughout the batch.
        var replacing = Jobs.Where(row => rerun || row.State != JobState.Completed)
            .SelectMany(row => row.Speakers).ToArray();
        try
        {
            IsRunning = true;
            foreach (var voice in replacing)
            {
                voice.IsBeingReplaced = true;
            }

            await StartCoreAsync(_selection(), rerun, cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusMessage = "Cancelled.";
        }
        finally
        {
            foreach (var voice in replacing)
            {
                voice.IsBeingReplaced = false;
            }

            _cancellation = null;
            IsRunning = false;
            RefreshQueueState();
            finished.TrySetResult();
        }
    }

    private async Task StartCoreAsync(EngineSelection selection, bool rerun, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_session is not null)
        {
            // With a session, the loaded engine is what runs — not whichever row happens to be
            // highlighted in the Models list, which may be a speaker model or nothing installed.
            // Start loads on demand. The first native load fixes the backend for this process.
            if (!_session.IsLoaded)
            {
                if (!_engines.IsModelAvailable(selection))
                {
                    StatusMessage = MissingModelHint(selection);
                    return;
                }

                StatusMessage = "Loading the model…";

                try
                {
                    await _session.LoadAsync(selection, ct).ConfigureAwait(true);
                    // Native loads may finish despite cancellation; never begin decoding afterward.
                    ct.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031 // A load failure belongs in the status line, not in a crash dialog.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    StatusMessage = exception.Message;
                    return;
                }

                if (!_session.IsLoaded)
                {
                    StatusMessage = "The model did not load.";
                    return;
                }

                StatusMessage = null;
            }
        }
        else if (!_engines.IsModelAvailable(selection))
        {
            StatusMessage = MissingModelHint(selection);
            return;
        }

        // Start keeps results in memory. Export chooses formats using the finished documents.

        // The Models tab can remove the translation entry while this window is open, and a ticked
        // box with nothing behind it would run a batch that quietly delivers no English. Asked of
        // the recogniser that is now loaded, which is the one whose language decides the translator.
        if (TranslateToEnglish && !_engines.SupportsTranslation(TranslationRecogniser))
        {
            RefreshTranslationAvailability();
            StatusMessage = "The translation model is no longer installed. Download it again from the Models tab.";
            return;
        }

        if (TidyUpTranscript && !_engines.SupportsTidying)
        {
            RefreshTidyAvailability();
            StatusMessage = "The tidying model is no longer installed. Download it again from the Models tab.";
            return;
        }

        // The diariser is a file on disk and can go away between opening the window and pressing
        // Start — the Models tab will remove it, since only the *loaded* transcription engine is
        // protected there. Asked again here rather than trusted from construction, because the
        // alternative is a transcript that was asked for names and comes back without them.
        if (LabelSpeakers && !_engines.SupportsSpeakerLabelling)
        {
            RefreshSpeakerAvailability();
            StatusMessage = _engines.DescribeUnavailable(ModelTask.Diarisation)
                ?? "The speaker labelling model is no longer installed. Download it again from the Models tab.";
            return;
        }

        // Refused with a reason rather than thrown from Validate deep inside the batch. The field
        // cannot go below one, so this is the path a saved setting or a test takes; zero speakers is
        // not a smaller request than one, it is a different one.
        if (LabelSpeakers && SpeakerCount is { } requested && requested < 1)
        {
            StatusMessage = "The speaker count is how many people are talking, so it starts at one.";
            return;
        }

        StatusMessage = null;
        LiveTranscript = string.Empty;

        ct.ThrowIfCancellationRequested();

        // Borrow the window session engine for the batch. A standalone batch owns and disposes its engine.
        ITranscriptionEngine engine;
        ITranscriptionEngine? owned = null;

        try
        {
            if (_session is not null)
            {
                engine = _session.Engine
                    ?? throw new InvalidOperationException("No model is loaded.");
            }
            else
            {
                owned = _engines.Create(selection);
                engine = owned;
            }

            // The speech detector for the whole batch, on the labeller's terms below: created only
            // when the opt-in is on and the provider has one to give, disposed with the batch. Fixed
            // windows make a detector decide nothing, so none is loaded under them. A graph on disk
            // that will not load is a sentence here rather than a silent fall-back to the gate — a
            // transcript cut by the gate when the box said detector would be provenance nobody could
            // read off it.
            ISpeechDetector? speechDetector = null;
            if (UseNeuralSpeechDetection && !UseFixedWindows)
            {
                if (!_engines.SupportsNeuralSpeechDetection)
                {
                    StatusMessage = "The speech detection model is no longer installed. Download it again from the Models tab.";
                    RefreshSpeechDetectionAvailability();
                    return;
                }

                try
                {
                    speechDetector = _engines.CreateSpeechDetector();
                }
                catch (SpeechDetectorException exception)
                {
                    StatusMessage = exception.Message;
                    return;
                }
            }

            using var detectorLifetime = speechDetector;
            var options = BuildOptions() with { SpeechDetector = speechDetector };

            // One labeller for the whole batch, created only when the opt-in is on and the
            // provider has one to give; disposed with the batch.
            await using var labeller = LabelSpeakers
                ? _engines.CreateSpeakerLabeller(_session?.LoadedBackend ?? selection.Backend)
                : null;

            if (LabelSpeakers && labeller is null)
            {
                StatusMessage = _engines.DescribeUnavailable(ModelTask.Diarisation)
                    ?? "The speaker labelling model is no longer installed. Download it again from the Models tab.";
                RefreshSpeakerAvailability();
                return;
            }

            // One translator for the whole batch, on the same terms as the labeller: 1.34 GiB of
            // graphs loaded once rather than per file, and disposed with the batch.
            await using var translator = TranslateToEnglish && _engines.SupportsTranslation(TranslationRecogniser)
                ? _engines.CreateTranslator(TranslationRecogniser)
                : null;

            if (TranslateToEnglish && translator is null)
            {
                StatusMessage = "The translation model is no longer installed. Download it again from the Models tab.";
                RefreshTranslationAvailability();
                return;
            }

            // One tidier for the whole batch: its child is loaded once, before the first file,
            // and sits beside the recogniser for every file — the residency exception decision 4
            // grants this one model (docs/V2-ASK-THE-TRANSCRIPT.md, amended 2026-09-01).
            await using var tidier = TidyUpTranscript && _engines.SupportsTidying
                ? _engines.CreateTidier()
                : null;

            if (TidyUpTranscript && tidier is null)
            {
                StatusMessage = "The tidying model is no longer installed. Download it again from the Models tab.";
                RefreshTidyAvailability();
                return;
            }

            // Loaded here, before a file is decoded, on the command line's terms (LabellerFactory
            // and TranslatorFactory do the same): a bundled Python that will not start, a
            // checkpoint that will not load, a provider that refuses — each is a sentence in the
            // status bar now, rather than a failed row after the first file's full decode and
            // again after every other file's, which is what loading inside the pass cost until
            // 2026-08-22. It also means the labeller's capabilities are real from here on, so the
            // backend and parity sentences read off a loaded engine rather than a guess at one.
            if (labeller is not null)
            {
                StatusMessage = "Loading the speaker labelling model…";
                await labeller.LoadAsync(ct).ConfigureAwait(true);
            }

            if (translator is not null)
            {
                StatusMessage = "Loading the translation model…";
                await translator.LoadAsync(ct).ConfigureAwait(true);
            }

            if (tidier is not null)
            {
                StatusMessage = "Loading the tidying model…";
                await tidier.LoadAsync(ct).ConfigureAwait(true);
            }

            StatusMessage = null;

            // Only Run again includes completed rows. Start retries failed and cancelled
            // recordings alongside new files, leaving successful rows alone.
            var pending = Jobs.Where(vm => rerun || vm.State != JobState.Completed).ToList();
            var alreadyDone = Jobs.Count - pending.Count;

            // Empty formats is the writer's documented "in memory only": a run produces the
            // transcript on screen and nothing on disk, and the Export tab's button does the
            // writing afterwards from the finished row.
            var jobs = pending.Select(vm => new TranscriptionJob
            {
                InputPath = vm.Path,
                Formats = [],
            }).ToList();

            // The user's count, carried into every file of the batch. Built once here rather than
            // per file so a batch cannot end up with two files labelled under different rules, and
            // built even when the opt-in is off, where it is never read.
            var speakerOptions = new SpeakerLabellingOptions { SpeakerCount = SpeakerCount };
            speakerOptions.Validate();
            ct.ThrowIfCancellationRequested();

            foreach (var vm in pending)
            {
                vm.Reset(keepTranscript: true);
            }

            RefreshTranscriptPane();

            var runner = new BatchTranscriptionRunner(
                (job, _, token) => RunJobAsync(engine, labeller, translator, tidier, job, options, speakerOptions, token));
            var results = await runner.RunAsync(jobs, progress: null, ct).ConfigureAwait(true);

            // The runner swallows per-file exceptions so the queue keeps going, which means a
            // failed or cancelled file never reaches the completion path inside RunJobAsync. If
            // its row is not updated here it sits at "Waiting" for ever with no error on it —
            // the silent failure this application exists to avoid, reproduced in its own UI.
            foreach (var result in results)
            {
                var vm = Jobs.FirstOrDefault(j =>
                    string.Equals(j.Path, result.Job.InputPath, StringComparison.OrdinalIgnoreCase));

                if (vm is { IsFinished: false })
                {
                    vm.Complete(result);
                }
            }

            var failed = results.Count(r => r.State == JobState.Failed);
            var cancelled = results.Count(r => r.State == JobState.Cancelled);

            var ran = failed == 0 && cancelled == 0
                ? $"Finished {results.Count} file{(results.Count == 1 ? string.Empty : "s")}."
                : $"Finished with {failed} failure{(failed == 1 ? string.Empty : "s")}" +
                  (cancelled > 0 ? $" and {cancelled} cancelled." : ".");

            // A transcript produced without a pass it asked for is finished and is not what was
            // asked for, and a summary that said only "finished" would be the first to hide it.
            // The row carries the reason; this names what is missing so that "Finished 3 files"
            // cannot be read as three transcripts with speakers. "Transcribed", not "written" —
            // a run puts nothing on disk, and a verb that says otherwise sends someone looking
            // for files that Export has not written yet.
            var incomplete = results.Where(r => r.State == JobState.Completed && r.FailedPasses.Count > 0).ToList();
            if (incomplete.Count > 0)
            {
                var missing = incomplete.SelectMany(r => r.FailedPasses).Select(f => f.Pass.Product).Distinct();
                ran += $" {incomplete.Count} of them transcribed without {string.Join(" or ", missing)}: the row says why.";
            }

            // What was skipped is said out loud. A queue of four reporting that it finished one is
            // otherwise indistinguishable from a queue of four that lost three.
            StatusMessage = alreadyDone == 0
                ? ran
                : $"{ran} {alreadyDone} already transcribed and left alone.";
        }
#pragma warning disable CA1031 // Anything that escapes here belongs on screen, not in a crash dialog.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync().ConfigureAwait(true);
            }
        }
    }

    private TranscriptionOptions BuildOptions()
    {
        var cap = TimeSpan.FromSeconds(Math.Clamp(MaxSegmentSeconds, 5, 30));
        var vad = (UseFixedWindows ? VoiceActivityOptions.Disabled : VoiceActivityOptions.Default) with
        {
            MaxSegmentLength = cap,
        };

        var options = new TranscriptionOptions
        {
            Language = SpokenLanguage.Code,
            MaxSegmentLength = cap,
            VoiceActivity = vad,
        };

        options.Validate();
        return options;
    }

    private async Task<JobResult> RunJobAsync(
        ITranscriptionEngine engine,
        ISpeakerLabeller? labeller,
        ITranscriptTranslator? translator,
        ITranscriptTidier? tidier,
        TranscriptionJob job,
        TranscriptionOptions options,
        SpeakerLabellingOptions speakerOptions,
        CancellationToken ct)
    {
        var vm = Jobs.First(j => string.Equals(j.Path, job.InputPath, StringComparison.OrdinalIgnoreCase));
        SelectedJob ??= vm;

        var started = DateTimeOffset.UtcNow;
        var text = new StringBuilder();

        await using var audio = AudioSources.Open(job.InputPath);

        // Keep the last finished transcript (including speaker edits) visible through a retry.
        // Streaming replacement lines into it would leave a mixture if the retry failed.
        var replacing = vm.Document is not null;
        var progress = new Progress<TranscriptionProgress>(vm.Apply);
        var segments = new List<TranscriptSegment>();

        // The transcript is streamed to the window as it is produced, because on a long recording
        // the alternative is a progress bar and nothing to read for a quarter of an hour. It is
        // published on a timer rather than per segment: rendering it every time costs a full copy
        // of the text plus a re-layout of the whole block, so on a three-hour file that is roughly
        // seventeen hundred copies of a string growing towards a third of a megabyte, and the
        // window stops responding long before the decode finishes.
        var lastPublished = Stopwatch.StartNew();

        // How many of `segments` have been turned into rows in the pane. The pane draws
        // JobViewModel.Lines, and until 2026-08-23 that collection was filled in one go by
        // Complete() — so the transcript area stayed empty for the whole decode and the streamed
        // text went into LiveTranscript, which no view has ever bound. A file being transcribed
        // showed a progress bar and nothing to read.
        var lined = 0;

        // The tidy stage beside the recogniser, when the opt-in is on. Every segment goes to it as
        // it arrives; a few are in flight against the model at any time; each comes back through
        // the contract on a worker thread and is queued here, and Publish — which runs on this
        // flow, where the collections are touched — swaps the tidied line in for the spoken one.
        // The window shows the spoken line at once, marked, and swaps in the tidied one when it
        // lands: the maintainer's choice of 2026-09-01 over a pane that trails the recogniser by a
        // growing backlog.
        var landed = new System.Collections.Concurrent.ConcurrentQueue<(int Index, TidyOutcome Outcome)>();
        await using var stage = tidier is null
            ? null
            : new TidyStage(tidier, TidyOptions.Default,
                replacing ? null : (index, outcome) => landed.Enqueue((index, outcome)), ct);

        // One row slot per submitted segment. Publish creates every slot before applying queued outcomes.
        var rowsBySegment = new List<TranscriptLineViewModel[]>();

        TranscriptLineViewModel[] RowsFor(TranscriptSegment segment, bool provisional)
        {
            var rows = TranscriptLineViewModel.LinesFor(segment, voice: null).ToArray();
            foreach (var row in rows)
            {
                row.IsProvisional = provisional;
            }

            return rows;
        }

        void Swap(int index, TidyOutcome outcome)
        {
            var old = rowsBySegment[index];
            if (!outcome.Accepted)
            {
                // The spoken line stays, and stops being provisional: this is what it will read.
                foreach (var row in old)
                {
                    row.IsProvisional = false;
                }

                return;
            }

            var at = old.Length > 0 ? vm.Lines.IndexOf(old[0]) : -1;
            foreach (var row in old)
            {
                vm.Lines.Remove(row);
            }

            var replacement = RowsFor(outcome.Segment, provisional: false);
            rowsBySegment[index] = replacement;
            if (at < 0)
            {
                at = vm.Lines.Count;
            }

            foreach (var row in replacement)
            {
                vm.Lines.Insert(at++, row);
            }
        }

        void Publish()
        {
            if (replacing)
            {
                return;
            }

            vm.Transcript = text.ToString();

            // Appended rather than rebuilt: the collection is what the pane is bound to, and
            // clearing it every 250 ms would scroll the reader back to the top of a transcript they
            // are in the middle of. No speaker and no chip — a speaker is what the opt-in pass
            // decides afterwards, and Complete() rebuilds these rows with the names on them. The
            // rows are cut the way Complete() will cut them — one per sentence, through the same
            // factory — so a transcript does not re-break itself the moment the decode ends.
            for (; lined < segments.Count; lined++)
            {
                var segment = segments[lined];
                if (segment.IsEmpty)
                {
                    rowsBySegment.Add([]);
                    continue;
                }

                var rows = RowsFor(segment, provisional: stage is not null);

                rowsBySegment.Add(rows);
                foreach (var line in rows)
                {
                    vm.Lines.Add(line);
                }
            }

            while (landed.TryDequeue(out var arrival))
            {
                Swap(arrival.Index, arrival.Outcome);
            }

            if (ReferenceEquals(SelectedJob, vm))
            {
                LiveTranscript = vm.Transcript;
            }
        }

        await foreach (var segment in engine.TranscribeAsync(audio, options, progress, ct).ConfigureAwait(true))
        {
            segments.Add(segment);
            if (!replacing)
            {
                text.Append(segment.Text).Append(' ');
            }

            stage?.Enqueue(segment);

            if (lastPublished.ElapsedMilliseconds >= TranscriptRefreshMilliseconds)
            {
                Publish();
                lastPublished.Restart();
            }
        }

        Publish();

        var document = new TranscriptDocument
        {
            Segments = segments,
            SourceName = vm.FileName,
            AudioDuration = audio.Duration,
            RecordingWarning = audio.RecordingWarning,
            ModelId = engine.Capabilities.ModelId,
            Quantisation = engine.Capabilities.Quantisation,
            Language = options.Language,
            Backend = engine.Capabilities.Backend,
            ProcessingTime = DateTimeOffset.UtcNow - started,
            DecodeTime = (engine as SegmentingTranscriptionEngine)?.LastDecodeDuration,
            SpeechDetector = (engine as SegmentingTranscriptionEngine)?.LastSegmentationReport?.SpeechDetector,
        };

        // The segments the stage was fed, before the speaker pass cuts them: the tidied version
        // is assembled against these and given the speakers afterwards.
        var raw = document;

        // Either opt-in pass can fail where the transcript did not, and when one does the transcript
        // is written and shown without it and the row says so — the command line's rule, for the
        // command line's reason: the words were waited for, the pass is a decoration of them, and a
        // row marked Failed over a finished decode is that decode thrown away.
        var failures = new List<PassFailure>();

        // First, because every pass below works from what could be read.
        if (audio.Damage is { } damage)
        {
            failures.Add(new PassFailure(OptInPass.Recording, damage));
        }

        string? speakerWarning = null;
        if (labeller is not null)
        {
            // The second pass. Both audio sources are single-read, so the file is opened again;
            // the labelled transcript then replaces the streamed one in the window, names in front.
            //
            // BeginPass rather than a status assignment: the bar is still full from the decode that
            // has just finished, and leaving it there under a new status is a finished-looking row
            // that then does not move for as long as this pass takes.
            vm.BeginPass("Labelling speakers");

            async Task<TranscriptDocument> LabelAsync()
            {
                await using var second = AudioSources.Open(job.InputPath);
                return await SpeakerLabelling
                    .LabelAsync(document, labeller, second,
                        speakerOptions with { ReopenAudio = () => AudioSources.Open(job.InputPath) }, progress, ct)
                    .ConfigureAwait(true);
            }

            var (labelled, failure) = await OptInPass.Speakers.RunAsync(document, LabelAsync).ConfigureAwait(true);

            if (failure is null)
            {
                document = labelled;

                // Four sentences, widest first, and each about a different thing: what ran and whether
                // it reproduces the published figure, the recording being longer than the labels are
                // established on, the count merging these labels into those, and the labeller finishing
                // at its ceiling. The duration one is on screen before the batch started
                // (SpeakerDurationWarning) and repeated here because it belongs to the transcript too —
                // an options panel is not where somebody reads a result a week later.
                //
                // The backend sentence is first because it is the one that changes what every other
                // sentence is about: on a stack that does not reproduce the reference, the labels those
                // three describe are this machine's own. It comes from the provider because only the
                // provider knows what kind of labeller this is, and it is read here rather than at
                // Start because the provider is chosen inside the sidecar and is not known until load.
                speakerWarning = Join(
                    Join(
                        _engines.DescribeLabeller(labeller),
                        Join(
                            SpeakerLabelling.DescribeDurationRisk(labeller.Capabilities, document.AudioDuration),
                            DescribeMerges(document.SpeakerFolds))),
                    SpeakerLabelling.DescribeLimit(labeller, document));

                text.Clear();
                text.Append(JobViewModel.Render(document));
                Publish();
            }
            else
            {
                failures.Add(failure);
            }
        }

        // Last, and after the speakers on purpose: SpeakerAssignment attributes a speaker per word
        // and cuts segments where the speaker changes, and a translated segment has no words. Run
        // the other way round it would fall back to "whoever talks most across the span" on every
        // segment — a coarser label, arrived at silently.
        //
        // The transcript as the engine wrote it is kept rather than replaced, which is what lets
        // the window offer both panes; it is also what the silence check below has to read, since
        // translation destroys the signal it rests on.
        var transcribed = document;
        var translated = false;
        string? numeralWarning = null;
        string? translatorWarning = null;

        if (translator is not null)
        {
            vm.BeginPass("Translating");

            var (english, failure) = await OptInPass.Translation.RunAsync(
                document,
                () => TranscriptTranslation.TranslateAsync(document, translator, progress: progress, ct: ct))
                .ConfigureAwait(true);

            if (failure is null)
            {
                document = english;
                translated = true;

                // Dates and figures are what a listener checks a transcript for, and they are where a
                // two-model cascade meets worst. Compared against what was heard rather than against a
                // second reading of the English.
                // Against the sentences the translator was given, not the segments: the English
                // pairs with those by index since it is translated a sentence at a time.
                if (!ReferenceEquals(transcribed.Segments, document.Segments))
                {
                    numeralWarning = TranslationNumerals.Describe(TranscriptTranslation.Units(transcribed), document.Segments);
                }

                // What ran, on the same terms as the labeller's. The translator checks itself against a
                // committed reference at load and this window was running that check and discarding the
                // answer — which costs the check and delivers none of what it buys.
                translatorWarning = _engines.DescribeTranslator(translator);

                text.Clear();
                text.Append(JobViewModel.Render(document));
                Publish();
            }
            else
            {
                failures.Add(failure);
            }
        }

        // The tidy, last: its stage has been running since the first segment, and what is waited
        // for here is whatever backlog the recogniser left it — said in the row, with the count,
        // because a queue that is never empty is the shape the tandem decision named. A failure
        // leaves the transcript whole on the other passes' terms; the tidied version is the spoken
        // document's edit with the spoken document's speakers put on it.
        TranscriptDocument? tidied = null;
        string? tidyWarning = null;
        if (stage is not null && tidier is not null)
        {
            var completion = stage.CompleteAsync();
            while (await Task.WhenAny(completion, Task.Delay(TranscriptRefreshMilliseconds, ct)).ConfigureAwait(true) != completion)
            {
                ct.ThrowIfCancellationRequested();
                var pending = stage.Pending;
                vm.BeginPass(pending == 1 ? "Tidying the last line" : $"Tidying, {pending} lines to go");
                Publish();
            }

            TidySummary? summary = null;

            async Task<TranscriptDocument> CompleteTidyAsync()
            {
                var outcomes = await completion.ConfigureAwait(true);
                var (assembled, tidySummary) = TranscriptTidy.Assemble(raw, outcomes, tidier.Capabilities);
                summary = tidySummary;
                return TranscriptTidy.WithSpeakersOf(assembled, transcribed, speakerOptions);
            }

            var (tidyResult, failure) = await OptInPass.Tidy.RunAsync(raw, CompleteTidyAsync).ConfigureAwait(true);
            if (failure is null)
            {
                tidied = tidyResult;
                tidyWarning = summary?.Describe();
                Publish();
            }
            else
            {
                failures.Add(failure);
            }
        }

        var silence = Join(DescribeSilence(engine, transcribed), DescribeUnsegmented(engine, transcribed));
        var result = new JobResult
        {
            Job = job,
            State = JobState.Completed,
            Document = document,
            TidiedDocument = tidied,
            Elapsed = DateTimeOffset.UtcNow - started,
            FailedPasses = failures,

            // Silence first, then the labeller at its cap, then what the translator's provider means
            // for the English, then a number the English lost, then what the tidy refused or
            // replaced: the file, the names, the whole translation, one segment, the edited copy —
            // widest first, as the command line orders them.
            Warning = Join(Join(Join(Join(silence, speakerWarning), translatorWarning), numeralWarning), tidyWarning),
        };

        // The pane switcher is drawn for a row that has more than one document; a row whose
        // translation failed has one, so it gets no switcher rather than two panes of the same text.
        ct.ThrowIfCancellationRequested();
        vm.Complete(result, translated ? transcribed : null);
        RefreshTranscriptPane();

        // A reader who watched the tidied lines land is left reading them: Complete() rebuilds the
        // spoken pane from the spoken document, so without this the text they were reading would
        // snap back to the raw lines the moment the run ended. Once, and only from the spoken
        // pane — a pane they chose is theirs.
        if (tidied is not null && ReferenceEquals(SelectedJob, vm) && TranscriptPane == 0)
        {
            TranscriptPane = 2;
        }

        return result;
    }

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first} {second}";

    /// <summary>
    /// What the speaker count actually merged, or null when it merged nothing.
    /// </summary>
    /// <remarks>
    /// A merge the user's own number asked for is still not a silent one, and each entry already
    /// carries the seconds the pair spent talking over each other <em>and</em> how far behind the
    /// next-closest pair was. The margin is what says whether the fold had a real choice to make:
    /// two hosts of a three-hour recording overlap for minutes however it is cut, so the absolute
    /// reads alarming on its own and means nothing without the runner-up beside it. Near-zero
    /// margin is a merge the count forced rather than one the timeline supports.
    /// </remarks>
    private static string? DescribeMerges(IReadOnlyList<SpeakerFold> merges) =>
        merges.Count == 0
            ? null
            : $"Folded to the speaker count you asked for: merged {string.Join("; ", merges.Select(m => m.Describe()))}. "
              + "A merge with little or no margin may have put two people under one name.";

    private static string? DescribeSilence(ITranscriptionEngine engine, TranscriptDocument document)
    {
        if (!document.IsEmpty)
        {
            return null;
        }

        var report = (engine as SegmentingTranscriptionEngine)?.LastSegmentationReport;

        if (report?.IsDigitalSilence == true)
        {
            return "This track is digitally silent: every sample is zero. If it should have sound, the wrong " +
                   "track or the wrong input was recorded.";
        }

        if (report?.LooksLikeMissedSpeech == true)
        {
            return "There is audio here but no speech was detected. Try 'fixed windows' on the Advanced tab of Settings, " +
                   "which decodes everything instead of trusting the detector.";
        }

        return "No speech was found in this file.";
    }

    private static string? DescribeUnsegmented(ITranscriptionEngine engine, TranscriptDocument document) =>
        UnsegmentedAudioWarning.Describe(engine, document,
            "Untick 'Neural speech detection' on the Advanced tab of Settings to use the loudness gate, " +
            "or try 'fixed windows' there to decode everything.",
            "If this is quiet speech over background noise, try 'fixed windows' on the Advanced tab of Settings, " +
            "which decodes everything.");
}
