using Parakeet.App.Services.Tools;

namespace Parakeet.App.Tests;

[Collection(nameof(ServiceToolEnvironment))]
public class MediaUrlFetcherTests
{
    private const string Url = "https://www.youtube.com/watch?v=X9mmCagxJTo";
    private const string MediaForbidden = "ERROR: unable to download video data: HTTP Error 403: Forbidden";

    [Fact]
    public async Task ATransientMediaRefusalRetriesOnceWithTheSameArgumentsAndFreshStaging()
    {
        using var tools = new ToolMarkers();
        var downloads = TestTemp.NewDirectory("retry-link");
        var folders = new List<string>();
        var progress = new FetchProgress();
        string[]? arguments = null;
        var fetcher = new YtDlpMediaUrlFetcher((start, _, _) =>
        {
            folders.Add(start.WorkingDirectory);
            if (arguments is null)
            {
                arguments = [.. start.ArgumentList];
                File.WriteAllText(Path.Combine(start.WorkingDirectory, "clip.m4a.part"), "partial");
                return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(1, [MediaForbidden]));
            }

            Assert.Equal(arguments, start.ArgumentList.ToArray());
            Assert.Equal(Url, start.ArgumentList[^1]);
            Assert.NotEqual(folders[0], start.WorkingDirectory);
            Assert.False(Directory.Exists(folders[0]));
            File.WriteAllText(Path.Combine(start.WorkingDirectory, "Recording.m4a"), "audio fixture");
            return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(0, []));
        });

        var media = await fetcher.FetchAudioAsync(Url, downloads, progress);

        Assert.Equal(2, folders.Count);
        Assert.Equal(Url, media.SourceUrl);
        Assert.Equal(media.Path, Assert.Single(Directory.GetFiles(downloads, "*", SearchOption.AllDirectories)));
        Assert.Contains(progress.Stages, stage => stage.Contains("Retrying once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecondMediaRefusalStopsAndExplainsHowToRecover()
    {
        using var tools = new ToolMarkers();
        var downloads = TestTemp.NewDirectory("persistent-link-refusal");
        var attempts = 0;
        var fetcher = new YtDlpMediaUrlFetcher((start, _, _) =>
        {
            attempts++;
            File.WriteAllText(Path.Combine(start.WorkingDirectory, "clip.m4a.part"), "partial");
            return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(1,
                ["Run yt-dlp --update or yt-dlp -U to update.", MediaForbidden]));
        });

        var error = await Assert.ThrowsAsync<MediaFetchException>(() => fetcher.FetchAudioAsync(Url, downloads));

        Assert.Equal(2, attempts);
        Assert.Contains("HTTP 403 Forbidden", error.Message, StringComparison.Ordinal);
        Assert.Contains("Update yt-dlp and Deno in Settings", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--update", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(downloads));
    }

    [Theory]
    [InlineData("ERROR: This video is private. Sign in to view it.", true)]
    [InlineData("ERROR: HTTP Error 403: Forbidden while extracting the page", false)]
    [InlineData("ERROR: Video unavailable.", false)]
    public async Task AccessOrExtractorFailuresKeepTheirExplanationAndDoNotRetry(string detail, bool mediaForbidden)
    {
        using var tools = new ToolMarkers();
        var downloads = TestTemp.NewDirectory("permanent-link-refusal");
        var attempts = 0;
        var fetcher = new YtDlpMediaUrlFetcher((_, _, _) =>
        {
            attempts++;
            return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(1,
                mediaForbidden ? [MediaForbidden, detail] : [detail]));
        });

        var error = await Assert.ThrowsAsync<MediaFetchException>(() => fetcher.FetchAudioAsync(Url, downloads));

        Assert.Equal(1, attempts);
        Assert.Contains(detail, error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(downloads));
    }

    [Fact]
    public async Task CancellationDuringTheRetryDelayLeavesNoStagingOrSecondAttempt()
    {
        using var tools = new ToolMarkers();
        using var cancel = new CancellationTokenSource();
        var downloads = TestTemp.NewDirectory("cancel-link-backoff");
        var attempts = 0;
        var progress = new FetchProgress(stage =>
        {
            if (stage.Contains("Retrying once", StringComparison.Ordinal))
            {
                cancel.Cancel();
            }
        });
        var fetcher = new YtDlpMediaUrlFetcher((start, _, _) =>
        {
            attempts++;
            File.WriteAllText(Path.Combine(start.WorkingDirectory, "clip.m4a.part"), "partial");
            return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(1, [MediaForbidden]));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.FetchAudioAsync(Url, downloads, progress, cancel.Token));

        Assert.Equal(1, attempts);
        Assert.Empty(Directory.GetFileSystemEntries(downloads));
    }

    [Fact]
    public async Task AZeroLengthFileDoesNotCountAsDownloadedAudio()
    {
        using var tools = new ToolMarkers();
        var downloads = TestTemp.NewDirectory("empty-link-output");
        var fetcher = new YtDlpMediaUrlFetcher((start, _, _) =>
        {
            File.WriteAllText(Path.Combine(start.WorkingDirectory, "Recording.m4a"), string.Empty);
            return Task.FromResult(new YtDlpMediaUrlFetcher.DownloadExit(0, []));
        });

        var error = await Assert.ThrowsAsync<MediaFetchException>(() => fetcher.FetchAudioAsync(Url, downloads));

        Assert.Equal("yt-dlp reported success but left no audio file.", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(downloads));
    }

    private sealed class ToolMarkers : IDisposable
    {
        private readonly string? _original = Environment.GetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable);

        public ToolMarkers()
        {
            var root = TestTemp.NewDirectory("link-tool-markers");
            File.WriteAllText(Path.Combine(root, "yt-dlp.exe"), string.Empty);
            File.WriteAllText(Path.Combine(root, "deno.exe"), string.Empty);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, root);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, _original);
    }

    private sealed class FetchProgress(Action<string>? report = null) : IProgress<UrlFetchProgress>
    {
        public List<string> Stages { get; } = [];

        public void Report(UrlFetchProgress value)
        {
            Stages.Add(value.Stage);
            report?.Invoke(value.Stage);
        }
    }
}
