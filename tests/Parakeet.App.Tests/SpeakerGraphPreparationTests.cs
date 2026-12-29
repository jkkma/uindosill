using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;
using Parakeet.Engine.Python;

namespace Parakeet.App.Tests;

/// <summary>
/// The graphics row's one-time preparation, driven through the window rather than the sidecar.
/// </summary>
/// <remarks>
/// <b>The whole point of the seam these use.</b> Preparing the graphs for real starts a Python,
/// loads a checkpoint and writes 32 MiB beside somebody's weights; none of that belongs in a suite
/// that must run on a machine with no model installed. What is asserted here is the behaviour the
/// window owns: when it prepares, what it says while it does, and — the one that matters — that a
/// preparation which fails takes the setting down with it.
/// </remarks>
public class SpeakerGraphPreparationTests
{
    private sealed class StubExporter : IDiariserGraphExporter
    {
        private readonly Exception? _throws;

        public StubExporter(Exception? throws = null) => _throws = throws;

        public int Calls { get; private set; }

        public string? AskedFor { get; private set; }

        public Task? Gate { get; init; }

        public async Task<string> ExportAsync(
            string modelDirectory,
            IProgress<(int Completed, int Total)>? progress = null,
            CancellationToken ct = default)
        {
            Calls++;
            AskedFor = modelDirectory;

            if (Gate is { } gate)
            {
                await gate.WaitAsync(ct);
            }

            if (_throws is not null)
            {
                throw _throws;
            }

            // The real one writes the files; a stub that only returned a path would let the window's
            // own check pass on nothing, so it writes them too.
            var graphs = Directory.CreateDirectory(
                Path.Combine(modelDirectory, DiariserGraphs.Subdirectory));
            foreach (var name in DiariserGraphs.FileNames)
            {
                File.WriteAllText(Path.Combine(graphs.FullName, name), "not a real graph");
            }

            return graphs.FullName;
        }
    }

    private static MainWindowViewModel NewViewModel(
        IEngineProvider provider, IDiariserGraphExporter exporter)
    {
        var directory = TestTemp.NewDirectory("uindosill-app");
        return new MainWindowViewModel(
            provider,
            new LocalModelStore(directory),
            ModelCatalog.Default,
            settings: new AppSettingsStore(Path.Combine(directory, "settings.json")),
            player: new FakeMediaPlayer(),
            graphExporter: () => exporter);
    }

    [Fact]
    public async Task ChoosingGraphicsPreparesTheGraphsOnceAndKeepsTheChoice()
    {
        var model = TestTemp.NewDirectory("uindosill-speaker-model");
        var exporter = new StubExporter();
        var viewModel = NewViewModel(new FakeEngineProvider { DiarisationModelDirectory = model }, exporter);

        Assert.False(viewModel.SpeakerGraphsInstalled);

        viewModel.DiarisationProvider = "webgpu";
        await WaitForPreparationAsync(viewModel);

        Assert.Equal(1, exporter.Calls);
        Assert.Equal(model, exporter.AskedFor);
        Assert.True(viewModel.SpeakerGraphsInstalled);
        Assert.Equal("webgpu", viewModel.DiarisationProvider);
        Assert.Null(viewModel.SpeakerGraphsMessage);

        // Chosen again with the graphs already there, nothing is prepared a second time.
        viewModel.DiarisationProvider = null;
        viewModel.DiarisationProvider = "webgpu";
        await WaitForPreparationAsync(viewModel);
        Assert.Equal(1, exporter.Calls);
    }

    [Fact]
    public async Task APreparationThatFailsPutsTheSettingBackAndSaysWhy()
    {
        // **The regression that matters.** A stored `webgpu` with no graphs fails inside the
        // sidecar at load — after a recording has been read — so a preparation that did not work
        // has to take the setting with it rather than leave a choice that breaks the next run.
        var model = TestTemp.NewDirectory("uindosill-speaker-model");
        var exporter = new StubExporter(new InvalidOperationException("the graphics driver said no"));
        var viewModel = NewViewModel(new FakeEngineProvider { DiarisationModelDirectory = model }, exporter);

        viewModel.DiarisationProvider = "webgpu";
        await WaitForPreparationAsync(viewModel);

        Assert.Equal(1, exporter.Calls);
        Assert.Null(viewModel.DiarisationProvider);
        Assert.False(viewModel.SpeakerGraphsInstalled);
        Assert.True(viewModel.HasSpeakerGraphsMessage);
        Assert.Contains("the graphics driver said no", viewModel.SpeakerGraphsMessage!, StringComparison.Ordinal);
        Assert.Contains("automatic", viewModel.SpeakerGraphsMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task APreparationFailureLeavesANewerProviderChoiceAlone()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = TestTemp.NewDirectory("uindosill-speaker-model");
        var exporter = new StubExporter(new InvalidOperationException("graphics failed")) { Gate = gate.Task };
        var viewModel = NewViewModel(new FakeEngineProvider { DiarisationModelDirectory = model }, exporter);

        viewModel.DiarisationProvider = "webgpu";
        Assert.True(viewModel.IsPreparingSpeakerGraphs);
        viewModel.DiarisationProvider = "cpu";
        gate.TrySetResult();
        await WaitForPreparationAsync(viewModel);

        Assert.Equal("cpu", viewModel.DiarisationProvider);
        Assert.Null(viewModel.SpeakerGraphsMessage);
    }

    [Fact]
    public async Task WithNoSpeakerModelInstalledNothingIsExportedAndTheChoiceGoesBack()
    {
        var exporter = new StubExporter();
        var viewModel = NewViewModel(new FakeEngineProvider(), exporter);

        viewModel.DiarisationProvider = "webgpu";
        await WaitForPreparationAsync(viewModel);

        Assert.Equal(0, exporter.Calls);
        Assert.Null(viewModel.DiarisationProvider);
        Assert.True(viewModel.HasSpeakerGraphsMessage);
    }

    [Fact]
    public void GraphNamesMatchIndependentPythonExportAndLoadDeclarations()
    {
        var diariser = Path.Combine(RepositoryRoot(), "python", "uindosill_engines", "diariser");
        var exporter = File.ReadAllLines(Path.Combine(diariser, "onnx_export.py"));
        var loader = File.ReadAllLines(Path.Combine(diariser, "pyannote_engine.py"));
        var names = DiariserGraphs.FileNames;
        var directory = DiariserGraphs.Subdirectory;

        Assert.Equal(2, names.Count);
        AssertDeclaration(exporter, "SEGMENTATION_FILE", $"\"{names[0]}\"");
        AssertDeclaration(exporter, "EMBEDDING_FILE", $"\"{names[1]}\"");
        Assert.Contains($"        out_dir = os.path.join(model_dir, \"{directory}\")", exporter);
        AssertDeclaration(loader, "ONNX_SUBDIR", $"\"{directory}\"");
        AssertDeclaration(loader, "ONNX_FILES", $"(\"{names[0]}\", \"{names[1]}\")");

        static void AssertDeclaration(string[] source, string name, string value)
        {
            var declaration = Assert.Single(source, line => line.StartsWith(name + " =", StringComparison.Ordinal));
            Assert.Equal($"{name} = {value}", declaration);
        }
    }

    /// <summary>
    /// The preparation is started without being awaited — a property setter cannot await — so the
    /// tests wait for the flag it raises rather than for a task they cannot see.
    /// </summary>
    private static async Task WaitForPreparationAsync(MainWindowViewModel viewModel)
    {
        for (var attempt = 0; attempt < 200 && viewModel.IsPreparingSpeakerGraphs; attempt++)
        {
            await Task.Delay(10);
        }

        // One more turn, so a continuation that completed synchronously has run its finally.
        await Task.Yield();
    }

    private static string RepositoryRoot()
    {
        var directory = TestPaths.FindRepositoryRoot();
        Assert.NotNull(directory);
        return directory;
    }
}
