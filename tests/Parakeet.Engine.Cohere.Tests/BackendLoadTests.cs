using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere.Interop;
using static Parakeet.Engine.Cohere.Interop.NativeMethods;

namespace Parakeet.Engine.Cohere.Tests;

public class BackendLoadTests
{
    [Theory]
    [InlineData(BackendFailure, false)]
    [InlineData(OutOfMemory, false)]
    [InlineData(BackendFailure, true)]
    [InlineData(OutOfMemory, true)]
    public void RecoverableGpuStartupFailureDisposesTheFirstHandleAndRetriesOnlyOnCpu(int gpuStatus, bool duringWarmUp)
    {
        var attempts = new List<Backend>();
        var failure = new CohereException("GPU startup failed", gpuStatus);
        using var failedGpu = duringWarmUp ? new ModelHandle() : null;
        using var cpu = new ModelHandle();

        ModelHandle Load(Backend backend)
        {
            attempts.Add(backend);
            if (backend == Backend.Vulkan)
            {
                return failedGpu ?? throw failure;
            }

            if (failedGpu is not null)
            {
                Assert.True(failedGpu.IsClosed);
            }

            return cpu;
        }

        void Finish(ModelHandle handle)
        {
            if (ReferenceEquals(handle, failedGpu))
            {
                throw failure;
            }
        }

        var result = CohereEngine.LoadWithCpuFallback(
            Backend.Vulkan, allowFallback: true, Load, Finish, CancellationToken.None);
        Assert.Equal([Backend.Vulkan, Backend.Cpu], attempts);
        Assert.Same(cpu, result);
        Assert.False(cpu.IsClosed);
    }

    [Theory]
    [InlineData(4, true, false)] // A malformed GGUF is independent of the backend.
    [InlineData(BackendFailure, false, false)]
    [InlineData(BackendFailure, true, true)]
    public void NonrecoverableFailureDoesNotTryAnotherBackend(int loadStatus, bool allowFallback, bool alreadyCpu)
    {
        var requested = alreadyCpu ? Backend.Cpu : Backend.Cuda;
        using var attempt = new ModelHandle();
        var attempts = new List<Backend>();

        ModelHandle Load(Backend backend)
        {
            attempts.Add(backend);
            return attempt;
        }

        var failure = new CohereException("Startup failed", loadStatus);
        var error = Assert.Throws<CohereException>(() => CohereEngine.LoadWithCpuFallback(
            requested, allowFallback, Load, _ => throw failure, CancellationToken.None));

        Assert.Equal(requested, Assert.Single(attempts));
        Assert.Same(failure, error);
        Assert.True(attempt.IsClosed);
    }

    [Fact]
    public void WhenBothAttemptsFailEachHandleIsFreedAndBothErrorsAreKept()
    {
        using var gpu = new ModelHandle();
        using var cpu = new ModelHandle();
        var gpuFailure = new CohereException("GPU failed", BackendFailure);
        var cpuFailure = new CohereException("CPU failed", OutOfMemory);

        var error = Assert.Throws<CohereException>(() => CohereEngine.LoadWithCpuFallback(
            Backend.Cuda, allowFallback: true, backend => backend == Backend.Cuda ? gpu : cpu,
            model => throw (ReferenceEquals(model, gpu) ? gpuFailure : cpuFailure), CancellationToken.None));

        Assert.True(gpu.IsClosed);
        Assert.True(cpu.IsClosed);
        var errors = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal([gpuFailure, cpuFailure], errors.InnerExceptions);
    }

    [Fact]
    public void CancellationAfterGpuFailureDisposesTheHandleWithoutLoadingOnCpu()
    {
        using var cancelled = new CancellationTokenSource();
        using var failedGpu = new ModelHandle();

        ModelHandle Load(Backend backend)
        {
            Assert.Equal(Backend.Cuda, backend);
            return failedGpu;
        }

        void Finish(ModelHandle model)
        {
            Assert.Same(failedGpu, model);
            cancelled.Cancel();
            throw new CohereException("GPU warm-up failed", BackendFailure);
        }

        Assert.ThrowsAny<OperationCanceledException>(() => CohereEngine.LoadWithCpuFallback(
            Backend.Cuda, allowFallback: true, Load, Finish, cancelled.Token));
        Assert.True(failedGpu.IsClosed);
    }

    [Fact]
    public void CudaFallbackKeepsTheStandardPackagesVulkanModuleAvailable()
    {
        var directory = Directory.CreateTempSubdirectory("uindosill-backend-registration-");
        var extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        var libraryPrefix = OperatingSystem.IsWindows() ? "" : "lib";
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, libraryPrefix + "ggml-vulkan" + extension), []);

            Assert.Equal(Backend.Vulkan, TranscribeNativeLibrary.RegistrationBackend(Backend.Cuda, directory.FullName));
            Assert.Equal(Backend.Cpu, TranscribeNativeLibrary.RegistrationBackend(Backend.Cpu, directory.FullName));

            // The compute choice and the companion's shared registration are independent.
            Assert.Equal(ComputeBackend.Vulkan,
                TranscribeNativeLibrary.SelectRegistrationBackend(ComputeBackend.Cpu, ComputeBackend.Vulkan));
            Assert.Equal(ComputeBackend.Vulkan,
                TranscribeNativeLibrary.SelectRegistrationBackend(ComputeBackend.Vulkan, ComputeBackend.Cpu));
            Assert.Equal(ComputeBackend.Cpu,
                TranscribeNativeLibrary.SelectRegistrationBackend(ComputeBackend.Cpu, null));
            var conflict = Assert.Throws<CohereException>(() =>
                TranscribeNativeLibrary.SelectRegistrationBackend(ComputeBackend.Vulkan, ComputeBackend.Cuda));
            Assert.Contains("Vulkan and Cuda", conflict.Message, StringComparison.Ordinal);

            File.WriteAllBytes(Path.Combine(directory.FullName, libraryPrefix + "ggml-cuda" + extension), []);
            Assert.Equal(Backend.Cuda, TranscribeNativeLibrary.RegistrationBackend(Backend.Cuda, directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
