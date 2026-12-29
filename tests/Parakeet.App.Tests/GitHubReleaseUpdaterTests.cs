using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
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

    [Fact]
    public async Task ReleaseDiscoveryFollowsNextPageLinksAndIgnoresUntrustedLinks()
    {
        using var handler = new StubHttp(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Query.Contains("page=2", StringComparison.Ordinal))
            {
                var page2 = Feed(Release("v2.5.0", false, Asset("v2.5.0")));
                page2.Headers.Add("Link", "<https://evil.invalid/repos/jkkma/uindosill/releases?page=3>; rel=\"next\"");
                return page2;
            }

            var page1 = Feed(Release("v1.5.0", false, Asset("v1.5.0")));
            page1.Headers.Add(
                "Link",
                "<https://api.github.com/repos/jkkma/uindosill/releases?per_page=100&page=2>; rel=\"next\"");
            return page1;
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client);

        Assert.Equal("2.5.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RateLimitAndNonArrayReleaseResponsesFailWithClearErrors()
    {
        using var rateLimitedHandler = new StubHttp(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return response;
        });
        using var rateLimitedClient = new HttpClient(rateLimitedHandler);
        using var rateLimitedUpdater = Updater(rateLimitedClient);
        var rateError = await Assert.ThrowsAsync<HttpRequestException>(
            () => rateLimitedUpdater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Contains("rate limit", rateError.Message, StringComparison.OrdinalIgnoreCase);

        using var badJsonHandler = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"message\":\"unexpected\"}"),
        });
        using var badJsonClient = new HttpClient(badJsonHandler);
        using var badJsonUpdater = Updater(badJsonClient);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => badJsonUpdater.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnIncompleteInstallationAllowsSameVersionRepairWithoutDowngrading()
    {
        using var handler = new StubHttp(_ => Feed(
            Release("v0.9.0", false, Asset("v0.9.0")),
            Release("v1.0.0", false, Asset("v1.0.0"))));
        using var client = new HttpClient(handler);
        var install = new DesktopInstallation(
            TestTemp.NewDirectory("uindosill-repair-install"),
            "win",
            RepairReason: "A previous update did not finish cleanly.");
        using var updater = new GitHubReleaseUpdater(
            install,
            "1.0.0",
            client,
            _ => throw new InvalidOperationException("Unexpected launch."),
            attemptStore: new UpdateAttemptStore(TestTemp.NewDirectory("uindosill-repair-data")),
            isSetupRunning: () => false);

        Assert.True(updater.NeedsRepair);
        Assert.Equal("1.0.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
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
        Assert.Null(updater.Channel);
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
    public async Task AVerifiedDownloadStartsInnoForTheSameInstallDirectoryWithLogAndRestartExitCode()
    {
        using var handler = new StubHttp(request => request.RequestUri!.Host switch
        {
            "api.github.com" => Feed(Release("v2.0.0", false, Asset("v2.0.0", "win-cuda"))),
            "github.com" => Redirect("https://release-assets.githubusercontent.com/path?signature=example"),
            "release-assets.githubusercontent.com" => Setup(SetupBytes),
            _ => throw new InvalidOperationException("Unexpected origin."),
        });
        using var client = new HttpClient(handler);
        ProcessStartInfo? started = null;
        var installRoot = TestTemp.NewDirectory("uindosill custom install");
        var dataRoot = TestTemp.NewDirectory("uindosill-update-data");
        var attemptStore = new UpdateAttemptStore(dataRoot);
        using var updater = new GitHubReleaseUpdater(
            new DesktopInstallation(installRoot, "win-cuda"),
            "1.0.0",
            client,
            info => started = info,
            attemptStore: attemptStore,
            isSetupRunning: () => false);
        var progress = new ProgressTracker();
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("win-cuda", updater.Channel);
        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        Assert.Single(handler.Requests);
        await updater.DownloadAsync(progress, ct);
        Assert.True(updater.HasVerifiedInstaller);
        updater.ApplyAndRestart();

        Assert.NotNull(started);
        Assert.Equal(SetupBytes, File.ReadAllBytes(started.FileName));
        Assert.Equal(7, started.ArgumentList.Count);
        Assert.Equal(
            ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RESTARTAPP", "/RESTARTEXITCODE=3010", $"/DIR={installRoot}"],
            started.ArgumentList.Take(6));
        Assert.StartsWith($"/LOG={attemptStore.LogDirectory}", started.ArgumentList[6], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(100, progress.Values[^1]);
        Assert.EndsWith("/UindosillDesktop-win-cuda-Setup.exe", handler.Requests[1].AbsolutePath,
            StringComparison.Ordinal);

        var attempt = attemptStore.Load();
        Assert.NotNull(attempt);
        Assert.Equal("2.0.0", attempt!.TargetVersion);
        Assert.Equal(installRoot, attempt.InstallRoot);
    }

    [Fact]
    public async Task StalledDownloadBodyTimesOutAndResumesWithRangeRequest()
    {
        var cdnRequests = 0;
        var rangeHeaders = new List<string?>();
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            if (request.RequestUri.Host == "github.com")
            {
                return Redirect($"https://release-assets.githubusercontent.com/path?attempt={cdnRequests + 1}");
            }

            cdnRequests++;
            rangeHeaders.Add(request.Headers.Range?.ToString());
            if (cdnRequests == 1)
            {
                var stalled = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallAfterBytesStream(SetupBytes[..2])),
                };
                stalled.Content.Headers.ContentLength = SetupBytes.Length;
                return stalled;
            }

            Assert.Equal("bytes=2-", request.Headers.Range?.ToString());
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(SetupBytes[2..]),
            };
            resumed.Content.Headers.ContentLength = SetupBytes.Length - 2;
            resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, SetupBytes.Length - 1, SetupBytes.Length);
            return resumed;
        });
        using var client = new HttpClient(handler);
        ProcessStartInfo? started = null;
        using var updater = new GitHubReleaseUpdater(
            new DesktopInstallation(TestTemp.NewDirectory("uindosill-stall-install"), "win"),
            "1.0.0",
            client,
            info => started = info,
            readTimeout: TimeSpan.FromMilliseconds(200),
            maxDownloadAttempts: 3,
            attemptStore: new UpdateAttemptStore(TestTemp.NewDirectory("uindosill-stall-data")),
            isSetupRunning: () => false,
            retryBaseDelay: TimeSpan.Zero);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await updater.DownloadAsync(null, ct);
        updater.ApplyAndRestart();

        Assert.Equal(2, cdnRequests);
        Assert.Equal([null, "bytes=2-"], rangeHeaders);
        Assert.NotNull(started);
        Assert.Equal(SetupBytes, File.ReadAllBytes(started!.FileName));
    }

    [Fact]
    public async Task MismatchedContentRangeOnResumeFailsVerification()
    {
        var assetRequests = 0;
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            assetRequests++;
            if (assetRequests == 1)
            {
                var truncated = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(SetupBytes[..2]),
                };
                truncated.Content.Headers.ContentLength = SetupBytes.Length;
                return truncated;
            }

            var badRange = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(SetupBytes[1..]),
            };
            badRange.Content.Headers.ContentLength = SetupBytes.Length - 1;
            badRange.Content.Headers.ContentRange = new ContentRangeHeaderValue(1, SetupBytes.Length - 1, SetupBytes.Length);
            return badRange;
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client, readTimeout: TimeSpan.FromMilliseconds(200));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(null, ct));
        Assert.False(updater.HasVerifiedInstaller);
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
    }

    [Fact]
    public async Task ResumeFallsBackCleanlyWhenServerIgnoresRangeWithFullResponse()
    {
        var assetRequests = 0;
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            assetRequests++;
            return assetRequests == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(SetupBytes[..2]) { Headers = { ContentLength = SetupBytes.Length } },
                }
                : Setup(SetupBytes);
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client, readTimeout: TimeSpan.FromMilliseconds(100));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await updater.DownloadAsync(null, ct);
        Assert.Equal(2, assetRequests);
        Assert.True(updater.HasVerifiedInstaller);
    }

    [Fact]
    public async Task CancellingDownloadCleansUpAndPreventsApply()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallAfterBytesStream(SetupBytes[..1], onStall: () => cts.Cancel())),
            };
            response.Content.Headers.ContentLength = SetupBytes.Length;
            return response;
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client, readTimeout: TimeSpan.FromSeconds(5));

        Assert.Equal("2.0.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.DownloadAsync(null, cts.Token));
        Assert.False(updater.HasVerifiedInstaller);
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
    }

    [Fact]
    public async Task FailedApplyPreservesVerifiedInstallerAndClearsAttemptRecordForRetry()
    {
        var downloads = 0;
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            downloads++;
            return Setup(SetupBytes);
        });
        using var client = new HttpClient(handler);
        var attemptStore = new UpdateAttemptStore(TestTemp.NewDirectory("uindosill-retry-apply"));
        var shouldFail = true;
        var launchCount = 0;
        using var updater = new GitHubReleaseUpdater(
            new DesktopInstallation(TestTemp.NewDirectory("uindosill-retry-install"), "win"),
            "1.0.0",
            client,
            _ =>
            {
                launchCount++;
                if (shouldFail)
                {
                    throw new InvalidOperationException("Blocked by security software.");
                }
            },
            attemptStore: attemptStore,
            isSetupRunning: () => false);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await updater.CheckAsync(ct));
        await updater.DownloadAsync(null, ct);
        Assert.Throws<InvalidOperationException>(updater.ApplyAndRestart);
        Assert.Null(attemptStore.Load());
        Assert.True(updater.HasVerifiedInstaller);

        shouldFail = false;
        await updater.DownloadAsync(null, ct);
        updater.ApplyAndRestart();

        Assert.Equal(1, downloads);
        Assert.Equal(2, launchCount);
        Assert.NotNull(attemptStore.Load());
    }

    [Fact]
    public void ReconcileHandlesRestartAppSuccessWhileSetupMutexStillClosingAndLocalizedLogs()
    {
        var installRoot = TestTemp.NewDirectory("uindosill-reconcile-ok");
        File.WriteAllText(Path.Combine(installRoot, "Uindosill.exe"), "stub");
        File.WriteAllText(Path.Combine(installRoot, "install-channel.txt"), "win\r\n");
        File.WriteAllText(Path.Combine(installRoot, "unins000.exe"), "stub");
        File.WriteAllText(Path.Combine(installRoot, "unins000.dat"), "stub");
        File.WriteAllText(
            Path.Combine(installRoot, "install-files.txt"),
            "Uindosill.exe\r\ninstall-channel.txt\r\ninstall-files.txt\r\n");

        var dataRoot = TestTemp.NewDirectory("uindosill-reconcile-data");
        var store = new UpdateAttemptStore(dataRoot);
        var logPath = store.CreateLogPath("2.0.0");
        // Non-English or custom log that closes without the exact English success phrase.
        File.WriteAllText(logPath, "Instalacion terminada.\r\nLog closed.\r\n");
        store.Save(new UpdateAttempt(
            "2.0.0", "1.0.0", "win", IsRepair: false, installRoot, logPath, DateTimeOffset.UtcNow));

        var installation = PackagingIdentity.FindInstallation(
            installRoot, installRoot, Path.Combine(installRoot, "Uindosill.exe"), isSetupRunning: () => true)!;
        using var updater = new GitHubReleaseUpdater(
            installation, "2.0.0", attemptStore: store, isSetupRunning: () => true);

        Assert.Null(updater.ConsumePreviousOutcome());
        Assert.Null(store.Load());
    }

    [Fact]
    public void ReconcileSurfacesFailedRollbackAndRebootRequiredAttemptsWithLogPath()
    {
        var installRoot = TestTemp.NewDirectory("uindosill-reconcile-fail");
        var dataRoot = TestTemp.NewDirectory("uindosill-reconcile-fail-data");
        var started = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var bootTime = started.AddHours(-2);
        var store = new UpdateAttemptStore(dataRoot, () => started, () => bootTime);

        var failLog = store.CreateLogPath("2.0.0");
        File.WriteAllText(failLog, "The previous application files are unchanged.\r\nUindosill was not updated.\r\n");
        store.Save(new UpdateAttempt("2.0.0", "1.0.0", "win", false, installRoot, failLog, started));

        var install = new DesktopInstallation(installRoot, "win");
        var failed = store.Reconcile(install, ReleaseVersion.Parse("1.0.0")!, () => true, out _);
        Assert.NotNull(failed);
        Assert.Equal(UpdateOutcomeKind.Failed, failed!.Kind);
        Assert.Contains(failLog, failed.Message, StringComparison.Ordinal);
        Assert.Null(store.Load());

        var rebootLog = store.CreateLogPath("2.0.0");
        File.WriteAllText(rebootLog, "Installation process succeeded.\r\nNeed to restart Windows? Yes\r\nLog closed.\r\n");
        store.Save(new UpdateAttempt("2.0.0", "1.0.0", "win", false, installRoot, rebootLog, started));

        var beforeReboot = store.Reconcile(install, ReleaseVersion.Parse("2.0.0")!, () => false, out _);
        Assert.NotNull(beforeReboot);
        Assert.Equal(UpdateOutcomeKind.RebootRequired, beforeReboot!.Kind);
        Assert.NotNull(store.Load());

        // Once the system has booted after the update ran, the pending reboot clears cleanly.
        bootTime = started.AddMinutes(2);
        var afterReboot = store.Reconcile(install, ReleaseVersion.Parse("2.0.0")!, () => false, out _);
        Assert.Null(afterReboot);
        Assert.Null(store.Load());
    }

    [Fact]
    public void PersistedAttemptIgnoresPathsOutsideControlledLogAndTempRoots()
    {
        var installRoot = TestTemp.NewDirectory("uindosill-controlled-install");
        var dataRoot = TestTemp.NewDirectory("uindosill-controlled-data");
        var tempRoot = TestTemp.NewDirectory("uindosill-controlled-temp");
        var outsideDir = TestTemp.NewDirectory("uindosill-outside-dir");
        var outsideLog = Path.Combine(outsideDir, "outside.log");
        var outsideDownload = Directory.CreateDirectory(Path.Combine(outsideDir, $"{PackagingIdentity.PackageId}-update-evil"));
        File.WriteAllText(outsideLog, "Need to restart Windows? Yes\r\nUindosill was not updated.\r\n");
        File.WriteAllBytes(Path.Combine(outsideDownload.FullName, "Setup.exe"), SetupBytes);

        var store = new UpdateAttemptStore(dataRoot);
        store.Save(new UpdateAttempt(
            "2.0.0", "1.0.0", "win", false, installRoot, outsideLog, DateTimeOffset.UtcNow, outsideDownload.FullName));

        var install = new DesktopInstallation(installRoot, "win");
        using var updater = new GitHubReleaseUpdater(
            install, "2.0.0", attemptStore: store, isSetupRunning: () => false, tempRoot: tempRoot);

        // Must ignore the outside log (no false reboot/failure) and must never delete outsideDownload.
        Assert.Null(updater.ConsumePreviousOutcome());
        Assert.True(Directory.Exists(outsideDownload.FullName));
        Assert.True(File.Exists(Path.Combine(outsideDownload.FullName, "Setup.exe")));
    }

    [Fact]
    public async Task NeedsRepairIsCachedBetweenPropertyReadsAndRefreshedOnCheck()
    {
        var installRoot = TestTemp.NewDirectory("uindosill-cached-health");
        var executable = Path.Combine(installRoot, "Uindosill.exe");
        var extra = Path.Combine(installRoot, "payload.dll");
        File.WriteAllText(executable, "stub");
        File.WriteAllText(extra, "stub");
        File.WriteAllText(Path.Combine(installRoot, "install-channel.txt"), "win\r\n");
        File.WriteAllText(Path.Combine(installRoot, "unins000.exe"), "stub");
        File.WriteAllText(Path.Combine(installRoot, "unins000.dat"), "stub");
        File.WriteAllText(
            Path.Combine(installRoot, "install-files.txt"),
            "Uindosill.exe\r\ninstall-channel.txt\r\ninstall-files.txt\r\npayload.dll\r\n");

        var installation = PackagingIdentity.FindInstallation(
            installRoot, installRoot, executable, isSetupRunning: () => false)!;
        using var handler = new StubHttp(_ => Feed(Release("v1.0.0", false, Asset("v1.0.0"))));
        using var client = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(
            installation, "1.0.0", client,
            attemptStore: new UpdateAttemptStore(TestTemp.NewDirectory("uindosill-cached-data")),
            isSetupRunning: () => false);

        Assert.False(updater.NeedsRepair);

        // Delete a payload file after construction: getters stay cheap/cached until CheckAsync refreshes.
        File.Delete(extra);
        Assert.False(updater.NeedsRepair);

        Assert.Equal("1.0.0", await updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.True(updater.NeedsRepair);
    }

    [Fact]
    public void RemoveStaleDownloadsDeletesExpiredUpdateFoldersAndKeepsFreshOnes()
    {
        var tempRoot = TestTemp.NewDirectory("uindosill-stale-temp");
        var stale = Directory.CreateDirectory(Path.Combine(tempRoot, $"{PackagingIdentity.PackageId}-update-stale"));
        var fresh = Directory.CreateDirectory(Path.Combine(tempRoot, $"{PackagingIdentity.PackageId}-update-fresh"));
        File.WriteAllBytes(Path.Combine(stale.FullName, "Setup.exe"), SetupBytes);
        File.WriteAllBytes(Path.Combine(fresh.FullName, "Setup.exe"), SetupBytes);
        Directory.SetLastWriteTimeUtc(stale.FullName, DateTime.UtcNow.AddHours(-2));

        GitHubReleaseUpdater.RemoveStaleDownloads(TimeSpan.FromHours(1), tempRoot);

        Assert.False(Directory.Exists(stale.FullName));
        Assert.True(Directory.Exists(fresh.FullName));
    }

    [Theory]
    [InlineData("https://other.invalid/path")]
    [InlineData("http://release-assets.githubusercontent.com/path")]
    public async Task TheDownloadRejectsRedirectsOutsideGitHubsHttpsAssetOrigins(string redirect)
    {
        using var handler = new StubHttp(request => request.RequestUri!.Host == "api.github.com"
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
        using var handler = new StubHttp(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return Feed(Release("v2.0.0", false, Asset("v2.0.0")));
            }

            var response = Setup(bytes);
            response.Content.Headers.ContentLength = contentLength;
            return response;
        });
        using var client = new HttpClient(handler);
        using var updater = Updater(client, readTimeout: TimeSpan.FromMilliseconds(100));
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

    private static GitHubReleaseUpdater Updater(
        HttpClient client,
        string version = "1.0.0",
        string channel = "win",
        TimeSpan? readTimeout = null) =>
        new(new DesktopInstallation(Path.GetTempPath(), channel),
            version,
            client,
            _ => throw new InvalidOperationException("Unexpected installer launch."),
            readTimeout: readTimeout,
            attemptStore: new UpdateAttemptStore(TestTemp.NewDirectory("uindosill-updater-test-data")),
            isSetupRunning: () => false);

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

    private sealed class StallAfterBytesStream(byte[] prefix, Action? onStall = null) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var toCopy = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                return toCopy;
            }

            onStall?.Invoke();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
