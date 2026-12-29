using Parakeet.App.Services;
using Parakeet.App.Services.Tools;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

public class DesktopLinkRegressionTests
{
    [Fact]
    public async Task LinkIdentityPreservesCaseAndDiscardsOnlyTheDuplicateDownload()
    {
        var root = TestTemp.NewDirectory("uindosill-link-identity");
        var downloads = Path.Combine(root, "downloads");
        var vm = Create(root, downloads);

        foreach (var url in new[]
        {
            "https://EXAMPLE.COM/watch?v=AbC",
            "https://example.com/watch?v=abc",
            "https://example.com:443/watch?v=AbC",
        })
        {
            vm.Url = url;
            await vm.FetchUrlCommand.ExecuteAsync(null);
        }

        Assert.Equal(2, vm.Jobs.Count);
        Assert.Equal(2, Directory.GetDirectories(downloads).Length);
        Assert.All(vm.Jobs, job => Assert.True(File.Exists(job.Path)));
        Assert.Contains("already in the queue", vm.UrlStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportingALinkRequiresAnOutputFolderAndWritesThere()
    {
        var root = TestTemp.NewDirectory("uindosill-link-export");
        var vm = Create(root, Path.Combine(root, "downloads"));
        vm.Url = "https://example.com/watch?v=recording";
        await vm.FetchUrlCommand.ExecuteAsync(null);
        await vm.StartCommand.ExecuteAsync(null);
        vm.SelectedJob = Assert.Single(vm.Jobs);
        foreach (var format in vm.Formats)
        {
            format.IsSelected = format.Id == "txt";
        }

        Assert.True(vm.SelectedJob.CanExport);
        Assert.False(vm.ExportFilesCommand.CanExecute(null));
        Assert.Equal("Choose an output folder", vm.OutputDirectoryPlaceholder);
        Assert.Contains("Choose an output folder", vm.ExportNotice, StringComparison.Ordinal);
        await vm.ExportFilesCommand.ExecuteAsync(null);
        Assert.Empty(vm.SelectedJob.OutputFiles);
        Assert.False(File.Exists(Path.ChangeExtension(vm.SelectedJob.Path, ".txt")));

        vm.OutputDirectory = Path.Combine(root, "exports");
        Assert.True(vm.ExportFilesCommand.CanExecute(null));
        await vm.ExportFilesCommand.ExecuteAsync(null);
        var exported = Assert.Single(vm.SelectedJob.OutputFiles);
        Assert.Equal(vm.OutputDirectory, Path.GetDirectoryName(exported));
        Assert.True(File.Exists(exported));
    }

    [Fact]
    public async Task ADownloadFolderBlockedByAFileReportsFailureWithoutThrowing()
    {
        var root = TestTemp.NewDirectory("uindosill-link-folder");
        var blockingFile = Path.Combine(root, "downloads");
        File.WriteAllText(blockingFile, "already here");
        var vm = Create(root, blockingFile);
        vm.Url = "https://example.com/watch?v=recording";

        await vm.FetchUrlCommand.ExecuteAsync(null);

        Assert.Empty(vm.Jobs);
        Assert.NotNull(vm.UrlStatus);
        Assert.Contains(blockingFile, vm.UrlStatus, StringComparison.Ordinal);
        Assert.True(vm.FetchUrlCommand.CanExecute(null));
        Assert.Equal("already here", File.ReadAllText(blockingFile));
    }

    private static TranscribeViewModel Create(string root, string downloads) =>
        new MainWindowViewModel(new FakeEngineProvider(),
            new LocalModelStore(Path.Combine(root, "models")),
            ModelCatalog.Default,
            settings: new AppSettingsStore(Path.Combine(root, "settings.json")),
            player: new FakeMediaPlayer(),
            fetcher: new FakeMediaUrlFetcher(),
            downloadRoot: downloads).Transcribe;
}
