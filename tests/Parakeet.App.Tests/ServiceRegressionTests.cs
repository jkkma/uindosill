using System.Net;
using Parakeet.App.Services;
using Parakeet.App.Services.Mpv;
using Parakeet.App.Services.Tools;
using Parakeet.Audio;
using Parakeet.Core.Models;
using Parakeet.Engine.Python;

namespace Parakeet.App.Tests;

public class ServiceRegressionTests
{
    [Theory]
    [InlineData("{\"checkForUpdatesOnLaunch\":false,")]
    [InlineData("[]")]
    public void PartialUpdatePreservesUnreadableSettings(string contents)
    {
        var path = TestTemp.NewPath("settings.json");
        File.WriteAllText(path, contents);
        var store = new AppSettingsStore(path);

        Assert.Equal(AppSettings.Default, store.Load());
        Assert.False(store.Update(current => current with { AskThinking = true }));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public void PartialUpdateCanCreateSettingsWhenTheFileIsMissing()
    {
        var path = Path.Combine(TestTemp.NewDirectory("settings"), "data", "settings.json");
        var store = new AppSettingsStore(path);

        Assert.True(store.Update(current => current with { CheckForUpdatesOnLaunch = false }));
        Assert.False(store.Load().CheckForUpdatesOnLaunch);
    }

    [Fact]
    public void PartialUpdateDoesNotReplaceSettingsThatAppearedAfterItsRead()
    {
        var path = TestTemp.NewPath("settings.json");
        var store = new AppSettingsStore(path);
        const string contents = """{"checkForUpdatesOnLaunch":false}""";

        Assert.False(store.Update(current =>
        {
            File.WriteAllText(path, contents);
            return current with { AskThinking = true };
        }));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public void ClosingWavPlaybackReleasesTheFile()
    {
        var path = TestTemp.NewPath("playback.wav");
        WavWriter.WriteFloat32File(path, new float[160], 16_000);
        using var player = new SystemAudioPlayer();

        player.Open(path);
        Assert.Throws<IOException>(() =>
        {
            using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });
        player.Close();

        using var reopened = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(reopened.Length > 0);
    }

    [Fact]
    public void MpvCountsBytesInAnOptionLiteral()
    {
        const string path = @"C:\José,=100%🚀";

        Assert.Equal("%18%" + path, MpvMediaPlayer.OptionLiteral(path));
    }

    [Fact]
    public void EachCollidingModelCanBeSelectedAndLegacyNamesStillResolve()
    {
        var root = TestTemp.NewDirectory("models");
        var nested = Directory.CreateDirectory(Path.Combine(root, "catalogue")).FullName;
        var manualModel = Path.Combine(root, "answer.gguf");
        var nestedModel = Path.Combine(nested, "answer.gguf");
        File.WriteAllBytes(manualModel, new byte[2]);
        File.WriteAllBytes(nestedModel, new byte[4]);
        var selected = "answer.gguf";
        var provider = new LlamaAnswerEngineProvider(new LocalModelStore(root), chosenModel: () => selected);

        Assert.Equal(["catalogue/answer.gguf", "./answer.gguf"], provider.AvailableModelFileNames(out var resolved));
        Assert.Equal("catalogue/answer.gguf", resolved);
        Assert.Equal(nestedModel, provider.FindModelFile());

        selected = "./answer.gguf";
        Assert.Equal(manualModel, provider.FindModelFile());
        selected = "catalogue/answer.gguf";
        Assert.Equal(nestedModel, provider.FindModelFile());

        File.Delete(manualModel);
        Assert.Equal(["answer.gguf"], provider.AvailableModelFileNames(out resolved));
        Assert.Equal("answer.gguf", resolved);
        Assert.Equal(nestedModel, provider.FindModelFile());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"assets":[]}""")]
    [InlineData("""{"tag_name":"v1"}""")]
    [InlineData("""{"tag_name":"v1","assets":[{"name":"yt-dlp.exe","browser_download_url":"/relative"}]}""")]
    public async Task MalformedToolReleaseIsReportedWithoutAttemptingADownload(string body)
    {
        using var handler = new ReleaseHandler(body);
        using var client = new HttpClient(handler);
        using var updater = new ToolUpdater(client);

        var failure = await Assert.ThrowsAsync<IOException>(() => updater.UpdateAsync(UpdatableTool.YtDlp));

        Assert.Contains("yt-dlp/yt-dlp", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task VersionProbeDrainsStderrWhileWaitingForStdout()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The fixture is a Unix executable.");
            return;
        }

        var path = TestTemp.NewPath("version");
        File.WriteAllText(path, "#!/bin/sh\nhead -c 1048576 /dev/zero >&2\nprintf 'deno 2.9.6\\n'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Equal("2.9.6", await ToolUpdater.ProbeVersionAsync(path, TimeSpan.FromSeconds(5), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(8)));
    }

    [Fact]
    public async Task VersionProbeStopsWaitingForAHungTool()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The fixture is a Unix executable.");
            return;
        }

        var path = TestTemp.NewPath("version");
        File.WriteAllText(path, "#!/bin/sh\nexec /bin/sleep 30\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Null(await ToolUpdater.ProbeVersionAsync(path, TimeSpan.FromMilliseconds(200), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task DiarisationWarningExplainsFailedCudaAndTheActualWebGpuRoute()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The fixture is a Unix executable.");
            return;
        }

        var path = TestTemp.NewPath("sidecar");
        File.WriteAllText(path, $$$"""
            #!/bin/sh
            read -r request
            printf '%s\n' '{"id":1,"type":"result","protocol":{{{PythonSidecar.ProtocolVersion}}}}'
            read -r request
            printf '%s\n' '{"id":2,"type":"result","capabilities":{"backend":"webgpu","embeddingBackend":"onnx:webgpu","supportsFixedSpeakerCount":false,"maxSpeakers":null,"reliableUpToSeconds":null,"fellBackFrom":["cuda: driver unavailable"]}}'
            read -r request
            printf '%s\n' '{"id":3,"type":"result"}'
            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var sidecar = new PythonSidecar(new PythonRuntime.Resolution
        {
            Interpreter = path,
            PackageRoot = Path.GetDirectoryName(path)!,
            Source = PythonRuntime.BundleSource.Environment,
        });
        await using var labeller = new SidecarSpeakerLabeller(
            new SidecarLabellerOptions { ModelPath = Path.GetDirectoryName(path)! }, sidecar);

        await labeller.LoadAsync(deadline.Token);
        var warning = new EngineProvider().DescribeLabeller(labeller);

        Assert.Contains("cuda: driver unavailable", warning, StringComparison.Ordinal);
        Assert.Contains("CPU segmentation and onnx:webgpu speaker embeddings", warning, StringComparison.Ordinal);
    }

    private sealed class ReleaseHandler(string body) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}

[CollectionDefinition(nameof(ServiceToolEnvironment), DisableParallelization = true)]
public class ServiceToolEnvironment;

[Collection(nameof(ServiceToolEnvironment))]
public class ServiceToolRegressionTests
{
    [Fact]
    public void MpvHookFollowsTheFirstUserToolUpdateAndRemoval()
    {
        var originalTools = Environment.GetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable);
        var originalProfile = Environment.GetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable);
        var profile = TestTemp.NewDirectory("mpv-tools");
        try
        {
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, profile);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, null);
            var initial = MpvMediaPlayer.YtDlpHookOptions();

            var userTools = Directory.CreateDirectory(ToolUpdater.UserToolsDirectory);
            var updated = Path.Combine(userTools.FullName, "yt-dlp.exe");
            File.WriteAllText(updated, "updated");
            var option = $"ytdl_hook-ytdl_path={MpvMediaPlayer.OptionLiteral(updated)}";
            Assert.NotEqual(initial, option);
            Assert.Equal(option, MpvMediaPlayer.YtDlpHookOptions());

            File.Delete(updated);
            Assert.Equal(initial, MpvMediaPlayer.YtDlpHookOptions());
        }
        finally
        {
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, originalTools);
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, originalProfile);
        }
    }

    [Fact]
    public void DenoSearchPrependsItsOwnDirectoryWhenToolsAreSplit()
    {
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalTools = Environment.GetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable);
        var originalProfile = Environment.GetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable);
        var profile = TestTemp.NewDirectory("split-tools");
        var userTools = Directory.CreateDirectory(Path.Combine(profile, "tools")).FullName;
        var overrideTools = Directory.CreateDirectory(userTools + "-old").FullName;
        try
        {
            var ytDlp = Path.Combine(overrideTools, "yt-dlp.exe");
            var deno = Path.Combine(userTools, "deno.exe");
            File.WriteAllText(ytDlp, string.Empty);
            File.WriteAllText(deno, string.Empty);
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, profile);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, overrideTools);
            Environment.SetEnvironmentVariable("PATH", overrideTools);

            Assert.True(BundledTools.CanFetchUrls);
            Assert.Equal(ytDlp, BundledTools.YtDlpPath);
            Assert.Equal(deno, BundledTools.DenoPath);
            Assert.False(ToolUpdater.IsFromUserData(UpdatableTool.YtDlp));
            Assert.True(ToolUpdater.IsFromUserData(UpdatableTool.Deno));
            BundledTools.PrependToPath();
            BundledTools.PrependToPath();

            Assert.Equal(userTools + Path.PathSeparator + overrideTools, Environment.GetEnvironmentVariable("PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, originalProfile);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, originalTools);
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Fact]
    public async Task FailedDownloaderStartRemovesItsWorkingDirectory()
    {
        var originalTools = Environment.GetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable);
        var tools = TestTemp.NewDirectory("invalid-downloader");
        var downloads = TestTemp.NewDirectory("downloads");
        try
        {
            File.WriteAllText(Path.Combine(tools, "yt-dlp.exe"), string.Empty);
            File.WriteAllText(Path.Combine(tools, "deno.exe"), string.Empty);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, tools);
            var fetcher = new YtDlpMediaUrlFetcher();

            var failure = await Assert.ThrowsAsync<MediaFetchException>(
                () => fetcher.FetchAudioAsync("https://example.invalid/audio", downloads));

            Assert.StartsWith("Could not start yt-dlp:", failure.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(downloads));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, originalTools);
        }
    }
}
