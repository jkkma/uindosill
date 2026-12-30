using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Audio;
using Parakeet.Core.Audio;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere;
using static Parakeet.App.Tests.AppAudioFixtures;

namespace Parakeet.App.Tests;

public class WindowTests
{
    [AvaloniaFact]
    public void MainWindowBuildsWithAllTabs()
    {
        var window = new MainWindow { DataContext = NewViewModel(out _) };
        window.Show();

        // The tabs stopped being the window's whole content when the update notice was docked above
        // them, so this looks the control up by name rather than asserting on window.Content.
        var tabs = window.FindControl<TabControl>("Tabs");
        Assert.NotNull(tabs);
        Assert.Equal(6, tabs!.Items.Count);
    }

    /// <summary>
    /// Every pill in the headerbar selects the page it names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The switcher's order and the TabControl's are two different lists and always have been, so
    /// each pill carries a hand-written <c>ConverterParameter</c> naming its page's index. That is
    /// six numbers typed by a person, in a file where the pages have twice been reordered, and
    /// nothing else checks them: a pill wired to the wrong index still renders, still highlights,
    /// and quietly shows the wrong page. Swapping any two of them leaves the suite green without
    /// this.
    /// </para>
    /// <para>
    /// Asserted on the TabItem's <c>Header</c> rather than on an index, because an index is the
    /// thing under test — restating it here would only check that a number equals itself.
    /// </para>
    /// </remarks>
    [AvaloniaTheory]
    [InlineData("TabTranscribe", "Transcribe")]
    [InlineData("TabAsk", "Ask")]
    [InlineData("TabExport", "Export")]
    [InlineData("TabSettings", "Settings")]
    [InlineData("TabModels", "Models")]
    [InlineData("TabUpdates", "Updates")]
    public void EveryPillSelectsThePageItNames(string pillName, string header)
    {
        var window = new MainWindow { DataContext = NewViewModel(out _) };
        window.Show();
        window.UpdateLayout();

        var pill = window.FindControl<RadioButton>(pillName);
        var tabs = window.FindControl<TabControl>("Tabs");
        Assert.NotNull(pill);
        Assert.NotNull(tabs);

        pill!.IsChecked = true;
        window.UpdateLayout();

        var selected = Assert.IsType<TabItem>(tabs!.SelectedItem);
        Assert.Equal(header, selected.Header);
    }

    /// <summary>The licence notice is reached from Settings, by the button that opens About.</summary>
    [AvaloniaFact]
    public void SettingsCarriesTheWayToTheNotice()
    {
        var viewModel = NewViewModel(out _);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();

        // Drawn on the page, which is a stronger claim than FindControl can make: the name scope
        // holds every page whether it is realised or not (gotcha 31), so this walks what the window
        // has actually put on screen.
        viewModel.SelectedTab = 5;
        window.UpdateLayout();

        var about = Assert.Single(
            window.GetVisualDescendants().OfType<Button>(),
            b => b.Name == "ShowAbout");

        Assert.Equal("About Uindosill", about.Content);
    }

    [AvaloniaFact]
    public void TheUpdateNoticeIsHiddenWhenThereIsNoUpdate()
    {
        // The banner is the visible half of the update decision, and it must be invisible the rest
        // of the time: a window that always carries a bar about updates is a window with a bar.
        var window = new MainWindow { DataContext = NewViewModel(out _) };
        window.Show();

        var notice = window.FindControl<Border>("UpdateNotice");
        Assert.NotNull(notice);
        Assert.False(notice!.IsVisible);
    }

    /// <summary>
    /// The other half of the fix in
    /// <see cref="TranscribeViewModelTests.AFileDroppedWhileTheBatchRunsIsRefusedRatherThanLeftADeadRow"/>.
    /// </summary>
    /// <remarks>
    /// The zone carried <c>AllowDrop="True"</c> unconditionally, so once the view model started
    /// refusing files the UI would still take the gesture and throw it away — the same shape as the
    /// disabled-control convention this window keeps everywhere else, broken in the one place a
    /// user is invited to act. The enabled state is driven from <c>IsRunning</c> here rather than
    /// from a real batch on purpose: what is under test is the binding, and the behaviour behind it
    /// is tested against a batch that really runs.
    /// </remarks>
    [AvaloniaFact]
    public void TheDropZoneShutsWhileABatchRunsAndSaysWhy()
    {
        var viewModel = NewViewModel(out _);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        var dropZone = window.FindControl<Border>("DropZone");
        Assert.NotNull(dropZone);
        Assert.True(Avalonia.Input.DragDrop.GetAllowDrop(dropZone!));

        viewModel.Transcribe.IsRunning = true;
        window.UpdateLayout();

        Assert.False(Avalonia.Input.DragDrop.GetAllowDrop(dropZone!));

        // And it says so where the invitation used to be, rather than going quietly dead.
        var lines = dropZone!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsVisible)
            .Select(t => t.Text)
            .ToList();

        Assert.Contains(lines, line => line is not null && line.Contains("Batch running", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line is not null && line.Contains("Drop audio", StringComparison.Ordinal));

        // The extension list goes with it. A zone that is not taking files has no business
        // advertising which ones it takes, and asserting on it is what keeps that binding honest:
        // the list matches neither phrase above, so on its own it could be inverted or deleted
        // with the suite still green.
        Assert.DoesNotContain(lines, line => line == viewModel.Transcribe.SupportedExtensionsHint);

        // Over is over: the queue reopens with the batch, so the refusal is not a dead end.
        viewModel.Transcribe.IsRunning = false;
        window.UpdateLayout();

        Assert.True(Avalonia.Input.DragDrop.GetAllowDrop(dropZone!));

        var reopened = dropZone.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsVisible)
            .Select(t => t.Text)
            .ToList();

        Assert.Contains(reopened, line => line is not null && line.Contains("Drop audio", StringComparison.Ordinal));
        Assert.Contains(reopened, line => line == viewModel.Transcribe.SupportedExtensionsHint);
    }

    [AvaloniaFact]
    public void ModelsTabExposesTheControlsItsOwnTextRefersTo()
    {
        // The provenance notice says an unverified download "requires the explicit unverified
        // opt-in below". The commands and the opt-in existed on the view model and were bound to
        // nothing, so the tab was read-only and the notice pointed at a control that did not
        // exist. Asserting on the bound surface, because the failure was that it was absent.
        var viewModel = NewViewModel(out _);
        viewModel.SelectedTab = 1;

        var window = new MainWindow { DataContext = viewModel };
        window.Show();

        // A TabControl only realises the selected tab, so the Models controls do not exist in the
        // visual tree until that tab is current and a layout pass has run.
        window.UpdateLayout();

        var buttons = window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).ToList();
        var checkboxes = window.GetVisualDescendants().OfType<CheckBox>().Select(c => c.Content as string).ToList();

        Assert.Contains(buttons, c => c is not null && c.Contains("Download", StringComparison.Ordinal));
        Assert.Contains(buttons, c => c is not null && c.Contains("Remove", StringComparison.Ordinal));
        Assert.NotEmpty(checkboxes);

        // The opt-in is found by name and tested by its binding rather than by its label. It used
        // to be matched on the word "unverified", which stopped being in the label when these
        // strings were rewritten for the people who read them — and a label match never tested the
        // thing that was actually broken, which was a control bound to nothing at all.
        var optIn = window.FindControl<CheckBox>("UnverifiedOptIn");
        Assert.NotNull(optIn);

        Assert.False(viewModel.Models.AllowUnverified);
        optIn!.IsChecked = true;
        Assert.True(viewModel.Models.AllowUnverified);
    }

    [AvaloniaFact]
    public void AVerifiedProvenanceLineIsNotPaintedAsAWarning()
    {
        // The flag below is only worth having if the view reads it, and this window has shipped a
        // control bound to nothing before. So this asserts on the rendered brush rather than on
        // the view model: every shipped entry is pinned and checked, so the line must not come out
        // in the warning colour.
        var viewModel = NewViewModel(out _);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();

        viewModel.SelectedTab = 1;
        viewModel.Models.Selected = viewModel.Models.Models.First();

        var provenance = window.FindControl<TextBlock>("Provenance");
        Assert.NotNull(provenance);
        Assert.True(viewModel.Models.Selected!.ProvenanceIsVerified);
        Assert.Contains("verified", (IEnumerable<string>)provenance!.Classes);

        var brush = Assert.IsType<SolidColorBrush>(provenance.Foreground);
        Assert.Equal(Color.Parse("#4A602C"), brush.Color);
    }

    [AvaloniaFact]
    public void TheAboutWindowCarriesTheFullNoticeInsideTheApplication()
    {
        var viewModel = NewViewModel(out _);
        var window = new AboutWindow { DataContext = viewModel.About };
        window.Show();
        window.FindControl<RadioButton>("PaneLicences")!.IsChecked = true;
        window.UpdateLayout();
        var notice = window.FindControl<SelectableTextBlock>("LicenceText")!;
        Assert.True(notice.IsEffectivelyVisible);
        var licence = notice.Text;
        Assert.Equal(viewModel.About.LicenceText, licence);
        window.Close();

        Assert.Contains("Cohere and Cohere Labs", licence, StringComparison.Ordinal);
        Assert.Contains("Modified:", licence, StringComparison.Ordinal);
        Assert.Contains("without warranties", licence, StringComparison.Ordinal);
        Assert.Contains("creativecommons.org/licenses/by/4.0", licence, StringComparison.Ordinal);
        Assert.Contains("technological measures", licence, StringComparison.Ordinal);
        Assert.Contains("MIT", licence, StringComparison.Ordinal);

        // The one non-MIT component, and its qualifying note. This panel used to render the
        // component line and drop the note, so both are asserted here rather than one standing
        // in for the other.
        Assert.Contains("NVIDIA CUDA Toolkit EULA", licence, StringComparison.Ordinal);
        Assert.Contains("opt-in CUDA backend", licence, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ClosingTheWindowUnloadsTheModelAndReleasesTheBackendBeforeItGoes()
    {
        // The app used to reach native static teardown with a CUDA backend still resident and abort
        // with 0xC0000409 on exit (gotcha 19). The window now turns the first close into a shutdown
        // — unload, release the backend — and only then closes. Asserted on the real window's
        // Closing path, not on the view model method it calls.
        var provider = new FakeEngineProvider();
        var directory = TestTemp.NewDirectory("uindosill-app");
        var viewModel = new MainWindowViewModel(provider, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        await viewModel.Session.LoadAsync(new EngineSelection { Model = viewModel.Models.SelectedDescriptor });

        var window = new MainWindow { DataContext = viewModel };
        window.Show();

        var closed = new TaskCompletionSource<(bool Loaded, int Releases)>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult((viewModel.Session.IsLoaded, provider.ReleaseCount));

        window.Close();

        Assert.Equal((false, 1), await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(viewModel.Session.IsLoaded);
        Assert.Equal(1, provider.ReleaseCount);
    }

    internal static MainWindowViewModel NewViewModel(out string directory)
    {
        directory = TestTemp.NewDirectory("uindosill-app");
        return new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
    }

    private static MainWindowViewModel NewViewModel(IAppUpdater updater)
    {
        var directory = TestTemp.NewDirectory("uindosill-app");
        return new MainWindowViewModel(
            new FakeEngineProvider(),
            new LocalModelStore(directory),
            ModelCatalog.Default,
            updater,
            new AppSettingsStore(Path.Combine(directory, "settings.json")), player: new FakeMediaPlayer());
    }

    /// <summary>
    /// The update offer is bound rather than commanded, and this is why.
    /// </summary>
    /// <remarks>
    /// The commands were first generated with a <c>CanExecute</c> and the buttons bound only
    /// <c>Command</c>. A generated <c>CanExecute</c> is re-queried only when the command is told to,
    /// and nothing was telling it — so the button was disabled at construction and stayed disabled
    /// after a check found an update. Every view-model test passed, because
    /// <c>IAsyncRelayCommand.ExecuteAsync</c> does not consult <c>CanExecute</c>: they were all
    /// reaching around the one thing that was broken. This asserts the enabled state of the control
    /// a person actually presses.
    /// </remarks>
    [AvaloniaFact]
    public async Task TheUpdateButtonIsDeadUntilThereIsAnUpdateAndThenLive()
    {
        // Nothing newer to begin with. Showing the window runs the launch check, so by the time
        // this looks at the button the check has already happened and found nothing.
        var updater = new FakeUpdater { Available = null };
        var viewModel = NewViewModel(updater);
        viewModel.SelectedTab = 3;

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        var button = window.FindControl<Button>("InstallUpdate");
        var notice = window.FindControl<Border>("UpdateNotice");
        Assert.NotNull(button);
        Assert.NotNull(notice);

        Assert.Equal(1, updater.Checks);
        Assert.False(button!.IsEnabled);
        Assert.False(notice!.IsVisible);

        // Now there is. The offer has to become live off the back of the property changing.
        updater.Available = "1.1.0";
        await viewModel.Updates.CheckCommand.ExecuteAsync(null);
        window.UpdateLayout();

        Assert.True(button.IsEnabled);
        Assert.True(notice.IsVisible);
    }

    [AvaloniaFact]
    public async Task TheUpdateBannerShowsProgressAndCancelDuringDownloadAndErrorsOnFailure()
    {
        var gate = new TaskCompletionSource();
        var updater = new FakeUpdater
        {
            Available = "1.2.0",
            DownloadGate = gate.Task,
        };
        var viewModel = NewViewModel(updater);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        var notice = window.FindControl<Border>("UpdateNotice")!;
        var progress = window.FindControl<ProgressBar>("UpdateBannerProgress")!;
        var cancel = window.FindControl<Button>("CancelUpdateBanner")!;
        var bannerText = window.FindControl<TextBlock>("UpdateBannerText")!;

        Assert.True(notice.IsVisible);
        Assert.False(progress.IsVisible);
        Assert.False(cancel.IsVisible);

        var install = viewModel.Updates.InstallCommand.ExecuteAsync(null);
        window.UpdateLayout();

        Assert.True(notice.IsVisible);
        Assert.True(progress.IsVisible);
        Assert.True(cancel.IsVisible);
        Assert.Contains("1.2.0", bannerText.Text, StringComparison.Ordinal);

        viewModel.Updates.CancelCommand.Execute(null);
        await install;
        window.UpdateLayout();

        Assert.False(progress.IsVisible);
        Assert.False(cancel.IsVisible);

        updater.DownloadGate = null;
        updater.DownloadThrows = new IOException("network interrupted");
        await viewModel.Updates.InstallCommand.ExecuteAsync(null);
        window.UpdateLayout();

        Assert.True(notice.IsVisible);
        Assert.Contains("network interrupted", bannerText.Text, StringComparison.Ordinal);
    }
}

public class ShutdownTests
{
    /// <summary>
    /// A provider that records whether a batch was still running at the moment the backend was
    /// released — the ordering the whole fix depends on, and the one thing a call count cannot show.
    /// </summary>
    internal sealed class OrderRecordingProvider(ObservedTranscriptionEngine? engine = null)
        : TestEngineProvider(new FakeEngineProvider(new FakeEngineOptions
        {
            PerSegmentDelay = TimeSpan.FromMilliseconds(100),
        }))
    {
        public Func<bool>? IsBatchRunning { get; set; }

        public bool? BatchWasRunningAtRelease { get; private set; }

        public List<bool> EngineDisposalAtRelease { get; } = [];

        public int ReleaseCount { get; private set; }

        public override bool IsModelAvailable(EngineSelection selection) => true;

        public override ITranscriptionEngine Create(EngineSelection selection) => engine ?? base.Create(selection);

        public override void ReleaseBackend()
        {
            ReleaseCount++;
            BatchWasRunningAtRelease = IsBatchRunning?.Invoke();
            if (engine is not null)
            {
                EngineDisposalAtRelease.Add(engine.IsDisposed);
            }
        }
    }

    [Fact]
    public async Task DisposingTheSessionUnloadsThenReleasesTheBackend()
    {
        var engine = new ObservedTranscriptionEngine();
        var provider = new OrderRecordingProvider(engine);
        var session = new ModelSession(provider);
        await session.LoadAsync(new EngineSelection { Model = ModelCatalog.Default.Models[0] });

        Assert.True(session.IsLoaded);
        Assert.False(engine.IsDisposed);
        Assert.Equal(0, provider.ReleaseCount);

        await session.DisposeAsync();

        Assert.False(session.IsLoaded);
        Assert.Equal(1, provider.ReleaseCount);
        Assert.True(Assert.Single(provider.EngineDisposalAtRelease));

        // Nothing loaded is not an error; the release is still made, because a failed load can
        // leave the native backend resident with no engine to show for it.
        var empty = new ModelSession(provider);
        await empty.DisposeAsync();
        Assert.Equal(2, provider.ReleaseCount);
    }

    [Fact]
    public async Task ShutdownStopsARunningBatchBeforeReleasingTheBackend()
    {
        // The ABI has no abort hook, so shutdown cancels the batch and then waits for it, and only
        // then disposes the session. Releasing the backend under a running decode would let the
        // decode recreate it, and the exit abort would come back.
        var provider = new OrderRecordingProvider();
        var directory = TestTemp.NewDirectory("uindosill-shutdown");
        var main = new MainWindowViewModel(provider, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        provider.IsBatchRunning = () => main.Transcribe.IsRunning;
        main.Transcribe.OutputDirectory = directory;
        main.Transcribe.UseFixedWindows = true;
        main.Transcribe.MaxSegmentSeconds = 5;

        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });

        // Thirty seconds of tone in five-second windows: six segments at 100 ms each, long enough
        // that shutdown arrives while the batch is genuinely in flight.
        var path = Path.Combine(directory, "long.wav");
        var samples = new float[16_000 * 30];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / 16_000.0));
        }

        WavWriter.WriteFile(path, samples, 16_000);
        main.Transcribe.AddFiles([path]);

        var batch = main.Transcribe.StartCommand.ExecuteAsync(null);
        Assert.True(main.Transcribe.IsRunning);

        await main.ShutdownAsync();
        await batch;

        Assert.False(main.Transcribe.IsRunning);
        Assert.False(main.Session.IsLoaded);
        Assert.Equal(1, provider.ReleaseCount);
        Assert.False(provider.BatchWasRunningAtRelease);
        Assert.Contains(main.Transcribe.Jobs, job => job.State != JobState.Completed);
    }
}

public class TranscribeViewModelTests
{
    private static (TranscribeViewModel ViewModel, string Directory) Create()
    {
        var (_, viewModel, directory) = TranscribeTestFixture.Create("uindosill-vm", static () => new FakeEngineProvider());
        return (viewModel, directory);
    }

    /// <summary>
    /// A plain tone of a chosen length. Thirty seconds of it in five-second fixed windows is six
    /// decodes, which is long enough that the batch is genuinely mid-flight when the test looks.
    /// </summary>
    private static string WriteTone(string directory, string name, int seconds)
    {
        var path = Path.Combine(directory, name);
        var samples = new float[16_000 * seconds];

        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / 16_000.0));
        }

        WavWriter.WriteFile(path, samples, 16_000);
        return path;
    }

    [Fact]
    public void AddingTheSameFileTwiceQueuesItOnce()
    {
        var (viewModel, directory) = Create();
        var path = WriteSpeechWav(directory, "a.wav");

        viewModel.AddFiles([path, path]);

        Assert.Single(viewModel.Jobs);
        Assert.True(viewModel.HasJobs);
    }

    [Fact]
    public void FilesThatDoNotExistAreReportedRatherThanQueued()
    {
        var (viewModel, directory) = Create();

        viewModel.AddFiles([Path.Combine(directory, "nope.wav")]);

        Assert.Empty(viewModel.Jobs);
        Assert.Contains("not found", viewModel.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileDroppedWhileTheBatchRunsIsRefusedRatherThanLeftADeadRow()
    {
        // Queue one long file, press Start, drop a second one on the zone while the first decodes.
        // Start works from a snapshot of the queue taken before the first file is opened, so the
        // new row was in neither that snapshot nor the results the batch reconciles against at the
        // end: it sat blank at "Waiting" for ever beside "Finished 1 file." — the silent dead row
        // that reconciliation was written to prevent, arriving by the one door it does not cover.
        // Adding is refused while a batch runs now, the way Clear already was, and says so.
        //
        // The decode is held part-way, so the drop lands on a batch that is known to be running
        // rather than on one long enough to probably still be.
        var decoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new ObservedTranscriptionEngine
        {
            AfterFirstSegmentAsync = ct =>
            {
                decoding.TrySetResult();
                return release.Task.WaitAsync(ct);
            },
        };
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var main = new MainWindowViewModel(new ShutdownTests.OrderRecordingProvider(engine),
            new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var viewModel = main.Transcribe;
        viewModel.OutputDirectory = directory;
        viewModel.UseFixedWindows = true;
        viewModel.MaxSegmentSeconds = 5;
        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });

        var queued = WriteTone(directory, "queued.wav", seconds: 4);
        var dropped = WriteTone(directory, "dropped.wav", seconds: 4);
        viewModel.AddFiles([queued]);

        var batch = viewModel.StartCommand.ExecuteAsync(null);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await decoding.Task.WaitAsync(timeout);
            Assert.True(viewModel.IsRunning);

            // The drop: what MainWindow's OnDrop hands over, with the batch in flight.
            viewModel.AddFiles([dropped]);

            Assert.Single(viewModel.Jobs);
            Assert.Contains("A batch is running", viewModel.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("Batch running", viewModel.DropHint, StringComparison.Ordinal);
            Assert.False(batch.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await batch.WaitAsync(timeout);
        }

        // Nothing extra in the queue, nothing left at "Waiting", and no output for a file the
        // batch never took on.
        var job = Assert.Single(viewModel.Jobs);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal("Finished 1 file.", viewModel.StatusMessage);
        Assert.False(File.Exists(Path.Combine(directory, "dropped.txt")));

        // Over is over: the queue reopens with the batch, so the refusal is not a dead end.
        Assert.False(viewModel.IsRunning);
        Assert.Contains("Drop audio", viewModel.DropHint, StringComparison.Ordinal);

        viewModel.AddFiles([dropped]);
        Assert.Equal(2, viewModel.Jobs.Count);
    }

    [Fact]
    public async Task StartLoadsTheModelItselfAndRefusesOnlyWhenNoneIsInstalled()
    {
        // Start refused with "open the Models tab and press Load" until 2026-08-23, which is a
        // second button for a decision already made by pressing this one. It loads for itself now.
        // What it deliberately does NOT do is load at launch: a load fixes the compute backend for
        // the rest of the process, so it waits for somebody to actually ask for work.
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var engines = new FakeEngineProvider { ModelAvailable = false };
        var main = new MainWindowViewModel(
            engines, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        main.Transcribe.OutputDirectory = directory;
        main.Transcribe.AddFiles([WriteSpeechWav(directory, "a.wav")]);

        // Nothing on disk is the one state that still refuses, and it names the thing to do.
        Assert.False(main.Transcribe.IsModelLoaded);
        Assert.False(main.Transcribe.CanStart);
        Assert.Contains("Open Models and download", main.Transcribe.StartHint, StringComparison.Ordinal);
        Assert.Contains("Cohere Transcribe 2 Q8_0", main.Transcribe.StartHint, StringComparison.Ordinal);
        Assert.Contains("2.19 GiB", main.Transcribe.StartHint, StringComparison.Ordinal);

        await main.Transcribe.StartCommand.ExecuteAsync(null);

        Assert.Contains("Cohere Transcribe 2 Q8_0", main.Transcribe.StatusMessage, StringComparison.Ordinal);
        Assert.All(main.Transcribe.Jobs, job => Assert.Equal(JobState.Pending, job.State));
        Assert.False(File.Exists(Path.Combine(directory, "a.txt")));

        // Weights arriving turn the button on without anything being loaded.
        engines.ModelAvailable = true;
        main.Transcribe.RefreshModelAvailability();

        Assert.False(main.Transcribe.IsModelLoaded);
        Assert.True(main.Transcribe.CanStart);
        Assert.Null(main.Transcribe.StartHint);

        // And Start does the loading on its way past.
        await main.Transcribe.StartCommand.ExecuteAsync(null);

        Assert.True(main.Transcribe.IsModelLoaded);
        Assert.Equal(JobState.Completed, main.Transcribe.Jobs[0].State);
        Assert.NotEmpty(main.Transcribe.Jobs[0].Transcript);

        // Unloading does not take the button away any more: the weights are still on disk, so the
        // next Start loads them again rather than being dead until somebody visits the other tab.
        await main.Session.UnloadAsync();

        Assert.False(main.Transcribe.IsModelLoaded);
        Assert.Single(main.Transcribe.Jobs);
    }

    [Theory]
    [InlineData("A single sentence", "A single sentence", null)]
    [InlineData("One here. Two there.", "One here", "Two there")]
    public async Task TheTranscriptPaneShowsEachSentenceBeforeTheFileFinishesDecoding(
        string decoded, string firstRow, string? secondRow)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new ObservedTranscriptionEngine(new FakeEngineOptions
        {
            Phrases = [decoded],

            // Four segments decode as one batch, so the first is yielded after 400 ms: past the
            // view model's 250 ms refresh interval, which is what makes it publish mid-decode.
            PerSegmentDelay = TimeSpan.FromMilliseconds(100),
        })
        {
            AfterFirstSegmentAsync = ct =>
            {
                waiting.TrySetResult();
                return release.Task.WaitAsync(ct);
            },
        };
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var main = new MainWindowViewModel(new ShutdownTests.OrderRecordingProvider(engine),
            new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var viewModel = main.Transcribe;
        viewModel.OutputDirectory = directory;
        viewModel.UseFixedWindows = true;
        viewModel.MaxSegmentSeconds = 5;
        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });

        viewModel.AddFiles([WriteTone(directory, "long.wav", seconds: 10)]);
        var job = Assert.Single(viewModel.Jobs);
        string[] expectedRows = secondRow is null ? [firstRow] : [firstRow, secondRow];
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.Lines.CollectionChanged += (_, _) =>
        {
            if (job.Lines.Count == expectedRows.Length)
            {
                shown.TrySetResult();
            }
        };
        var batch = viewModel.StartCommand.ExecuteAsync(null);
        var timeout = TimeSpan.FromSeconds(5);

        try
        {
            await shown.Task.WaitAsync(timeout);
            await waiting.Task.WaitAsync(timeout);
            Assert.False(batch.IsCompleted);
            Assert.Null(job.Document);
            Assert.Equal(expectedRows, job.Lines.Select(line => line.Text));
        }
        finally
        {
            release.TrySetResult();
            await batch.WaitAsync(timeout);
        }

        Assert.Equal(JobState.Completed, job.State);
        var spokenSegments = job.Document!.Segments.Count(segment => !segment.IsEmpty);
        Assert.True(spokenSegments > 1);
        Assert.Equal(Enumerable.Range(0, spokenSegments).SelectMany(_ => expectedRows),
            job.Lines.Select(line => line.Text));
    }

    [Fact]
    public void ASecondPassClearsTheBarTheDecodeLeftFull()
    {
        // The decode ends at 100%. Speaker labelling then reads and resamples the whole file again
        // before its own first report arrives — minutes on a long recording — and the row used to
        // keep the full bar under the new status for all of it, which is the shape of a hang and
        // was mistaken for one.
        var job = new JobViewModel("a.wav");
        job.Apply(new TranscriptionProgress
        {
            Stage = TranscriptionStage.Decoding,
            Processed = TimeSpan.FromMinutes(10),
            Total = TimeSpan.FromMinutes(10),
        });

        Assert.Equal(100, job.Progress);
        Assert.False(job.IsIndeterminate);

        job.BeginPass("Labelling speakers");

        Assert.Equal("Labelling speakers", job.Status);
        Assert.Equal(0, job.Progress);
        Assert.True(job.IsIndeterminate);

        // Starting the model comes first and has no length anybody has measured, so it names itself
        // over an indeterminate bar rather than inventing a percentage. Silent until 2026-08-28,
        // and silence over a bar the decode left full is the shape of a hang — which is exactly how
        // it was read.
        job.Apply(new TranscriptionProgress
        {
            Stage = TranscriptionStage.LabellingSpeakers,
            Detail = "Labelling speakers — starting the speaker model",
        });

        Assert.Equal("Labelling speakers — starting the speaker model", job.Status);
        Assert.True(job.IsIndeterminate);

        // Then the two halves that each sweep 0–100%, both numbered. They stay two bars because no
        // measured ratio exists to weight one combined bar with; numbering them costs no such ratio
        // and is what stops the second from reading as the work starting over.
        job.Apply(new TranscriptionProgress
        {
            Stage = TranscriptionStage.LabellingSpeakers,
            Detail = "Labelling speakers — reading the audio again (1 of 2)",
            Processed = TimeSpan.FromMinutes(5),
            Total = TimeSpan.FromMinutes(10),
        });

        Assert.Equal("Labelling speakers — reading the audio again (1 of 2)", job.Status);
        Assert.Equal(50, job.Progress);
        Assert.False(job.IsIndeterminate);

        job.Apply(new TranscriptionProgress
        {
            Stage = TranscriptionStage.LabellingSpeakers,
            Detail = "Labelling speakers — working out who is speaking (2 of 2)",
            Processed = TimeSpan.FromMinutes(2),
            Total = TimeSpan.FromMinutes(10),
        });

        Assert.Equal("Labelling speakers — working out who is speaking (2 of 2)", job.Status);
        Assert.Equal(20, job.Progress);

        // A report with no detail still falls back to the stage's own name. Nothing in the shipping
        // path sends one for this stage any more, and the rule is the row's rather than the
        // sidecar's — every other stage relies on it.
        job.Apply(new TranscriptionProgress
        {
            Stage = TranscriptionStage.LabellingSpeakers,
            Processed = TimeSpan.FromMinutes(3),
            Total = TimeSpan.FromMinutes(10),
        });

        Assert.Equal("Labelling speakers", job.Status);
        Assert.Equal(30, job.Progress);
    }

    [Fact]
    public void AFolderNoEntryClaimsIsShownAndRemovedLikeAStrayFile()
    {
        // **The blind spot this closes.** ListInstalled lists directories from the catalogue rather
        // than from the disk, so an entry that leaves the catalogue takes its folder out of every
        // listing with it — a retired diariser's weights sat in the folder this tab names at the
        // top of itself, invisible to the panel written for exactly this and unreachable by the
        // only command that deletes leftovers, because that one takes bare file names.
        var directory = TestTemp.NewDirectory("uindosill-models");
        var orphan = Path.Combine(directory, "diarizen-wavlm-large-s80-md-v2");
        Directory.CreateDirectory(Path.Combine(orphan, "nested"));
        File.WriteAllText(Path.Combine(orphan, "pytorch_model.bin"), "abandoned weights");
        File.WriteAllText(Path.Combine(orphan, "nested", "plda.npz"), "more");

        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        var folder = Assert.Single(main.Models.Sideloaded);
        Assert.Equal("diarizen-wavlm-large-s80-md-v2", folder.Name);
        Assert.True(folder.IsDirectory);

        // Named as a folder rather than counted as a file: the sentence over the Delete button is
        // the one place the difference is legible, and it said "files" for both.
        Assert.Contains("1 folder", main.Models.SideloadedSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("1 file ", main.Models.SideloadedSummary, StringComparison.Ordinal);

        // Nothing claims it, so Move into place has nothing to offer and does not pretend to.
        main.Models.SelectedSideloaded = folder;
        Assert.False(main.Models.CanMoveIntoPlace);
        Assert.True(main.Models.CanRemoveSideloaded);

        main.Models.RemoveSideloadedCommand.Execute(null);

        Assert.False(Directory.Exists(orphan));
        Assert.Empty(main.Models.Sideloaded);
    }

    [Fact]
    public void WeightsInTheWrongFolderAreFiledWhereTheyBelongRatherThanDeleted()
    {
        // **The state this fixes.** A multi-file entry's weights are only ever looked for under
        // that entry's own directory, so a copy in the root matched nothing: the tab announced
        // 12.66 GiB that "no entry above accounts for" and put a Delete button under it, while the
        // entry that declares those exact files — by name and to the byte — sat above reading Not
        // installed with a Download button. Both offers cost the user the bytes they already had.
        var directory = TestTemp.NewDirectory("uindosill-models");
        File.WriteAllText(Path.Combine(directory, "gemma-4-26B-A4B-it-UD-Q4_K_XL.gguf"), "weights");
        File.WriteAllText(Path.Combine(directory, "mtp-gemma-4-26B-A4B-it.gguf"), "the head");

        var store = new LocalModelStore(directory);
        var main = new MainWindowViewModel(
            new FakeEngineProvider(), store, ModelCatalog.Default, player: new FakeMediaPlayer());

        var entry = ModelCatalog.Default.Get("gemma-4-26b-a4b-it-ud-q4-k-xl");
        Assert.False(store.IsInstalled(entry));

        var file = Assert.Single(main.Models.Sideloaded);
        // The paired head is accounted for. The listed model belongs in its catalogue folder.
        Assert.Equal("gemma-4-26B-A4B-it-UD-Q4_K_XL.gguf", file.Name);
        Assert.True(file.IsMisplaced);
        Assert.Equal("gemma-4-26b-a4b-it-ud-q4-k-xl", file.ClaimedBy?.Id);
        Assert.DoesNotContain("does not use these files", main.Models.SideloadedSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("Outside the catalogue", main.Models.SideloadedSummary, StringComparison.Ordinal);
        Assert.Contains("Move into place", main.Models.SideloadedSummary, StringComparison.Ordinal);

        main.Models.SelectedSideloaded = file;
        Assert.True(main.Models.CanMoveIntoPlace);

        main.Models.MoveIntoPlaceCommand.Execute(null);

        // The whole set moves, not the selected row alone: an entry is installed only when every
        // file it declares is present, so filing the 12.66 GiB model and leaving its drafting head
        // in the root would have moved nearly everything and installed nothing.
        Assert.True(store.IsInstalled(entry));
        Assert.False(File.Exists(Path.Combine(directory, "gemma-4-26B-A4B-it-UD-Q4_K_XL.gguf")));
        Assert.False(File.Exists(Path.Combine(directory, "mtp-gemma-4-26B-A4B-it.gguf")));
        Assert.Empty(main.Models.Sideloaded);
    }

    [Fact]
    public void AHeadWithNothingToDraftForIsStillDeadWeight()
    {
        // The other half: a head whose model has been removed drafts for nothing, occupies
        // hundreds of megabytes, and is exactly what this list exists to surface.
        //
        // **The head is a retired model's, and it has to be, which is a fact about `ClaimingEntry`
        // rather than about this test.** It used the 26B-A4B head until 2026-08-29 and passed for a
        // reason that was never the intended one: *two* entries declared that file, and a file
        // declared more than once is deliberately left unclaimed because the catalogue cannot say
        // which entry it belongs to. Shelving the UD-IQ4_XS quantisation left one claimant, so that
        // head became correctly attributed and stopped being an orphan — which is an improvement to
        // the window and the end of this fixture. A head no entry declares is the case the sentence
        // under test is actually about.
        var directory = TestTemp.NewDirectory("uindosill-models");
        File.WriteAllText(Path.Combine(directory, "mtp-a-model-that-was-withdrawn.gguf"), "an orphan");

        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        var file = Assert.Single(main.Models.Sideloaded);
        Assert.Equal("mtp-a-model-that-was-withdrawn.gguf", file.Name);
        Assert.Null(file.ClaimedBy);

        // Not a .gguf model anybody answers with, so the original sentence is the true one here.
        Assert.DoesNotContain("An answering model may be in use", main.Models.SideloadedSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void TheModelsTabShowsAndRemovesWeightsTheCatalogueDoesNotClaim()
    {
        // Four quantisations were withdrawn from the catalogue on 2026-08-20 and stayed on disk.
        // This tab names the model directory at the top of itself and then described only part of
        // its contents, so it sat beside gigabytes it would neither show nor remove.
        var directory = TestTemp.NewDirectory("uindosill-models");
        File.WriteAllText(Path.Combine(directory, "tdt-0.6b-v3-q8_0.gguf"), "withdrawn weights");

        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        Assert.True(main.Models.HasSideloaded);
        var file = Assert.Single(main.Models.Sideloaded);
        Assert.Equal("tdt-0.6b-v3-q8_0.gguf", file.Name);
        Assert.Contains("Outside the catalogue", main.Models.SideloadedSummary, StringComparison.Ordinal);

        // The uninstall notice measures the folder rather than repeating a sentence typed once.
        // Asserted on the measurement itself rather than on the phrase that carried it, since
        // the wording changed on 2026-08-29 and the claim under test did not.
        Assert.Contains(ByteSize.Describe(new FileInfo(
            Path.Combine(directory, "tdt-0.6b-v3-q8_0.gguf")).Length),
            main.Models.UninstallNotice, StringComparison.Ordinal);

        Assert.Contains("survive updates and reinstalls", main.Models.UninstallNotice, StringComparison.Ordinal);
        Assert.Contains("Remove them here", main.Models.UninstallNotice, StringComparison.Ordinal);
        Assert.Contains("verified downloads in the default folder", main.Models.UninstallNotice, StringComparison.Ordinal);

        main.Models.SelectedSideloaded = file;
        Assert.True(main.Models.CanRemoveSideloaded);

        main.Models.RemoveSideloadedCommand.Execute(null);

        Assert.False(File.Exists(Path.Combine(directory, "tdt-0.6b-v3-q8_0.gguf")));
        Assert.False(main.Models.HasSideloaded);
        Assert.Empty(main.Models.Sideloaded);
    }

    [Fact]
    public void TheModelsTabLabelsRetiredSpeechAndKeepsManuallyAddedWeights()
    {
        var directory = TestTemp.NewDirectory("speech-upgrade");
        var retiredPath = Path.Combine(directory, RetiredSpeechModels.Parakeet);
        var manualPath = Path.Combine(directory, "manual-answer.gguf");
        File.WriteAllText(retiredPath, "retired");
        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        var retired = Assert.Single(main.Models.Sideloaded);
        Assert.Equal("Retired Parakeet speech model", retired.PlacementLabel);
        Assert.Contains("Cohere Transcribe 2 Q8_0", main.Models.SideloadedSummary, StringComparison.Ordinal);
        Assert.Contains("2.19 GiB", main.Models.SideloadedSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("An answering model may be in use", main.Models.SideloadedSummary, StringComparison.Ordinal);

        File.WriteAllText(manualPath, "manual");
        main.Models.Refresh();
        Assert.Contains("An answering model may be in use", main.Models.SideloadedSummary, StringComparison.Ordinal);
        main.Models.SelectedSideloaded = main.Models.Sideloaded.Single(file => file.Name == retired.Name);
        main.Models.RemoveSideloadedCommand.Execute(null);
        Assert.False(File.Exists(retiredPath));
        Assert.True(File.Exists(manualPath));
    }

    [Fact]
    public void TheEnginePanelIsNotDrawnOnAModelItCannotLoad()
    {
        // The panel is the window's one ASR engine, and it used to be drawn inside the per-entry
        // detail pane, so selecting Speaker labelling put a Backend picker and a dead Load button
        // underneath it, reading as that model's backend. It is neither: the diariser picks its own
        // provider inside the sidecar, and CanLoad has always required a transcription entry.
        //
        // **Three repairs, and only the third was the one asked for.** It moved out of the pane;
        // then it was retitled, because "LOADED MODEL" names no model in particular and read as the
        // one just clicked; and on 2026-08-29 it stopped being drawn at all under an entry it
        // cannot load. The first two made an out-of-place panel honest about itself. The complaint
        // was never what it claimed to be, it was that it appeared, so the hint that used to
        // apologise for it is gone and the panel is simply absent.
        var directory = TestTemp.NewDirectory("uindosill-models");
        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        var diariser = main.Models.Models.First(m => m.Descriptor.Task == ModelTask.Diarisation);
        main.Models.Selected = diariser;

        Assert.False(main.Models.CanLoad);
        Assert.False(main.Models.ShowEnginePanel);

        // No hint either: it would be text under a block nobody is looking at.
        Assert.Null(main.Models.LoadHint);

        // What survives is the useful half, and it moved to the entry's own detail.
        Assert.True(main.Models.HasWhereItRuns);
        Assert.Contains("'Label speakers'", main.Models.WhereItRuns, StringComparison.Ordinal);

        // The translation entry names its own opt-in rather than the diariser's.
        main.Models.Selected = main.Models.Models.First(m => m.Descriptor.Task == ModelTask.Translation);
        Assert.False(main.Models.ShowEnginePanel);
        Assert.Contains("'Translate to English'", main.Models.WhereItRuns, StringComparison.Ordinal);

        // And on a transcription entry the panel is back, with the hint that belongs to it.
        main.Models.Selected = main.Models.Models.First(m => m.IsTranscriptionModel);
        Assert.True(main.Models.ShowEnginePanel);
        Assert.False(main.Models.HasWhereItRuns);
        Assert.Equal("Download it first.", main.Models.LoadHint);
    }

    [Fact]
    public void TheLoadedSummarySaysTranscriptionLoadsAModelItself()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        Assert.False(main.Models.IsLoaded);
        Assert.Contains("Transcription loads a speech model automatically", main.Models.LoadedSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void OpeningTheModelsTabRereadsTheFolder()
    {
        // Every fact on the tab was established once, at construction, and Refresh() existed with
        // nothing calling it — so weights arriving from anywhere but this window's own Download
        // button stayed invisible until a restart.
        var directory = TestTemp.NewDirectory("uindosill-models");
        var main = new MainWindowViewModel(
            new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());

        Assert.False(main.Models.HasSideloaded);

        // Something else puts a file there: another copy of the application, or an older version.
        File.WriteAllText(Path.Combine(directory, "left-behind.gguf"), "weights");

        Assert.False(main.Models.HasSideloaded);

        main.SelectedTab = 1;

        Assert.True(main.Models.HasSideloaded);
        Assert.Equal("left-behind.gguf", Assert.Single(main.Models.Sideloaded).Name);
    }

    [Fact]
    public async Task RunningTheQueueFillsTranscriptsAndExportWritesTheFiles()
    {
        var (viewModel, directory) = Create();
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav"), WriteSpeechWav(directory, "b.wav")]);

        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.All(viewModel.Jobs, job => Assert.Equal(JobState.Completed, job.State));
        Assert.All(viewModel.Jobs, job => Assert.NotEmpty(job.Transcript));
        Assert.False(viewModel.IsRunning);

        // The run wrote nothing: files are the Export button's business, for the selected row.
        Assert.False(File.Exists(Path.Combine(directory, "a.srt")));

        viewModel.SelectedJob = viewModel.Jobs[0];
        Assert.True(viewModel.CanExportFiles);
        await viewModel.ExportFilesCommand.ExecuteAsync(null);

        // The default tick is SRT alone, so one press writes exactly one file and nothing else.
        Assert.True(File.Exists(Path.Combine(directory, "a.srt")));
        Assert.False(File.Exists(Path.Combine(directory, "a.txt")));
        Assert.Contains("Wrote 1 file", viewModel.ExportNotice, StringComparison.Ordinal);

        // And only for it: the other row's files wait for their own press.
        Assert.False(File.Exists(Path.Combine(directory, "b.srt")));
    }

    [Fact]
    public async Task StartRunsWhatHasNotBeenRunAndLeavesFinishedRowsAlone()
    {
        // Start used to hand the whole queue to the runner and reset every row on the way, so
        // adding a fourth file to a queue of three re-decoded the three — minutes a file, and a
        // second copy of every output beside the first. It runs what has not been run now, and a
        // row that failed is not one of those: pressing Start after a failure retries it.
        var (viewModel, directory) = Create();
        var good = WriteSpeechWav(directory, "good.wav");
        var broken = Path.Combine(directory, "broken.wav");
        await File.WriteAllTextAsync(broken, "this is not a wave file at all");

        viewModel.AddFiles([good, broken]);
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.Equal(JobState.Failed, viewModel.Jobs[1].State);

        var transcript = viewModel.Jobs[0].Transcript;
        Assert.NotEmpty(transcript);

        // Repair the unreadable one and add a third file: the two that have work to do run, and
        // the one that is done is not touched.
        WriteSpeechWav(directory, "broken.wav");
        viewModel.AddFiles([WriteSpeechWav(directory, "late.wav")]);
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.All(viewModel.Jobs, job => Assert.Equal(JobState.Completed, job.State));
        Assert.All(viewModel.Jobs, job => Assert.NotEmpty(job.Transcript));

        // The finished row kept everything a finished row has, untouched by the second batch.
        Assert.Equal(transcript, viewModel.Jobs[0].Transcript);
        Assert.Equal("Done", viewModel.Jobs[0].Status);

        // And the count is of what ran, with what was skipped said rather than left to be guessed
        // at from a queue of three reporting two.
        Assert.Equal("Finished 2 files. 1 already transcribed and left alone.", viewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task ASecondRecordingOpenedInAskCanFinishInTheBatch()
    {
        var directory = TestTemp.NewDirectory("asr-batch");
        // Force the first job to yield, as the native decoder does.
        var provider = new FakeEngineProvider(new FakeEngineOptions
        {
            PerSegmentDelay = TimeSpan.FromMilliseconds(100),
        });
        var main = new MainWindowViewModel(provider, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            var queue = main.Transcribe;
            queue.AddFiles([WriteSpeechWav(directory, "first.wav"), WriteSpeechWav(directory, "second.wav")]);
            window.FindControl<RadioButton>("TabAsk")!.IsChecked = true;
            main.Ask.IsRecordingsDrawerOpen = true;
            window.UpdateLayout();
            var drawer = window.FindControl<Border>("RecordingsDrawer")!;
            drawer.GetVisualDescendants().OfType<ListBox>().Single().SelectedIndex = 1;
            Assert.Same(queue.Jobs[1], main.Ask.SelectedRecording);
            window.FindControl<RadioButton>("TabTranscribe")!.IsChecked = true;

            await queue.StartCommand.ExecuteAsync(null);

            Assert.Equal(JobState.Completed, queue.Jobs[0].State);
            var second = queue.Jobs[1];
            Assert.True(second.State == JobState.Completed, $"Second file {second.State}. {second.Error}");
            Assert.True(second.CanExport);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task ARefusedRerunRetainsTheLastExportableTranscript()
    {
        var directory = TestTemp.NewDirectory("asr-retry");
        var provider = new FakeEngineProvider();
        var main = new MainWindowViewModel(provider, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var queue = main.Transcribe;
        queue.AddFiles([WriteSpeechWav(directory, "recording.wav")]);
        await queue.StartCommand.ExecuteAsync(null);
        var job = Assert.Single(queue.Jobs);
        var original = job.Document;
        Assert.NotNull(original);

        await main.Session.UnloadAsync();
        provider.ModelAvailable = false;
        queue.RefreshModelAvailability();
        Assert.False(queue.CanRunAgain);
        // Exercise the command too, in case availability changed after the button was enabled.
        await queue.RunAgainCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, job.State);
        Assert.Same(original, job.Document);
        Assert.True(job.CanExport);
        Assert.NotEmpty(job.Lines);
    }

    [Fact]
    public async Task AFailedRerunKeepsEditsAndOutputsUntilTheRetrySucceeds()
    {
        var (queue, directory) = Create();
        var path = WriteSpeechWav(directory, "recording.wav");
        queue.LabelSpeakers = true;
        queue.SpeakerCount = 2;
        queue.TranslateToEnglish = true;
        queue.TidyUpTranscript = true;
        queue.AddFiles([path]);
        await queue.StartCommand.ExecuteAsync(null);
        var job = Assert.Single(queue.Jobs);
        queue.SelectedJob = job;
        job.Speakers[0].Name = "Guest";
        var original = job.Document;
        var previousLine = job.Lines[0];
        await queue.ExportFilesCommand.ExecuteAsync(null);
        var outputs = job.OutputFiles.ToArray();
        Assert.NotEmpty(outputs);

        File.Delete(path);
        queue.LabelSpeakers = false;
        queue.TranslateToEnglish = false;
        queue.TidyUpTranscript = false;
        await queue.RunAgainCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Failed, job.State);
        Assert.NotEmpty(job.Error!);
        Assert.True(queue.CanExportFiles);
        Assert.Same(original, job.Document);
        Assert.Same(previousLine, job.Lines[0]);
        Assert.Equal("Guest", job.Speakers[0].Name);
        Assert.Equal(outputs, job.OutputFiles);
        Assert.True(job.HasTranslation);
        Assert.True(job.HasTidy);

        WriteSpeechWav(directory, "recording.wav");
        await queue.StartCommand.ExecuteAsync(null);
        Assert.Equal(JobState.Completed, job.State);
        Assert.NotSame(original, job.Document);
        Assert.Empty(job.Speakers);
        Assert.Empty(job.OutputFiles);
        Assert.False(job.HasTranslation);
        Assert.False(job.HasTidy);
        Assert.Empty(job.TranslatedLines);
        Assert.Empty(job.TidiedLines);
    }

    [AvaloniaFact]
    public async Task CancellingARerunKeepsBothTheActiveAndWaitingTranscripts()
    {
        var directory = TestTemp.NewDirectory("asr-cancel");
        var provider = new FakeEngineProvider(new FakeEngineOptions { PerSegmentDelay = TimeSpan.FromMilliseconds(100) });
        var queue = new TranscribeViewModel(provider, () => new EngineSelection());
        queue.AddFiles([WriteSpeechWav(directory, "first.wav"), WriteSpeechWav(directory, "second.wav")]);
        await queue.StartCommand.ExecuteAsync(null);
        var originals = queue.Jobs.Select(job => job.Document).ToArray();
        var first = queue.Jobs[0];
        first.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(JobViewModel.State) && first.State == JobState.Running)
            {
                queue.CancelCommand.Execute(null);
            }
        };

        await queue.RunAgainCommand.ExecuteAsync(null);

        Assert.All(queue.Jobs, (job, index) =>
        {
            Assert.Equal(JobState.Cancelled, job.State);
            Assert.Same(originals[index], job.Document);
            Assert.True(job.CanExport);
            Assert.NotEmpty(job.Lines);
        });
    }

    [AvaloniaFact]
    public void BrowsingTheTranslatorKeepsTheChosenRecogniserAndJapanesePrompt()
    {
        var directory = TestTemp.NewDirectory("asr-choice");
        var store = new LocalModelStore(directory);
        var catalogue = ModelCatalog.Default;
        var translator = catalogue.TranslationModels.Single(m => m.Languages.Contains("ja"));
        foreach (var file in translator.Files)
        {
            var path = store.PathFor(translator, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "present");
        }

        // Only the alternative recogniser is installed. Falling back to the recommendation
        // while browsing the translator would disable Start before the first load.
        var model = catalogue.Recommended!;
        var alternative = model with
        {
            Id = "alternative",
            Files = [model.Files[0] with { FileName = "alternative.gguf" }],
        };
        File.WriteAllText(store.PathFor(alternative, alternative.Files[0]), "present");
        var main = new MainWindowViewModel(new EngineProvider(store, () => true), store, catalogue, player: new FakeMediaPlayer());
        var choice = new ModelViewModel(alternative, installed: true, hasStoredFiles: true);
        main.Models.Models.Add(choice);
        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            var queue = main.Transcribe;
            queue.AddFiles([WriteSpeechWav(directory, "recording.wav")]);
            var languages = window.FindControl<ComboBox>("SpokenLanguage")!;
            languages.SelectedItem = TranscribeViewModel.SpokenLanguages.Single(c => c.Code == "ja");
            Assert.False(queue.CanStart);
            main.Models.Selected = choice;
            Assert.True(queue.CanStart);
            Assert.True(queue.CanTranslate);
            queue.TranslateToEnglish = true;
            main.Models.Selected = main.Models.Models.Single(m => m.Id == translator.Id);
            window.UpdateLayout();

            var start = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Start");
            Assert.True(start.IsEnabled, queue.StartHint);
            Assert.Equal("ja", queue.SpokenLanguage.Code);
            Assert.True(queue.CanTranslate, queue.TranslationHint);
            Assert.True(queue.TranslateToEnglish);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task AFinishedQueueTurnsStartOffAndSaysWhichButtonRunsItAgain()
    {
        // The other half of the decision: Start is disabled once there is nothing left to run,
        // because a live button that does nothing is the Phase 4 defect this window already fixed
        // once. 'Run again' is the way back, and it is the only way.
        var (viewModel, directory) = Create();
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);

        Assert.True(viewModel.CanStart);
        Assert.False(viewModel.CanRunAgain);

        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.False(viewModel.HasWorkToDo);
        Assert.False(viewModel.CanStart);
        Assert.True(viewModel.CanRunAgain);
        Assert.Contains("'Run again'", viewModel.StartHint, StringComparison.Ordinal);

        // Pressing Start anyway — the command runs even when its button is off — runs nothing
        // and says so instead of quietly re-transcribing.
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Contains("transcribed already", viewModel.StatusMessage, StringComparison.Ordinal);

        // 'Run again' puts the row back to waiting and runs it — asked for, this time.
        await viewModel.RunAgainCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.NotEmpty(viewModel.Jobs[0].Transcript);
        Assert.Equal("Finished 1 file.", viewModel.StatusMessage);
    }

    [Fact]
    public async Task OneUnreadableFileDoesNotStopTheOthers()
    {
        var (viewModel, directory) = Create();
        var broken = Path.Combine(directory, "broken.wav");
        await File.WriteAllTextAsync(broken, "this is not a wave file at all");

        viewModel.AddFiles([broken, WriteSpeechWav(directory, "good.wav")]);
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Failed, viewModel.Jobs[0].State);
        Assert.NotNull(viewModel.Jobs[0].Error);
        Assert.Equal(JobState.Completed, viewModel.Jobs[1].State);
        Assert.NotEmpty(viewModel.Jobs[1].Transcript);
    }

    [Fact]
    public async Task TheSpeakerOptInIsOffByDefaultAndNamesTheVoicesWhenOn()
    {
        var (viewModel, directory) = Create();
        Assert.False(viewModel.LabelSpeakers);
        Assert.True(viewModel.CanLabelSpeakers);   // the fake provider has a labeller
        Assert.Null(viewModel.SpeakerHint);

        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = format.Id is "txt" or "rttm";
        }

        // Off: nothing about speakers anywhere — and exporting with RTTM ticked skips it with the
        // reason beside the button, rather than refusing the run up front or writing an empty
        // file. The finished document answers what Start could only predict.
        await viewModel.StartCommand.ExecuteAsync(null);
        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.DoesNotContain("Speaker", viewModel.Jobs[0].Transcript, StringComparison.Ordinal);

        viewModel.SelectedJob = viewModel.Jobs[0];
        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(directory, "a.txt")));
        Assert.False(File.Exists(Path.Combine(directory, "a.rttm")));
        Assert.Contains("no RTTM", viewModel.ExportNotice, StringComparison.Ordinal);

        // Run again applies the speaker opt-in to the already completed recording.
        // Both the displayed transcript and the next export should carry the names.
        viewModel.LabelSpeakers = true;
        viewModel.SpeakerCount = 2;
        Assert.False(viewModel.CanStart);
        Assert.True(viewModel.CanRunAgain);

        await viewModel.RunAgainCommand.ExecuteAsync(null);
        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.Contains("Speaker 1: ", viewModel.Jobs[0].Transcript, StringComparison.Ordinal);

        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        Assert.Contains("Speaker 1: ", await File.ReadAllTextAsync(Path.Combine(directory, "a (2).txt")), StringComparison.Ordinal);
        Assert.StartsWith("SPEAKER a 1 0.000", await File.ReadAllTextAsync(Path.Combine(directory, "a.rttm")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoadedModelStartsEvenWhenTheSelectedRowIsNotOne()
    {
        // The loaded engine is what runs, not whichever row is highlighted; a selection the engine
        // provider will not build must not be reported as "no model is installed".
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var main = new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        main.Transcribe.OutputDirectory = directory;
        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });
        main.Models.Selected = null;   // nothing highlighted: the session still holds the engine

        main.Transcribe.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        await main.Transcribe.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, main.Transcribe.Jobs[0].State);
        Assert.DoesNotContain("No model is installed", main.Transcribe.StatusMessage ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutTheDiarisationModelTheOptInIsDisabledWithAReasonAUserCanActOn()
    {
        var viewModel = new TranscribeViewModel(new EngineProvider(new LocalModelStore(TestTemp.NewDirectory("uindosill-vm")), () => true), () => new EngineSelection());

        Assert.False(viewModel.CanLabelSpeakers);
        Assert.Contains("Download Nemotron or pyannote", viewModel.SpeakerHint, StringComparison.Ordinal);
        Assert.Contains("Models", viewModel.SpeakerHint, StringComparison.Ordinal);
        Assert.Contains("Only pyannote requires a Hugging Face account", viewModel.SpeakerHint, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutTheSpeechDetectionModelTheOptInIsDisabledWithAReasonAUserCanActOn()
    {
        // The third opt-in on the first two's terms — and with one reason rather than two, because
        // the detector runs in this process: a missing Python is not its problem and a hint that
        // mentioned one would send somebody to repair a thing that is not broken.
        var viewModel = new TranscribeViewModel(new EngineProvider(new LocalModelStore(TestTemp.NewDirectory("uindosill-vm")), () => false), () => new EngineSelection());

        Assert.False(viewModel.CanUseNeuralSpeechDetection);
        Assert.Contains("Download the speech detection model", viewModel.SpeechDetectionHint, StringComparison.Ordinal);
        Assert.Contains("Models", viewModel.SpeechDetectionHint, StringComparison.Ordinal);
        Assert.DoesNotContain("Python", viewModel.SpeechDetectionHint, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallingTheSpeechDetectionModelIsWhatTurnsTheOptInOnAndFixedWindowsAreSaidToMakeItInert()
    {
        // A file of the right name is enough here: nothing loads it until Start, and what is under
        // test is the wiring between the store and the checkbox — and the one case where the box is
        // live but inert, which the hint names instead of leaving a ticked box that changes nothing.
        var directory = TestTemp.NewDirectory("uindosill-vad");
        var store = new LocalModelStore(directory);
        var model = Assert.Single(ModelCatalog.Default.VoiceActivityModels);

        var before = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        Assert.False(before.CanUseNeuralSpeechDetection);
        Assert.False(before.UseNeuralSpeechDetection);

        File.WriteAllText(store.PathFor(model), "not really a graph");

        // Ticked, not merely enabled: on is the default whenever the model is there.
        var after = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        Assert.True(after.CanUseNeuralSpeechDetection);
        Assert.True(after.UseNeuralSpeechDetection);
        Assert.Null(after.SpeechDetectionHint);

        after.UseFixedWindows = true;
        Assert.Contains("Fixed windows bypass speech detection", after.SpeechDetectionHint, StringComparison.Ordinal);

        after.UseFixedWindows = false;
        Assert.Null(after.SpeechDetectionHint);
    }

    [Fact]
    public void TheDetectorIsOnByDefaultWhenItsModelIsThereAndAnAnswerAgainstItSurvivesTheModelComingAndGoing()
    {
        // The box follows the model — off with nothing behind it, on the moment the model arrives
        // from the Models tab — because on is the default; and an answer the user gave is theirs:
        // untick it, remove the model, install it again, and it comes back unticked rather than
        // reset to the default. The same in the other direction, because the answer is a choice
        // and not a ratchet.
        var directory = TestTemp.NewDirectory("uindosill-vad");
        var store = new LocalModelStore(directory);
        var model = Assert.Single(ModelCatalog.Default.VoiceActivityModels);
        var path = store.PathFor(model);

        var viewModel = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        Assert.False(viewModel.UseNeuralSpeechDetection);

        File.WriteAllText(path, "not really a graph");
        viewModel.RefreshSpeechDetectionAvailability();
        Assert.True(viewModel.UseNeuralSpeechDetection);

        viewModel.UseNeuralSpeechDetection = false;
        File.Delete(path);
        viewModel.RefreshSpeechDetectionAvailability();
        Assert.False(viewModel.UseNeuralSpeechDetection);

        File.WriteAllText(path, "not really a graph");
        viewModel.RefreshSpeechDetectionAvailability();
        Assert.False(viewModel.UseNeuralSpeechDetection);

        viewModel.UseNeuralSpeechDetection = true;
        File.Delete(path);
        viewModel.RefreshSpeechDetectionAvailability();
        Assert.False(viewModel.UseNeuralSpeechDetection);

        File.WriteAllText(path, "not really a graph");
        viewModel.RefreshSpeechDetectionAvailability();
        Assert.True(viewModel.UseNeuralSpeechDetection);
    }

    [Fact]
    public async Task TickingNeuralDetectionHandsTheEngineOneDetectorForTheBatchAndAStreamPerFile()
    {
        // The window's half of the detector contract: one detector per batch, created only when the
        // box is ticked and fixed windows are off, disposed with the batch — and the engine opens a
        // stream on it per file, at the file's rate, and closes each.
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var provider = new FakeEngineProvider();
        var main = new MainWindowViewModel(
            provider, new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var viewModel = main.Transcribe;
        viewModel.OutputDirectory = directory;
        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });

        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav"), WriteSpeechWav(directory, "b.wav", sampleRate: 24_000)]);

        // Ticked under fixed windows: no detector is loaded, because none would decide anything.
        viewModel.UseNeuralSpeechDetection = true;
        viewModel.UseFixedWindows = true;
        viewModel.MaxSegmentSeconds = 5;
        await viewModel.StartCommand.ExecuteAsync(null);
        Assert.Null(provider.LastSpeechDetector);

        // Ticked with detection on: one detector, two streams, both closed, the detector disposed
        // with the batch.
        viewModel.UseFixedWindows = false;
        await viewModel.RunAgainCommand.ExecuteAsync(null);

        var detector = provider.LastSpeechDetector;
        Assert.NotNull(detector);
        Assert.Equal([16_000, 24_000], detector.OpenedRates);
        Assert.Equal(2, detector.Closed);
        Assert.True(detector.Disposed);
        Assert.All(viewModel.Jobs, job => Assert.Equal(JobState.Completed, job.State));
    }

    [Fact]
    public void InstallingTheDiarisationModelIsWhatTurnsTheOptInOn()
    {
        // The provider asks about the file on disk rather than about the build, so the checkbox and
        // the rttm format come alive when the download finishes rather than at the next release.
        // A file of the right name is enough here: nothing loads it, and what is under test is the
        // wiring between the model store and the window.
        var directory = TestTemp.NewDirectory("uindosill-diar");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.DiarisationModels.Single(model => model.Engine == "pyannote");

        var before = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        Assert.False(before.CanLabelSpeakers);
        Assert.DoesNotContain(before.Formats, f => f.Id == "rttm");

        TestInstalls.FakeInstall(store, model);

        var after = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        Assert.True(after.CanLabelSpeakers);
        Assert.Null(after.SpeakerHint);
        Assert.Contains(after.Formats, f => f.Id == "rttm");
    }

    [Fact]
    public async Task TheInterpreterHintAppliesToPyannoteAndNemotronReportsItsNativeBackendConflict()
    {
        // The resolver knows what it looked for — two bundle directories, or an override that
        // points at nothing — and until 2026-08-22 the window threw that away and said "reinstall",
        // which is the wrong advice when UINDOSILL_PYTHON names a path that does not exist.
        var directory = TestTemp.NewDirectory("uindosill-diar");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.DiarisationModels.Single(model => model.Engine == "pyannote");
        TestInstalls.FakeInstall(store, model);

        string? preferred = null;
        var provider = new EngineProvider(
            store,
            () => (false, "UINDOSILL_PYTHON points at C:\\nowhere\\python.exe, which is neither a file nor a directory holding one."),
            () => preferred,
            nemotronBackend: () => ComputeBackend.Vulkan);
        var asrPath = Path.Combine(directory, "transcription.gguf");
        File.WriteAllText(asrPath, "not a real checkpoint");
        var viewModel = new TranscribeViewModel(provider, () => new EngineSelection
        {
            ModelPath = asrPath,
            Backend = ComputeBackend.Cuda,
        });

        Assert.False(viewModel.CanLabelSpeakers);
        Assert.Contains("points at", viewModel.SpeakerHint, StringComparison.Ordinal);
        Assert.DoesNotContain("reinstalling", viewModel.SpeakerHint, StringComparison.Ordinal);

        var nemotron = ModelCatalog.Default.DiarisationModels.Single(
            model => model.Engine == NemotronSpeakerLabeller.EngineId);
        TestInstalls.FakeInstall(store, nemotron);
        preferred = nemotron.Id;
        viewModel.RefreshSpeakerAvailability();

        Assert.True(viewModel.CanLabelSpeakers);
        Assert.Null(viewModel.SpeakerHint);
        Assert.Null(provider.DiarisationModelDirectory);
        Assert.False(provider.SupportsDiariserBatchSize);
        Assert.Equal(nemotron.Id, provider.SpeakerLimits?.Name);
        Assert.Equal(8, provider.SpeakerLimits?.MaxSpeakers);
        Assert.False(provider.SpeakerLimits?.SupportsFixedSpeakerCount);
        await using var labeller = Assert.IsType<NemotronSpeakerLabeller>(provider.CreateSpeakerLabeller());

        viewModel.LabelSpeakers = true;
        viewModel.SpeakerCount = 9;
        Assert.Contains("8", viewModel.SpeakerCountHint, StringComparison.Ordinal);
        viewModel.SpeakerCount = 3;
        Assert.Contains("folded down to 3", viewModel.SpeakerCountHint, StringComparison.Ordinal);
        viewModel.AddFiles([WriteSpeechWav(directory, "speaker-conflict.wav")]);
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Contains("Vulkan", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CUDA", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CPU", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(Assert.Single(viewModel.Jobs).Document);
    }

    [Fact]
    public void TheOptInComesAliveWithoutReopeningTheWindow()
    {
        // The view model is constructed once for the life of the window, so a snapshot taken in its
        // constructor is a hint that reads "install it from the Models tab" for the rest of the
        // session after the user has done exactly that. Asserted on one instance across the change,
        // not on two instances either side of it.
        var directory = TestTemp.NewDirectory("uindosill-diar");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.DiarisationModels.Single(model => model.Engine == "pyannote");
        var viewModel = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());

        var notified = new List<string?>();
        viewModel.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.False(viewModel.CanLabelSpeakers);
        TestInstalls.FakeInstall(store, model);
        viewModel.RefreshSpeakerAvailability();

        Assert.True(viewModel.CanLabelSpeakers);
        Assert.Null(viewModel.SpeakerHint);
        Assert.Contains(viewModel.Formats, f => f.Id == "rttm");
        Assert.Contains(nameof(TranscribeViewModel.CanLabelSpeakers), notified);
        Assert.Contains(nameof(TranscribeViewModel.SpeakerHint), notified);
    }

    [Fact]
    public void RemovingTheDiariserTurnsTheOptInOffRatherThanLeavingItTicked()
    {
        // The Models tab will remove the diariser — only the *loaded* transcription engine is
        // protected there. A checkbox left ticked with nothing behind it produces a transcript with
        // no names and a zero-byte .rttm, reported as "Finished": exactly the silent failure the
        // command line refuses.
        var directory = TestTemp.NewDirectory("uindosill-diar");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.DiarisationModels.Single(model => model.Engine == "pyannote");
        TestInstalls.FakeInstall(store, model);

        var viewModel = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        viewModel.LabelSpeakers = true;
        Assert.Contains(viewModel.Formats, f => f.Id == "rttm");

        Assert.True(store.Remove(model));
        viewModel.RefreshSpeakerAvailability();

        Assert.False(viewModel.CanLabelSpeakers);
        Assert.False(viewModel.LabelSpeakers);
        Assert.DoesNotContain(viewModel.Formats, f => f.Id == "rttm");
        Assert.NotNull(viewModel.SpeakerHint);
    }

    [AvaloniaFact]
    public void TheModelsTabTellsTheTranscribeTabWhenTheDiariserArrives()
    {
        var directory = TestTemp.NewDirectory("uindosill-app");
        var store = new LocalModelStore(directory);
        var settings = new AppSettingsStore(Path.Combine(directory, "settings.json"));
        Assert.True(settings.Save(new AppSettings { DiarisationProvider = "webgpu", DiarisationBatchSize = 16 }));
        var pyannote = ModelCatalog.Default.DiarisationModels.Single(model => model.Engine == "pyannote");
        TestInstalls.FakeInstall(store, pyannote);
        var provider = new EngineProvider(
            store, () => (false, "No Python in this fixture."),
            () => settings.Load().DiarisationModelId,
            () => (settings.Load().DiarisationProvider, settings.Load().DiarisationBatchSize),
            () => settings.Load().NemotronBackend);
        var graphPreparations = 0;
        MainWindowViewModel MakeViewModel() => new(
            provider, store, settings: settings,
            backendsOnDisk: () => [ComputeBackend.Cpu, ComputeBackend.Vulkan],
            player: new FakeMediaPlayer(),
            answerEngines: new FakeAnswerEngineProvider(),
            graphExporter: () =>
            {
                graphPreparations++;
                throw new InvalidOperationException("Nemotron should never prepare speaker graphs.");
            });
        var main = MakeViewModel();
        var diariser = main.Models.Models.Single(m => m.Descriptor.Engine == NemotronSpeakerLabeller.EngineId);
        var sidecar = main.Models.Models.Single(m => m.Id == pyannote.Id);

        var notified = false;
        main.Transcribe.PropertyChanged += (_, e) =>
            notified |= e.PropertyName == nameof(TranscribeViewModel.CanLabelSpeakers);

        Assert.False(main.Transcribe.CanLabelSpeakers);
        Assert.False(diariser.IsInstalled);

        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            window.FindControl<RadioButton>("TabModels")!.IsChecked = true;
            main.Models.Selected = diariser;
            window.UpdateLayout();
            var download = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Download"));
            Assert.True(download.IsEffectivelyEnabled);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsVisible && text.Text == diariser.Descriptor.License);
            Assert.Equal("OpenMDW-1.1", diariser.Descriptor.License);

            TestInstalls.FakeInstall(store, diariser.Descriptor);
            main.Models.Refresh();
            window.UpdateLayout();
            Assert.True(notified, "the Transcribe tab was never told the diariser arrived");
            Assert.True(diariser.IsInstalled);
            Assert.False(diariser.IsActiveDiariser);
            Assert.False(download.IsEffectivelyEnabled);
            var useForSpeakers = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Use this one for speakers"));
            Assert.True(useForSpeakers.IsEffectivelyEnabled);
            useForSpeakers.Command!.Execute(useForSpeakers.CommandParameter);
            Assert.True(diariser.IsActiveDiariser);
            Assert.Equal(diariser.Id, settings.Load().DiarisationModelId);
            Assert.True(main.Transcribe.CanLabelSpeakers);
            Assert.Contains(main.Transcribe.Formats, format => format.Id == "rttm");

            window.FindControl<RadioButton>("TabSettings")!.IsChecked = true;
            window.FindControl<RadioButton>("SettingsAdvanced")!.IsChecked = true;
            window.UpdateLayout();
            var picker = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(),
                control => control.Name == "NemotronProviderPicker" && control.IsVisible);
            Assert.True(picker.IsEffectivelyEnabled);
            Assert.Equal(new[] { null, "cpu", "vulkan" },
                picker.Items.Cast<DiarisationProviderChoice>().Select(row => row.Provider));
            Assert.False(window.FindControl<StackPanel>("DiarisationBatchSettings")!.IsVisible);
            picker.SelectedItem = main.NemotronProviders.Single(row => row.Provider == "vulkan");
            Assert.Equal(ComputeBackend.Vulkan, settings.Load().NemotronBackend);
            Assert.Equal("webgpu", settings.Load().DiarisationProvider);
            Assert.Equal(16, settings.Load().DiarisationBatchSize);
            Assert.Equal(0, graphPreparations);

            // Blocking the atomic-write temporary path simulates a rejected save without
            // changing ACLs or touching the user's configuration.
            var blockedTemporaryPath = Directory.CreateDirectory(settings.Path + ".tmp");
            var cpuChoice = main.NemotronProviders.Single(row => row.Provider == "cpu");
            picker.SelectedItem = cpuChoice;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(ComputeBackend.Vulkan, settings.Load().NemotronBackend);
            Assert.Equal("vulkan", main.SelectedNemotronProvider.Provider);
            Assert.Equal("vulkan", Assert.IsType<DiarisationProviderChoice>(picker.SelectedItem).Provider);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.IsEffectivelyVisible && text.Text?.Contains("Could not save the Nemotron backend",
                    StringComparison.Ordinal) == true);
            blockedTemporaryPath.Delete();

            picker.SelectedItem = cpuChoice;
            Assert.Equal(ComputeBackend.Cpu, settings.Load().NemotronBackend);
            Assert.Null(main.NemotronBackendMessage);
            picker.SelectedItem = main.NemotronProviders.Single(row => row.Provider == "vulkan");

            main.Models.UseForSpeakersCommand.Execute(sidecar);
            Assert.False(picker.IsVisible);
            Assert.Equal("webgpu", main.SelectedDiarisationProvider.Provider);
            main.Models.UseForSpeakersCommand.Execute(diariser);
            Assert.True(picker.IsVisible);
            Assert.Equal("vulkan", Assert.IsType<DiarisationProviderChoice>(picker.SelectedItem).Provider);

            // Removing the chosen model falls back to the installed Pyannote row. The choices
            // for both engines survive, and the native opt-in cannot remain ticked without Python.
            main.Transcribe.LabelSpeakers = true;
            Assert.True(store.Remove(diariser.Descriptor));
            main.Models.Refresh();
            window.UpdateLayout();
            Assert.False(diariser.IsActiveDiariser);
            Assert.True(sidecar.IsActiveDiariser);
            Assert.False(main.Transcribe.CanLabelSpeakers);
            Assert.False(main.Transcribe.LabelSpeakers);
            Assert.Contains("No Python", main.Transcribe.SpeakerHint, StringComparison.Ordinal);
            Assert.True(window.FindControl<StackPanel>("DiarisationBatchSettings")!.IsVisible);
            Assert.False(picker.IsVisible);
            var pyannotePicker = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(),
                control => control.Name == "DiarisationProviderPicker" && control.IsVisible);
            Assert.Equal("webgpu", Assert.IsType<DiarisationProviderChoice>(pyannotePicker.SelectedItem).Provider);
            Assert.Equal(ComputeBackend.Vulkan, settings.Load().NemotronBackend);

            TestInstalls.FakeInstall(store, diariser.Descriptor);
            main.Models.Refresh();
            window.UpdateLayout();
            Assert.True(diariser.IsActiveDiariser);
            Assert.True(main.Transcribe.CanLabelSpeakers);
            Assert.True(picker.IsVisible);
            Assert.Equal("vulkan", Assert.IsType<DiarisationProviderChoice>(picker.SelectedItem).Provider);
        }
        finally
        {
            window.Close();
        }

        var savedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(settings.Path, savedAt);
        var reopened = new MainWindow { DataContext = MakeViewModel() };
        reopened.Show();
        try
        {
            reopened.FindControl<RadioButton>("TabSettings")!.IsChecked = true;
            reopened.FindControl<RadioButton>("SettingsAdvanced")!.IsChecked = true;
            reopened.UpdateLayout();
            var picker = reopened.FindControl<ComboBox>("NemotronProviderPicker")!;
            Assert.Equal("vulkan", Assert.IsType<DiarisationProviderChoice>(picker.SelectedItem).Provider);
            Assert.Equal(savedAt, File.GetLastWriteTimeUtc(settings.Path));
        }
        finally
        {
            reopened.Close();
        }
    }

    [Fact]
    public async Task SelectingNoFormatStopsExportRatherThanTheRun()
    {
        // Formats are the Export button's question now, so a bare queue runs fine — the
        // transcript on screen needs no format — and it is Export that goes dark, with the
        // reason beside it.
        var directory = TestTemp.NewDirectory("uindosill-vm");
        var provider = new FakeEngineProvider();
        await using var session = new ModelSession(provider);
        var selection = new EngineSelection { Model = ModelCatalog.Default.Recommended };
        var exporterCalls = 0;
        var viewModel = new TranscribeViewModel(provider, () => selection, session,
            writeTranscript: (_, _, _) =>
            {
                exporterCalls++;
                return Task.FromResult<IReadOnlyList<string>>([]);
            })
        {
            OutputDirectory = directory,
        };
        await session.LoadAsync(selection);
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);

        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = false;
        }

        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.NotEmpty(viewModel.Jobs[0].Transcript);

        viewModel.SelectedJob = viewModel.Jobs[0];
        Assert.False(viewModel.CanExportFiles);
        Assert.Contains("at least one output format", viewModel.ExportNotice, StringComparison.Ordinal);

        // The command guards itself too — a live keyboard shortcut is a button of its own.
        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        Assert.Equal(0, exporterCalls);
        Assert.Equal(Path.Combine(directory, "a.wav"), Assert.Single(Directory.EnumerateFiles(directory)));
    }

    [Fact]
    public async Task SilentFileProducesAWarningTheUserCanActOn()
    {
        var (viewModel, directory) = Create();
        var path = Path.Combine(directory, "silent.wav");
        WavWriter.WriteFile(path, new float[16_000 * 3], 16_000);

        viewModel.AddFiles([path]);
        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.Contains("digitally silent", viewModel.Jobs[0].Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void LateProgressDoesNotResurrectAFinishedJob()
    {
        var job = new JobViewModel("/tmp/a.wav");
        job.Complete(new JobResult
        {
            Job = new Parakeet.Core.Jobs.TranscriptionJob { InputPath = "/tmp/a.wav" },
            State = JobState.Completed,
        });

        job.Apply(new Parakeet.Core.Transcription.TranscriptionProgress
        {
            Stage = Parakeet.Core.Transcription.TranscriptionStage.Decoding,
            Processed = TimeSpan.FromSeconds(3),
        });

        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal("Done", job.Status);
    }

    [Fact]
    public void TheOnlyFormatTickedByDefaultIsSubtitles()
    {
        // SRT alone since 2026-08-23 — it was txt and srt. One default tick makes the Export
        // page's first press write one predictable file; anything more is asked for by ticking.
        var (viewModel, _) = Create();
        var selected = viewModel.Formats.Where(f => f.IsSelected).Select(f => f.Id).ToList();

        Assert.Equal(["srt"], selected);
    }
}

internal sealed class ObservedTranscriptionEngine(FakeEngineOptions? options = null) : ITranscriptionEngine
{
    private readonly FakeTranscriptionEngine _inner = new(options);

    public Func<CancellationToken, Task>? BeforeLoadAsync { get; init; }

    public Func<CancellationToken, Task>? AfterFirstSegmentAsync { get; init; }

    public bool IsDisposed { get; private set; }

    public EngineCapabilities Capabilities => _inner.Capabilities;

    public async ValueTask LoadAsync(CancellationToken ct = default)
    {
        if (BeforeLoadAsync is { } wait)
        {
            await wait(ct);
        }
        await _inner.LoadAsync(ct);
    }

    public async IAsyncEnumerable<TranscriptSegment> TranscribeAsync(
        IAudioSource audio, TranscriptionOptions options, IProgress<TranscriptionProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var first = true;
        await foreach (var segment in _inner.TranscribeAsync(audio, options, progress, ct))
        {
            yield return segment;
            if (first && AfterFirstSegmentAsync is { } wait)
            {
                first = false;
                await wait(ct);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync();
        IsDisposed = true;
    }
}

public class ModelsViewModelTests
{
    /// <summary>
    /// A catalogue with one unpinned entry. The shipped catalogue no longer has one — every entry
    /// is pinned against the repository's LFS digests — but the behaviour when an entry lacks a
    /// digest still has to hold, because that is the state of any entry somebody adds later.
    /// Sourcing these tests from the shipped data made them assert a fact about the data rather
    /// than the behaviour, and pinning the catalogue would have broken them for the wrong reason.
    /// </summary>
    private static ModelCatalog UnpinnedCatalogue() => ModelCatalog.Parse("""
        {
          "schema": 1,
          "models": [
            {
              "id": "test-unpinned",
              "family": "parakeet-tdt-0.6b-v3",
              "displayName": "Unpinned test entry",
              "quantisation": "q8_0",
              "fileName": "test-unpinned.gguf",
              "url": "https://example.invalid/test-unpinned.gguf",
              "sizeBytes": null,
              "sha256": null,
              "verified": false,
              "license": "CC-BY-4.0",
              "attributionId": "cohere-transcribe-2.0",
              "languages": ["en"]
            }
          ]
        }
        """);

    [Fact]
    public void UnverifiedEntriesAreLabelledAsSuch()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), UnpinnedCatalogue());

        var model = viewModel.Models.First(m => !m.Descriptor.Verified);

        // Asserted on the meaning rather than on one word. This looked for the literal "Unverified"
        // until the provenance lines were rewritten for the people who read them — "Unverified:
        // file name, size and digest were never checked against the repository" is a sentence for
        // whoever maintains the catalogue, not for somebody deciding whether to press Download.
        // A test that pins the vocabulary makes the text hard to improve without making it any
        // harder to ship a line that says nothing.
        Assert.False(model.ProvenanceIsVerified);
        Assert.True(model.NeedsUnverifiedOptIn);

        // It still has to *say* so, in whatever words: silence here would let an unchecked entry
        // look exactly like a checked one.
        Assert.Contains("Neither the source nor the download checksum can be verified", model.Provenance, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(
            new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default)
                .Models.First(m => m.ProvenanceIsVerified).Provenance,
            model.Provenance);
    }

    [Fact]
    public async Task DownloadIsRefusedWithoutTheUnverifiedOptIn()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), UnpinnedCatalogue())
        {
            AllowUnverified = false,
        };

        viewModel.Selected = viewModel.Models.First(m => m.NeedsUnverifiedOptIn);
        await viewModel.DownloadCommand.ExecuteAsync(null);

        Assert.NotNull(viewModel.StatusMessage);
        Assert.Contains("cannot", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        // A refusal that does not say how to proceed is a dead end, and this one has a way out.
        Assert.Contains("tick", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(viewModel.Selected!.IsInstalled);
    }

    [Fact]
    public void OnlyAFullyCheckedEntryCountsAsVerifiedProvenance()
    {
        // The view painted all four provenance lines in the warning colour, so "digest pinned" —
        // the one reassuring case — was drawn as a problem. The colour now follows this flag, and
        // it must be true for the checked case only: the other three each name something that was
        // never verified, and an unpinned entry saying "cannot be verified" in green would be the
        // same defect pointing the other way.
        var directory = TestTemp.NewDirectory("uindosill-models");
        var unpinned = new ModelsViewModel(new LocalModelStore(directory), UnpinnedCatalogue());

        var unchecked_ = unpinned.Models.First(m => !m.Descriptor.Verified);
        Assert.False(unchecked_.ProvenanceIsVerified);

        // On the shipped catalogue the property still has to track the descriptor exactly. The
        // negative case is the constructed catalogue above, which is where it belongs — a flag
        // exercised only by whatever the shipped manifest happens to contain stops being exercised
        // the moment the manifest changes.
        var shipped = new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default);
        Assert.All(shipped.Models, model => Assert.Equal(model.Descriptor.Verified, model.ProvenanceIsVerified));

        // The text has to distinguish the two states without this test dictating which words do
        // it: a *checked* entry must not be handed the sentence an unchecked one gets. Every
        // shipped entry is checked now, so this covers all of them rather than a subset.
        Assert.All(
            shipped.Models.Where(m => m.ProvenanceIsVerified),
            model => Assert.NotEqual(unchecked_.Provenance, model.Provenance));
    }

    [Fact]
    public void ShippedEntriesAreAllPinnedAndSaySo()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default);

        // "and say so" is the half worth testing, so it is tested as a property of the pair of
        // states rather than as a search for the phrase "digest pinned". These lines are read by
        // people deciding whether to download a gigabyte, so they get rewritten; a test that
        // spells the wording makes rewriting them look like a regression.
        //
        // **No entry is exempt, and the exemption that sat here for one day is gone.**
        // `pyannote/speaker-diarization-community-1` is gated, and an unauthenticated reader sees
        // its file sizes but not its LFS object ids — so for a day it shipped honestly unpinned,
        // demanding the unverified opt-in rather than carrying a digest nobody checked. Accepting
        // the agreement makes the ids readable and the entry is pinned from them, so every shipped
        // entry is back to being checked and none of them asks for the opt-in.
        Assert.NotEmpty(viewModel.Models);
        Assert.All(viewModel.Models, model =>
        {
            Assert.False(model.NeedsUnverifiedOptIn);
            Assert.True(model.ProvenanceIsVerified);
            Assert.NotEmpty(model.Provenance);
        });

        // Sizes are pinned alongside the digests, and that matters independently: a truncated
        // download fails on the byte count before a digest is ever computed.
        Assert.All(viewModel.Models, model => Assert.All(model.Descriptor.Files, file => Assert.True(file.SizeBytes > 0)));
    }

    [Fact]
    public void DownloadIsOfferedOnlyForModelsThatAreNotAlreadyHere()
    {
        // The button bound to IsBusy alone, so an installed model still offered Download — a
        // 1.34 GiB re-fetch of a file the store already had, next to a Remove button that was
        // correctly disabled on the opposite condition. Asserting on CanDownload, which is what
        // the binding and the command guard both read.
        var directory = TestTemp.NewDirectory("uindosill-models");
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default);
        var model = viewModel.Models.First();

        Assert.False(model.IsInstalled);
        Assert.True(model.CanDownload);

        model.IsInstalled = true;
        Assert.False(model.CanDownload);

        // Removing it puts the offer back, which is the only route from installed to downloadable.
        model.IsInstalled = false;
        Assert.True(model.CanDownload);

        // And a download in flight still suppresses it, as it did before.
        model.IsBusy = true;
        Assert.False(model.CanDownload);
    }

    [Fact]
    public async Task DownloadingAnInstalledModelDoesNothing()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var installerAttempts = 0;
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default,
            installerFactory: () =>
            {
                installerAttempts++;
                throw new InvalidOperationException("Unexpected installer creation for an installed model.");
            });

        viewModel.Selected = viewModel.Models.First();
        viewModel.Selected.IsInstalled = true;

        await viewModel.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(0, installerAttempts);
        Assert.Null(viewModel.StatusMessage);
        Assert.False(viewModel.Selected.IsBusy);
    }

    [Fact]
    public async Task TheSessionNamesWhatIsLoadedAndTheBackendItActuallyGot()
    {
        // The window could not say which model was loaded because nothing stayed loaded: the engine
        // was created and disposed inside one Start. This asserts the session answers it, and that
        // it reports the backend the engine came back with rather than the one that was asked for.
        var session = new ModelSession(new FakeEngineProvider());
        var descriptor = ModelCatalog.Default.Models[0];

        Assert.False(session.IsLoaded);
        Assert.Null(session.LoadedBackend);

        await session.LoadAsync(new EngineSelection { Backend = ComputeBackend.Cuda, Model = descriptor });

        Assert.True(session.IsLoaded);
        Assert.NotNull(session.Engine);
        Assert.Equal(descriptor.Id, session.Model?.Id);
        Assert.Equal(ComputeBackend.Cuda, session.RequestedBackend);

        // The fake engine reports CPU whatever it is handed, which is exactly the fallback shape
        // the summary has to be able to show: asked for one backend, given another.
        Assert.Equal(ComputeBackend.Cpu, session.LoadedBackend);

        await session.UnloadAsync();

        Assert.False(session.IsLoaded);
        Assert.Null(session.Engine);
        Assert.Null(session.Model);
        Assert.Null(session.LoadedBackend);
    }

    [Fact]
    public async Task TheModelsTabReportsTheLoadedModelAndFlagsAFallback()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var session = new ModelSession(new FakeEngineProvider());
        var viewModel = new ModelsViewModel(
            new LocalModelStore(directory),
            ModelCatalog.Default,
            session: session,
            backend: () => ComputeBackend.Cuda);

        Assert.Contains("Transcription loads a speech model automatically", viewModel.LoadedSummary, StringComparison.Ordinal);
        Assert.False(viewModel.CanUnload);

        // Loading is offered only for a model that is actually on disk.
        viewModel.Selected = viewModel.Models[0];
        Assert.False(viewModel.CanLoad);

        viewModel.Selected.IsInstalled = true;
        Assert.True(viewModel.CanLoad);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsLoaded);
        Assert.True(viewModel.CanUnload);
        Assert.True(viewModel.Models[0].IsLoaded);
        Assert.Contains("Loaded:", viewModel.LoadedSummary, StringComparison.Ordinal);
        Assert.Contains("cpu", viewModel.LoadedSummary, StringComparison.Ordinal);

        // Asked for cuda, given cpu — the summary has to say so rather than repeat the request.
        Assert.Contains("fell back", viewModel.LoadedSummary, StringComparison.Ordinal);

        // The backend cannot change after a load, and the note says that rather than the UI
        // offering a control that quietly does nothing.
        Assert.Contains("Restart Uindosill to change the backend", viewModel.BackendNote, StringComparison.Ordinal);

        await viewModel.UnloadCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsLoaded);
        Assert.False(viewModel.Models[0].IsLoaded);
        Assert.Contains("Transcription loads a speech model automatically", viewModel.LoadedSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAndUnloadAreShutOffWhileATranscriptionIsRunning()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var session = new ModelSession(new FakeEngineProvider());
        var viewModel = new ModelsViewModel(
            new LocalModelStore(directory), ModelCatalog.Default, session: session);

        viewModel.Selected = viewModel.Models[0];
        viewModel.Selected.IsInstalled = true;
        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.True(viewModel.CanUnload);

        // The running batch is holding the engine an unload would dispose.
        viewModel.IsTranscribing = true;

        Assert.False(viewModel.CanUnload);
        Assert.False(viewModel.CanLoad);

        viewModel.IsTranscribing = false;
        Assert.True(viewModel.CanUnload);
    }

    [Fact]
    public async Task ALoadedModelCannotBeRemovedFromUnderTheEngine()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var session = new ModelSession(new FakeEngineProvider());
        var viewModel = new ModelsViewModel(
            new LocalModelStore(directory), ModelCatalog.Default, session: session);

        viewModel.Selected = viewModel.Models[0];
        viewModel.Selected.IsInstalled = true;
        await viewModel.LoadCommand.ExecuteAsync(null);

        viewModel.RemoveCommand.Execute(null);

        Assert.Contains("Unload it first", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.True(viewModel.Models[0].IsInstalled);
    }

    [Fact]
    public void AttributionIsAvailableForDisplayNextToTheModels()
    {
        var directory = TestTemp.NewDirectory("uindosill-models");
        var viewModel = new ModelsViewModel(new LocalModelStore(directory), ModelCatalog.Default);

        Assert.Contains("Cohere", viewModel.Attribution, StringComparison.Ordinal);
    }
}


/// <summary>Shared test fakery for putting a model on disk.</summary>
internal static class TestInstalls
{
    /// <summary>
    /// Puts stand-in bytes where a descriptor's weights would be, for either shape of entry.
    /// </summary>
    /// <remarks>
    /// <see cref="LocalModelStore.IsInstalled"/> checks every file declared by the descriptor.
    /// Create each destination directory so nested files satisfy the same check.
    /// </remarks>
    public static void FakeInstall(LocalModelStore store, ModelDescriptor model)
    {
        foreach (var file in model.Files)
        {
            var path = store.PathFor(model, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "not really a graph");
        }
    }

}
