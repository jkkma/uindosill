using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Models;
using Parakeet.Engine.Python;

namespace Parakeet.App.Tests;

public class CudaPackSettingsTests
{
    internal static CudaPackManifest PackManifest(bool verified) => new()
    {
        ArchiveName = "fixture.zip",
        ArchiveSha256 = new string('0', 64),
        ArchiveBytes = 8,
        UnpackedBytes = 16,
        Verified = verified,
        TorchVersion = CudaPackInstaller.BundledTorchVersion,
        BaseUrl = "https://example.invalid/",
        Parts = [new CudaPackPart { FileName = "fixture.zip.part", SizeBytes = 8, Sha256 = new string('0', 64) }],
    };

    private static MainWindowViewModel NewViewModel(
        CudaDriverAvailability availability,
        Func<bool> installed,
        CudaPackManifest? manifest,
        Func<CancellationToken, Task>? install = null)
    {
        var directory = TestTemp.NewDirectory("uindosill-cudapack");
        return new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default,
            settings: new AppSettingsStore(Path.Combine(directory, "settings.json")), player: new FakeMediaPlayer())
        {
            DescribeCudaDriver = () => new CudaDriver(availability, availability == CudaDriverAvailability.Present ? 1 : 0, 0),
            CheckCudaPackInstalled = installed,
            ReadCudaPackManifest = () => manifest,
            InstallCudaPackFiles = (_, _, ct) => install?.Invoke(ct)
                ?? throw new InvalidOperationException("Unexpected download."),
        };
    }

    [Theory]
    [InlineData(CudaDriverAvailability.Present, false, true, true, true, true)]
    [InlineData(CudaDriverAvailability.Present, false, false, true, true, false)]
    [InlineData(CudaDriverAvailability.Present, false, null, true, true, false)]
    [InlineData(CudaDriverAvailability.Present, true, true, true, false, false)]
    [InlineData(CudaDriverAvailability.Unknown, true, true, true, false, false)]
    [InlineData(CudaDriverAvailability.Unknown, false, true, false, false, false)]
    [InlineData(CudaDriverAvailability.Absent, false, true, false, false, false)]
    public void ThePackStateControlsTheSettingsOffer(
        CudaDriverAvailability availability, bool installed, bool? verified, bool show, bool offer, bool canInstall)
    {
        var viewModel = NewViewModel(availability, () => installed,
            verified is { } hasVerifiedManifest ? PackManifest(hasVerifiedManifest) : null);

        Assert.Equal(installed, viewModel.IsCudaPackInstalled);
        Assert.Equal(show, viewModel.ShowCudaPack);
        Assert.Equal(offer, viewModel.CanOfferCudaPack);
        Assert.Equal(canInstall, viewModel.CanInstallCudaPack);
        Assert.Equal(canInstall, viewModel.InstallCudaPackCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(true, true, "is installed")]
    [InlineData(false, true, "one-time 8 B download, about 16 B on disk")]
    [InlineData(false, false, "no published download")]
    [InlineData(false, null, "not available in this build")]
    public void TheExplanationDescribesTheCurrentPackWithoutSpeedOrAccuracyClaims(
        bool installed, bool? verified, string explanation)
    {
        var viewModel = NewViewModel(CudaDriverAvailability.Present, () => installed,
            verified is { } hasVerifiedManifest ? PackManifest(hasVerifiedManifest) : null);
        var text = viewModel.CudaPackExplanation;

        Assert.Contains(explanation, text, StringComparison.Ordinal);
        if (verified == true && !installed)
        {
            Assert.Contains("NVIDIA card", text, StringComparison.Ordinal);
            Assert.DoesNotContain("no published download", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("faster", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("more accurate", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheCommandTracksASetupInProgressAndRefreshesTheInstalledState()
    {
        var installed = false;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = NewViewModel(CudaDriverAvailability.Present, () => installed, PackManifest(true), _ => finish.Task);
        var visibleStates = new List<bool>();
        var installedStates = new List<bool>();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.ShowCudaPack))
            {
                visibleStates.Add(viewModel.ShowCudaPack);
            }
            if (args.PropertyName == nameof(viewModel.IsCudaPackInstalled))
            {
                installedStates.Add(viewModel.IsCudaPackInstalled);
            }
        };

        Assert.True(viewModel.ShowCudaPack);
        Assert.True(viewModel.InstallCudaPackCommand.CanExecute(null));
        var setup = viewModel.InstallCudaPackCommand.ExecuteAsync(null);
        try
        {
            Assert.True(viewModel.IsInstallingCudaPack);
            Assert.True(viewModel.CanOfferCudaPack);
            Assert.False(viewModel.CanInstallCudaPack);
            Assert.False(viewModel.InstallCudaPackCommand.CanExecute(null));
            installed = true;
        }
        finally
        {
            finish.TrySetResult();
            await setup.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal([true], installedStates);
        Assert.Equal([true], visibleStates);
        Assert.False(viewModel.IsInstallingCudaPack);
        Assert.False(viewModel.CanOfferCudaPack);
        Assert.True(viewModel.ShowCudaPack);
        Assert.False(viewModel.InstallCudaPackCommand.CanExecute(null));
    }
}
