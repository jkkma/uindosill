using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Parakeet.App.Services;
using Parakeet.App.Services.Tools;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

/// <summary>
/// Taking a link instead of a file: the fetch, what it puts in the queue, and what the Ask tab
/// then plays.
/// </summary>
/// <remarks>
/// All of it against <see cref="FakeMediaUrlFetcher"/>, which writes a real WAVE file and touches
/// no network. <c>YtDlpMediaUrlFetcher</c> needs the vendored tools and a live site, so nothing in
/// the suite runs it — see <c>docs/UNPROVEN.md</c> § <i>Fetching a link</i> for what was driven by
/// hand instead.
/// </remarks>
public class LinkTests
{
    [Fact]
    public async Task AFetchedLinkJoinsTheQueueUnderTheTitleTheSiteGaveIt()
    {
        // A temporary file name nobody chose is not what a person should see in their queue, so the
        // row carries the title and keeps the path for the pipeline.
        var (viewModel, fetcher, _) = Create();
        fetcher.Title = "Big Buck Bunny";
        viewModel.Url = "https://example.com/watch?v=abc";

        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        var job = Assert.Single(viewModel.Jobs);
        Assert.Equal("Big Buck Bunny", job.DisplayName);
        Assert.Equal("https://example.com/watch?v=abc", job.SourceUrl);
        Assert.True(job.IsFromUrl);
        Assert.True(File.Exists(job.Path));

        // The duration is read from the file it actually fetched, like any other queued row.
        Assert.NotNull(job.Duration);

        // And the box empties, so the next paste is not appended to the last link.
        Assert.Empty(viewModel.Url!);
    }

    [Fact]
    public async Task TheSameLinkTwiceIsNotTwoRows()
    {
        var (viewModel, _, _) = Create();

        viewModel.Url = "https://example.com/watch?v=abc";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        viewModel.Url = "https://example.com/watch?v=abc";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.Single(viewModel.Jobs);
        Assert.Contains("already in the queue", viewModel.UrlStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFetchThatFailsSaysWhyAndLeavesTheQueueAlone()
    {
        // The failure has to land somewhere a person is looking, and it must not cost them the
        // link they pasted — retyping it because the site was briefly down is the kind of small
        // insult this window avoids elsewhere.
        var (viewModel, fetcher, _) = Create();
        fetcher.RefuseWith = "Could not fetch that link. Video unavailable.";
        viewModel.Url = "https://example.com/watch?v=gone";

        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.Jobs);
        Assert.Equal(fetcher.RefuseWith, viewModel.UrlStatus);
        Assert.Equal("https://example.com/watch?v=gone", viewModel.Url);
        Assert.False(viewModel.IsFetchingUrl);
    }

    [Fact]
    public void ABuildWithNoDownloaderSaysSoRatherThanOfferingADeadBox()
    {
        var fetcher = new FakeMediaUrlFetcher { IsAvailable = false };
        var (unavailable, _, _) = Create(fetcher);

        Assert.False(unavailable.CanAddUrl);
        Assert.False(unavailable.CanFetchUrl);
        Assert.NotNull(unavailable.UrlHint);
        Assert.Contains("cannot open links", unavailable.UrlHint, StringComparison.Ordinal);

        unavailable.Url = "https://example.com/watch?v=abc";
        Assert.False(unavailable.CanFetchUrl);
        Assert.False(unavailable.FetchUrlCommand.CanExecute(null));
    }

    [Fact]
    public void TheButtonIsDeadOnAnEmptyBoxAndWhileABatchRuns()
    {
        var (viewModel, _, _) = Create();

        Assert.False(viewModel.CanFetchUrl);

        viewModel.Url = "   ";
        Assert.False(viewModel.CanFetchUrl);

        viewModel.Url = "https://example.com/watch?v=abc";
        Assert.True(viewModel.CanFetchUrl);

        // The queue behind it is shut while a batch runs, so this is too — the same rule the drop
        // zone follows, for the same reason.
        viewModel.IsRunning = true;
        Assert.False(viewModel.CanFetchUrl);

        viewModel.IsRunning = false;
        Assert.True(viewModel.CanFetchUrl);
    }

    [Fact]
    public async Task AFetchInFlightShutsTheButtonUntilItFinishes()
    {
        // Without this a second press queues a second download of the same link.
        var (viewModel, fetcher, _) = Create();
        fetcher.Gate = new TaskCompletionSource();
        viewModel.Url = "https://example.com/watch?v=abc";

        var fetching = viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsFetchingUrl);
        Assert.False(viewModel.CanFetchUrl);
        Assert.Equal("Reading the link", viewModel.UrlStatus);

        fetcher.Gate.SetResult();
        await fetching;

        Assert.False(viewModel.IsFetchingUrl);
        Assert.Single(viewModel.Jobs);
        Assert.Empty(viewModel.Url!);
    }

    [Fact]
    public async Task EditingTheLinkDuringAFetchPreservesTheNextLink()
    {
        var (viewModel, fetcher, _) = Create();
        fetcher.Gate = new TaskCompletionSource();
        const string fetchingUrl = "https://example.com/watch?v=first";
        const string nextUrl = "https://example.com/watch?v=next";
        viewModel.Url = fetchingUrl;

        var fetching = viewModel.FetchUrlCommand.ExecuteAsync(null);
        Assert.Equal([fetchingUrl], fetcher.Requests);

        viewModel.Url = nextUrl;
        fetcher.Gate.SetResult();
        await fetching;

        var job = Assert.Single(viewModel.Jobs);
        Assert.Equal(fetchingUrl, job.SourceUrl);
        Assert.Equal(nextUrl, viewModel.Url);
        Assert.True(viewModel.CanFetchUrl);
        Assert.True(viewModel.FetchUrlCommand.CanExecute(null));
    }

    [Fact]
    public async Task OnlyHttpLinksReachTheDownloader()
    {
        // The one place a string from the clipboard becomes an argument to a process. yt-dlp will
        // happily take a local path, and this is what stops one getting there.
        var fetcher = new YtDlpMediaUrlFetcher();
        var root = TestTemp.NewDirectory("uindosill-link");

        foreach (var bad in new[] { "file:///C:/Windows/System32/notepad.exe", "not a url", "ftp://example.com/x.mp3" })
        {
            var refused = await Assert.ThrowsAsync<MediaFetchException>(
                () => fetcher.FetchAudioAsync(bad, root));

            Assert.Equal("That is not a http or https link.", refused.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
    }

    [Fact]
    public async Task TheAskTabStreamsThePictureFromTheLinkRatherThanTheDownloadedAudio()
    {
        // The whole point of downloading audio alone: the transcript comes from the file, and the
        // picture is streamed from the link on demand. So the player is handed the URL, not the m4a.
        var player = new FakeMediaPlayer { DurationToReport = TimeSpan.FromMinutes(10) };
        var (viewModel, _, main) = Create(player: player);

        viewModel.Url = "https://example.com/watch?v=abc";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.Equal("https://example.com/watch?v=abc", player.Path);
        Assert.Same(main.Transcribe.Jobs[0], main.Ask.SelectedRecording);
    }

    [AvaloniaFact]
    public async Task ADelayedLinkLeavesTheTranscriptAvailableAndFallsBackToDownloadedAudio()
    {
        const string url = "https://example.com/watch";
        var stream = new TaskCompletionSource();
        var ready = new TaskCompletionSource();
        var player = new FakeMediaPlayer
        {
            BeforeOpenAsync = (path, _) => path == url ? stream.Task : Task.CompletedTask,
        };
        using var ask = new AskViewModel([], player);
        ask.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AskViewModel.CanPlay) && ask.CanPlay)
            {
                ready.TrySetResult();
            }
        };
        var job = LinkRecording(url);

        ask.Recordings.Add(job);

        Assert.Same(job, ask.SelectedRecording);
        Assert.True(ask.HasTranscript);
        Assert.False(ask.CanPlay);
        Assert.Contains("Opening", ask.PlaybackNotice, StringComparison.Ordinal);
        stream.SetException(new PlaybackException("The link is no longer available."));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(job.Path, player.Path);
        Assert.False(ask.IsPlaying);
        Assert.Contains("Downloaded audio", ask.PlaybackNotice, StringComparison.Ordinal);
        ask.PlayPauseCommand.Execute(null);
        Assert.True(ask.IsPlaying);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingAPendingLinkCancelsItsOpenAndItsLateFailureCannotReplaceTheSelection(bool dispose)
    {
        const string url = "https://example.com/watch";
        var stream = new TaskCompletionSource();
        var returned = new TaskCompletionSource();
        CancellationToken pending = default;
        var player = new FakeMediaPlayer
        {
            BeforeOpenAsync = async (path, token) =>
            {
                if (path == url)
                {
                    pending = token;
                    await stream.Task;
                }
            },
        };
        using var ask = new AskViewModel([], player);
        ask.Recordings.Add(LinkRecording(url));

        var local = AskTabTests.Transcribed("/tmp/next.wav");
        if (dispose)
        {
            ask.Dispose();
        }
        else
        {
            ask.Recordings.Add(local);
            ask.SelectedRecording = local;
        }

        Assert.True(pending.IsCancellationRequested);
        stream.SetException(new PlaybackException("An old request failed."));
        Avalonia.Threading.Dispatcher.UIThread.Post(() => returned.SetResult(), Avalonia.Threading.DispatcherPriority.Background);
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(dispose ? null : local.Path, player.Path);
        Assert.Equal(dispose ? 0 : 1, player.Opens);
        if (!dispose)
        {
            Assert.Null(ask.PlaybackNotice);
        }
    }

    private static JobViewModel LinkRecording(string url)
    {
        var job = new JobViewModel("/tmp/downloaded.wav") { SourceUrl = url };
        job.Complete(new Parakeet.Core.Jobs.JobResult
        {
            Job = new Parakeet.Core.Jobs.TranscriptionJob { InputPath = job.Path },
            State = Parakeet.Core.Jobs.JobState.Completed,
            Document = AskTabTests.Transcribed().Document,
        });
        return job;
    }

    [Fact]
    public async Task AnAudioOnlyBuildPlaysTheFileItDownloadedInsteadOfTheLink()
    {
        // Streaming buys nothing without a picture, and costs a network round trip on every
        // selection, so a build that cannot draw one opens the audio it already has.
        var player = new FakeMediaPlayer
        {
            DurationToReport = TimeSpan.FromMinutes(10),
            CanDrawVideo = false,
        };

        var (viewModel, _, main) = Create(player: player);

        viewModel.Url = "https://example.com/watch?v=abc";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.Equal(main.Transcribe.Jobs[0].Path, player.Path);
        Assert.NotEqual("https://example.com/watch?v=abc", player.Path);

        // And it says why there is no picture, because a link is a thing that usually has one.
        Assert.NotNull(main.Ask.VideoNotice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoredAudioReopensOnlyWhenItsRecordingIsSelected(bool selectStale)
    {
        var player = new FakeMediaPlayer
        {
            CanDrawVideo = false,
            BeforeOpenAsync = (path, _) => File.Exists(path)
                ? Task.CompletedTask
                : Task.FromException(new PlaybackException("Downloaded audio is missing.")),
        };
        var (viewModel, _, main) = Create(player: player);
        viewModel.Url = "https://www.youtube.com/watch?v=LzExSq9DU9w";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);
        var stale = Assert.Single(viewModel.Jobs);
        var otherPath = TestTemp.NewPath("other.wav");
        File.Copy(stale.Path, otherPath);
        viewModel.AddFiles([otherPath]);
        File.Delete(stale.Path);

        main.Ask.SelectedRecording = null;
        var selected = selectStale ? stale : viewModel.Jobs[1];
        main.Ask.SelectedRecording = selected;
        Assert.Equal(selectStale ? null : otherPath, player.Path);

        viewModel.Url = "https://youtu.be/LzExSq9DU9w";
        await viewModel.FetchUrlCommand.ExecuteAsync(null);

        Assert.Same(selected, main.Ask.SelectedRecording);
        Assert.Equal(selectStale ? stale.Path : otherPath, player.Path);
        Assert.Null(main.Ask.PlaybackNotice);
    }

    [AvaloniaFact]
    public void TheLinkBoxAndItsButtonAreBoundRatherThanMerelyDrawn()
    {
        // Every interface defect this window has shipped was a control wired to nothing.
        var directory = TestTemp.NewDirectory("uindosill-link");
        var fetcher = new FakeMediaUrlFetcher();
        var main = new MainWindowViewModel(
            new FakeEngineProvider(),
            new LocalModelStore(directory),
            ModelCatalog.Default,
            player: new FakeMediaPlayer(),
            fetcher: fetcher,
            downloadRoot: directory);

        var window = new MainWindow { DataContext = main };
        window.Show();
        window.UpdateLayout();

        var box = window.FindControl<TextBox>("LinkBox");
        var button = window.FindControl<Button>("FetchLink");
        var cancel = window.FindControl<Button>("CancelFetchLink");
        Assert.NotNull(box);
        Assert.NotNull(button);
        Assert.NotNull(cancel);

        Assert.False(button!.IsEnabled);

        box!.Text = "https://example.com/watch?v=abc";
        window.UpdateLayout();

        Assert.Equal("https://example.com/watch?v=abc", main.Transcribe.Url);
        Assert.True(button.IsEnabled);
        Assert.NotNull(button.Command);
        Assert.Same(main.Transcribe.FetchUrlCancelCommand, cancel.Command);
    }

    private static (TranscribeViewModel Transcribe, FakeMediaUrlFetcher Fetcher, MainWindowViewModel Main) Create(
        FakeMediaUrlFetcher? fetcher = null,
        FakeMediaPlayer? player = null)
    {
        var directory = TestTemp.NewDirectory("uindosill-link");
        var used = fetcher ?? new FakeMediaUrlFetcher();

        var main = new MainWindowViewModel(
            new FakeEngineProvider(),
            new LocalModelStore(directory),
            ModelCatalog.Default,
            player: player ?? new FakeMediaPlayer(),
            fetcher: used,
            downloadRoot: directory);

        main.Transcribe.OutputDirectory = directory;
        return (main.Transcribe, used, main);
    }
}
