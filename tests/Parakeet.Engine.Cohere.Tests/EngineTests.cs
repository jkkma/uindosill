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

        // A linear ramp at one unit per second has known values at these interior times.
        var ramp = Enumerable.Range(0, rate / 2).Select(i => (float)i / rate).ToArray();
        var converted = CohereEngine.ToMono16K(new AudioSegment
        {
            Index = segment.Index, Start = segment.Start, SampleRate = rate, Samples = ramp,
        });
        Assert.Equal(8000, converted.Length);
        Assert.InRange(converted.Span[2000], 0.124f, 0.126f);
        Assert.InRange(converted.Span[6000], 0.374f, 0.376f);
    }

    [Fact]
    public void NativeBatchSkipsOnlyClipsBelowTheResampledMinimumAndRetainsTheirOriginalSlots()
    {
        var batch = new[]
        {
            Segment(41, 16000, 319),
            Segment(42, 16000, 320),
            Segment(43, 48000, 957), // 319 samples after conversion.
            Segment(44, 48000, 960), // Exactly 320 samples after conversion.
        };

        var prepared = CohereEngine.PrepareDecodeBatch(batch, default);

        Assert.Equal(new[] { 1, 3 }, prepared.Select(clip => clip.BatchIndex));
        Assert.Equal(batch[1].Samples, prepared[0].Samples);
        Assert.Equal(320, prepared[1].Samples.Length);
        Assert.Equal(TimeSpan.FromMilliseconds(20), batch[3].Duration);
    }

    [Fact]
    public void AllShortClipsLeaveNothingToSendToTheNativeBatch()
    {
        var batch = new[] { Segment(0, 16000, 0), Segment(1, 48000, 1), Segment(2, 8000, 159) };

        Assert.Empty(CohereEngine.PrepareDecodeBatch(batch, default));
        Assert.Throws<OperationCanceledException>(() => CohereEngine.PrepareDecodeBatch(batch, new(true)));
    }

    [Fact]
    public void ExactSilenceIsSkippedOnlyInVadSegmentsAndLeavesOtherSlotsInOrder()
    {
        var silentVad = Segment(0, 16000, 960, level: 0f);
        var veryQuietVad = Segment(1, 16000, 960, level: 1e-10f);
        var resampledSilentVad = Segment(2, 48000, 2880, level: 0f);
        var silentFixedWindow = Segment(3, 16000, 960, level: 0f, speechDetected: false);

        var prepared = CohereEngine.PrepareDecodeBatch([silentVad, veryQuietVad, resampledSilentVad, silentFixedWindow], default);

        Assert.Equal(new[] { 1, 3 }, prepared.Select(clip => clip.BatchIndex));
        Assert.Equal(veryQuietVad.Samples, prepared[0].Samples);
        Assert.Equal(silentFixedWindow.Samples, prepared[1].Samples);
        Assert.Empty(CohereEngine.PrepareDecodeBatch([silentVad, resampledSilentVad], default));
    }

    private static AudioSegment Segment(int index, int rate, int sampleCount, float level = 0.5f, bool speechDetected = true) => new()
    {
        Index = index,
        SampleRate = rate,
        Start = TimeSpan.FromSeconds(index),
        Samples = Enumerable.Repeat(level, sampleCount).ToArray(),
        SpeechDetected = speechDetected,
    };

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
