using Parakeet.App.Services;
using Parakeet.App.Services.Tools;
using Parakeet.App.ViewModels;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

public class DesktopLinkRegressionTests
{
    private const string WatchUrl = "https://www.youtube.com/watch?v=LzExSq9DU9w";
    private const string ShortUrl = "https://youtu.be/LzExSq9DU9w";

    [Fact]
    public async Task LinkIdentityPreservesCaseAndAvoidsTheDuplicateDownload()
    {
        var root = TestTemp.NewDirectory("uindosill-link-identity");
        var downloads = Path.Combine(root, "downloads");
        var fetcher = new FakeMediaUrlFetcher();
        var vm = Create(root, downloads, fetcher);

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
        Assert.Equal(2, fetcher.Requests.Count);
        Assert.Equal(2, Directory.GetDirectories(downloads).Length);
        Assert.All(vm.Jobs, job => Assert.True(File.Exists(job.Path)));
        Assert.Contains("already in the queue", vm.UrlStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task YouTubeAliasesUseTheExistingFileWithoutChangingTheOriginalPlaybackLink()
    {
        var root = TestTemp.NewDirectory("uindosill-youtube-alias");
        var downloads = Path.Combine(root, "downloads");
        var fetcher = new FakeMediaUrlFetcher();
        var vm = Create(root, downloads, fetcher);
        const string original = WatchUrl + "&t=20";
        vm.Url = original;
        await vm.FetchUrlCommand.ExecuteAsync(null);
        var first = Assert.Single(vm.Jobs);

        foreach (var alias in new[]
        {
            WatchUrl,
            ShortUrl + "?si=share",
            "http://youtube.com/watch?v=LzExSq9DU9w&source_ve_path=OTY3MTQ&embeds_referring_euri=https%3A%2F%2Fabc.xyz%2F",
            "https://www.youtube.com/embed/LzExSq9DU9w?start=120",
            "https://www.youtube-nocookie.com/embed/LzExSq9DU9w",
            "https://m.youtube.com/watch?list=example&v=LzExSq9DU9w",
            "https://www.youtube.com/live/LzExSq9DU9w",
            "https://www.youtube.com/shorts/LzExSq9DU9w",
        })
        {
            vm.Url = $" {alias} ";
            await vm.FetchUrlCommand.ExecuteAsync(null);
            Assert.Equal("That link is already in the queue.", vm.UrlStatus);
        }

        Assert.Equal([original], fetcher.Requests);
        Assert.Same(first, Assert.Single(vm.Jobs));
        Assert.Equal(original, first.SourceUrl);
        Assert.Equal(first.Path, Assert.Single(Directory.GetFiles(downloads, "*", SearchOption.AllDirectories)));
    }

    [Fact]
    public async Task ACaseDifferentVideoOrUnsupportedAddressKeepsItsOwnIdentity()
    {
        var root = TestTemp.NewDirectory("uindosill-distinct-links");
        var fetcher = new FakeMediaUrlFetcher();
        var vm = Create(root, Path.Combine(root, "downloads"), fetcher);
        string[] unique =
        [
            WatchUrl,
            "https://youtu.be/lzExSq9DU9w",
            "https://youtu.be/X9mmCagxJTo",
            "https://www.youtube.com.example.invalid/watch?v=LzExSq9DU9w",
            "https://youtube.com:8443/watch?v=LzExSq9DU9w",
            "https://youtube.com/clip/LzExSq9DU9w",
            "https://www.youtube.com/watch?v=LzExSq9DU9w&v=X9mmCagxJTo",
        ];

        foreach (var url in unique)
        {
            vm.Url = url;
            await vm.FetchUrlCommand.ExecuteAsync(null);
        }

        Assert.Equal(unique, fetcher.Requests);
        Assert.Equal(unique.Length, vm.Jobs.Count);
    }

    [Fact]
    public async Task BatchAndFetchInProgressDoNotStartAnAliasDownload()
    {
        var root = TestTemp.NewDirectory("uindosill-link-busy");
        var fetcher = new FakeMediaUrlFetcher { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = Create(root, Path.Combine(root, "downloads"), fetcher);
        vm.Url = WatchUrl;
        vm.IsRunning = true;
        await vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.Empty(fetcher.Requests);

        vm.IsRunning = false;
        var pending = vm.FetchUrlCommand.ExecuteAsync(null);
        vm.Url = ShortUrl;
        Assert.False(vm.FetchUrlCommand.CanExecute(null));
        Assert.True(vm.FetchUrlCancelCommand.CanExecute(null));
        Assert.Equal([WatchUrl], fetcher.Requests);

        fetcher.Gate.SetResult();
        await pending;
        Assert.Equal(ShortUrl, vm.Url);
        Assert.False(vm.FetchUrlCancelCommand.CanExecute(null));
        await vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.Equal([WatchUrl], fetcher.Requests);
        Assert.Single(vm.Jobs);
    }

    [Fact]
    public async Task ARowAddedWhileAnAliasIsFetchingKeepsItsFileAndDiscardsTheUnusedDownload()
    {
        var root = TestTemp.NewDirectory("uindosill-link-queued-during-fetch");
        var downloads = Path.Combine(root, "downloads");
        var fetcher = new FakeMediaUrlFetcher { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = Create(root, downloads, fetcher);
        vm.Url = ShortUrl;
        var pending = vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.True(vm.IsFetchingUrl);

        var existing = Path.Combine(root, "existing.wav");
        File.WriteAllText(existing, "existing content");
        var row = new JobViewModel(existing) { SourceUrl = WatchUrl };
        vm.Jobs.Add(row);

        fetcher.Gate.SetResult();
        await pending;
        Assert.Same(row, Assert.Single(vm.Jobs));
        Assert.Equal("existing content", File.ReadAllText(existing));
        Assert.Empty(Directory.GetFileSystemEntries(downloads));
        Assert.Equal("That link is already in the queue.", vm.UrlStatus);
    }

    [Fact]
    public async Task CancelledAndFailedDownloadsLeaveTheLinkAvailableForRetry()
    {
        var root = TestTemp.NewDirectory("uindosill-link-retry");
        var downloads = Path.Combine(root, "downloads");
        var fetcher = new FakeMediaUrlFetcher { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = Create(root, downloads, fetcher);
        vm.Url = WatchUrl;
        var pending = vm.FetchUrlCommand.ExecuteAsync(null);
        vm.FetchUrlCancelCommand.Execute(null);
        await pending;

        Assert.Equal("Cancelled.", vm.UrlStatus);
        Assert.Equal(WatchUrl, vm.Url);
        Assert.Empty(vm.Jobs);
        Assert.Empty(Directory.GetFileSystemEntries(downloads));

        fetcher.RefuseWith = "Recording temporarily unavailable.";
        vm.Url = ShortUrl;
        await vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.Equal(fetcher.RefuseWith, vm.UrlStatus);
        Assert.Equal(ShortUrl, vm.Url);

        fetcher.Gate = null;
        fetcher.RefuseWith = null;
        await vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.Equal([WatchUrl, ShortUrl, ShortUrl], fetcher.Requests);
        Assert.Equal(ShortUrl, Assert.Single(vm.Jobs).SourceUrl);
        Assert.Single(Directory.GetDirectories(downloads));
    }

    [Fact]
    public async Task AStaleLinkIsRestoredInPlaceAndKeepsItsTranscriptAndExport()
    {
        var root = TestTemp.NewDirectory("uindosill-link-restore");
        var downloads = Path.Combine(root, "downloads");
        var fetcher = new FakeMediaUrlFetcher();
        var vm = Create(root, downloads, fetcher);
        vm.Url = WatchUrl;
        await vm.FetchUrlCommand.ExecuteAsync(null);
        await vm.StartCommand.ExecuteAsync(null);
        var job = Assert.Single(vm.Jobs);
        vm.SelectedJob = job;
        var transcript = Assert.IsType<Parakeet.Core.Transcription.TranscriptDocument>(job.Document);
        var oldPath = job.Path;
        File.Delete(oldPath);
        var sidecar = Path.Combine(Path.GetDirectoryName(oldPath)!, "notes.txt");
        File.WriteAllText(sidecar, "Existing output");
        job.OutputFiles.Add(sidecar);

        vm.Url = ShortUrl;
        fetcher.RefuseWith = "Recording temporarily unavailable.";
        await vm.FetchUrlCommand.ExecuteAsync(null);
        Assert.Equal(oldPath, job.Path);
        Assert.Equal(ShortUrl, vm.Url);
        Assert.Same(transcript, job.Document);

        fetcher.RefuseWith = null;
        await vm.FetchUrlCommand.ExecuteAsync(null);

        Assert.Equal([WatchUrl, ShortUrl, ShortUrl], fetcher.Requests);
        Assert.Same(job, Assert.Single(vm.Jobs));
        Assert.Same(job, vm.SelectedJob);
        Assert.Equal(WatchUrl, job.SourceUrl);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Same(transcript, job.Document);
        Assert.Contains(sidecar, job.OutputFiles);
        Assert.Equal("Existing output", File.ReadAllText(sidecar));
        Assert.NotEqual(oldPath, job.Path);
        Assert.True(File.Exists(job.Path));
        Assert.Empty(vm.Url!);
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

    private static TranscribeViewModel Create(string root, string downloads, FakeMediaUrlFetcher? fetcher = null) =>
        new MainWindowViewModel(new FakeEngineProvider(),
            new LocalModelStore(Path.Combine(root, "models")),
            ModelCatalog.Default,
            settings: new AppSettingsStore(Path.Combine(root, "settings.json")),
            player: new FakeMediaPlayer(),
            fetcher: fetcher ?? new FakeMediaUrlFetcher(),
            downloadRoot: downloads).Transcribe;
}
