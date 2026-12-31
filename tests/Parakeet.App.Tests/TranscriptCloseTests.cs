using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using static Parakeet.App.Tests.AppAudioFixtures;

namespace Parakeet.App.Tests;

public class TranscriptCloseTests
{
    [AvaloniaFact]
    public async Task ClosingAfterStartProtectsTheResultUntilItIsExported()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        queue.AddFiles([WriteSpeechWav(directory, "speech.wav")]);
        await queue.StartCommand.ExecuteAsync(null);
        var row = Assert.Single(queue.Jobs);
        Assert.True(row.CanExport);

        window.Close();
        await Task.Yield();
        var prompt = Assert.Single(window.OwnedWindows);
        Assert.True(window.IsVisible);
        Click(prompt, "GoToExport");
        await Task.Yield();
        Assert.True(window.IsVisible);
        Assert.Same(row, queue.SelectedJob);
        Assert.Equal(2, main.SelectedTab);
        await queue.ExportFilesCommand.ExecuteAsync(null);
        Assert.NotEmpty(row.OutputFiles);

        window.Close();
        await Task.Yield();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task RepeatCloseEscapeAndDialogDismissalKeepWorkAndTheEngineAlive()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        queue.AddFiles([WriteSpeechWav(directory, "speech.wav")]);
        await queue.StartCommand.ExecuteAsync(null);
        Assert.True(main.Session.IsLoaded);

        window.Close();
        window.Close();
        var prompt = Assert.Single(window.OwnedWindows);
        Assert.True(prompt.FindControl<Button>("Cancel")!.IsFocused);
        prompt.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Task.Yield();
        Assert.Empty(window.OwnedWindows);
        Assert.True(window.IsVisible);
        Assert.True(main.Session.IsLoaded);
        Assert.True(queue.CanRunAgain);

        window.Close();
        Assert.Single(window.OwnedWindows).Close();
        await Task.Yield();
        Assert.True(window.IsVisible);
        Assert.True(main.Session.IsLoaded);

        window.Close();
        Click(Assert.Single(window.OwnedWindows), "Discard");
        await Task.Yield();
        await Task.Yield();
        Assert.False(window.IsVisible);
        Assert.False(main.Session.IsLoaded);
    }

    [AvaloniaFact]
    public async Task ClosingRechecksResultsThatFinishUnderThePrompt()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        var first = AddResult(queue, directory, "first.wav");
        var second = AddResult(queue, directory, "second.wav");
        queue.SelectedJob = second;
        await queue.ExportFilesCommand.ExecuteAsync(null);
        var shutdown = new ShutdownRequestedEventArgs();
        window.OnShutdownRequested(null, shutdown);
        Assert.True(shutdown.Cancel);
        Dispatcher.UIThread.RunJobs();
        var prompt = Assert.Single(window.OwnedWindows);
        Assert.Equal(first.DisplayName, prompt.FindControl<TextBlock>("Recording")!.Text);
        AddResult(queue, directory, "third.wav");
        Click(prompt, "Discard");
        Dispatcher.UIThread.RunJobs();
        prompt = Assert.Single(window.OwnedWindows);
        Assert.Equal("2 unexported transcripts", prompt.FindControl<TextBlock>("Summary")!.Text);
        Click(prompt, "GoToExport");
        Dispatcher.UIThread.RunJobs();
        Assert.Same(first, queue.SelectedJob);
        Assert.True(queue.CanExportFiles);
        await queue.ExportFilesCommand.ExecuteAsync(null);
        window.Close();
        prompt = Assert.Single(window.OwnedWindows);
        Assert.Equal("third.wav", prompt.FindControl<TextBlock>("Recording")!.Text);
        Click(prompt, "Discard");
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task CancellingCloseLetsTheNextRecordingFinish()
    {
        var directory = TestTemp.NewDirectory("uindosill-busy-close");
        var main = new MainWindowViewModel(new ShutdownTests.OrderRecordingProvider(), new LocalModelStore(directory),
            ModelCatalog.Default, player: new FakeMediaPlayer());
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        AddResult(queue, directory, "first.wav");
        queue.AddFiles([WriteSpeechWav(directory, "second.wav")]);
        var batch = queue.StartCommand.ExecuteAsync(null);
        Assert.True(queue.IsRunning);
        window.Close();
        Click(Assert.Single(window.OwnedWindows), "Cancel");
        await batch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(window.IsVisible);
        Assert.Equal(2, queue.Jobs.Count);
        Assert.All(queue.Jobs, row => Assert.True(row.HasUnexportedTranscript));
        window.Close();
        Click(Assert.Single(window.OwnedWindows), "Discard");
        await Task.Yield();
        await Task.Yield();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task CancellingARerunRestoresEditingAndKeepsTheExportBaseline()
    {
        var directory = TestTemp.NewDirectory("uindosill-replacing-voices");
        var main = new MainWindowViewModel(new ShutdownTests.OrderRecordingProvider(), new LocalModelStore(directory),
            ModelCatalog.Default, player: new FakeMediaPlayer());
        var queue = main.Transcribe;
        var row = AddResult(queue, directory, "rerun.wav");
        queue.SelectedJob = row;
        main.SelectedTab = 2;
        var window = new MainWindow { DataContext = main };
        window.Show();
        await queue.ExportFilesCommand.ExecuteAsync(null);
        window.UpdateLayout();
        var editor = window.FindControl<ItemsControl>("ExportVoices")!.GetVisualDescendants().OfType<TextBox>().Single();
        var rerun = queue.RunAgainCommand.ExecuteAsync(null);
        Assert.Empty(window.OwnedWindows);
        Assert.True(queue.IsRunning);
        Assert.False(editor.IsEnabled);
        queue.CancelCommand.Execute(null);
        await rerun.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobState.Cancelled, row.State);
        Assert.True(editor.IsEnabled);
        Assert.False(row.HasUnexportedTranscript);
        window.Close();
        await Task.Yield();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task SpeakerTurnsAloneAreNotASavedTranscript()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        queue.LabelSpeakers = true;
        queue.SpeakerCount = 2;
        queue.AddFiles([WriteSpeechWav(directory, "turns.wav")]);
        await queue.StartCommand.ExecuteAsync(null);
        var row = Assert.Single(queue.Jobs);
        queue.SelectedJob = row;
        foreach (var format in queue.Formats)
        {
            format.IsSelected = format.Id == "rttm";
        }

        await queue.ExportFilesCommand.ExecuteAsync(null);
        Assert.EndsWith(".rttm", Assert.Single(row.OutputFiles), StringComparison.Ordinal);
        window.Close();
        Click(Assert.Single(window.OwnedWindows), "Discard");
        await Task.Yield();
        await Task.Yield();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task ClosingWithFocusInTheRenameEditorProtectsTheLastKeystroke()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var queue = main.Transcribe;
        var row = AddResult(queue, directory, "edit.wav");
        queue.SelectedJob = row;
        main.SelectedTab = 2;
        var window = new MainWindow { DataContext = main };
        window.Show();
        await queue.ExportFilesCommand.ExecuteAsync(null);
        Assert.False(row.HasUnexportedTranscript);
        window.UpdateLayout();
        var strip = window.FindControl<ItemsControl>("ExportVoices")!;
        var editor = strip.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.True(editor.Focus());
        editor.Text = "Guest";
        window.Close();
        Click(Assert.Single(window.OwnedWindows), "Cancel");
        await Task.Yield();
        Assert.Equal("Guest", Assert.Single(row.Speakers).Name);
        Assert.True(row.HasUnexportedTranscript);
        await queue.ExportFilesCommand.ExecuteAsync(null);
        Assert.False(row.HasUnexportedTranscript);
        window.Close();
        await Task.Yield();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task ClearAndRetryRequireConsentForRetainedTranscripts()
    {
        var main = WindowTests.NewViewModel(out var directory);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var queue = main.Transcribe;
        var row = AddResult(queue, directory, "retry.wav");
        var rerun = queue.RunAgainCommand.ExecuteAsync(null);
        Click(Assert.Single(window.OwnedWindows), "Cancel");
        await rerun;
        Assert.True(row.HasUnexportedTranscript);

        row.Reset(keepTranscript: true);
        row.Complete(new JobResult { Job = new TranscriptionJob { InputPath = row.Path }, State = JobState.Cancelled });
        var retry = queue.StartCommand.ExecuteAsync(null);
        Click(Assert.Single(window.OwnedWindows), "Cancel");
        await retry;
        Assert.True(row.HasUnexportedTranscript);

        var clear = queue.ClearCommand.ExecuteAsync(null);
        Click(Assert.Single(window.OwnedWindows), "Cancel");
        await clear;
        Assert.Same(row, Assert.Single(queue.Jobs));
        clear = queue.ClearCommand.ExecuteAsync(null);
        Click(Assert.Single(window.OwnedWindows), "Discard");
        await clear;
        Assert.Empty(queue.Jobs);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DecliningAnUpdateRestartLeavesExportAndTheVerifiedInstallerAvailable()
    {
        var directory = TestTemp.NewDirectory("uindosill-update-transcript");
        var updater = new FakeUpdater { Available = "2.0.0", MarkVerifiedOnDownload = true };
        var main = new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default,
            updater, new AppSettingsStore(Path.Combine(directory, "settings.json")), player: new FakeMediaPlayer());
        var window = new MainWindow { DataContext = main };
        window.Show();
        await main.Updates.CheckCommand.ExecuteAsync(null);
        var row = AddResult(main.Transcribe, directory, "update.wav");
        var install = main.Updates.InstallCommand.ExecuteAsync(null);
        window.Close();
        Click(Assert.Single(window.OwnedWindows), "GoToExport");
        await install.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(main.Updates.CanInstall);
        Assert.True(main.Updates.CanCheck);
        Assert.Equal(0, updater.Applies);
        Assert.True(main.Transcribe.CanExportFiles);
        await main.Transcribe.ExportFilesCommand.ExecuteAsync(null);
        Assert.False(row.HasUnexportedTranscript);
        await main.Updates.InstallCommand.ExecuteAsync(null);
        Assert.Equal(1, updater.Applies);
        Assert.Equal(1, updater.Downloads);
        window.Close();
    }

    private static JobViewModel AddResult(TranscribeViewModel queue, string directory, string name)
    {
        var row = new JobViewModel(WriteSpeechWav(directory, name));
        row.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = row.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument
            {
                Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "Hello", Speaker = "Speaker 1" }],
            },
        });
        queue.Jobs.Add(row);
        return row;
    }

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
