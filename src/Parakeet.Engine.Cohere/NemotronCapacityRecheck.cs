using Parakeet.Audio;
using Parakeet.Core.Audio;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.Cohere;

/// <summary>
/// At saturation on a long recording with a few dominant voices, give the other voices a
/// fresh speaker cache. Each new identity must come from the model hearing the audio again.
/// Never allocate new IDs just because time passed, a speaker returned or a count was requested.
/// </summary>
internal static class NemotronCapacityRecheck
{
    private const int Rate = 16_000;
    private const long TicksPerSample = TimeSpan.TicksPerSecond / Rate;
    private static readonly float[] Silence = new float[Rate];

    private sealed class Clip(int index, SpeakerTurn turn)
    {
        public int Index { get; } = index;
        public SpeakerTurn Turn { get; } = turn;
        public long Start { get; } = turn.Start.Ticks / TicksPerSample;
        public long End { get; } = turn.End.Ticks / TicksPerSample;
        public float[] Audio { get; } = new float[turn.Duration.Ticks / TicksPerSample];
        public string Label { get; set; } = turn.Speaker;
        public long Offset { get; set; }
    }

    internal static async Task<IReadOnlyList<SpeakerTurn>> RefineAsync(
        IReadOnlyList<SpeakerTurn> turns, long sampleCount, SpeakerLabellingOptions options,
        Func<IReadOnlyList<ReadOnlyMemory<float>>, Task<IReadOnlyList<SpeakerTurn>>> listen,
        IProgress<TranscriptionProgress>? progress, CancellationToken ct)
    {
        try
        {
            return await RefineCoreAsync(turns, sampleCount, options, listen, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AudioDecodeException or IOException or UnauthorizedAccessException or CohereException)
        {
            ct.ThrowIfCancellationRequested();
            return new SpeakerRecheckFallback(turns, ex.Message);
        }
    }

    private static async Task<IReadOnlyList<SpeakerTurn>> RefineCoreAsync(
        IReadOnlyList<SpeakerTurn> turns, long sampleCount, SpeakerLabellingOptions options,
        Func<IReadOnlyList<ReadOnlyMemory<float>>, Task<IReadOnlyList<SpeakerTurn>>> listen,
        IProgress<TranscriptionProgress>? progress, CancellationToken ct)
    {
        var slots = NemotronSpeakerLabeller.DeclaredLimits.MaxSpeakers!.Value;
        if (options.ReopenAudio is null || options.SpeakerCount <= slots || sampleCount < 600L * Rate)
        {
            return turns;
        }

        var durations = turns.GroupBy(t => t.Speaker).ToDictionary(g => g.Key, g => g.Sum(t => t.Duration.TotalSeconds));
        var total = durations.Values.Sum();
        if (durations.Count != slots || total < 300)
        {
            return turns;
        }

        // Preserve the dominant voices across the entire file. A balanced panel at capacity is
        // poor evidence of overflow. Reserve a second of gap padding per clip before allocating
        // audio. Each clip can run once in the joint pass and once in a subdivision. This bounds
        // stored PCM to 58 MB and total inference to 30 additional minutes across three sessions.
        var dominant = durations.Where(p => p.Value > total / slots).Select(p => p.Key).ToHashSet();
        var remaining = total - dominant.Sum(id => durations[id]);
        if (dominant.Count < 2 || remaining > total * 0.4 || remaining < 60
            || remaining + turns.Count(t => !dominant.Contains(t.Speaker)) > 900)
        {
            return turns;
        }

        var clips = new List<Clip>();
        for (var i = 0; i < turns.Count; i++)
        {
            // Real crosstalk cannot safely be replayed as two independent examples. Allow only
            // frame-boundary jitter, which can be coalesced if the new labels agree.
            if (i > 0 && turns[i - 1].End - turns[i].Start > TimeSpan.FromMilliseconds(20))
            {
                return turns;
            }
            if (!dominant.Contains(turns[i].Speaker))
            {
                clips.Add(new Clip(i, turns[i]));
            }
        }

        progress?.Report(new TranscriptionProgress
        {
            Stage = TranscriptionStage.LabellingSpeakers,
            Detail = "Checking for additional voices at the speaker limit",
        });

        ct.ThrowIfCancellationRequested();
        await using (var audio = options.ReopenAudio())
        {
            long position = 0;
            var first = 0;
            var read = await NemotronSpeakerLabeller.ReadPcmAsync(audio, block =>
            {
                while (first < clips.Count && clips[first].End <= position)
                {
                    first++;
                }
                for (var i = first; i < clips.Count && clips[i].Start < position + block.Length; i++)
                {
                    var clip = clips[i];
                    var from = Math.Max(position, clip.Start);
                    var to = Math.Min(position + block.Length, clip.End);
                    if (to > from)
                    {
                        block.Slice((int)(from - position), (int)(to - from)).CopyTo(clip.Audio.AsSpan((int)(from - clip.Start)));
                    }
                }
                position += block.Length;
            }, null, ct).ConfigureAwait(false);
            if (read != sampleCount)
            {
                throw new AudioDecodeException("Audio length changed while rechecking speaker labels.");
            }
        }

        if (!await RecheckAsync(clips, false, listen, ct).ConfigureAwait(false))
        {
            return turns;
        }

        var provisional = clips.Select(c => c.Label).Distinct().ToList();
        if (provisional.Count == slots)
        {
            // Still saturated. Keep every occurrence of a provisional voice together. Interleave
            // whole clusters so that each smaller pass hears early and late voices. Only accept
            // a refinement if it preserves the distinctions made by the joint pass.
            var groups = clips.GroupBy(c => provisional.IndexOf(c.Label) % 2).ToList();
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                if (!await RecheckAsync(group.ToList(), true, listen, ct).ConfigureAwait(false))
                {
                    return turns;
                }
            }
        }

        // One extra cluster can be an unstable voice. Without a count above the native limit,
        // require at least two additional sustained labels before replacing the original result.
        var labels = clips.Select(c => c.Label).Distinct().Count() + dominant.Count;
        if (labels < slots + (options.SpeakerCount is null ? 2 : 1))
        {
            return turns;
        }

        var result = turns.ToArray();
        foreach (var clip in clips)
        {
            result[clip.Index] = clip.Turn with { Speaker = clip.Label };
        }
        var merged = new List<SpeakerTurn>(result.Length);
        foreach (var turn in result)
        {
            if (merged.Count > 0 && merged[^1].Speaker == turn.Speaker && merged[^1].End > turn.Start)
            {
                merged[^1] = merged[^1] with { End = TimeSpan.FromTicks(Math.Max(merged[^1].End.Ticks, turn.End.Ticks)) };
            }
            else
            {
                merged.Add(turn);
            }
        }
        return SpeakerTurns.RenameByFirstAppearance(merged, "{0}");
    }

    private static async Task<bool> RecheckAsync(List<Clip> clips, bool subdivide,
        Func<IReadOnlyList<ReadOnlyMemory<float>>, Task<IReadOnlyList<SpeakerTurn>>> listen, CancellationToken ct)
    {
        var blocks = new List<ReadOnlyMemory<float>>();
        long offset = 0, lastEnd = 0;
        foreach (var clip in clips)
        {
            var gap = (int)Math.Clamp(clip.Start - lastEnd, 0, Rate);
            blocks.Add(Silence.AsMemory(0, gap));
            blocks.Add(clip.Audio);
            clip.Offset = offset + gap;
            offset = clip.Offset + clip.Audio.Length;
            lastEnd = clip.End;
        }
        var heard = await listen(blocks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (heard.Count == 0)
        {
            return false;
        }

        var prior = clips.Select(c => c.Label).ToArray();
        var support = new Dictionary<string, long>();
        var heardLabels = new HashSet<string>();
        var cursor = 0;
        for (var i = 0; i < clips.Count;)
        {
            // Vote over an uninterrupted run of one voice. This avoids assigning a short
            // fragment to a neighbouring voice when a fresh session misses its onset.
            var first = i++;
            while (i < clips.Count && clips[i].Index == clips[i - 1].Index + 1
                && clips[i].Label == clips[first].Label && clips[i].Start - clips[i - 1].End <= Rate)
            {
                i++;
            }
            var start = clips[first].Offset;
            var end = clips[i - 1].Offset + clips[i - 1].Audio.Length;
            var votes = new Dictionary<string, long>();
            while (cursor < heard.Count && heard[cursor].End.Ticks / TicksPerSample <= start)
            {
                cursor++;
            }
            for (var j = cursor; j < heard.Count && heard[j].Start.Ticks / TicksPerSample < end; j++)
            {
                var t = heard[j];
                var overlap = Math.Min(end, t.End.Ticks / TicksPerSample) - Math.Max(start, t.Start.Ticks / TicksPerSample);
                if (overlap > 0)
                {
                    votes[t.Speaker] = votes.GetValueOrDefault(t.Speaker) + overlap;
                }
            }
            KeyValuePair<string, long> winner = votes.Count == 0 ? default : votes.MaxBy(p => p.Value);
            if (votes.Count == 0)
            {
                if (end - start > Rate)
                {
                    return false;
                }
                var before = cursor > 0 ? start - heard[cursor - 1].End.Ticks / TicksPerSample : long.MaxValue;
                var after = cursor < heard.Count ? heard[cursor].Start.Ticks / TicksPerSample - end : long.MaxValue;
                if (Math.Min(before, after) > Rate * 1.5)
                {
                    return false;
                }
                winner = new(heard[before <= after ? cursor - 1 : cursor].Speaker, 0);
            }
            heardLabels.Add(winner.Key);
            var label = subdivide ? $"{prior[first]}.{winner.Key}" : $"a.{winner.Key}";
            support[label] = support.GetValueOrDefault(label) + winner.Value;
            for (var j = first; j < i; j++)
            {
                clips[j].Label = label;
            }
        }
        // A later cache sometimes reuses one of its slots for two already distinct voices.
        // Never merge those voices. Accept a subdivision only if every child has sustained
        // acoustic support. A weak fragment leaves that entire parent cluster intact.
        if (!subdivide)
        {
            return support.Values.All(s => s >= Rate * 8);
        }
        if (heardLabels.Count < prior.Distinct().Count())
        {
            return false;
        }
        foreach (var group in Enumerable.Range(0, clips.Count).GroupBy(i => prior[i]))
        {
            if (group.Any(i => support[clips[i].Label] < Rate * 8))
            {
                foreach (var i in group)
                {
                    clips[i].Label = prior[i];
                }
            }
        }
        return true;
    }
}
