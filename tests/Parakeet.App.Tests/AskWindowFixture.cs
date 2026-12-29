using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

internal static class AskWindowFixture
{
    internal static MainWindowViewModel CreateViewModel(
        string prefix, FakeMediaPlayer player, Func<IAnswerEngineProvider?>? createAnswerEngines = null)
    {
        var directory = TestTemp.NewDirectory(prefix);
        return new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default,
            player: player, answerEngines: createAnswerEngines?.Invoke());
    }
}
