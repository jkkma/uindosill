using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

/// <summary>
/// Regressions from the desktop audit: getters were current while the bound controls stayed stale.
/// These show the real window on Avalonia's headless host; no model inference or network is needed.
/// </summary>
public class AuditUiRegressionTests
{
    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SelectingFinishedRecordingsUpdatesThePaneControlsAndTheirContents(bool tidied, bool translated)
    {
        var main = NewMain(out var directory);
        var plain = CompletedRecording(Path.Combine(directory, "plain.wav"));
        var alternate = CompletedRecording(Path.Combine(directory, "alternate.wav"), tidied, translated);
        main.Transcribe.Jobs.Add(plain);
        main.Transcribe.Jobs.Add(alternate);
        main.Transcribe.SelectedJob = plain;

        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            var switcher = window.FindControl<Border>("TranscriptPaneSwitcher")!;
            var tidyPill = window.FindControl<RadioButton>("PaneTidied")!;
            var englishPill = window.FindControl<RadioButton>("PaneEnglish")!;
            var lines = window.FindControl<ItemsControl>("TranscriptLines")!;
            Settle(window);

            Assert.False(switcher.IsVisible);
            Assert.False(tidyPill.IsVisible);
            Assert.False(englishPill.IsVisible);
            Assert.Same(plain.Lines, lines.ItemsSource);

            // The window is already bound to a plain recording. Rebinding the whole window would
            // hide the regression: each getter already returned the correct value in the audit.
            main.Transcribe.SelectedJob = alternate;
            Settle(window);

            Assert.True(switcher.IsVisible);
            Assert.Equal(tidied, tidyPill.IsVisible);
            Assert.Equal(translated, englishPill.IsVisible);

            if (translated)
            {
                englishPill.IsChecked = true;
                Settle(window);
                Assert.Same(alternate.TranslatedLines, lines.ItemsSource);
            }

            if (tidied)
            {
                tidyPill.IsChecked = true;
                Settle(window);
                Assert.Same(alternate.TidiedLines, lines.ItemsSource);
            }

            main.Transcribe.SelectedJob = plain;
            Settle(window);
            Assert.False(switcher.IsVisible);
            Assert.False(tidyPill.IsVisible);
            Assert.False(englishPill.IsVisible);
            Assert.Same(plain.Lines, lines.ItemsSource);

            // The chosen pane is preserved, but a plain recording falls back to its spoken text.
            main.Transcribe.SelectedJob = alternate;
            Settle(window);
            Assert.True(switcher.IsVisible);
            Assert.Same(tidied ? alternate.TidiedLines : alternate.TranslatedLines, lines.ItemsSource);

            main.Transcribe.SelectedJob = null;
            Settle(window);
            Assert.False(switcher.IsVisible);
            Assert.False(tidyPill.IsVisible);
            Assert.False(englishPill.IsVisible);
            Assert.Null(lines.ItemsSource);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("single")]
    [InlineData("all")]
    [InlineData("external")]
    public void TheRemoveAllButtonFollowsInstallationAndEveryRemovalRoute(string removal)
    {
        var main = NewMain(out var directory);
        main.SelectedTab = 1;
        var model = main.Models.SelectedDescriptor!;
        var store = new LocalModelStore(directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            var button = window.FindControl<Button>("RemoveAllModels")!;
            Settle(window);
            AssertRemoveState(main.Models, button, expected: false);

            var commandChanges = 0;
            var properties = new List<string?>();
            main.Models.RemoveAllCommand.CanExecuteChanged += (_, _) => commandChanges++;
            main.Models.PropertyChanged += (_, e) => properties.Add(e.PropertyName);

            Install(directory, model);
            main.Models.Refresh();
            Settle(window);

            AssertRemoveState(main.Models, button, expected: true);
            Assert.True(commandChanges > 0);
            Assert.Contains(nameof(ModelsViewModel.CanRemoveAll), properties);

            commandChanges = 0;
            properties.Clear();
            switch (removal)
            {
                case "single":
                    main.Models.RemoveCommand.Execute(null);
                    break;
                case "all":
                    main.Models.RemoveAllCommand.Execute(null);
                    break;
                default:
                    Assert.True(store.Remove(model));
                    main.Models.Refresh();
                    break;
            }

            Settle(window);
            Assert.False(store.IsInstalled(model));
            AssertRemoveState(main.Models, button, expected: false);
            Assert.True(commandChanges > 0);
            Assert.Contains(nameof(ModelsViewModel.CanRemoveAll), properties);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void RefreshUpdatesTheSelectedModelStatusAndLoadControls()
    {
        var main = NewMain(out var directory);
        var tab = main.Models;
        var selected = tab.Selected!;
        var store = new LocalModelStore(directory);
        var changes = new List<string?>();
        tab.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        Install(directory, selected.Descriptor);
        tab.Refresh();

        Assert.Equal("Installed", selected.Status);
        Assert.True(tab.CanLoad);
        Assert.Null(tab.LoadHint);
        Assert.Contains(nameof(ModelsViewModel.CanLoad), changes);
        Assert.Contains(nameof(ModelsViewModel.LoadHint), changes);

        changes.Clear();
        Assert.True(store.Remove(selected.Descriptor));
        tab.Refresh();

        Assert.Equal("Not installed", selected.Status);
        Assert.False(tab.CanLoad);
        Assert.NotNull(tab.LoadHint);
        Assert.Contains(nameof(ModelsViewModel.CanLoad), changes);
        Assert.Contains(nameof(ModelsViewModel.LoadHint), changes);
    }

    [Fact]
    public void StorageIncludesRetiredFoldersAndAModelMovedIntoPlaceWithoutAllItsFiles()
    {
        var root = TestTemp.NewDirectory("uindosill-model-storage");
        var directory = Directory.CreateDirectory(Path.Combine(root, "models")).FullName;
        var store = new LocalModelStore(directory);
        var tab = new MainWindowViewModel(new FakeEngineProvider(), store, ModelCatalog.Default,
            settings: new AppSettingsStore(Path.Combine(root, "settings.json")),
            player: new FakeMediaPlayer()).Models;
        var model = ModelCatalog.Default.Models.First(m => m.IsMultiFile && m.Files.Count > 1
            && m.Files.Any(CanGather));
        var loose = model.Files.First(CanGather);
        var retired = Directory.CreateDirectory(Path.Combine(directory, "retired-model"));
        File.WriteAllBytes(Path.Combine(retired.FullName, "weights.bin"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(directory, loose.FileName), new byte[2048]);
        tab.Refresh();
        tab.SelectedSideloaded = tab.Sideloaded.Single(file => file.Name == loose.FileName);

        tab.MoveIntoPlaceCommand.Execute(null);

        Assert.True(File.Exists(store.PathFor(model, loose)));
        Assert.False(store.IsInstalled(model));
        Assert.Equal("Incomplete", tab.Models.Single(row => row.Id == model.Id).Status);
        Assert.Contains("still needs files", tab.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("3 KiB", tab.UninstallNotice, StringComparison.Ordinal);

        static bool CanGather(ModelFile file) =>
            Path.GetExtension(file.FileName) is ".gguf" or ".onnx"
            && Path.GetFileName(file.FileName) == file.FileName
            && ModelCatalog.Default.EntriesDeclaringFile(file.FileName).Count == 1;
    }

    [AvaloniaFact]
    public void ModelRemovalButtonsDisableDuringABatchAndRecoverWhenItEnds()
    {
        var main = NewMain(out var directory);
        var selected = main.Models.Models.First(model => !model.IsTranscriptionModel);
        Install(directory, selected.Descriptor);
        main.Models.Refresh();
        main.Models.Selected = selected;
        main.SelectedTab = 1;
        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            var removeAll = window.FindControl<Button>("RemoveAllModels")!;
            var remove = window.FindControl<Button>("RemoveModel")!;
            Settle(window);
            AssertRemoveState(main.Models, removeAll, expected: true);
            Assert.True(main.Models.CanRemoveSelected);
            Assert.True(main.Models.RemoveCommand.CanExecute(null));
            Assert.True(remove.IsEffectivelyEnabled);

            var commandChanges = 0;
            main.Models.RemoveAllCommand.CanExecuteChanged += (_, _) => commandChanges++;
            main.Transcribe.IsRunning = true;
            Settle(window);

            AssertRemoveState(main.Models, removeAll, expected: false);
            Assert.False(main.Models.CanRemoveSelected);
            Assert.False(main.Models.RemoveCommand.CanExecute(null));
            Assert.False(remove.IsEffectivelyEnabled);
            Assert.True(commandChanges > 0);

            // RelayCommand.Execute itself does not check CanExecute. A caller other than the
            // button must not be able to remove an ancillary model while the batch holds it either.
            main.Models.RemoveCommand.Execute(null);
            main.Models.RemoveAllCommand.Execute(null);
            Assert.True(new LocalModelStore(directory).IsInstalled(selected.Descriptor));
            Assert.Contains("batch is running", main.Models.StatusMessage, StringComparison.OrdinalIgnoreCase);

            commandChanges = 0;
            main.Transcribe.IsRunning = false;
            Settle(window);
            AssertRemoveState(main.Models, removeAll, expected: true);
            Assert.True(main.Models.CanRemoveSelected);
            Assert.True(main.Models.RemoveCommand.CanExecute(null));
            Assert.True(remove.IsEffectivelyEnabled);
            Assert.True(commandChanges > 0);
        }
        finally
        {
            main.Transcribe.IsRunning = false;
            window.Close();
        }
    }

    private static MainWindowViewModel NewMain(out string directory)
    {
        directory = TestTemp.NewDirectory("uindosill-audit-ui");
        var settings = new AppSettingsStore(Path.Combine(directory, "settings.json"));
        settings.Save(new AppSettings { CheckForUpdatesOnLaunch = false, CudaPackAutoInstallDeclined = true });
        return new MainWindowViewModel(
            new FakeEngineProvider(),
            new LocalModelStore(directory),
            ModelCatalog.Default,
            settings: settings,
            backendsOnDisk: () => [ComputeBackend.Cpu],
            player: new FakeMediaPlayer());
    }

    private static JobViewModel CompletedRecording(string path, bool tidied = false, bool translated = false)
    {
        var spoken = new TranscriptDocument
        {
            SourceName = path,
            AudioDuration = TimeSpan.FromSeconds(1),
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "spoken words" }],
        };
        var english = spoken with
        {
            TranslatedTo = "en",
            Segments = [spoken.Segments[0] with { Text = "English words" }],
        };
        var tidy = spoken with { Segments = [spoken.Segments[0] with { Text = "Spoken words." }] };
        var job = new JobViewModel(path);
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = path },
            State = JobState.Completed,
            Document = translated ? english : spoken,
            TidiedDocument = tidied ? tidy : null,
        }, source: translated ? spoken : null);
        return job;
    }

    private static void Install(string directory, ModelDescriptor model)
    {
        foreach (var file in model.Files)
        {
            var path = model.IsMultiFile
                ? Path.Combine(directory, model.DirectoryName!, file.FileName)
                : Path.Combine(directory, file.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "weights");
        }
    }

    private static void AssertRemoveState(ModelsViewModel tab, Button button, bool expected)
    {
        Assert.Equal(expected, tab.CanRemoveAll);
        Assert.Equal(expected, tab.RemoveAllCommand.CanExecute(null));
        Assert.Equal(expected, button.IsEffectivelyEnabled);
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
