using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere.Interop;

namespace Parakeet.Cli.Tests;

/// <summary>
/// What <c>--backend</c> means when it is given, and when it is not.
/// </summary>
/// <remarks>
/// A bare <c>--backend</c> meant Vulkan unconditionally until 2026-08-20, so a build carrying the
/// CUDA drop ran at RTF 0.0110 where 0.0064 was available unless every single invocation said so.
/// It now resolves to the fastest tier whose binaries are present, sharing one rule with the
/// window's first-run default — <see cref="TranscribeNativeLibrary.PreferredBackend"/> — so an install
/// cannot disagree with itself about which tier it runs.
/// </remarks>
[Collection("environment")]
public class BackendDefaultTests
{
    [Theory]
    [InlineData("cpu", ComputeBackend.Cpu)]
    [InlineData("vulkan", ComputeBackend.Vulkan)]
    [InlineData("vk", ComputeBackend.Vulkan)]
    [InlineData("cuda", ComputeBackend.Cuda)]
    [InlineData("nvidia", ComputeBackend.Cuda)]
    [InlineData("  CUDA  ", ComputeBackend.Cuda)]
    public void ANamedBackendIsTakenLiterally(string value, ComputeBackend expected) =>
        Assert.Equal(expected, EngineFactory.ParseBackend(value));

    [Fact]
    public void AnUnknownBackendIsRefusedRatherThanDefaulted()
    {
        // Refused, not silently resolved to the default: a typo that quietly ran somewhere else
        // would be a benchmark attributed to the wrong tier, which this repository has a rule about.
        var exception = Assert.Throws<CliUsageException>(() => EngineFactory.ParseBackend("metal"));

        Assert.Contains("Choose cpu, vulkan or cuda", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NothingNamedResolvesToTheSharedDefault(string? value) =>
        Assert.Equal(EngineFactory.DefaultBackend(), EngineFactory.ParseBackend(value));

    [Fact]
    public void TheCliAndDiskDefaultsFollowTheAvailableBackend() =>
        WithNativeDirectory(directory =>
        {
            CheckDefaults(ComputeBackend.Vulkan);
            AddNativeFile(directory, "transcribe");
            CheckDefaults(ComputeBackend.Cpu);
            AddNativeFile(directory, "ggml-vulkan");
            CheckDefaults(ComputeBackend.Vulkan);
            AddNativeFile(directory, "ggml-cuda");
            CheckDefaults(ComputeBackend.Cuda);

            static void CheckDefaults(ComputeBackend expected)
            {
                Assert.Equal(expected, TranscribeNativeLibrary.PreferredBackendOnDisk());
                Assert.Equal(expected, EngineFactory.DefaultBackend());
                Assert.Equal(expected, EngineFactory.ParseBackend(null));
                Assert.Equal(expected, new EngineRequest().Backend);
            }
        });

    [Fact]
    public void TheRequestRecordDefaultsToTheSameThingToo() =>
        // The record's initialiser is dead code today — every call site passes ParseBackend — and
        // that is exactly why it would rot into a second answer if it were left as a literal.
        Assert.Equal(EngineFactory.DefaultBackend(), new EngineRequest().Backend);

    [Fact]
    public void AFlatNativeDirectoryDeterminesTheDefaultUnlessTheBackendWasNamed()
    {
        var directory = Directory.CreateTempSubdirectory("uindosill-native-override-");
        try
        {
            AddNativeFile(directory, "transcribe");
            Assert.Equal(ComputeBackend.Cpu, EngineFactory.ParseBackend(value: null, directory.FullName));

            AddNativeFile(directory, "ggml-cuda");
            Assert.Equal(ComputeBackend.Cuda, EngineFactory.ParseBackend(value: null, directory.FullName));
            Assert.Equal(ComputeBackend.Cpu, EngineFactory.ParseBackend("cpu", directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ComputeBackend.Cuda)]
    [InlineData(ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda)]
    public void CudaWinsWhenItIsThere(params ComputeBackend[] present) =>
        Assert.Equal(ComputeBackend.Cuda, TranscribeNativeLibrary.PreferredBackend(present));

    [Fact]
    public void TheDefaultChannelResolvesToVulkan() =>
        Assert.Equal(
            ComputeBackend.Vulkan,
            TranscribeNativeLibrary.PreferredBackend([ComputeBackend.Cpu, ComputeBackend.Vulkan]));

    [Fact]
    public void NoNativesAtAllStillResolvesToVulkan() =>
        // A build from source with nothing vendored: resolve to what always shipped and let the
        // loader's own message name what is missing, rather than settling for the slowest tier.
        Assert.Equal(ComputeBackend.Vulkan, TranscribeNativeLibrary.PreferredBackend([]));

    [Fact]
    public void ACpuOnlyDropResolvesToCpu() =>
        Assert.Equal(ComputeBackend.Cpu, TranscribeNativeLibrary.PreferredBackend([ComputeBackend.Cpu]));

    [Fact]
    public void TheProbeReportsOnlyWhatIsOnDisk() =>
        WithNativeDirectory(directory =>
        {
            Assert.Empty(TranscribeNativeLibrary.BackendsPresentOnDisk());
            AddNativeFile(directory, "ggml-vulkan");
            Assert.Empty(TranscribeNativeLibrary.BackendsPresentOnDisk());
            AddNativeFile(directory, "transcribe");
            Assert.Equal([ComputeBackend.Cpu, ComputeBackend.Vulkan], TranscribeNativeLibrary.BackendsPresentOnDisk());
            AddNativeFile(directory, "ggml-cuda");
            AddNativeFile(directory, "ggml-directml");
            AddNativeFile(directory, "ggml-webgpu");
            Assert.Equal([ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda],
                TranscribeNativeLibrary.BackendsPresentOnDisk());
        });

    private static void WithNativeDirectory(Action<DirectoryInfo> check)
    {
        const string variable = TranscribeNativeLibrary.DirectoryEnvironmentVariable;
        var previous = Environment.GetEnvironmentVariable(variable);
        var directory = Directory.CreateTempSubdirectory("uindosill-native-override-");
        try
        {
            Environment.SetEnvironmentVariable(variable, directory.FullName);
            check(directory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            directory.Delete(recursive: true);
        }
    }

    private static void AddNativeFile(DirectoryInfo directory, string name)
    {
        var filename = OperatingSystem.IsWindows() ? name + ".dll"
            : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";
        File.WriteAllBytes(Path.Combine(directory.FullName, filename), []);
    }
}
