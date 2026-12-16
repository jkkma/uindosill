using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Answers;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public class AskModelRemovalTests
{
    [Fact]
    public async Task CatalogueWeightsStayProtectedDuringColdLoadAndSlowUnload()
    {
        await using var fixture = new Fixture();
        var load = fixture.NewGate();
        var dispose = fixture.NewGate();
        var host = fixture.Open(new AnswerEngineSelection(fixture.Main, false, default, DraftModelPath: fixture.Draft),
            new FakeAnswerOptions { LoadGate = load.Task, DisposeGate = dispose.Task });
        var tab = host.Models;
        tab.Selected = tab.Models.Single(model => model.Id == fixture.Answer.Id);

        var question = Ask(host);
        Assert.False(question.IsCompleted);
        Assert.True(tab.ShowAnswerEnginePanel);
        Assert.False(tab.ShowEnginePanel);
        CheckProtected();
        tab.RemoveAllCommand.Execute(null);
        Assert.False(fixture.Store.IsInstalled(fixture.Unrelated));
        Assert.Contains(fixture.Answer.DisplayName, tab.StatusMessage, StringComparison.Ordinal);
        CheckProtected();

        load.SetResult();
        await question.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(tab.Selected.IsLoaded);
        Assert.Contains("Loaded", tab.AnswerModelSummary, StringComparison.Ordinal);
        CheckProtected();

        var release = tab.UnloadAnswerModelCommand.ExecuteAsync(null);
        Assert.False(release.IsCompleted);
        Assert.Contains("Unloading", tab.AnswerModelSummary, StringComparison.Ordinal);
        CheckProtected();

        dispose.SetResult();
        await release.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(tab.ShowAnswerEnginePanel);
        Assert.False(tab.Selected.IsLoaded);
        Assert.True(tab.CanRemoveSelected);
        tab.RemoveCommand.Execute(null);
        Assert.False(File.Exists(fixture.Main));
        Assert.False(File.Exists(fixture.Draft));

        void CheckProtected()
        {
            Assert.False(tab.RemoveCommand.CanExecute(null));
            tab.RemoveCommand.Execute(null);
            Assert.True(File.Exists(fixture.Main));
            Assert.True(File.Exists(fixture.Draft));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedEngineProtectsSideloadedMainAndCatalogueDraftUntilDisposal(bool failOnLoad)
    {
        await using var fixture = new Fixture();
        var main = Path.Combine(fixture.Store.RootDirectory, "custom-answer.gguf");
        File.WriteAllText(main, "weights");
        var dispose = fixture.NewGate();
        var host = fixture.Open(new AnswerEngineSelection(main, false, default, DraftModelPath: fixture.Draft),
            new FakeAnswerOptions { FailOnLoad = failOnLoad, FailAfterChunks = 0, DisposeGate = dispose.Task });
        var tab = host.Models;
        tab.Selected = tab.Models.Single(model => model.Id == fixture.Answer.Id);
        tab.SelectedSideloaded = tab.Sideloaded.Single(model => model.Name == Path.GetFileName(main));

        var question = Ask(host);
        Assert.False(question.IsCompleted);
        Assert.True(tab.ShowAnswerEnginePanel);
        Assert.False(tab.CanRemoveSideloaded);
        tab.RemoveSideloadedCommand.Execute(null);
        tab.RemoveAllCommand.Execute(null);
        Assert.True(File.Exists(main));
        Assert.True(fixture.Store.IsInstalled(fixture.Answer));
        Assert.False(fixture.Store.IsInstalled(fixture.Unrelated));

        dispose.SetResult();
        await question.WaitAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(host.Ask.Chat.Entries[^1].Failure);
        Assert.True(tab.CanRemoveSideloaded);
        tab.RemoveSideloadedCommand.Execute(null);
        Assert.False(File.Exists(main));
        Assert.True(tab.CanRemoveSelected);
        tab.RemoveCommand.Execute(null);
        Assert.False(File.Exists(fixture.Draft));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = TestTemp.NewDirectory("uindosill-ask-removal");
        private readonly List<TaskCompletionSource> _gates = [];
        private MainWindowViewModel? _host;

        public Fixture()
        {
            Store = new LocalModelStore(Path.Combine(_root, "models"));
            foreach (var model in new[] { Answer, Unrelated })
            {
                foreach (var file in model.Files)
                {
                    var path = Store.PathFor(model, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "weights");
                }
            }
        }

        public LocalModelStore Store { get; }
        public ModelDescriptor Answer { get; } = ModelCatalog.Default.Get("gemma-4-12b-it-qat-ud-q4-k-xl");
        public ModelDescriptor Unrelated { get; } = ModelCatalog.Default.Models.First(model => model.Task == ModelTask.Transcription);
        public string Main => Store.PathFor(Answer, Answer.Files[0]);
        public string Draft => Store.PathFor(Answer, Answer.Files[1]);

        public TaskCompletionSource NewGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _gates.Add(gate);
            return gate;
        }

        public MainWindowViewModel Open(AnswerEngineSelection selection, FakeAnswerOptions options)
        {
            _host = new MainWindowViewModel(new FakeEngineProvider(), Store, ModelCatalog.Default,
                settings: new AppSettingsStore(Path.Combine(_root, "settings.json")),
                player: new FakeMediaPlayer(), answerEngines: new SelectionProvider(selection, options));
            var job = new JobViewModel(Path.Combine(_root, "ask-removal.wav"));
            job.Complete(new JobResult
            {
                Job = new TranscriptionJob { InputPath = job.Path },
                State = JobState.Completed,
                Document = new TranscriptDocument
                {
                    AudioDuration = TimeSpan.FromSeconds(10),
                    Segments = [new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "The budget was approved." }],
                },
            });
            _host.Ask.Chat.SetRecording(job);
            return _host;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var gate in _gates)
            {
                gate.TrySetResult();
            }

            try
            {
                if (_host is { } host)
                {
                    await host.ShutdownAsync();
                }
            }
            finally
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private static Task Ask(MainWindowViewModel host)
    {
        host.Ask.Chat.QuestionText = "What was said about the budget?";
        return host.Ask.Chat.AskCommand.ExecuteAsync(null);
    }

    private sealed class SelectionProvider(AnswerEngineSelection selection, FakeAnswerOptions options) : IAnswerEngineProvider
    {
        public AskModePreference ModePreference => AskModePreference.Retrieval;
        public int EvidenceWindows => AskEvidenceSelector.DefaultWindowCount;
        public AnswerEngineAvailability Check() => new() { ModelFileName = Path.GetFileName(selection.ModelPath) };
        public AnswerEngineSelection SelectEngine() => selection;
        public IAnswerEngine Create(AnswerEngineSelection selection, int contextTokens) => new FakeAnswerEngine(options);
    }
}
