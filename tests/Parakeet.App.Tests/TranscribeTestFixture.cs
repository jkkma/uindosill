using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

internal static class TranscribeTestFixture
{
    internal static (MainWindowViewModel Main, TranscribeViewModel ViewModel, string Directory) Create(
        string prefix, Func<FakeEngineProvider> createEngine)
    {
        var directory = TestTemp.NewDirectory(prefix);
        var main = new MainWindowViewModel(createEngine(), new LocalModelStore(directory), ModelCatalog.Default,
            player: new FakeMediaPlayer());
        main.Transcribe.OutputDirectory = directory;

        // Finish the load before giving the test a batch to start.
        main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor })
            .GetAwaiter().GetResult();

        return (main, main.Transcribe, directory);
    }
}
