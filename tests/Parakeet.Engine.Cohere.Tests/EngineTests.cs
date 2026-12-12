using System.Runtime.InteropServices;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere.Interop;

namespace Parakeet.Engine.Cohere.Tests;

public class EngineTests
{
    [Fact]
    public void InvalidOptionsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new CohereEngine(new() { ModelPath = "" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CohereEngine(new() { ModelPath = "model.gguf", BatchSize = 0 }));
    }

    [Fact]
    public async Task MissingWeightsAreReportedBeforeLoadingNativeCode()
    {
        await using var engine = new CohereEngine(new() { ModelPath = $"{Guid.NewGuid():N}.gguf" });
        await Assert.ThrowsAsync<FileNotFoundException>(() => engine.LoadAsync().AsTask());
    }

    [Fact]
    public async Task CapabilitiesDoNotClaimTheRequestedBackendBeforeLoad()
    {
        await using var engine = new CohereEngine(new() { ModelPath = "test.gguf", Backend = ComputeBackend.Cuda });
        var caps = engine.Capabilities;
        Assert.Null(caps.Backend);
        Assert.Contains("Cohere Transcribe 2", caps.EngineName, StringComparison.Ordinal);
        Assert.True(caps.SupportsWordTimestamps);
        Assert.True(caps.SupportsBatchDecode);
        Assert.True(caps.SupportsDecodeCancellation);
        Assert.True(caps.SupportsThreadCount);
        Assert.True(caps.SupportsLanguageSelection);
        Assert.Contains("ja", caps.Languages);
        Assert.Contains("en", caps.Languages);
    }

    [Fact]
    public async Task CancelledLoadDoesNotTouchDisk()
    {
        await using var engine = new CohereEngine(new() { ModelPath = "test.gguf" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.LoadAsync(new(true)).AsTask());
    }

    [Theory]
    [InlineData("CPU", ComputeBackend.Cpu)]
    [InlineData("CUDA0", ComputeBackend.Cuda)]
    [InlineData("Vulkan0", ComputeBackend.Vulkan)]
    [InlineData("", null)]
    [InlineData("Other", null)]
    public void BackendIsReadFromTheModel(string name, ComputeBackend? expected) =>
        Assert.Equal(expected, CohereEngine.ParseBackend(name));

    [Fact]
    public void ManagedLayoutsMatchThePinnedX64Header()
    {
        Assert.Equal("0.6.0", NativeMethods.ExpectedVersion);
        Assert.Equal(32, Marshal.SizeOf<NativeMethods.LoadParams>());
        Assert.Equal(24, Marshal.SizeOf<NativeMethods.SessionParams>());
        Assert.Equal(112, Marshal.SizeOf<NativeMethods.RunParams>());
        Assert.Equal(48, Marshal.SizeOf<NativeMethods.Word>());
        Assert.Equal(24, Marshal.SizeOf<NativeMethods.BackendParams>());
        Assert.Equal(32, Marshal.OffsetOf<NativeMethods.RunParams>("Language").ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<NativeMethods.Word>("Text").ToInt32());
    }

    [Fact]
    public void ExplicitDirectoryIsAbsoluteAndDoesNotFallThroughToASeparateDrop()
    {
        var explicitDir = Assert.Single(TranscribeNativeLibrary.Directories(ComputeBackend.Cuda, "my-native"));
        Assert.Equal(Path.GetFullPath("my-native"), explicitDir);
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(8000)]
    public void EachClipIsResampledTo16KhzWithoutChangingItsDuration(int rate)
    {
        var segment = new AudioSegment
        {
            Index = 1, Start = TimeSpan.FromSeconds(3), SampleRate = rate,
            Samples = Enumerable.Repeat(0.5f, rate / 2).ToArray(),
        };
        var pcm = CohereEngine.ToMono16K(segment);
        Assert.Equal(8000, pcm.Length);
        Assert.InRange(pcm.Span[4000], 0.49f, 0.51f);
        if (rate == 16000) Assert.Equal(segment.Samples, pcm);
    }

    [Fact]
    public void WordsUseMillisecondsWithoutInventingConfidenceOrRunningPastTheCut()
    {
        var cut = TimeSpan.FromMilliseconds(437);
        var word = CohereEngine.TimedWord("café", 120, 440, cut);
        Assert.Equal(TimeSpan.FromMilliseconds(120), word.Start);
        Assert.Equal(cut, word.End);
        Assert.Null(word.Confidence);
        Assert.Equal(word, Assert.Single(CohereEngine.Result("café", [word]).Words));
    }

    [Theory]
    [InlineData("one two three", "one", "three")]
    [InlineData("日本語。", "日本", "語")]
    public void IncompleteOrUnspacedAlignmentPreservesTheFullTranscript(string text, string first, string second)
    {
        var duration = TimeSpan.FromSeconds(1);
        var result = CohereEngine.Result(text,
            [CohereEngine.TimedWord(first, 0, 400, duration), CohereEngine.TimedWord(second, 400, 900, duration)]);
        Assert.Equal(text, result.Text);
        Assert.Empty(result.Words);
    }
}
