using System.Runtime.CompilerServices;
using Parakeet.Core.Audio;
using Parakeet.Core.Diarisation;

namespace Parakeet.Engine.Cohere.Tests;

public class NemotronCapacityRecheckTests
{
    private const int Rate = 16_000;
    private const int Length = 610 * Rate;

    [Fact]
    public async Task CandidateBudgetIncludesPaddingBeforeOpeningOrAllocatingAudio()
    {
        var turns = new[] { Turn(0, 1000, "A"), Turn(1000, 2000, "B") }
            .Concat(Enumerable.Range(0, 400).Select(i => Turn(2000 + 3 * i, 2002.25 + 3 * i, $"other-{i % 6}")))
            .ToArray();
        var result = await NemotronCapacityRecheck.RefineAsync(turns, 3200L * Rate,
            new() { ReopenAudio = () => throw new InvalidOperationException() },
            _ => throw new InvalidOperationException(), null, default);
        Assert.Same(turns, result);
    }

    private static SpeakerTurn Turn(double start, double end, string id) => new()
    {
        Start = TimeSpan.FromSeconds(start), End = TimeSpan.FromSeconds(end), Speaker = id,
    };

    private static SpeakerTurn[] Recording() =>
    [
        Turn(0, 120, "A"), Turn(120, 240, "B"), Turn(240, 360, "C"),
        Turn(362, 372, "D"), Turn(373, 383, "E"), Turn(384, 394, "F"),
        Turn(395, 405, "G"), Turn(406, 416, "H"), Turn(417, 427, "D"),
        Turn(428, 438, "E"), Turn(439, 449, "F"), Turn(450, 460, "G"),
        Turn(461, 480, "A"),
    ];

    private sealed class Audio(int length = Length) : IAudioSource
    {
        public bool Disposed { get; private set; }
        public int SampleRate => Rate;
        public TimeSpan? Duration => AudioMath.SamplesToTime(length, Rate);
        public async IAsyncEnumerable<ReadOnlyMemory<float>> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var buffer = new float[7_231];
            for (var position = 0; position < length; position += buffer.Length)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < buffer.Length; i++)
                {
                    buffer[i] = (float)(position + i) / Length;
                }
                yield return buffer.AsMemory(0, Math.Min(buffer.Length, length - position));
            }
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static Task<IReadOnlyList<SpeakerTurn>> Recognise(params string[] labels) =>
        Task.FromResult<IReadOnlyList<SpeakerTurn>>(labels.Select((s, i) => Turn(1 + 11 * i, 11 + 11 * i, s)).ToArray());

    [Fact]
    public async Task OnlyReopensSaturatedLongSkewedRecordingsWithNoConflictingCountOrCrosstalk()
    {
        var original = Recording();
        var balanced = Enumerable.Range(0, 8).Select(i => Turn(i * 60, (i + 1) * 60, i.ToString())).ToArray();
        var overlapping = Recording();
        overlapping[4] = Turn(371, 383, "E");
        var options = new SpeakerLabellingOptions { ReopenAudio = () => throw new InvalidOperationException() };
        foreach (var (turns, duration, request) in new[]
        {
            (original, Length, options with { SpeakerCount = 8 }),
            (original, Length, options with { SpeakerCount = 6 }),
            (original, Length, options with { ReopenAudio = null }),
            (original, 500 * Rate, options),
            (original.Where(t => t.Speaker != "H").ToArray(), Length, options),
            (balanced, Length, options),
            (overlapping, Length, options),
        })
        {
            Assert.Same(turns, await NemotronCapacityRecheck.RefineAsync(turns, duration, request,
                _ => throw new InvalidOperationException(), null, default));
        }
    }

    [Theory]
    [InlineData("same")]
    [InlineData("weak")]
    [InlineData("missing")]
    [InlineData("single extra")]
    [InlineData("lost distinction")]
    public async Task RejectsUncorroboratedChangesToAnEightSpeakerRecording(string reason)
    {
        var turns = Recording();
        var passes = 0;
        var result = await NemotronCapacityRecheck.RefineAsync(turns, Length, new() { ReopenAudio = () => new Audio() },
            _ => reason switch
            {
                "same" => Recognise("d", "e", "f", "g", "h", "d", "e", "f", "g"),
                "single extra" => Recognise("d", "e", "f", "g", "h", "i", "e", "f", "g"),
                "weak" => Task.FromResult<IReadOnlyList<SpeakerTurn>>(
                    Enumerable.Range(0, 9).Select(i => Turn(1 + 11 * i, 2 + 11 * i, i.ToString())).ToArray()),
                "lost distinction" when passes++ == 0 => Recognise("1", "2", "3", "4", "5", "6", "7", "8", "1"),
                "lost distinction" => Recognise("one", "one", "one", "one", "one"),
                _ => Recognise(),
            }, null, default);
        Assert.Same(turns, result);
    }

    [Fact]
    public async Task RecheckUsesOnlySelectedAudioAndPreservesReturningVoicesAndTimeline()
    {
        var turns = Recording();
        var audio = new Audio();
        var passes = 0;
        var result = await NemotronCapacityRecheck.RefineAsync(turns, Length, new() { ReopenAudio = () => audio },
            blocks =>
            {
                var starts = blocks.Where(b => b.Length > Rate).Select(b => (int)Math.Round(b.Span[0] * 610)).ToArray();
                switch (++passes)
                {
                    case 1:
                        Assert.Equal([362, 373, 384, 395, 406, 417, 428, 439, 450], starts);
                        return Recognise("1", "2", "3", "4", "5", "6", "7", "8", "1");
                    case 2:
                        Assert.Equal([362, 384, 406, 428, 450], starts);
                        return Recognise("1", "2", "3", "4", "1");
                    default:
                        Assert.Equal([373, 395, 417, 439], starts);
                        return Recognise("1", "2", "3", "4");
                }
            }, null, default);
        Assert.Equal(3, passes);
        Assert.True(audio.Disposed);
        Assert.Equal(11, SpeakerTurns.Speakers(result).Count);
        Assert.Equal(result[0].Speaker, result[^1].Speaker);
        Assert.Equal(result[3].Speaker, result[^2].Speaker);
        Assert.NotEqual(result[3].Speaker, result[8].Speaker);
        Assert.Equal(turns.Select(t => (t.Start, t.End)), result.Select(t => (t.Start, t.End)));
    }

    [Fact]
    public async Task AReusedSlotInASmallerPassCannotMergeTwoEstablishedVoices()
    {
        var passes = 0;
        var result = await NemotronCapacityRecheck.RefineAsync(Recording(), Length,
            new() { ReopenAudio = () => new Audio() }, _ => ++passes switch
            {
                1 => Recognise("1", "2", "3", "4", "5", "6", "7", "8", "1"),
                2 => Recognise("1", "2", "3", "4", "4"),
                _ => Recognise("1", "2", "3", "4"),
            }, null, default);
        // The last two voices in the first subdivision had different joint-pass labels (7
        // and 1). The smaller pass distinguishes the last occurrence of 1 from its first.
        Assert.Equal(12, SpeakerTurns.Speakers(result).Count);
        Assert.NotEqual(result[9].Speaker, result[11].Speaker);
        Assert.NotEqual(result[3].Speaker, result[11].Speaker);
    }

    [Fact]
    public async Task ReplayFailurePreservesPrimaryTurnsAndDiagnosticButCancellationPropagates()
    {
        var shortAudio = new Audio(Length - 1);
        var turns = Recording();
        var fallback = await NemotronCapacityRecheck.RefineAsync(
            turns, Length, new() { ReopenAudio = () => shortAudio }, _ => Recognise(), null, default);
        Assert.Equal(turns, fallback);
        Assert.Contains("length changed", Assert.IsType<SpeakerRecheckFallback>(fallback).Reason, StringComparison.Ordinal);
        Assert.True(shortAudio.Disposed);
        fallback = await NemotronCapacityRecheck.RefineAsync(turns, Length,
            new() { ReopenAudio = () => throw new IOException("file unavailable") }, _ => Recognise(), null, default);
        Assert.Equal(turns, fallback);
        var warning = SpeakerLabelling.DescribeCapacity(new() { EngineName = "test", MaxSpeakers = 8 }, fallback);
        Assert.Contains("8 first-pass labels", warning, StringComparison.Ordinal);
        Assert.Contains("file unavailable", warning, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NemotronCapacityRecheck.RefineAsync(
            turns, Length, new() { ReopenAudio = () => throw new OperationCanceledException() },
            _ => Recognise(), null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NemotronCapacityRecheck.RefineAsync(
            Recording(), Length, new() { ReopenAudio = () => throw new InvalidOperationException() },
            _ => Recognise(), null, new CancellationToken(true)));
    }
}
