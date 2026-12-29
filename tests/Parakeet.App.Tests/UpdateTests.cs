using Parakeet.App.Services;
using Parakeet.App.ViewModels;

namespace Parakeet.App.Tests;

/// <summary>An <see cref="IAppUpdater"/> that records what was asked of it and reaches no network.</summary>
internal sealed class FakeUpdater : IAppUpdater
{
    private bool _outcomeConsumed;

    public bool IsInstalled { get; set; } = true;

    public string? Channel { get; set; } = "win";

    public string CurrentVersion { get; set; } = "1.0.0";

    public bool NeedsRepair { get; set; }

    public string? RepairReason { get; set; }

    public bool HasVerifiedInstaller { get; set; }

    public UpdateAttemptOutcome? PreviousOutcome { get; set; }

    public string? Available { get; set; }

    public Exception? CheckThrows { get; set; }

    /// <summary>Held open so a test can look at the view model mid-check.</summary>
    public Task? CheckGate { get; set; }

    public Task? DownloadGate { get; set; }

    public Exception? DownloadThrows { get; set; }

    public Exception? ApplyThrows { get; set; }

    public bool MarkVerifiedOnDownload { get; set; }

    public int Checks { get; private set; }

    public int Downloads { get; private set; }

    public int Applies { get; private set; }

    public bool ProgressWasSupplied { get; private set; }

    public List<string> Order { get; } = [];

    public UpdateAttemptOutcome? ConsumePreviousOutcome()
    {
        if (_outcomeConsumed)
        {
            return null;
        }

        _outcomeConsumed = true;
        return PreviousOutcome;
    }

    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        Checks++;
        Order.Add("check");

        if (CheckGate is not null)
        {
            await CheckGate.WaitAsync(ct);
        }

        ct.ThrowIfCancellationRequested();

        if (CheckThrows is not null)
        {
            throw CheckThrows;
        }

        return Available;
    }

    public async Task DownloadAsync(IProgress<int>? progress, CancellationToken ct)
    {
        Downloads++;
        Order.Add("download");
        ProgressWasSupplied = progress is not null;

        // The same shape as CheckGate, and for the same reason: it holds the call open so a test
        // can read what the window is saying while the download is still running, which is the
        // only moment that line is on screen.
        if (DownloadGate is not null)
        {
            await DownloadGate.WaitAsync(ct);
        }

        ct.ThrowIfCancellationRequested();

        if (DownloadThrows is not null)
        {
            throw DownloadThrows;
        }

        if (MarkVerifiedOnDownload)
        {
            HasVerifiedInstaller = true;
        }

        progress?.Report(100);
    }

    public void ApplyAndRestart()
    {
        Applies++;
        Order.Add("apply");
        if (ApplyThrows is not null)
        {
            throw ApplyThrows;
        }
    }
}

public class UpdatesViewModelTests
{
    private static AppSettingsStore TempSettings() =>
        new(TestTemp.NewPath("settings.json"));

    private static UpdatesViewModel New(FakeUpdater updater, Func<Task>? shutdown = null) =>
        new(updater, TempSettings(), shutdown);

    [Fact]
    public async Task ANewerVersionBecomesAVisibleNotice()
    {
        var updater = new FakeUpdater { Available = "1.1.0", CurrentVersion = "1.0.0" };
        var viewModel = New(updater);

        await viewModel.CheckOnLaunchAsync();

        Assert.True(viewModel.IsUpdateAvailable);
        Assert.True(viewModel.ShowBanner);
        Assert.Equal("1.1.0", viewModel.AvailableVersion);
        Assert.Contains("1.1.0", viewModel.Notice, StringComparison.Ordinal);
        Assert.Contains("1.0.0", viewModel.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoNewerVersionSaysSoAndShowsNoNotice()
    {
        var updater = new FakeUpdater { Available = null };
        var viewModel = New(updater);

        await viewModel.CheckOnLaunchAsync();

        Assert.False(viewModel.IsUpdateAvailable);
        Assert.False(viewModel.ShowBanner);
        Assert.Empty(viewModel.Notice);
        Assert.Contains("Up to date", viewModel.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepairNeededNeverClaimsUpToDateAndOffersSameVersionRepair()
    {
        var missingRelease = new FakeUpdater
        {
            CurrentVersion = "1.2.0",
            NeedsRepair = true,
            RepairReason = "One or more installed files are missing.",
            Available = null,
        };
        var missingVm = New(missingRelease);
        await missingVm.CheckOnLaunchAsync();

        Assert.True(missingVm.ShowBanner);
        Assert.DoesNotContain("Up to date", missingVm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing", missingVm.Status, StringComparison.OrdinalIgnoreCase);

        var sameVersion = new FakeUpdater
        {
            CurrentVersion = "1.2.0",
            NeedsRepair = true,
            RepairReason = "A previous update did not finish cleanly.",
            Available = "1.2.0",
        };
        var repairVm = New(sameVersion);
        await repairVm.CheckOnLaunchAsync();

        Assert.True(repairVm.IsUpdateAvailable);
        Assert.True(repairVm.IsRepairAvailable);
        Assert.Equal("Repair and restart", repairVm.InstallActionLabel);
        Assert.Contains("repair", repairVm.Notice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreviousUpdateFailureAndRebootOutcomesSurfaceAndAreNotHiddenByLaunchCheck()
    {
        var failedUpdater = new FakeUpdater
        {
            Available = "1.2.0",
            PreviousOutcome = new UpdateAttemptOutcome(
                UpdateOutcomeKind.Failed,
                "1.2.0",
                "The update to version 1.2.0 did not finish. Setup log: C:\\logs\\update.log",
                @"C:\logs\update.log"),
        };
        var failedVm = New(failedUpdater);
        Assert.True(failedVm.ShowBanner);
        await failedVm.CheckOnLaunchAsync();
        Assert.True(failedVm.ShowBanner);
        Assert.Contains(@"C:\logs\update.log", failedVm.BannerText, StringComparison.Ordinal);
        Assert.True(failedVm.CanInstall);

        var rebootUpdater = new FakeUpdater
        {
            Available = "1.2.0",
            PreviousOutcome = new UpdateAttemptOutcome(
                UpdateOutcomeKind.RebootRequired,
                "1.2.0",
                "Updating to version 1.2.0 requires restarting Windows to finish.",
                null),
        };
        var rebootVm = New(rebootUpdater);
        await rebootVm.CheckOnLaunchAsync();
        Assert.Equal(0, rebootUpdater.Checks);
        Assert.True(rebootVm.ShowBanner);
        Assert.Contains("restarting Windows", rebootVm.BannerText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancellingDownloadLeavesAvailableVersionIntactAndNeverApplies()
    {
        var gate = new TaskCompletionSource();
        var updater = new FakeUpdater { Available = "1.1.0", DownloadGate = gate.Task };
        var viewModel = New(updater);
        await viewModel.CheckOnLaunchAsync();

        var install = viewModel.InstallCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsDownloading);
        Assert.True(viewModel.CanCancel);
        Assert.True(viewModel.ShowBanner);

        viewModel.CancelCommand.Execute(null);
        await install;

        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.IsDownloading);
        Assert.Equal(0, updater.Applies);
        Assert.True(viewModel.CanInstall);
        Assert.Contains("cancelled", viewModel.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nothing was changed", viewModel.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingDuringDownloadCancelsAndNeverLaunchesSetup()
    {
        var gate = new TaskCompletionSource();
        var updater = new FakeUpdater { Available = "1.1.0", DownloadGate = gate.Task };
        var shutdownCalls = 0;
        var viewModel = New(updater, shutdown: () =>
        {
            shutdownCalls++;
            return Task.CompletedTask;
        });
        await viewModel.CheckOnLaunchAsync();

        var install = viewModel.InstallCommand.ExecuteAsync(null);
        viewModel.CancelForClose();
        await install;

        Assert.Equal(0, shutdownCalls);
        Assert.Equal(0, updater.Applies);
        Assert.False(viewModel.CanCheck);
        Assert.False(viewModel.CanInstall);
    }

    [Fact]
    public async Task ShutdownFailureMarksEngineReleasedAndBlocksBothCheckAndRetryEvenWhenVerified()
    {
        var updater = new FakeUpdater { Available = "1.1.0", MarkVerifiedOnDownload = true };
        var shutdownCalls = 0;
        var viewModel = New(updater, shutdown: () =>
        {
            shutdownCalls++;
            throw new InvalidOperationException("GPU teardown failed");
        });
        await viewModel.CheckOnLaunchAsync();

        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(1, shutdownCalls);
        Assert.Equal(0, updater.Applies);
        Assert.False(viewModel.CanCheck);
        Assert.False(viewModel.CanInstall);
        Assert.True(viewModel.ShowBanner);
        Assert.Contains("already shut its engine down", viewModel.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was changed", viewModel.Status, StringComparison.Ordinal);

        // A second Install invocation must not bypass the failed shutdown.
        await viewModel.InstallCommand.ExecuteAsync(null);
        Assert.Equal(0, updater.Applies);
    }

    [Fact]
    public async Task PostShutdownApplyFailureAllowsRetryingVerifiedInstallerWithoutRedownloading()
    {
        var updater = new FakeUpdater
        {
            Available = "1.1.0",
            MarkVerifiedOnDownload = true,
            ApplyThrows = new InvalidOperationException("Launch blocked"),
        };
        var shutdownCalls = 0;
        var viewModel = New(updater, shutdown: () =>
        {
            shutdownCalls++;
            return Task.CompletedTask;
        });
        await viewModel.CheckOnLaunchAsync();

        await viewModel.InstallCommand.ExecuteAsync(null);
        Assert.Equal(1, updater.Downloads);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, updater.Applies);
        Assert.False(viewModel.CanCheck);
        Assert.True(viewModel.CanInstall);
        Assert.True(viewModel.ShowBanner);
        Assert.Equal("Restart and install", viewModel.InstallActionLabel);

        updater.ApplyThrows = null;
        await viewModel.InstallCommand.ExecuteAsync(null);
        Assert.Equal(1, updater.Downloads);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(2, updater.Applies);
    }

    [Fact]
    public async Task TheSettingBeingOffMeansNoRequestAtAll()
    {
        // Not a request whose answer is thrown away: the one unprompted network call this product
        // makes has to actually stop being made when a user switches it off.
        var updater = new FakeUpdater { Available = "1.1.0" };
        var viewModel = New(updater);

        viewModel.CheckOnLaunch = false;
        await viewModel.CheckOnLaunchAsync();

        Assert.Equal(0, updater.Checks);
        Assert.False(viewModel.IsUpdateAvailable);
    }

    [Fact]
    public void TheSettingIsWrittenThroughImmediately()
    {
        // A preference saved only on a clean exit is a preference that does not hold.
        var settings = TempSettings();
        var viewModel = new UpdatesViewModel(new FakeUpdater(), settings);

        Assert.True(viewModel.CheckOnLaunch);
        viewModel.CheckOnLaunch = false;

        Assert.False(settings.Load().CheckForUpdatesOnLaunch);
        Assert.False(new UpdatesViewModel(new FakeUpdater(), settings).CheckOnLaunch);
    }

    [Fact]
    public async Task ACopyThatNoInstallerPutThereChecksNothing()
    {
        var updater = new FakeUpdater { IsInstalled = false, Channel = null, Available = "1.1.0" };
        var viewModel = New(updater);

        await viewModel.CheckOnLaunchAsync();

        Assert.Equal(0, updater.Checks);
        Assert.False(viewModel.IsSupported);
        Assert.False(viewModel.CanCheck);
        Assert.False(viewModel.CanInstall);
        Assert.Contains("require an installed copy", viewModel.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedCheckIsALineOfTextRatherThanAnException()
    {
        // Offline, rate-limited, or GitHub is down. None of it stops the product transcribing.
        var updater = new FakeUpdater { CheckThrows = new HttpRequestException("no route to host") };
        var viewModel = New(updater);

        await viewModel.CheckOnLaunchAsync();

        Assert.False(viewModel.IsUpdateAvailable);
        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.ShowBanner);
        Assert.Contains("Could not check for updates", viewModel.Status, StringComparison.Ordinal);
        Assert.Contains("no route to host", viewModel.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NothingIsDownloadedOrAppliedWithoutTheClick()
    {
        var updater = new FakeUpdater { Available = "1.1.0" };
        var viewModel = New(updater);

        await viewModel.CheckOnLaunchAsync();

        Assert.Equal(0, updater.Downloads);
        Assert.Equal(0, updater.Applies);
    }

    [Fact]
    public async Task TheInstallOfferTurnsOnWhenACheckFindsSomethingAndOffWhileItIsWorking()
    {
        var updater = new FakeUpdater { Available = "1.1.0" };
        var viewModel = New(updater);

        Assert.True(viewModel.CanCheck);
        Assert.False(viewModel.CanInstall);

        await viewModel.CheckOnLaunchAsync();

        Assert.True(viewModel.CanInstall);
        Assert.True(viewModel.CanCheck);
    }

    [Fact]
    public async Task NeitherOfferIsLiveWhileSomethingIsAlreadyRunning()
    {
        var gate = new TaskCompletionSource();
        var updater = new FakeUpdater { Available = "1.1.0", CheckGate = gate.Task };
        var viewModel = New(updater);

        var checking = viewModel.CheckCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsBusy);
        Assert.True(viewModel.IsChecking);
        Assert.False(viewModel.IsDownloading);
        Assert.False(viewModel.CanCheck);
        Assert.False(viewModel.CanInstall);

        gate.SetResult();
        await checking;

        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.IsChecking);
        Assert.True(viewModel.CanCheck);
    }

    [Fact]
    public async Task InstallingWithNothingToInstallDoesNothing()
    {
        var updater = new FakeUpdater { Available = null };
        var viewModel = New(updater);
        await viewModel.CheckOnLaunchAsync();

        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(0, updater.Downloads);
        Assert.Equal(0, updater.Applies);
    }

    [Fact]
    public async Task TheClickDownloadsAndThenRestarts()
    {
        var updater = new FakeUpdater { Available = "1.1.0" };
        var viewModel = New(updater);
        await viewModel.CheckOnLaunchAsync();

        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(1, updater.Downloads);
        Assert.Equal(1, updater.Applies);
        Assert.True(updater.ProgressWasSupplied);
    }

    [Fact]
    public async Task TheLineNamesTheDownloadAndVerification()
    {
        var gate = new TaskCompletionSource();
        var updater = new FakeUpdater { Available = "1.1.0", DownloadGate = gate.Task };
        var viewModel = New(updater);
        await viewModel.CheckOnLaunchAsync();

        var install = viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Contains("1.1.0", viewModel.Status, StringComparison.Ordinal);
        Assert.Contains("verifying", viewModel.Status, StringComparison.OrdinalIgnoreCase);

        gate.SetResult();
        await install;
    }

    [Fact]
    public async Task TheEngineIsShutDownBeforeTheProcessIsReplaced()
    {
        var updater = new FakeUpdater { Available = "1.1.0" };
        var viewModel = New(updater, shutdown: () =>
        {
            updater.Order.Add("shutdown");
            return Task.CompletedTask;
        });

        await viewModel.CheckOnLaunchAsync();
        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(["check", "download", "shutdown", "apply"], updater.Order);
    }

    [Fact]
    public async Task AFailedDownloadLeavesTheInstalledCopyAlone()
    {
        var updater = new FakeUpdater
        {
            Available = "1.1.0",
            DownloadThrows = new IOException("the disk is full"),
        };
        var viewModel = New(updater);
        await viewModel.CheckOnLaunchAsync();

        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(0, updater.Applies);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.ShowBanner);
        Assert.Contains("could not be installed", viewModel.Status, StringComparison.Ordinal);
        Assert.Contains("the disk is full", viewModel.Status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.0.0-rc.9", true)]
    [InlineData("1.0.0-rc.10", true)]
    [InlineData("2.1.3-beta.1", true)]
    [InlineData("1.0.0-rc.9+5fb4a10", true)]
    [InlineData("1.0.0+5fb4a10e85f00e91ab5b2b8d3512c62441b8a68e", false)]
    [InlineData("1.0.0", false)]
    [InlineData("2.0.1", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ABuildTracksTheTrainItIsOn(string? version, bool expected)
    {
        Assert.Equal(expected, ReleaseVersion.Parse(version)?.IsPrerelease ?? false);
    }
}
