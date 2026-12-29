using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Python;

namespace Parakeet.App.Tests;

/// <summary>
/// The launch that starts the CUDA pack install by itself, and the refusals that keep it quiet:
/// the wrong flavour, a recorded stop, and a machine the Settings button would be dead on anyway.
/// </summary>
/// <remarks>
/// Settings install is available in every fixture so launch refusal proves its own gate.
/// The usual fixture is an installed copy; the portable-copy case supplies its own state.
/// </remarks>
public class CudaPackLaunchStartTests
{
    private static AppSettingsStore NewSettings() =>
        new(Path.Combine(TestTemp.NewDirectory("uindosill-cudapack-launch"), "settings.json"));

    private static MainWindowViewModel NewViewModel(
        AppSettingsStore settings, params ComputeBackend[] onDisk) =>
        NewViewModel(settings, installedCopy: true, channel: "win-cuda", onDisk);

    private static MainWindowViewModel NewViewModel(
        AppSettingsStore settings, bool installedCopy, string? channel, params ComputeBackend[] onDisk) =>
        new(new FakeEngineProvider(),
            new LocalModelStore(TestTemp.NewDirectory("uindosill-cudapack-launch")),
            ModelCatalog.Default,
            updater: new FakeUpdater { IsInstalled = installedCopy, Channel = channel },
            settings: settings,
            backendsOnDisk: () => onDisk,
            player: new FakeMediaPlayer())
        {
            DescribeCudaDriver = () => new CudaDriver(CudaDriverAvailability.Present, 1, 13000),
            CheckCudaPackInstalled = () => false,
            ReadCudaPackManifest = () => CudaPackSettingsTests.PackManifest(verified: true),
            InstallCudaPackFiles = (_, _, _) => throw new InvalidOperationException("Unexpected download."),
        };

    [Fact]
    public void TheStandardChannelNeverStartsCudaPackEvenWithCudaNativesOnDisk()
    {
        // A standard win install with CUDA natives reachable via an environment override or stray
        // folder must never auto-start the 1.8 GB CUDA pack download meant for the win-cuda channel.
        var viewModel = NewViewModel(
            NewSettings(),
            installedCopy: true,
            channel: "win",
            ComputeBackend.Cpu,
            ComputeBackend.Vulkan,
            ComputeBackend.Cuda);

        Assert.True(viewModel.HasCudaBackendOnDisk);
        Assert.True(viewModel.CanInstallCudaPack);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);
        Assert.False(viewModel.InstallCudaPackOnLaunch());
        Assert.False(viewModel.IsInstallingCudaPack);
        Assert.False(viewModel.ShowCudaPackLaunchNotice);
    }

    [Fact]
    public void TheDefaultFlavourNeverStartsByItself()
    {
        // The default channel's disk — cpu and vulkan, no cuda directory — on any machine at all,
        // an NVIDIA desktop included: its user did not choose the CUDA download, and a launch
        // that starts one anyway would be this feature reaching a channel it was refused from.
        var viewModel = NewViewModel(NewSettings(), ComputeBackend.Cpu, ComputeBackend.Vulkan);

        Assert.False(viewModel.HasCudaBackendOnDisk);
        Assert.True(viewModel.CanInstallCudaPack);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);
        Assert.False(viewModel.ShowCudaPackLaunchNotice);
        Assert.Equal(string.Empty, viewModel.CudaPackLaunchNotice);

        Assert.False(viewModel.InstallCudaPackOnLaunch());
        Assert.False(viewModel.IsInstallingCudaPack);
        Assert.False(viewModel.ShowCudaPackLaunchNotice);
    }

    [Fact]
    public void ARecordedStopKeepsEveryLaterLaunchQuiet()
    {
        var settings = NewSettings();
        settings.Update(current => current with { CudaPackAutoInstallDeclined = true });

        var viewModel = NewViewModel(
            settings, ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda);

        // The CUDA flavour, and still no start: the flag outranks everything else the decision
        // reads, because it is the one part of it a person put there.
        Assert.True(viewModel.CanInstallCudaPack);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);
        Assert.False(viewModel.InstallCudaPackOnLaunch());
        Assert.False(viewModel.IsInstallingCudaPack);
    }

    [Fact]
    public void TheLaunchStartFollowsTheSettingsButtonExactly()
    {
        var viewModel = NewViewModel(NewSettings(), ComputeBackend.Cuda);

        Assert.True(viewModel.CanInstallCudaPack);
        Assert.True(viewModel.WouldInstallCudaPackOnLaunch);

        viewModel.IsInstallingCudaPack = true;
        Assert.False(viewModel.CanInstallCudaPack);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);
    }

    [Fact]
    public void ACopyNoInstallerPutThereNeverStartsByItself()
    {
        // A stale release channel cannot establish that setup actually installed this copy.
        var viewModel = NewViewModel(
            NewSettings(), installedCopy: false, channel: "win-cuda", ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda);

        Assert.True(viewModel.HasCudaBackendOnDisk);
        Assert.True(viewModel.CanInstallCudaPack);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);

        Assert.False(viewModel.InstallCudaPackOnLaunch());
        Assert.False(viewModel.IsInstallingCudaPack);
        Assert.False(viewModel.ShowCudaPackLaunchNotice);
    }

    [Fact]
    public void TheStopIsARefusalTheFileRemembers()
    {
        // Execute directly rather than through CanExecute — the UI's gate is the running
        // install, and what is held here is the other half of the gesture: whoever reaches Stop,
        // the refusal lands in the file the next launch reads.
        var settings = NewSettings();
        var viewModel = NewViewModel(
            settings, ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda);

        Assert.False(settings.Load().CudaPackAutoInstallDeclined);
        Assert.True(viewModel.WouldInstallCudaPackOnLaunch);

        viewModel.StopCudaPackInstallCommand.Execute(null);

        Assert.True(settings.Load().CudaPackAutoInstallDeclined);
        Assert.False(viewModel.WouldInstallCudaPackOnLaunch);
    }

    [Fact]
    public void FailedStopPersistenceDoesNotPromiseThatSetupStaysOff()
    {
        var directory = TestTemp.NewDirectory("uindosill-cudapack-stop");
        var settingsPath = Path.Combine(directory, "settings-parent");
        File.WriteAllText(settingsPath, "blocks the settings folder");
        var settings = new AppSettingsStore(Path.Combine(settingsPath, "settings.json"));
        var viewModel = NewViewModel(settings, ComputeBackend.Cpu, ComputeBackend.Cuda);

        viewModel.StopCudaPackInstallCommand.Execute(null);

        Assert.False(settings.Load().CudaPackAutoInstallDeclined);
        Assert.Contains("could not be saved", viewModel.CudaPackMessage, StringComparison.Ordinal);
        Assert.Contains("may restart", viewModel.CudaPackMessage, StringComparison.Ordinal);
    }

}
