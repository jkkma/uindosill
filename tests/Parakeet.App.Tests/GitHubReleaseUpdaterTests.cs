using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Parakeet.App.Services;

namespace Parakeet.App.Tests;

public class GitHubReleaseUpdaterTests
{
    private static readonly byte[] SetupBytes = [1, 2, 3, 4];
    private static readonly string Digest = $"sha256:{Convert.ToHexString(SHA256.HashData(SetupBytes))}";

    [Fact]
    public async Task StableBuildChoosesTheHighestNewStableReleaseWithItsOwnInstaller()
    {
        using var handler = new StubHttp(_ => Feed(
            Release("v9.0.0-rc.1", true, Asset("v9.0.0-rc.1")),
            Release("v8.0.0-rc.1", false, Asset("v8.0.0-rc.1")),
            Release("v7.0.0", false, Asset("v7.0.0", "win-cuda")),
            Release("v6.0.0", false, Asset("v6.0.0"), new { name = "releases.win.json" }),
            Release("v2.9.0", false, Asset("v2.9.0")),
            Release("v2.10.0", false, Asset("v2.10.0"))));
        using var client = new HttpClient(handler);
        using var updater = Updater(client);

        Assert.Equal("2.10.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("https://api.github.com/repos/jkkma/uindosill/releases?per_page=100",
            Assert.Single(handler.Requests).AbsoluteUri);
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
    }

    [Theory]
    [InlineData("2.0.0-rc.9", "2.0.0-rc.10")]
    [InlineData("2.0.0-rc.10+old", "2.0.0-rc.10+new")]
    public async Task PrereleaseBuildAlsoConsidersStableAndUsesSemverOrdering(string current, string newestCandidate)
    {
        var tag = $"v{newestCandidate}";
        using var handler = new StubHttp(_ => Feed(
            Release(tag, true, Asset(tag, "win-cuda")),
            Release("v1.9.0", false, Asset("v1.9.0", "win-cuda")),
            Release("v3.0.0", false, Asset("v3.0.0"))));
        using var client = new HttpClient(handler);
        using var updater = Updater(client, current, "win-cuda");

        var expected = current.Contains("+old", StringComparison.Ordinal) ? null : newestCandidate;
        Assert.Equal(expected, await updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StableReleaseCanReplaceItsReleaseCandidate()
    {
        using var handler = new StubHttp(_ => Feed(
            Release("v2.0.0-rc.10", true, Asset("v2.0.0-rc.10", "win-cuda")),
            Release("v2.0.0", false, Asset("v2.0.0", "win-cuda"))));
        using var client = new HttpClient(handler);
        using var updater = Updater(client, "2.0.0-rc.9", "win-cuda");

        Assert.Equal("2.0.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UninstalledCopyMakesNoRequest()
    {
        using var handler = new StubHttp(_ => throw new InvalidOperationException("Unexpected request."));
        using var client = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(null, "1.0.0", client);

        Assert.False(updater.IsInstalled);
        Assert.Null(await updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null, "https://github.com/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 4)]
    [InlineData("md5:01020304", "https://github.com/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 4)]
    [InlineData("valid", "https://github.com.evil.invalid/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 4)]
    [InlineData("valid", "https://github.com/other/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 4)]
    [InlineData("valid", "http://github.com/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 4)]
    [InlineData("valid", "https://github.com/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 0)]
    [InlineData("valid", "https://github.com/jkkma/uindosill/releases/download/v2.0.0/UindosillDesktop-win-Setup.exe", 2147483648L)]
    public async Task InvalidReleaseMetadataProducesNoDownload(string? digest, string url, long size)
    {
        using var handler = new StubHttp(_ => Feed(Release("v2.0.0", false, new
        {
            name = $"{PackagingIdentity.PackageId}-win-Setup.exe",
            state = "uploaded",
            digest = digest == "valid" ? Digest : digest,
            size,
            browser_download_url = url,
        })));
        using var client = new HttpClient(handler);
        using var updater = Updater(client);

        Assert.Null(await updater.CheckAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            updater.DownloadAsync(null, TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AVerifiedDownloadStartsInnoForTheSameInstallDirectory()
    {
        using var handler = new StubHttp(uri => uri.Host switch
        {
            "api.github.com" => Feed(Release("v2.0.0", false, Asset("v2.0.0", "win-cuda"))),
            "github.com" => Redirect("https://release-assets.githubusercontent.com/path?signature=example"),
            "release-assets.githubusercontent.com" => Setup(SetupBytes),
            _ => throw new InvalidOperationException("Unexpected origin."),
        });
        using var client = new HttpClient(handler);
        ProcessStartInfo? started = null;
        var installRoot = TestTemp.NewDirectory("uindosill custom install");
        using var updater = new GitHubReleaseUpdater(
            new DesktopInstallation(installRoot, "win-cuda"), "1.0.0", client, info => started = info);
        var progress = new ProgressTracker();
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        Assert.Single(handler.Requests);
        await updater.DownloadAsync(progress, ct);
        updater.ApplyAndRestart();

        Assert.NotNull(started);
        Assert.Equal(SetupBytes, File.ReadAllBytes(started.FileName));
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RESTARTAPP", $"/DIR={installRoot}"],
            started.ArgumentList);
        Assert.Equal(100, progress.Values[^1]);
        Assert.EndsWith("/UindosillDesktop-win-cuda-Setup.exe", handler.Requests[1].AbsolutePath,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://other.invalid/path")]
    [InlineData("http://release-assets.githubusercontent.com/path")]
    public async Task TheDownloadRejectsRedirectsOutsideGitHubsHttpsAssetOrigins(string redirect)
    {
        using var handler = new StubHttp(uri => uri.Host == "api.github.com"
            ? Feed(Release("v2.0.0", false, Asset("v2.0.0")))
            : Redirect(redirect));
        using var client = new HttpClient(handler);
        using var updater = Updater(client);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(null, ct));
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 }, 4)]             // truncated body
    [InlineData(new byte[] { 1, 2, 3, 4, 5 }, 4)]       // oversized body
    [InlineData(new byte[] { 1, 2, 3, 0 }, 4)]          // digest mismatch
    [InlineData(new byte[] { 1, 2, 3, 4 }, 99)]         // conflicting Content-Length
    public async Task AFailedVerificationCannotLaunchSetup(byte[] bytes, long contentLength)
    {
        using var handler = new StubHttp(uri =>
        {
            if (uri.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            var response = Setup(bytes);
            response.Content.Headers.ContentLength = contentLength;
            return response;
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(null, ct));
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
    }

    [Theory]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-rc.01")]
    [InlineData("1.0.0.0")]
    [InlineData("1.0.0-rc..1")]
    public void RejectsMalformedSemver(string version) => Assert.Null(ReleaseVersion.Parse(version));

    private static GitHubReleaseUpdater Updater(HttpClient client, string version = "1.0.0", string channel = "win") =>
        new(new DesktopInstallation(Path.GetTempPath(), channel), version, client,
            _ => throw new InvalidOperationException("Unexpected installer launch."));

    private static object Release(string tag, bool prerelease, params object[] assets) =>
        new { tag_name = tag, draft = false, prerelease, assets };

    private static object Asset(string tag, string channel = "win")
    {
        var name = $"{PackagingIdentity.PackageId}-{channel}-Setup.exe";
        return new
        {
            name,
            state = "uploaded",
            size = SetupBytes.Length,
            digest = Digest,
            browser_download_url = $"https://github.com/jkkma/uindosill/releases/download/{tag}/{name}",
        };
    }

    private static HttpResponseMessage Feed(params object[] releases) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(releases)),
    };

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(location) },
    };

    private static HttpResponseMessage Setup(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    private sealed class ProgressTracker : IProgress<int>
    {
        public List<int> Values { get; } = [];

        public void Report(int value) => Values.Add(value);
    }

    private sealed class StubHttp(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            return Task.FromResult(respond(uri));
        }
    }
}
