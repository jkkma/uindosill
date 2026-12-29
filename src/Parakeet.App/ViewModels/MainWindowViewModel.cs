using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parakeet.App.Services.Tools;
using Parakeet.App.Services;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Engine.LlamaServer;
using Parakeet.Engine.Cohere.Interop;
using Parakeet.Engine.Python;

namespace Parakeet.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AppSettingsStore _settings;

    /// <summary>
    /// Which transcription backends are on disk, asked lazily: the launch's flavour question
    /// (<see cref="HasCudaBackendOnDisk"/>) and the default backend both read it, and the tests
    /// hand in an answer so neither depends on what this machine has vendored.
    /// </summary>
    private readonly Func<IReadOnlyList<ComputeBackend>> _backendsOnDisk;

    /// <summary>The real provider when this window built one, so the model picker can list what
    /// is on disk. Null under the fake provider the tests supply, and the picker is then empty
    /// but for its automatic row.</summary>
    private readonly LlamaAnswerEngineProvider? _llamaAnswerEngines;

    /// <summary>Asked which diariser is chosen, for the settings that apply to only one of them.</summary>
    private readonly IEngineProvider _engines;

    /// <summary>
    /// Builds the thing that derives the diariser's ONNX graphs. A factory rather than an instance
    /// because each export runs its own short-lived sidecar, and a seam rather than a `new` because
    /// the headless tests exercise this path and must not start a Python.
    /// </summary>
    private readonly Func<IDiariserGraphExporter> _graphExporter;

    [ObservableProperty]
    private ComputeBackend _backend = ComputeBackend.Vulkan;

    /// <summary>The Settings toggle: the ask model thinks before answering. Off as shipped —
    /// the measured cost on integrated graphics is minutes per question.</summary>
    [ObservableProperty]
    private bool _askThinking;

    /// <summary>The Settings picker: where answers are drawn from, or that the question decides.
    /// Automatic as shipped — the register's decision 3 router.</summary>
    [ObservableProperty]
    private AskModePreference _askMode;

    /// <summary>The Settings picker: how much evidence an answer is built from. Thorough as
    /// shipped — see <see cref="AskEvidenceDepth"/> for the measured trade.</summary>
    [ObservableProperty]
    private AskEvidenceDepth _askEvidence;

    /// <summary>The .gguf chosen for asking, or null for "the recommended model, or the largest
    /// if it is missing" — the catalogue's recommended answering entry when installed, the largest
    /// file otherwise (<c>AnswerEngines.FindModelFile</c>).</summary>
    [ObservableProperty]
    private string? _askModelFileName;

    /// <summary>
    /// The Hugging Face access token, for the one model whose repository is gated, or null when
    /// nobody has supplied one.
    /// </summary>
    /// <remarks>
    /// <b>This is a credential in a settings file, so the box that edits it says so rather than
    /// looking like any other field.</b> It is stored as written — see
    /// <see cref="AppSettings.HuggingFaceToken"/> for why nothing here pretends to encrypt it — and
    /// it is sent to <c>huggingface.co</c> and to nowhere else. <c>HF_TOKEN</c> in the environment
    /// wins over whatever is stored here, so a machine already set up for the hub needs this box at
    /// all only if it is not.
    /// </remarks>
    [ObservableProperty]
    private string? _huggingFaceToken;

    /// <summary>The Settings picker: where a mixture's expert layers run. Automatic as shipped —
    /// the Vulkan loader is asked which kind of graphics this is.</summary>
    [ObservableProperty]
    private MoeExpertPlacement _askExpertPlacement;

    /// <summary>The Settings picker: which execution provider labels speakers, or null for
    /// automatic. Separate from <see cref="Backend"/>, which is the recogniser's and whose
    /// backends are a different runtime's.</summary>
    [ObservableProperty]
    private string? _diarisationProvider;

    /// <summary>The Settings picker: how much audio the second diariser holds at once, or null
    /// for the model's own value. A memory setting; see <see cref="AppSettings.DiarisationBatchSize"/>
    /// for why it is not a speed one.</summary>
    [ObservableProperty]
    private int? _diarisationBatchSize;

    [ObservableProperty]
    private int _selectedTab;

    public MainWindowViewModel(
        IEngineProvider engines,
        IModelStore? store = null,
        ModelCatalog? catalog = null,
        IAppUpdater? updater = null,
        AppSettingsStore? settings = null,
        Func<IReadOnlyList<ComputeBackend>>? backendsOnDisk = null,
        IMediaPlayer? player = null,
        Parakeet.App.Services.Tools.IMediaUrlFetcher? fetcher = null,
        string? downloadRoot = null,
        IAnswerEngineProvider? answerEngines = null,
        Func<IDiariserGraphExporter>? graphExporter = null)
    {
        ArgumentNullException.ThrowIfNull(engines);

        _graphExporter = graphExporter
            ?? (static () => new SidecarDiariserGraphExporterAdapter());

        var modelStore = store ?? new LocalModelStore();
        var modelCatalog = catalog ?? ModelCatalog.Default;
        _settings = settings ?? new AppSettingsStore();

        _backendsOnDisk = backendsOnDisk ?? TranscribeNativeLibrary.BackendsPresentOnDisk;

        // The field, not the property: assigning the property here would fire OnBackendChanged and
        // write the file on every launch, including the launches where nothing was chosen.
        var loaded = _settings.Load();
        var detectedBackends = _backendsOnDisk();
        var cudaOffered = detectedBackends.Count == 0 || detectedBackends.Contains(ComputeBackend.Cuda);
        Backends = cudaOffered
            ? [ComputeBackend.Vulkan, ComputeBackend.Cuda, ComputeBackend.Cpu]
            : [ComputeBackend.Vulkan, ComputeBackend.Cpu];
        var savedBackend = loaded.Backend == ComputeBackend.Cuda && !cudaOffered ? null : loaded.Backend;
        _backend = savedBackend ?? TranscribeNativeLibrary.PreferredBackend(detectedBackends);
        _askThinking = loaded.AskThinking;
        _askMode = loaded.AskMode;
        _askEvidence = loaded.AskEvidence;
        _askModelFileName = loaded.AskModelFileName;
        _huggingFaceToken = loaded.HuggingFaceToken;
        _askExpertPlacement = loaded.AskExpertPlacement;
        _diarisationProvider = loaded.DiarisationProvider;
        _nemotronBackend = loaded.NemotronBackend;
        _diarisationBatchSize = loaded.DiarisationBatchSize;

        _engines = engines;

        Session = new ModelSession(engines);

        Models = new ModelsViewModel(modelStore, modelCatalog, session: Session, backend: () => Backend,
            settings: _settings);
        Transcribe = new TranscribeViewModel(
            engines,
            () => new EngineSelection
            {
                Backend = Backend,
                Model = Models.SelectedRecogniser ?? modelCatalog.Recommended,
            },
            Session,
            fetcher,
            downloadRoot);

        // The queue is handed over rather than copied: the Ask tab plays and reads the same rows
        // the Transcribe tab is filling, so a transcript that finishes while this tab is open
        // fills in where it stands. Two collections would need reconciling, and getting that
        // wrong shows a transcript beside the wrong recording. The session goes with it for R9 —
        // the chat's first question unloads the transcription model through it — and the
        // IsRunning probe, together with the session's own busy flag for the stretch a load
        // spends inside its await, is what keeps the two model loads from overlapping.
        // Kept as well as handed over, so the model picker can ask it what is on the disk. The
        // tests supply their own provider and leave this null; the picker is then just its
        // automatic row, which is the honest thing to show when nothing can enumerate a folder.
        if (answerEngines is null)
        {
            _llamaAnswerEngines = new LlamaAnswerEngineProvider(
                modelStore,
                () => AskThinking,
                () => AskMode,
                () => AskModelFileName,
                () => AskExpertPlacement,
                () => AppSettings.WindowsFor(AskEvidence));
        }

        Ask = new AskViewModel(
            Transcribe.Jobs,
            player ?? MediaPlayers.ForThisBuild(),
            Session,
            answerEngines ?? _llamaAnswerEngines,
            () => Transcribe.IsRunning);
        Models.AttachAnswerEngine(Ask.Chat);

        // Every recogniser load, including Models > Load, waits for the ask's active request and
        // its child to finish unloading. ModelSession marks itself busy before calling this, so
        // another question cannot slip into the handoff before the recogniser starts loading.
        Session.BeforeLoadAsync = Ask.Chat.OnTranscriptionModelLoadingAsync;
        Session.Changed += (_, _) => Ask.Chat.RefreshTranscriptionAvailability();

        // The output folder outlives the run — chosen once, restored at every launch — but only
        // while the directory is really there: the folder people choose is often a removable
        // drive, and a restored path with nothing behind it would aim every export at a location
        // that cannot take one. Missing means the box goes blank AND the file forgets it, so the
        // stale choice cannot come back by itself a week later.
        if (_settings.Load().OutputDirectory is { Length: > 0 } savedOutput)
        {
            if (Directory.Exists(savedOutput))
            {
                Transcribe.OutputDirectory = savedOutput;
            }
            else
            {
                _settings.Update(current => current with { OutputDirectory = null });
            }
        }

        // Saved as it changes rather than at exit, because this application has a documented way
        // of dying abruptly (gotcha 19) and a setting saved on close is lost exactly then.
        Transcribe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TranscribeViewModel.OutputDirectory))
            {
                var chosen = Transcribe.OutputDirectory;
                _settings.Update(current => current with
                {
                    OutputDirectory = string.IsNullOrWhiteSpace(chosen) ? null : chosen,
                });
            }
        };

        // Load and unload have to be shut off for the duration of a batch: the running jobs hold
        // the engine an unload would dispose out from under them.
        Transcribe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TranscribeViewModel.IsRunning))
            {
                Models.IsTranscribing = Transcribe.IsRunning;
                Ask.Chat.RefreshTranscriptionAvailability();

                // Cancel immediately when a batch starts. The session's before-load hook above
                // joins this release and waits for its cleanup before allocating the recogniser;
                // this synchronous notification handler itself cannot await that handoff.
                if (Transcribe.IsRunning)
                {
                    _ = Ask.Chat.OnTranscriptionStartedAsync();
                }
            }
        };

        // Both opt-ins are gated on a model being on disk, and the Models tab is where those
        // arrive and leave. Without this the Transcribe tab answers that question once, at
        // construction, and never again — so a checkbox stays greyed out with a hint telling the
        // user to install the model they have just installed, and stays lit after a removal until
        // the batch fails. The two tabs are siblings and neither should know about the other, so
        // the wiring is here, where they are both already known.
        //
        // Re-evaluate the selected language and translator when the model changes.
        Models.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModelsViewModel.Selected))
            {
                Transcribe.RefreshModelAvailability();
                Transcribe.RefreshTranslationAvailability();
            }
        };

        // By task, and each to its own refresh: the diariser and the translator are separate
        // downloads that come and go independently, and one call for both would light a checkbox
        // whose model is still missing.
        foreach (var model in Models.Models)
        {
            var task = model.Descriptor.Task;

            model.PropertyChanged += (_, e) =>
            {
                if (task == ModelTask.Diarisation && e.PropertyName == nameof(ModelViewModel.IsActiveDiariser))
                {
                    Transcribe.RefreshSpeakerAvailability();
                    RefreshDiariserSettings();
                    return;
                }

                if (e.PropertyName != nameof(ModelViewModel.IsInstalled))
                {
                    return;
                }

                switch (task)
                {
                    case ModelTask.Diarisation:
                        Transcribe.RefreshSpeakerAvailability();
                        RefreshDiariserSettings();
                        break;
                    case ModelTask.Translation:
                        Transcribe.RefreshTranslationAvailability();
                        break;
                    case ModelTask.Tidying:
                        Transcribe.RefreshTidyAvailability();
                        break;
                    case ModelTask.VoiceActivity:
                        Transcribe.RefreshSpeechDetectionAvailability();
                        break;

                    // The answering entry, from 2026-08-27. It has to be named rather than left to
                    // the default below, which refreshes the transcribe panel: installing a
                    // language model would have lit up a control that does not use it and left the
                    // Ask panel still saying it has no model until the next selection change.
                    case ModelTask.Answering:
                        Ask.Chat.RefreshDocument();
                        break;

                    // The transcription entry joined this on 2026-08-23, when Start began loading
                    // for itself: whether Start is live now depends on weights being on disk, so
                    // downloading them has to light the button and removing them has to darken it.
                    default:
                        Transcribe.RefreshModelAvailability();
                        break;
                }
            };
        }

        // ShutdownAsync is handed to the updater rather than left to the window's close handler:
        // applying an update replaces the process without a Closing event, so the backend release
        // that avoids the teardown abort has to be reached from there too.
        // _settings rather than the parameter: both view models write the same file, and handing
        // one a null it resolves for itself would let the two disagree about which file that is
        // the moment anything overrides the path.
        var appUpdater = updater ?? new NotInstalledUpdater();

        Updates = new UpdatesViewModel(
            appUpdater,
            _settings,
            shutdown: () => ShutdownCoreAsync(cancelUpdates: false));

        // Everything the About window says, built here because this is the only place that knows
        // all three of the version, the model directory and the settings file. It is handed the
        // values rather than the objects: the About window is opened by a Settings-tab button and
        // has no business reaching the queue, the session or the updater through its DataContext.
        About = new AboutViewModel(
            appUpdater.CurrentVersion,
            modelStore.RootDirectory,
            _settings.Path);
    }

    public TranscribeViewModel Transcribe { get; }

    public ModelsViewModel Models { get; }

    /// <summary>
    /// The v2 tab: a recording with a transport, its transcript as cues that seek it, and the
    /// chat panel that asks it questions through a local language model.
    /// </summary>
    public AskViewModel Ask { get; }

    /// <summary>The launch check, the notice it produces, and the setting that switches it off.</summary>
    public UpdatesViewModel Updates { get; }

    /// <summary>
    /// What the About window shows. Not a tab: the Licences page retired into that window on
    /// 2026-08-23, and it is opened from the Settings tab rather than reached along the switcher.
    /// </summary>
    public AboutViewModel About { get; }

    /// <summary>The one loaded model, shared by the Models tab that controls it and the
    /// Transcribe tab that uses it.</summary>
    public ModelSession Session { get; }

    /// <summary>
    /// Everything that has to happen before the process may exit: cancel transcription, downloads
    /// and exports and await their cleanup, then dispose the session, which unloads the model and
    /// releases the process-level backend while the GPU driver is still alive.
    /// </summary>
    /// <remarks>
    /// The wait is real. The ABI has no abort hook, so a cancelled batch still finishes the native
    /// call it is inside — up to one batch of segments, which on CPU can be several seconds. Not
    /// waiting would mean releasing the backend under a decode that then recreates it, and the
    /// exit abort this exists to prevent comes back. The window stays open with a status line for
    /// that long, and a second close request while this is in progress closes it regardless.
    /// </remarks>
    private Task? _shutdownCoreTask;

    public Task ShutdownAsync() => ShutdownCoreAsync(cancelUpdates: true);

    private async Task ShutdownCoreAsync(bool cancelUpdates)
    {
        if (cancelUpdates)
        {
            Updates.CancelForClose();
        }

        // Guard against overlapping or repeated shutdown (for example, an update shutdown whose
        // installer launch fails followed by closing the window) so Ask and Session are never
        // disposed twice.
        _shutdownCoreTask ??= RunShutdownOnceAsync();
        await _shutdownCoreTask.ConfigureAwait(true);

        if (cancelUpdates)
        {
            await Updates.WaitForCancellationAsync().ConfigureAwait(true);
        }
    }

    private async Task RunShutdownOnceAsync()
    {
        // Cancel background downloads and tool updates cleanly so neither keeps writing into user
        // data during exit or update replacement. Stopping the CUDA pack here does not record a
        // user refusal so the next launch can resume it.
        Models.CancelDownloadCommand.Execute(null);
        if (IsInstallingCudaPack)
        {
            _cudaPackShutdownCancel = true;
            InstallCudaPackCommand.Cancel();
        }

        if (IsUpdatingTools)
        {
            UpdateToolsCommand.Cancel();
        }

        if (Transcribe.IsRunning || Transcribe.IsFetchingUrl)
        {
            Transcribe.StatusMessage = "Closing: waiting for current work to finish…";
        }

        await Transcribe.StopAsync().ConfigureAwait(true);

        // The language model's child first: it is a process, the kill is fast, and the job object
        // would catch an abrupt death anyway — this is the orderly version of the same end.
        await Ask.Chat.ReleaseEngineAsync().ConfigureAwait(true);

        // Before the session, and it is not arbitrary: the audio device is a COM object activated
        // on this thread, and it has to be released while the process still has one. It is also
        // the cheaper of the two, so a window closing during playback goes quiet at once rather
        // than after however long the engine takes to unload.
        Ask.Dispose();

        await Session.DisposeAsync().ConfigureAwait(true);

        await WaitQuietlyAsync(Models.DownloadCommand.ExecutionTask).ConfigureAwait(true);
        await WaitQuietlyAsync(InstallCudaPackCommand.ExecutionTask).ConfigureAwait(true);
        await WaitQuietlyAsync(UpdateToolsCommand.ExecutionTask).ConfigureAwait(true);
    }

    private static async Task WaitQuietlyAsync(Task? task)
    {
        if (task is null || task.IsCompleted)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Shutdown waits for cancelled background tasks to settle without aborting exit.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// Remembers the choice. A backend that has to be re-picked on every launch is a backend most
    /// users never pick, which is what made the CUDA channel's speed opt-in twice over.
    /// </summary>
    partial void OnBackendChanged(ComputeBackend value) =>
        _settings.Update(current => current with { Backend = value });

    /// <summary>Remembers the choice; the engine picks it up at the next question.</summary>
    partial void OnAskThinkingChanged(bool value) =>
        _settings.Update(current => current with { AskThinking = value });

    /// <summary>Keeps the bound row in step when the mode is set from anywhere else.</summary>
    partial void OnAskModeChanged(AskModePreference value)
    {
        OnPropertyChanged(nameof(SelectedAskMode));
        PersistAskMode(value);
    }

    /// <summary>Remembers the depth. The panel reads it at the next question — no new engine is
    /// needed, because the evidence count is a prompt fact and not a child-process argument.</summary>
    partial void OnAskEvidenceChanged(AskEvidenceDepth value)
    {
        OnPropertyChanged(nameof(SelectedAskEvidence));
        _settings.Update(current => current with { AskEvidence = value });
    }

    /// <summary>Remembers the model; the panel builds a fresh engine at the next question.</summary>
    partial void OnAskModelFileNameChanged(string? value) =>
        _settings.Update(current => current with { AskModelFileName = value });

    /// <summary>
    /// Remembers the token. Whitespace is stored as nothing, so clearing the box removes the key
    /// rather than persisting a blank that would be sent as an empty bearer credential — which the
    /// hub answers with a 401 that reads as "your token is wrong" rather than "you have not set one".
    /// </summary>
    /// <remarks>
    /// Read at each download rather than captured, so pasting a token makes the gated entry
    /// installable without restarting, and clearing it takes effect just as immediately. See
    /// <c>ModelsViewModel</c>'s installer factory.
    /// </remarks>
    partial void OnHuggingFaceTokenChanged(string? value) =>
        _settings.Update(current => current with
        {
            HuggingFaceToken = string.IsNullOrWhiteSpace(value) ? null : value.Trim(),
        });

    /// <summary>
    /// Keeps the bound row in step and remembers the choice. The panel drops an engine built
    /// under the other placement, so this takes effect at the next question — the placement is
    /// the child process's environment and cannot be changed under a running one.
    /// </summary>
    partial void OnAskExpertPlacementChanged(MoeExpertPlacement value)
    {
        OnPropertyChanged(nameof(SelectedAskExpertPlacement));
        _settings.Update(current => current with { AskExpertPlacement = value });
    }

    /// <summary>
    /// Keeps the bound row in step and remembers the choice. Takes effect at the next recording:
    /// the provider is fixed when the sidecar loads the model, and a labeller already loaded under
    /// another one is not re-negotiated under this.
    /// </summary>
    partial void OnDiarisationProviderChanged(string? value)
    {
        // The list first: a stored-but-unregistered choice appears in it as a marked row, so the
        // rows depend on this value and the bound SelectedItem must be re-resolved after them.
        OnPropertyChanged(nameof(DiarisationProviders));
        OnPropertyChanged(nameof(SelectedDiarisationProvider));
        OnPropertyChanged(nameof(DiarisationProviderExplanation));
        _settings.Update(current => current with { DiarisationProvider = value });

        // The graphics option needs a one-time preparation, and this is where a person asked for
        // it. Started here rather than offered as a second control the user has to find: choosing
        // the row is the whole of the intent, and a setting that silently does not work until you
        // run something is not a setting.
        if (value == "webgpu" && !SpeakerGraphsInstalled && !IsPreparingSpeakerGraphs)
        {
            _ = PrepareSpeakerGraphsAsync();
        }
        else if (value != "webgpu" && IsPreparingSpeakerGraphs)
        {
            SpeakerGraphsMessage = null;
        }
    }

    private ComputeBackend? _nemotronBackend;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNemotronBackendMessage))]
    private string? _nemotronBackendMessage;

    public bool HasNemotronBackendMessage => ShowNativeDiarisationSettings
        && NemotronBackendMessage is { Length: > 0 };

    /// <summary>Whether the graphics option's one-time preparation has already been done.</summary>
    /// <remarks>
    /// A file check, read fresh every time rather than cached: the models folder is not this
    /// application's alone, and the graphs go with the model when somebody removes it.
    /// </remarks>
    public bool SpeakerGraphsInstalled =>
        DiariserGraphs.AreInstalled(_engines.DiarisationModelDirectory);

    /// <summary>True while the graphs are being prepared, so the picker can show it is working.</summary>
    [ObservableProperty]
    private bool _isPreparingSpeakerGraphs;

    /// <summary>
    /// What the preparation is doing, or what went wrong. Null when there is nothing to say.
    /// </summary>
    [ObservableProperty]
    private string? _speakerGraphsMessage;

    partial void OnIsPreparingSpeakerGraphsChanged(bool value) =>
        OnPropertyChanged(nameof(DiarisationProviderExplanation));

    partial void OnSpeakerGraphsMessageChanged(string? value) =>
        OnPropertyChanged(nameof(HasSpeakerGraphsMessage));

    /// <summary>Whether there is a preparation message to draw. Bound to the line's visibility.</summary>
    public bool HasSpeakerGraphsMessage => !_engines.UsesNativeDiariser
        && SpeakerGraphsMessage is { Length: > 0 };

    /// <summary>
    /// Prepares the graphics option, once, and puts the choice back if it cannot be prepared.
    /// </summary>
    /// <remarks>
    /// <b>Reverting on failure is the part that matters.</b> A stored <c>webgpu</c> whose graphs
    /// are missing fails at load, which is after the recording has been read — so a preparation
    /// that did not work has to take the setting down with it rather than leave a choice that will
    /// break the next transcription.
    /// </remarks>
    private async Task PrepareSpeakerGraphsAsync()
    {
        if (_engines.UsesNativeDiariser)
        {
            return;
        }

        if (_engines.DiarisationModelDirectory is not { Length: > 0 } directory)
        {
            SpeakerGraphsMessage = "Speaker labelling needs its model installed first.";
            DiarisationProvider = null;
            return;
        }

        IsPreparingSpeakerGraphs = true;
        SpeakerGraphsMessage = "Preparing the speaker model for your graphics. This happens once.";

        try
        {
            var exporter = _graphExporter();

            // ConfigureAwait(true): everything after this touches bound properties.
            await exporter.ExportAsync(directory, progress: null).ConfigureAwait(true);

            SpeakerGraphsMessage = null;
        }
        catch (Exception exception)
        {
            if (DiarisationProvider != "webgpu"
                || !string.Equals(directory, _engines.DiarisationModelDirectory, StringComparison.Ordinal)
                || _engines.UsesNativeDiariser)
            {
                SpeakerGraphsMessage = null;
                return;
            }

            // The message lands in the window verbatim, so it is user copy: what happened, and what
            // they are left with.
            DiarisationProvider = null;
            SpeakerGraphsMessage =
                "Could not prepare the speaker model for your graphics, so speaker labelling has "
                + $"gone back to automatic. {exception.Message}";
        }
        finally
        {
            IsPreparingSpeakerGraphs = false;
            OnPropertyChanged(nameof(SpeakerGraphsInstalled));
            OnPropertyChanged(nameof(DiarisationProviderExplanation));

            // A newly selected model has a different set of graphs from the one just exported.
            if (DiarisationProvider == "webgpu" && !_engines.UsesNativeDiariser
                && !string.Equals(directory, _engines.DiarisationModelDirectory, StringComparison.Ordinal)
                && !SpeakerGraphsInstalled && !IsPreparingSpeakerGraphs)
            {
                _ = PrepareSpeakerGraphsAsync();
            }
        }
    }

    /// <summary>
    /// Re-offers the rows once the probe has answered, in ItemsSource-then-SelectedItem order.
    /// </summary>
    partial void OnRegisteredDiariserProvidersChanged(IReadOnlyList<string>? value)
    {
        OnPropertyChanged(nameof(DiarisationProviders));
        OnPropertyChanged(nameof(SelectedDiarisationProvider));
        OnPropertyChanged(nameof(DiarisationProviderExplanation));
    }

    /// <summary>True once a probe has been started, so opening the tab repeatedly asks once.</summary>
    private bool _diariserProviderProbeStarted;

    /// <summary>
    /// Asks the sidecar what ONNX Runtime registered, off the UI thread, at most once per window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Started when the Settings page is opened rather than at launch: the op reports each engine's
    /// automatic resolution as well as the raw list, and getting that honestly costs the engines'
    /// imports — seconds of torch — which is not a cost to put on every start of an application
    /// most of whose users never open this page.
    /// </para>
    /// <para>
    /// A null answer leaves the flag down so a later visit tries again. "Not established" is
    /// usually a sidecar that has not been installed yet or a machine that was busy, and both of
    /// those stop being true without the window restarting.
    /// </para>
    /// </remarks>
    private async Task ProbeDiariserProvidersAsync()
    {
        if (_engines.UsesNativeDiariser || _diariserProviderProbeStarted)
        {
            return;
        }

        _diariserProviderProbeStarted = true;

        // ConfigureAwait(true): the continuation raises property changes for bound controls, which
        // belongs on the UI thread.
        var registered = await _engines.AvailableDiariserProvidersAsync().ConfigureAwait(true);
        if (registered is null)
        {
            _diariserProviderProbeStarted = false;
            return;
        }

        RegisteredDiariserProviders = registered;
    }

    /// <summary>The twin of the above, and for the same reason.</summary>
    partial void OnDiarisationBatchSizeChanged(int? value)
    {
        OnPropertyChanged(nameof(SelectedDiarisationBatchSize));
        _settings.Update(current => current with { DiarisationBatchSize = value });
    }

    private void RefreshDiariserSettings()
    {
        OnPropertyChanged(nameof(DiarisationProviderExplanation));
        OnPropertyChanged(nameof(ShowNativeDiarisationSettings));
        OnPropertyChanged(nameof(HasNemotronBackendMessage));
        OnPropertyChanged(nameof(CanSetDiarisationBatchSize));
        OnPropertyChanged(nameof(DiarisationBatchSizeHint));
        OnPropertyChanged(nameof(SpeakerGraphsInstalled));
        OnPropertyChanged(nameof(HasSpeakerGraphsMessage));
    }

    /// <summary>Remembers the choice; the panel reads it at the next question.</summary>
    private void PersistAskMode(AskModePreference value) =>
        _settings.Update(current => current with { AskMode = value });

    /// <summary>
    /// Re-reads the model directory whenever the Models tab is opened.
    /// </summary>
    /// <remarks>
    /// The tab answers questions about files on a disk that this application is not the only writer
    /// of — another copy of it, an older version's leftovers, Explorer — and it used to answer them
    /// from a reading taken when the window opened and never taken again. Opening the tab is the
    /// moment a person is about to trust what it says, so it is the moment to look.
    /// </remarks>
    partial void OnSelectedTabChanged(int value)
    {
        if (value == ModelsTabIndex)
        {
            Models.Refresh();
        }
        else if (value == AskTabIndex)
        {
            // The same principle for the chat panel's cover: it tells the user to put a .gguf in
            // the models folder "and come back here", and switching to this tab is the coming
            // back — the refresh re-runs the availability check, in both directions.
            Ask.Chat.RefreshDocument();
        }
        else if (value == SettingsTabIndex)
        {
            // And the same again for the model picker, which lists files on that same disk.
            OnPropertyChanged(nameof(AskModels));
            OnPropertyChanged(nameof(SelectedAskModel));

            // The batch setting belongs to one of the two diarisers, and which one is chosen is
            // changed on the Models tab — so the control's enabled state is stale exactly when
            // somebody has just been there. Opening this page is when they are about to read it.
            RefreshDiariserSettings();

            // And the provider rows, which cannot be known without asking the runtime. Deliberately
            // not awaited: the page draws now with every row on offer and narrows when the answer
            // arrives, rather than blocking a tab switch on a torch import.
            _ = ProbeDiariserProvidersAsync();

            // **Repairs a stored choice whose graphs are gone.** The only way to store `webgpu` is
            // to have prepared it once, so this fires for one situation: the speaker model was
            // removed and reinstalled, taking its `onnx` subdirectory with it. Left alone the next
            // transcription would read the whole recording and then fail in the sidecar; done here
            // it costs a minute on a page the person is already looking at.
            if (DiarisationProvider == "webgpu" && !SpeakerGraphsInstalled && !IsPreparingSpeakerGraphs)
            {
                _ = PrepareSpeakerGraphsAsync();
            }
        }
    }

    /// <summary>Where the Models page sits in the TabControl. The switcher's order is its own.</summary>
    private const int ModelsTabIndex = 1;

    /// <summary>Where the Ask page sits in the TabControl.</summary>
    private const int AskTabIndex = 4;

    /// <summary>Where the Settings page sits — the model picker reads the disk when it opens.</summary>
    private const int SettingsTabIndex = 5;

    public IReadOnlyList<ComputeBackend> Backends { get; }

    /// <summary>The ask-mode picker's rows. Plain names, not enum spellings: this list is read by
    /// someone choosing, not by a developer reading code.</summary>
    public IReadOnlyList<AskModeChoice> AskModes { get; } =
    [
        new(AskModePreference.Automatic, "Automatic"),
        new(AskModePreference.Retrieval, "Matching passages"),
        new(AskModePreference.WholeTranscript, "Whole transcript"),
    ];

    /// <summary>
    /// The evidence-depth picker's rows. The labels say what the reader gets rather than how many
    /// windows it is: the count is an implementation number, and the thing being chosen is how
    /// carefully the recording is searched before the model answers.
    /// </summary>
    public IReadOnlyList<AskEvidenceChoice> AskEvidenceLevels { get; } =
    [
        new(AskEvidenceDepth.Thorough, "Thorough"),
        new(AskEvidenceDepth.Balanced, "Balanced"),
        new(AskEvidenceDepth.Fast, "Fast"),
    ];

    /// <summary>The twin of <see cref="SelectedAskMode"/>, and for the same reason.</summary>
    public AskEvidenceChoice SelectedAskEvidence
    {
        get => AskEvidenceLevels.First(choice => choice.Depth == AskEvidence);
        set => AskEvidence = value.Depth;
    }

    /// <summary>The picker binds a row rather than the enum, and this keeps the two in step.</summary>
    public AskModeChoice SelectedAskMode
    {
        get => AskModes.First(choice => choice.Mode == AskMode);
        set => AskMode = value.Mode;
    }

    /// <summary>
    /// The expert-placement picker's rows. Named for what a person sees happen — where the work
    /// runs — rather than for the two environment variables underneath.
    /// </summary>
    public IReadOnlyList<AskExpertPlacementChoice> AskExpertPlacements { get; } =
    [
        new(MoeExpertPlacement.Automatic, "Automatic"),
        new(MoeExpertPlacement.Device, "Graphics memory"),
        new(MoeExpertPlacement.SystemMemory, "System memory"),
    ];

    /// <summary>The twin of <see cref="SelectedAskMode"/>, and for the same reason.</summary>
    public AskExpertPlacementChoice SelectedAskExpertPlacement
    {
        get => AskExpertPlacements.First(choice => choice.Placement == AskExpertPlacement);
        set => AskExpertPlacement = value.Placement;
    }

    /// <summary>
    /// The ask-model picker's rows: every .gguf in the models folder, largest first, under a
    /// row for letting the application choose. Re-read whenever the Settings page is opened,
    /// because the folder is not this application's alone to write.
    /// </summary>
    public IReadOnlyList<AskModelChoice> AskModels => GetAskModels(out _);

    private IReadOnlyList<AskModelChoice> GetAskModels(out string? selected)
    {
        var rows = new List<AskModelChoice> { new(null, "Automatic") };
        selected = AskModelFileName;

        if (_llamaAnswerEngines is { } provider)
        {
            rows.AddRange(provider.AvailableModelFileNames(out var resolved)
                .Select(name => new AskModelChoice(name, name)));
            selected = resolved ?? selected;
        }

        if (selected is { Length: > 0 } chosen
            && !rows.Any(row => string.Equals(row.FileName, chosen, ModelFileNameComparison)))
        {
            rows.Add(new AskModelChoice(chosen, chosen + " (missing)"));
        }

        return rows;
    }

    private static StringComparison ModelFileNameComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public AskModelChoice SelectedAskModel
    {
        get
        {
            var rows = GetAskModels(out var selected);
            return rows.FirstOrDefault(row => string.Equals(row.FileName, selected, ModelFileNameComparison)) ?? rows[0];
        }
        set => AskModelFileName = value?.FileName;
    }

    public string AskModelExplanation =>
        "Automatic uses the recommended model when installed, otherwise the largest available. Changes apply to your next question.";

    // Explain the Automatic row in terms of the material the answer will use.
    public string AskModeExplanation =>
        "Automatic reads the whole transcript for summaries and matching passages for other questions.";

    // **What this used to say was true and unusable**: `--cpu-moe`, expert tensors, 13.4 of
    // 15.8 GiB, 22.4 tok/s on CUDA. Every figure in it was measured and none of it told the
    // person reading it which row to pick. The numbers are in `docs/UNPROVEN.md`, where somebody
    // looking for them can find them and the panel does not have to carry them.
    public string AskExpertPlacementExplanation =>
        "Choose graphics or system memory for large mixture models. Automatic adapts to your graphics hardware.";

    public string BackendExplanation =>
        "Vulkan uses a compatible graphics driver; CUDA needs NVIDIA hardware and runtime files. " +
        "CPU is the fallback. Your choice is saved.";

    /// <summary>
    /// The speaker-provider picker's rows. Automatic first, and it is the shipped choice.
    /// </summary>
    /// <remarks>
    /// The names are <see cref="AppSettings.DiarisationProviders"/>'s, which is the list this
    /// window offers rather than everything the sidecar accepts; that property says what is left
    /// out and why.
    /// </remarks>
    private static readonly IReadOnlyList<DiarisationProviderChoice> AllDiarisationProviders =
    [
        new(null, "Automatic"),
        new("cpu", "CPU"),
        new("cuda", "CUDA (NVIDIA)"),
        new("webgpu", "Graphics (WebGPU)"),
    ];

    public IReadOnlyList<DiarisationProviderChoice> NemotronProviders { get; } =
    [
        new(null, "Automatic"),
        new("cpu", "CPU"),
        new("vulkan", "Graphics (Vulkan)"),
    ];

    /// <summary>
    /// What ONNX Runtime registered here, or null until the probe has answered. Null keeps every
    /// row on offer — see <see cref="IEngineProvider.AvailableDiariserProvidersAsync"/> for why a
    /// failed probe must not empty the picker.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<string>? _registeredDiariserProviders;

    /// <summary>
    /// The rows on offer: Automatic, the CPU, and CUDA.
    /// </summary>
    /// <remarks>
    /// <b>Three fixed rows, because the diariser has one vocabulary.</b> It is a torch pipeline, so
    /// these are torch devices; <c>webgpu</c> and <c>dml</c> are ONNX Runtime execution providers
    /// and the sidecar refuses them by name rather than falling back to the CPU.
    /// <para>
    /// <b>This filtered by what ONNX Runtime had registered until 2026-08-27, and that machinery is
    /// gone with the engine it served.</b> Two corrections landed on it that day — a CUDA row the
    /// bundle's <c>onnxruntime-webgpu</c> wheel could not have provided, then a WebGPU row the torch
    /// pipeline would have refused — and shelving the ONNX diariser removed the question both were
    /// answering. What went with them is a real capability: <b>nothing now checks whether this
    /// machine can use the CUDA row before offering it.</b> A torch build without CUDA answers at
    /// load, which is later and worse than not offering it, and restoring the check means asking
    /// torch rather than ONNX Runtime — which nothing does. <c>docs/UNPROVEN.md</c> carries it.
    /// </para>
    /// </remarks>
    public IReadOnlyList<DiarisationProviderChoice> DiarisationProviders => AllDiarisationProviders;

    /// <summary>The twin of <see cref="SelectedAskExpertPlacement"/>, and for the same reason.</summary>
    public DiarisationProviderChoice SelectedDiarisationProvider
    {
        get => DiarisationProviders.FirstOrDefault(choice => choice.Provider == DiarisationProvider)
               ?? DiarisationProviders[0];
        set
        {
            if (value is not null)
            {
                DiarisationProvider = value.Provider;
            }
        }
    }

    public DiarisationProviderChoice SelectedNemotronProvider
    {
        get => NemotronProviders.FirstOrDefault(choice =>
                   choice.Provider == _nemotronBackend?.ToString().ToLowerInvariant())
               ?? NemotronProviders[0];
        set
        {
            if (value is null)
            {
                return;
            }

            var backend = value.Provider switch
            {
                "cpu" => ComputeBackend.Cpu,
                "vulkan" => ComputeBackend.Vulkan,
                _ => (ComputeBackend?)null,
            };
            if (backend == _nemotronBackend)
            {
                return;
            }

            if (_settings.Update(current => current with { NemotronBackend = backend }))
            {
                _nemotronBackend = backend;
                NemotronBackendMessage = null;
                OnPropertyChanged(nameof(SelectedNemotronProvider));
            }
            else
            {
                _nemotronBackend = _settings.Load().NemotronBackend;
                NemotronBackendMessage = "Could not save the Nemotron backend. Check write access to settings.json.";
                OnPropertyChanged(nameof(SelectedNemotronProvider));
            }
        }
    }

    /// <summary>
    /// The batch-size picker's rows. The model's own value first, which is the shipped choice.
    /// </summary>
    /// <remarks>
    /// Three sizes rather than a free number, because these are the only ones anything was ever
    /// observed at — on DiariZen, which is not the engine this control now drives. **Nothing has
    /// been observed on the pyannote pipeline at any of them**, including whether the labels are
    /// invariant to the choice, which is what used to make choosing between them safe. The rows are
    /// kept because they are still plausible window counts and because removing the control would
    /// hide a setting the sidecar accepts; the explanation beside them no longer promises anything.
    /// "Windows" rather than "batch" because the thing being counted is the segmentation windows of
    /// the recording — ten seconds each on the shipping pyannote pipeline; sixteen was DiariZen's —
    /// which is something a person can picture.
    /// </remarks>
    public IReadOnlyList<DiarisationBatchSizeChoice> DiarisationBatchSizes { get; } =
    [
        new(null, "Model default"),
        new(8, "8 windows: lower memory use"),
        new(16, "16 windows"),
        new(32, "32 windows: higher memory use"),
    ];

    /// <summary>The twin of the above.</summary>
    public DiarisationBatchSizeChoice SelectedDiarisationBatchSize
    {
        get => DiarisationBatchSizes.FirstOrDefault(choice => choice.Size == DiarisationBatchSize)
               ?? DiarisationBatchSizes[0];
        set => DiarisationBatchSize = value.Size;
    }

    /// <summary>
    /// True when the chosen speaker model has a batch size to set. Drawn disabled otherwise, with
    /// the reason beside it, on the same terms as the neural speech detection box.
    /// </summary>
    public bool CanSetDiarisationBatchSize => _engines.SupportsDiariserBatchSize;

    public bool ShowNativeDiarisationSettings => _engines.UsesNativeDiariser;

    /// <summary>Why the batch picker is disabled, or null when it is not.</summary>
    public string? DiarisationBatchSizeHint =>
        CanSetDiarisationBatchSize
            ? null
            // Until 2026-08-27 this said the setting belonged to one of two speaker models and not
            // to the built-in one. There is one model, it is not built in, and this property is
            // false only when speaker labelling is unavailable at all — so the sentence named a
            // cause that could not be the cause.
            : "Install the speaker model and use a build with bundled Python to change memory use.";

    /// <summary>
    /// What the choices mean, naming only the ones on offer.
    /// </summary>
    /// <remarks>
    /// Built from the offered rows rather than written once, because the earlier fixed text
    /// explained CUDA on machines where no CUDA row exists — a paragraph about a control that is
    /// not there reads as a missing feature rather than as an absent one.
    /// </remarks>
    public string DiarisationProviderExplanation
    {
        get
        {
            if (_engines.UsesNativeDiariser)
            {
                return "Automatic shares Vulkan with transcription when available and otherwise uses CPU.";
            }

            var offered = DiarisationProviders.Select(row => row.Provider).ToArray();

            // **What automatic means gained a second state on 2026-08-28, and the CUDA pack makes
            // a third.** It was the processor unconditionally — the diariser is torch and the
            // bundled torch is the CPU build. The sidecar's auto is now a shortlist tried
            // best-first: CUDA where a torch with it is present, which is what the pack installs,
            // then WebGPU where the derived graphs exist, then the processor.
            // Disk state does not prove a provider can initialise, so describe the fallback
            // policy rather than promising which hardware will run the next recording.
            //
            // The accuracy sentence that stood here — "nothing here has been measured for accuracy
            // on any option" — and the equivalence sentences below it left on 2026-09-06 at the
            // maintainer's request, with every other measurement figure on the Settings page. The
            // copy says what each option does and makes no speed or accuracy claim, so there is
            // nothing to hedge; the measurements themselves stay in docs/UNPROVEN.md.
            var text = "Automatic tries available graphics acceleration, then CPU.";

            if (offered.Contains("webgpu"))
            {
                // **This sentence has made three different claims.** Until 2026-08-28 it was
                // Sortformer's warning that the labels would not match; from that day it reported
                // the shipping pipeline's equivalence run — the same turns to the millisecond on a
                // five-minute recording — hedged as "on what has been tried"; since 2026-09-06 it
                // says only what the option does, on the terms in the note above.
                text += SpeakerGraphsInstalled
                    ? " WebGPU uses the prepared speaker model."
                    : " WebGPU needs a one-time model preparation.";
            }

            if (offered.Contains("cuda"))
            {
                // **"Has not been checked" stood here until it stopped being true**, and the
                // 2026-08-28 equivalence run that replaced it — six runs on a ten-minute recording,
                // processor against CUDA, every RTTM byte-identical, docs/UNPROVEN.md — left the
                // copy on 2026-09-06 with the rest of the page's measurements. The entry is still
                // the record; the sentence just no longer quotes it.
                text += " CUDA needs NVIDIA hardware and compatible runtime files.";
            }

            // **No availability claim, because this list makes none.** `DiariserRunsInTorch` is
            // unconditionally true since 2026-08-27, so `DiarisationProviders` is a fixed torch
            // device list and the probe's answer is never applied; CUDA is offered whether or not
            // this torch build has it, which is what the CUDA sentence above says. "Takes effect at
            // your next recording" left on 2026-09-06 for the Advanced banner, which says it once
            // for the whole page — two lines per description, measured by tools/measure-lines.
            return text;
        }
    }

    // **The 11 GB figure and the "same labels either way" assurance were DiariZen's**, measured on
    // the engine this setting used to belong to. That engine was shelved on 2026-08-27 and this
    // control now applies to the pyannote pipeline, on which neither has been measured — so both
    // sentences left rather than being re-pointed at a model they were never about.
    public string DiarisationBatchSizeExplanation =>
        // No identifiers here. They sat on a reference line under this control until
        // 2026-09-07, when every such line left the page; a description that spends one of its
        // two lines on `segmentation_batch_size` is not explaining the control to the person
        // changing it.
        "Process fewer audio windows at once to use less memory. Keep the model default unless you need to reduce memory use.";

    // ---- The CUDA pack ------------------------------------------------------------------------
    //
    // **The row is drawn only where it would do something**, which takes two questions rather than
    // one: does this machine's driver have CUDA (`CudaDriverProbe`, which asks nvcuda.dll rather
    // than an adapter name), and is the pack already installed. A machine that answers no to the
    // first is not shown a 1.8 GB download it cannot use, and is not told about it either — an
    // absent row is the honest treatment of a feature that does not apply, where a disabled one
    // with an explanation is an advertisement.
    //
    // **`Unknown` is treated as absent for the row and said so in the hint.** The probe's three
    // answers exist precisely so this decision is not made on a guess, and offering a download on
    // "I could not tell" is the guess it was built to avoid.

    /// <summary>What the driver said, asked once and cached: the probe pays a driver init.</summary>
    private CudaDriver? _cudaDriver;

    private CudaDriver CudaDriver => _cudaDriver ??= CudaDriverProbe.Describe();

    /// <summary>Where the pack would be installed — the directory holding the bundle.</summary>
    private static string CudaPackRoot => UserDataPaths.RootDirectory();

    /// <summary>True when this machine could use the pack and has not got it.</summary>
    public bool CanOfferCudaPack =>
        CudaDriver.Availability == CudaDriverAvailability.Present && !IsCudaPackInstalled;

    /// <summary>True when the pack is on disk, whatever the driver says.</summary>
    public bool IsCudaPackInstalled => CudaPackInstaller.IsInstalled(CudaPackRoot);

    /// <summary>Whether to draw the block at all: either it is installed, or it could be.</summary>
    public bool ShowCudaPack => CanOfferCudaPack || IsCudaPackInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCudaPackMessage))]
    [NotifyPropertyChangedFor(nameof(CudaPackLaunchNotice))]
    private string? _cudaPackMessage;

    public bool HasCudaPackMessage => !string.IsNullOrWhiteSpace(CudaPackMessage);

    /// <summary>
    /// What the block says, which differs by state rather than being one sentence with a blank in it.
    /// </summary>
    public string CudaPackExplanation
    {
        get
        {
            if (IsCudaPackInstalled)
            {
                return "NVIDIA acceleration is installed for speaker labelling. Automatic mode can use it.";
            }

            var manifest = CudaPackManifestOrNull;
            if (manifest is null)
            {
                return "Graphics acceleration for speaker labelling is not available in this build.";
            }

            var download = ByteSize.Describe(manifest.TotalDownloadBytes);
            var disk = ByteSize.Describe(manifest.UnpackedBytes);

            var text = $"Speaker labelling can run on your NVIDIA card: a one-time {download} "
                + $"download, about {disk} on disk.";

            if (!manifest.Verified)
            {
                text += " This build has no published download for it yet, so it cannot be "
                    + "installed from here.";
            }

            return text;
        }
    }

    /// <summary>The pinned manifest, or null where it could not be read — never a throw into the UI.</summary>
    private static CudaPackManifest? CudaPackManifestOrNull
    {
        get
        {
            try
            {
                return CudaPackManifest.Shipped;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PythonSidecarException
                                                  or System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>True when the button should be live: offered, and there is something to fetch.</summary>
    public bool CanInstallCudaPack =>
        CanOfferCudaPack && CudaPackManifestOrNull is { Verified: true } && !IsInstallingCudaPack;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallCudaPack))]
    [NotifyPropertyChangedFor(nameof(CudaPackLaunchNotice))]
    [NotifyCanExecuteChangedFor(nameof(StopCudaPackInstallCommand))]
    private bool _isInstallingCudaPack;

    [ObservableProperty]
    private double _cudaPackProgress;

    /// <summary>
    /// Downloads and installs the pack, reporting into <see cref="CudaPackMessage"/>.
    /// </summary>
    /// <remarks>
    /// <b>The failure is shown rather than thrown.</b> Every way this can go wrong — a part that
    /// will not fetch, a digest that disagrees, a disk without 2.8 GB free — is a thing the user can
    /// act on, and none of them is a reason to take the window down. The pack is an accelerator for
    /// something that already works, so the product on the other side of any of these failures is
    /// the product as it ships.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanInstallCudaPack))]
    private async Task InstallCudaPackAsync(CancellationToken ct)
    {
        var manifest = CudaPackManifestOrNull;
        if (manifest is null || IsInstallingCudaPack)
        {
            return;
        }

        _cudaPackStopSaved = null;
        IsInstallingCudaPack = true;
        CudaPackMessage = "Starting…";
        CudaPackProgress = 0;
        var progressGate = new object();
        var acceptingProgress = true;
        var phase = CudaPackPhase.Downloading;

        void StopReporting()
        {
            lock (progressGate)
            {
                acceptingProgress = false;
            }
        }

        try
        {
            var root = CudaPackRoot;
            var store = new LocalModelStore(Path.Combine(root, "models"));

            // No Hugging Face token, unlike every other download this application makes: the pack
            // is a release asset of this project rather than a model from the hub, and handing a
            // credential to a request that does not need one is how a credential reaches a host it
            // was never meant for.
            using var downloader = new ModelInstaller(store);
            var installer = new CudaPackInstaller(store, downloader);

            var progress = new Progress<CudaPackProgress>(p =>
            {
                lock (progressGate)
                {
                    if (!acceptingProgress || ct.IsCancellationRequested || p.Phase < phase)
                    {
                        return;
                    }

                    phase = p.Phase;
                    CudaPackProgress = p.Fraction ?? 0;
                    CudaPackMessage = p.Phase switch
                    {
                        CudaPackPhase.Downloading => "Downloading…",
                        CudaPackPhase.Assembling => "Putting the pieces together…",
                        CudaPackPhase.Verifying => "Checking it arrived intact…",
                        CudaPackPhase.Unpacking => "Unpacking…",
                        _ => "Finishing…",
                    };
                }
            });

            await installer.InstallAsync(
                manifest,
                root,
                CudaPackInstaller.BundledTorchVersion,
                allowUnverified: false,
                progress,
                ct).ConfigureAwait(true);

            StopReporting();
            CudaPackMessage = "Installed. Speaker labelling can use NVIDIA acceleration from your next recording.";
        }
        catch (OperationCanceledException)
        {
            StopReporting();
            CudaPackMessage = _cudaPackStopSaved switch
            {
                true => "Stopped. Downloaded parts are kept. Resume with Set up graphics acceleration in Settings; "
                        + "it will not restart automatically.",
                false => CudaPackStopNotSavedMessage,
                _ when _cudaPackShutdownCancel => "Stopped while closing. Downloaded parts are kept and will resume next time.",
                _ => "Stopped. Downloaded parts are kept.",
            };
        }
        catch (Exception exception) when (exception is CudaPackException or ModelInstallException
                                              or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            StopReporting();
            CudaPackMessage = exception.Message;
        }
        finally
        {
            StopReporting();
            _cudaPackShutdownCancel = false;
            IsInstallingCudaPack = false;
            RefreshCudaPack();
        }
    }

    // ---- The launch that starts the pack itself -------------------------------------------------
    //
    // **The win-cuda channel cannot carry the pack inside its installer** — the Setup.exe was
    // measured at 1,998,899,901 bytes against GitHub's 2,147,483,648-byte asset limit, and the
    // pack is 1.8 GB compressed on its own — so "part of that channel's install" has to mean the
    // application finishing its own set-up: a launch of the CUDA flavour starts the download
    // where the machine could use it, instead of leaving it as a Settings row somebody has to
    // find. Decided 2026-08-30; docs/PHASES.md holds the decision and the alternatives priced.
    //
    // The available backend is read off the disk independently of the installer channel, on
    // TranscribeNativeLibrary.BackendsPresentOnDisk's own reasoning: the cuda directory is exactly
    // what that channel adds, and what the build can reach is the question being asked.

    /// <summary>True when the CUDA transcription backend is on disk — what the win-cuda channel
    /// adds and the default channel omits, and so how a build knows its flavour.</summary>
    public bool HasCudaBackendOnDisk => _backendsOnDisk().Contains(ComputeBackend.Cuda);

    /// <summary>
    /// True where a launch would start the install by itself: an installed copy, the CUDA flavour
    /// on disk, the button live (<see cref="CanInstallCudaPack"/>: a card the driver reports,
    /// nothing installed yet, a verified manifest), and no recorded refusal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Held apart from <see cref="InstallCudaPackOnLaunch"/> so the decision can be asserted
    /// without the 1.8 GB action behind it: the tests hold this against the button on any
    /// machine, and only configurations that must refuse ever call the start.
    /// </para>
    /// <para>
    /// <b>An installed copy first, which is the same rule the other launch action already
    /// keeps</b> — <c>UpdatesViewModel.CheckOnLaunchAsync</c> makes no request unless
    /// <see cref="UpdatesViewModel.IsSupported"/>, so a build running out of <c>bin/</c> reaches
    /// the network on neither path. The consent story this feature rests on is that the user
    /// chose the win-cuda installer; a checkout with the cuda natives vendored chose nothing, and
    /// on 2026-09-01 that distinction was measured rather than argued — the App suite, on a
    /// machine with those natives and an NVIDIA driver, opened a window per test and fetched
    /// 122 MB of the pack into the real <c>%LOCALAPPDATA%</c> before anyone noticed. The Settings
    /// row is unaffected and stays the manual path, here as everywhere else.
    /// </para>
    /// </remarks>
    public bool WouldInstallCudaPackOnLaunch =>
        Updates.IsSupported
        && string.Equals(Updates.Channel, "win-cuda", StringComparison.Ordinal)
        && HasCudaBackendOnDisk
        && CanInstallCudaPack
        && !_settings.Load().CudaPackAutoInstallDeclined;

    private bool _cudaPackLaunchStarted;
    private bool _cudaPackShutdownCancel;
    private bool? _cudaPackStopSaved;
    private const string CudaPackStopNotSavedMessage =
        "The choice to stop automatic setup could not be saved. Setup may restart the next time Uindosill opens.";

    /// <summary>
    /// Whether to draw the window-level strip: true once this launch has started the install by
    /// itself, and for the rest of the session — the strip keeps the outcome (installed, stopped,
    /// or the failure) rather than vanishing under the reader.
    /// </summary>
    public bool ShowCudaPackLaunchNotice => _cudaPackLaunchStarted;

    /// <summary>
    /// The strip's text: what is downloading and why while the install runs, and the outcome
    /// alone after it — "Installed", "Stopped" and a failure each already say what happened, and
    /// an intro in the present tense would sit wrongly beside all three.
    /// </summary>
    public string CudaPackLaunchNotice
    {
        get
        {
            var live = CudaPackMessage ?? string.Empty;
            if (!IsInstallingCudaPack)
            {
                return live;
            }

            var manifest = CudaPackManifestOrNull;
            var size = manifest is null
                ? string.Empty
                : $" ({ByteSize.Describe(manifest.TotalDownloadBytes)}, once)";

            return $"Setting up NVIDIA acceleration for speaker labelling{size}. "
                + $"You can use Uindosill while it downloads. {live}";
        }
    }

    /// <summary>
    /// Starts the install without being asked, where <see cref="WouldInstallCudaPackOnLaunch"/>
    /// says a launch should. Returns whether it did — the window ignores the answer; the tests
    /// read it.
    /// </summary>
    /// <remarks>
    /// Once per launch, not per condition change: a manifest that becomes installable while the
    /// window is open gets the Settings row, and the next launch. An interrupted download is the
    /// case this quietly finishes — the installer resumes from the parts it kept, so closing the
    /// window mid-fetch costs the bytes of the part in flight and nothing more.
    /// </remarks>
    public bool InstallCudaPackOnLaunch()
    {
        if (_cudaPackLaunchStarted || !WouldInstallCudaPackOnLaunch)
        {
            return false;
        }

        _cudaPackLaunchStarted = true;
        OnPropertyChanged(nameof(ShowCudaPackLaunchNotice));

        InstallCudaPackCommand.Execute(null);
        return true;
    }

    /// <summary>
    /// Stops the running install and records the refusal, so no later launch starts it again.
    /// </summary>
    /// <remarks>
    /// The refusal is written before the cancel rather than inside the install's own cancel
    /// handling, because the distinction matters: a window closed mid-download has said nothing
    /// and resumes at the next launch, and only this gesture is somebody saying no. It refuses
    /// the <i>self-start</i>, not the feature — the Settings button stays, resumes from what was
    /// kept, and never reads the flag.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(IsInstallingCudaPack))]
    private void StopCudaPackInstall()
    {
        _cudaPackStopSaved = _settings.Update(current => current with { CudaPackAutoInstallDeclined = true });
        InstallCudaPackCommand.Cancel();
        if (_cudaPackStopSaved == false)
        {
            CudaPackMessage = CudaPackStopNotSavedMessage;
        }
    }

    // ---- yt-dlp and Deno --------------------------------------------------------------------
    //
    // **The one pair of vendored binaries with a shelf life of weeks.** YouTube changes what it
    // serves, yt-dlp changes to match, and Deno goes with it because yt-dlp needs a JavaScript
    // runtime for the signature challenge. A pinned yt-dlp is eventually a broken one, and
    // "reinstall the application to fix a download" is not an answer — so this is the one place the
    // product fetches something newer than it shipped with.
    //
    // See `ToolUpdater` for what replaces the pin: the publisher's own digest, which is weaker than
    // a hash committed in this repository and is deliberately weaker.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolsMessage))]
    private string? _toolsMessage;

    public bool HasToolsMessage => !string.IsNullOrWhiteSpace(ToolsMessage);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateToolsCommand))]
    private bool _isUpdatingTools;

    /// <summary>What the two binaries say they are, filled in by the button rather than at launch.</summary>
    [ObservableProperty]
    private string _toolVersions = "Not checked yet.";

    public bool CanUpdateTools => !IsUpdatingTools;

    public string ToolsExplanation =>
        "Update yt-dlp and Deno when link downloads stop working. Uindosill checks new downloads "
        + "and keeps the bundled tools as a fallback.";

    /// <summary>
    /// Checks both tools and installs whichever the publisher has moved on from.
    /// </summary>
    /// <remarks>
    /// <b>One button rather than a check followed by an update.</b> The question a user has is
    /// "is my downloader broken because it is old", and the answer they want is that it is not any
    /// more. Splitting it into two presses buys a confirmation nobody needs for a 17 MB binary that
    /// is verified before it is written and reverts by deleting a folder.
    /// <para>
    /// Failures are reported per tool and never thrown: one publisher being unreachable must not
    /// stop the other being updated, and neither must close the window — which is the lesson of the
    /// model download that terminated the process on 2026-08-29.
    /// </para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanUpdateTools))]
    private async Task UpdateToolsAsync(CancellationToken ct)
    {
        IsUpdatingTools = true;
        ToolsMessage = "Checking…";

        var report = new List<string>();
        try
        {
            using var updater = new ToolUpdater();

            foreach (var tool in new[] { UpdatableTool.YtDlp, UpdatableTool.Deno })
            {
                var name = tool == UpdatableTool.YtDlp ? "yt-dlp" : "Deno";

                if (ToolUpdater.PathFor(tool) is null)
                {
                    report.Add($"{name}: this build did not come with it.");
                    continue;
                }

                try
                {
                    var status = await updater.CheckAsync(tool, ct).ConfigureAwait(true);

                    if (status.Problem is { Length: > 0 } problem)
                    {
                        report.Add($"{name}: could not check: {problem}");
                        continue;
                    }

                    if (status.InstalledVersion is null)
                    {
                        report.Add($"{name}: could not determine the installed version.");
                        continue;
                    }

                    if (!status.UpdateAvailable)
                    {
                        report.Add($"{name} {status.InstalledVersion} is current.");
                        continue;
                    }

                    ToolsMessage = $"Updating {name} to {status.LatestVersion}…";
                    var installed = await updater.UpdateAsync(
                        tool,
                        new Progress<string>(step => ToolsMessage = $"{name}: {step}"),
                        ct).ConfigureAwait(true);

                    report.Add($"{name} updated from {status.InstalledVersion} to {installed}.");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException
                                                      or InvalidOperationException
                                                      or UnauthorizedAccessException)
                {
                    report.Add($"{name}: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            report.Add("Stopped.");
        }
        finally
        {
            IsUpdatingTools = false;
            ToolsMessage = string.Join(" ", report);
            await RefreshToolVersionsAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Asks both binaries what they are, for the line under the button.</summary>
    public async Task RefreshToolVersionsAsync(CancellationToken ct = default)
    {
        var ytDlp = await ToolUpdater.InstalledVersionAsync(UpdatableTool.YtDlp, ct).ConfigureAwait(true);
        var deno = await ToolUpdater.InstalledVersionAsync(UpdatableTool.Deno, ct).ConfigureAwait(true);

        // Which copy is running matters as much as its version: an updated tool lives in the user's
        // profile and the shipped one does not, and somebody debugging a download needs to know
        // which of the two they are looking at.
        var updated = ToolUpdater.IsFromUserData(UpdatableTool.YtDlp)
            || ToolUpdater.IsFromUserData(UpdatableTool.Deno);

        ToolVersions =
            $"yt-dlp {ytDlp ?? "not found"} · Deno {deno ?? "not found"}"
            + (updated ? " (updated copy)" : string.Empty);
    }

    /// <summary>
    /// Re-asks the two questions after an install, so the block redraws without a restart.
    /// </summary>
    public void RefreshCudaPack()
    {
        OnPropertyChanged(nameof(IsCudaPackInstalled));
        OnPropertyChanged(nameof(CanOfferCudaPack));
        OnPropertyChanged(nameof(ShowCudaPack));
        OnPropertyChanged(nameof(CanInstallCudaPack));
        OnPropertyChanged(nameof(CudaPackExplanation));

        // The Advanced tab's provider explanation reads the pack state too — its "Automatic"
        // sentence names the NVIDIA card once the pack is in — so an install redraws it as well.
        OnPropertyChanged(nameof(DiarisationProviderExplanation));
    }
}

/// <summary>One row of the speaker-provider picker: the stored name, under the name a person reads.</summary>
/// <remarks>
/// Null is "Automatic" and is a real row rather than a missing value — the same shape the settings
/// file uses, where absent means automatic.
/// </remarks>
public sealed record DiarisationProviderChoice(string? Provider, string Label)
{
    /// <summary>What the picker shows. The list is bound directly, so this is the label.</summary>
    public override string ToString() => Label;
}

/// <summary>One row of the speaker batch-size picker.</summary>
public sealed record DiarisationBatchSizeChoice(int? Size, string Label)
{
    /// <summary>What the picker shows. The list is bound directly, so this is the label.</summary>
    public override string ToString() => Label;
}

/// <summary>One row of the ask-mode picker: the setting, under the name a person reads.</summary>
public sealed record AskEvidenceChoice(AskEvidenceDepth Depth, string Label)
{
    public override string ToString() => Label;
}

public sealed record AskModeChoice(AskModePreference Mode, string Label)
{
    /// <summary>What the picker shows. The list is bound directly, so this is the label.</summary>
    public override string ToString() => Label;
}

/// <summary>One row of the ask-model picker; a null file name is "let the application choose".</summary>
public sealed record AskModelChoice(string? FileName, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One row of the expert-placement picker: the setting, under the name a person reads.</summary>
public sealed record AskExpertPlacementChoice(MoeExpertPlacement Placement, string Label)
{
    /// <summary>What the picker shows. The list is bound directly, so this is the label.</summary>
    public override string ToString() => Label;
}

