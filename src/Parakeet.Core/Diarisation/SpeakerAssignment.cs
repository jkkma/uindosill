using Parakeet.Core.Audio;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Diarisation;

/// <summary>
/// Puts speaker turns onto a transcript: every word gets the speaker whose turn it falls in, and
/// every segment is cut at the points where that speaker changes, so what the formatters print
/// under a name is only what that person said. A pure function of two lists — no audio, no model —
/// which is what keeps it testable to the word.
/// </summary>
/// <remarks>
/// <para>
/// <b>Attribution.</b> A word goes to the turn that overlaps it most; when no turn overlaps it at
/// all, to the nearest turn within <see cref="SpeakerLabellingOptions.AttributionTolerance"/>;
/// otherwise it stays unattributed. Each word has at most one speaker, including during crosstalk.
/// </para>
/// <para>
/// <b>Crosstalk ties, and why the tie-break is the turn that ends later.</b> "Overlaps it most"
/// decides nothing while two turns both contain the word — the overlap is the word's own length
/// for each, so every word inside a crosstalk stretch ties, and the tie-break alone chooses the
/// name. Two shapes reach it. In a <i>back-channel</i> one speaker's "yeah" lands inside another's
/// turn, and the words are the interrupted speaker's; in a <i>handoff</i> one speaker finishes
/// while the next is already under way, and the words run on into what the next speaker says.
/// Ending later separates them, because the container of a back-channel also outlasts it: the
/// interrupted speaker keeps their words, and at a handoff the incoming speaker takes the
/// overlapped ones, so the name changes where the crosstalk starts rather than where it ends.
/// Turn-level diarisation scores cannot establish word-level attribution accuracy.
/// </para>
/// <para>
/// <b>Splitting.</b> Cut at speaker changes only when the timed words reproduce the segment text.
/// Otherwise keep the segment whole, using the dominant speaker by duration. With no word timings,
/// determine dominance from speaker turns over the segment.
/// </para>
/// </remarks>
public static class SpeakerAssignment
{
    public static IReadOnlyList<TranscriptSegment> Apply(
        IReadOnlyList<TranscriptSegment> segments,
        IReadOnlyList<SpeakerTurn> turns,
        SpeakerLabellingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(turns);
        options ??= SpeakerLabellingOptions.Default;
        options.Validate();

        if (turns.Count == 0)
        {
            return segments;
        }

        var sorted = turns.OrderBy(t => t.Start).ThenBy(t => t.End).ToArray();
        // Break exact ties as before, by the original turn-order names. Display numbers can
        // change after attribution, so comparing them directly on a tidy pass could switch voices.
        var tieNames = options.DisplayNameFormat is { } format
            ? SpeakerTurns.DisplayNames(sorted.Select(t => t.Speaker), format)
            : null;
        IComparer<string> tieOrder = tieNames is null
            ? StringComparer.Ordinal
            : Comparer<string>.Create((a, b) => string.CompareOrdinal(tieNames[a], tieNames[b]));
        var result = new List<TranscriptSegment>(segments.Count);

        foreach (var segment in segments)
        {
            if (segment.Words.Count == 0)
            {
                result.Add(segment with { Speaker = MostByDuration(sorted, segment.Start, segment.End, tieOrder) });
                continue;
            }

            var words = segment.Words
                .Select(w => w with { Speaker = Dominant(sorted, w.Start, w.End, options, tieOrder) })
                .ToList();

            if (!TranscriptSegment.WordsReproduceText(words, segment.Text))
            {
                result.Add(segment with { Words = words, Speaker = MostByDuration(words, tieOrder) });
                continue;
            }

            var runStart = 0;
            for (var i = 1; i <= words.Count; i++)
            {
                if (i < words.Count && string.Equals(words[i].Speaker, words[runStart].Speaker, StringComparison.Ordinal))
                {
                    continue;
                }

                var run = words.GetRange(runStart, i - runStart);
                result.Add(segment with
                {
                    Start = runStart == 0 ? segment.Start : run[0].Start,
                    End = i == words.Count ? segment.End : run[^1].End,
                    Text = string.Join(' ', run.Select(w => w.Text.Trim())),
                    Words = run,
                    Speaker = run[0].Speaker,
                });

                runStart = i;
            }
        }

        return result;
    }

    /// <summary>
    /// The turn that overlaps <c>[start, end]</c> most — a word is short enough that "the turn" and
    /// "the speaker" are the same question; ties go to the turn that ends later, then to the label
    /// that sorts first, so the answer is deterministic. When nothing overlaps, the nearest turn
    /// within the tolerance; otherwise null. A word inside crosstalk ties by construction, so that
    /// first tie-break is the whole of the decision there; the class remarks say why it is the end.
    /// </summary>
    private static string? Dominant(
        SpeakerTurn[] sortedTurns, TimeSpan start, TimeSpan end, SpeakerLabellingOptions options, IComparer<string> tieOrder)
    {
        SpeakerTurn? best = null;
        var bestOverlap = TimeSpan.Zero;
        SpeakerTurn? nearest = null;
        var nearestGap = TimeSpan.MaxValue;

        foreach (var turn in sortedTurns)
        {
            var overlap = Min(turn.End, end) - Max(turn.Start, start);

            // A zero-length word — the decoder's end-before-start collapse — overlaps nothing, so it
            // is judged by containment: inside a turn it is that turn's, and inside two it takes the
            // tie-break every other word in the crosstalk takes.
            var contained = start == end && overlap == TimeSpan.Zero;
            if (overlap > TimeSpan.Zero || contained)
            {
                if (best is null || overlap > bestOverlap
                    || (overlap == bestOverlap && (turn.End > best.End
                        || (turn.End == best.End && tieOrder.Compare(turn.Speaker, best.Speaker) < 0))))
                {
                    best = turn;
                    bestOverlap = overlap;
                }

                continue;
            }

            var gap = turn.End <= start ? start - turn.End : turn.Start - end;
            if (gap < nearestGap)
            {
                nearest = turn;
                nearestGap = gap;
            }
        }

        if (best is not null)
        {
            return best.Speaker;
        }

        return nearest is not null && nearestGap <= options.AttributionTolerance ? nearest.Speaker : null;
    }

    /// <summary>
    /// The speaker with the most speech inside <c>[start, end]</c>, summed over every turn of
    /// theirs — a thirty-second segment can hold many short turns of one speaker, and the one who
    /// talks most is not always the one whose single longest turn is longest. Ties go to the label
    /// that sorts first. Null when nobody talks during it.
    /// </summary>
    private static string? MostByDuration(SpeakerTurn[] sortedTurns, TimeSpan start, TimeSpan end, IComparer<string> tieOrder)
    {
        var totals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var turn in sortedTurns)
        {
            var overlap = Min(turn.End, end) - Max(turn.Start, start);
            if (overlap <= TimeSpan.Zero)
            {
                continue;
            }

            totals.TryGetValue(turn.Speaker, out var total);
            totals[turn.Speaker] = total + overlap;
        }

        return DurationWinner(totals, tieOrder);
    }

    private static string? MostByDuration(List<TranscriptWord> words, IComparer<string> tieOrder)
    {
        var totals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (word.Speaker is null)
            {
                continue;
            }

            totals.TryGetValue(word.Speaker, out var total);
            totals[word.Speaker] = total + (word.End > word.Start ? word.End - word.Start : TimeSpan.Zero);
        }

        return DurationWinner(totals, tieOrder);
    }

    private static string? DurationWinner(Dictionary<string, TimeSpan> totals, IComparer<string> tieOrder) =>
        totals.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, tieOrder).FirstOrDefault().Key;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

/// <summary>Drives a labeller over a source and puts the result onto a finished document.</summary>
public static class SpeakerLabelling
{
    /// <summary>
    /// Labels <paramref name="audio"/> with <paramref name="labeller"/>, attributes the document's
    /// words and segments, renames the voices for display when the options ask for it, and
    /// returns a document that also carries the raw turns, the labeller's model id and backend, and
    /// what the requested speaker count did to the labels, all as provenance. The caller opens
    /// <paramref name="audio"/> — a fresh source, because the one the transcript came from has been
    /// read to its end.
    /// </summary>
    public static async Task<TranscriptDocument> LabelAsync(
        TranscriptDocument document,
        ISpeakerLabeller labeller,
        IAudioSource audio,
        SpeakerLabellingOptions? options = null,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(labeller);
        ArgumentNullException.ThrowIfNull(audio);
        options ??= SpeakerLabellingOptions.Default;
        options.Validate();

        var raw = await labeller.LabelAsync(audio, options, progress, ct).ConfigureAwait(false);

        // The user's count, applied where the model could not be told it. A labeller that estimates
        // its own count can over-segment one person into two labels on a long recording, and that
        // is the one failure a post-step can repair — two labels merge, one label cannot be split.
        // A no-op when the model already produced no more labels than were asked for.
        IReadOnlyList<SpeakerFold> folds = [];
        var counted = options.SpeakerCount is { } wanted ? SpeakerTurns.FoldDownTo(raw, wanted, out folds) : raw;

        var labelled = document with
        {
            Segments = SpeakerAssignment.Apply(document.Segments, counted, options),
            SpeakerTurns = counted,
            SpeakerModelId = labeller.Capabilities.ModelId,
            SpeakerCapacityWarning = DescribeCapacity(labeller.Capabilities, raw),

            // Read provenance after the labeller has loaded.
            SpeakerBackend = labeller.Capabilities.Backend,

            // The embedding runtime can differ from the segmentation provider.
            SpeakerEmbeddingBackend = labeller.Capabilities.EmbeddingBackend is { Length: > 0 } embedding
                ? embedding
                : null,

            // The count as asked for, and what honouring it cost. Both, because they answer
            // different questions and neither implies the other: a count that folded nothing still
            // constrained the run, and folds cannot occur without a count.
            RequestedSpeakerCount = options.SpeakerCount,
            SpeakerFolds = folds,
        };

        if (options.DisplayNameFormat is not { } format || counted.Count == 0)
        {
            return labelled;
        }

        // A diariser can detect a voice in an intro with no transcript. Number visible voices
        // first, then any seen only in an unsplit segment's words, then the remaining turns.
        // One map keeps word, segment and RTTM identities in sync without discarding evidence.
        var visible = labelled.Segments.Where(s => !s.IsEmpty);
        var speakers = visible.Select(s => s.Speaker)
            .Concat(visible.SelectMany(s => s.Words).Select(w => w.Speaker))
            .OfType<string>()
            .Concat(SpeakerTurns.Speakers(counted));
        return labelled.WithSpeakerNames(SpeakerTurns.DisplayNames(speakers, format));
    }

    /// <summary>
    /// The sentence a caller owes the user when the labeller has a speaker cap and the file
    /// reached it: at the cap, a further voice is merged into one of the others by construction,
    /// and labels that look complete are not. Null when there is no cap or it was not reached.
    /// </summary>
    public static string? DescribeLimit(ISpeakerLabeller labeller, TranscriptDocument document)
    {
        ArgumentNullException.ThrowIfNull(labeller);
        ArgumentNullException.ThrowIfNull(document);

        return document.SpeakerCapacityWarning ?? DescribeCapacity(labeller.Capabilities, document.SpeakerTurns);
    }

    public static string? DescribeCapacity(SpeakerLabellerCapabilities capabilities, IReadOnlyList<SpeakerTurn> turns)
    {
        if (capabilities.MaxSpeakers is not { } max)
        {
            return null;
        }

        var found = SpeakerTurns.Speakers(turns).Count;
        if (turns is SpeakerRecheckFallback fallback)
        {
            return $"Could not recheck the audio for additional speakers. Kept all {found} first-pass labels. Additional voices may share a label. {fallback.Reason}";
        }
        if (capabilities.SupportsCapacityRecheck && found >= max)
        {
            return found > max
                ? $"The model reached its {max}-speaker limit per pass. Rechecking the audio produced {found} estimated labels before any requested merges. Review them for split or merged voices."
                : $"The model reached its {max}-speaker limit per pass. Additional voices may share a label. For larger groups, consider pyannote Community-1.";
        }

        return found >= max
            ? $"{found} speakers were labelled, which is the most this labeller can tell apart; a further voice, if there is one, has been merged into one of them."
            : null;
    }

    /// <summary>
    /// The sentence a caller owes the user when the recording is longer than anything this
    /// labeller's output has been established on. Null when there is no such bound, the length is
    /// unknown, or the file is inside it.
    /// </summary>
    /// <remarks>A recording past the measured limit still transcribes, with speaker labels of unestablished reliability.</remarks>
    public static string? DescribeDurationRisk(SpeakerLabellerCapabilities capabilities, TimeSpan? duration)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return DescribeDurationRisk(capabilities.Limits, duration);
    }

    /// <summary>
    /// The same sentence, from what is known before anything is loaded.
    /// </summary>
    public static string? DescribeDurationRisk(SpeakerLabellerLimits limits, TimeSpan? duration)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (duration is not { } length || limits.ReliableUpTo is not { } bound || length <= bound)
        {
            return null;
        }

        var who = limits.Name;
        return $"this recording is {length.TotalMinutes:F0} minutes and {who}'s speaker labels are only reliable "
            + $"up to {bound.TotalMinutes:F0} minutes. On a recording this long it can report the wrong number "
            + "of speakers, so treat the names as a guess; the words are unaffected.";
    }

    /// <summary>
    /// The sentence a caller owes the user <i>before</i> the run, when they have asked for more
    /// speakers than the labeller can ever produce. Null when there is no cap, no count was asked
    /// for, or the count is within the cap.
    /// </summary>
    /// <remarks>The architectural cap limits speaker labels. Transcription continues after the warning.</remarks>
    public static string? DescribeUnreachableCount(SpeakerLabellerCapabilities capabilities, int? requested)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return DescribeUnreachableCount(capabilities.Limits, requested);
    }

    /// <summary>The same sentence, from what is known before anything is loaded.</summary>
    public static string? DescribeUnreachableCount(SpeakerLabellerLimits limits, int? requested)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (requested is not { } count || limits.MaxSpeakers is not { } max || count <= max)
        {
            return null;
        }

        var who = limits.Name;
        if (limits.SupportsCapacityRecheck)
        {
            return $"{who} can separate {max} voices per pass. Rechecking selected speech in long recordings may find more, but {count} distinct labels are not guaranteed.";
        }
        return $"{count} speakers were asked for and {who} can tell apart at most {max}, so {count} was never "
            + $"reachable. Voices past the {max} it finds are merged into those {max} rather than reported, and the "
            + "speaker labels will look complete when they are not. Continuing rather than refusing: everything "
            + "but the speaker labels is unaffected.";
    }
}
