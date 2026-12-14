using System.Text;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Answers;

/// <summary>What one citation survived, each check decidable without judging any prose.</summary>
public sealed record CitationCheck
{
    /// <summary>Both ids parsed, in order, and inside the transcript: 1 ≤ first ≤ last ≤ segment count.</summary>
    public required bool Resolves { get; init; }

    /// <summary>The cited run contains some non-whitespace text — a citation of silence anchors nothing.</summary>
    public required bool NonEmpty { get; init; }

    /// <summary>
    /// The run ends within the known duration, allowing 25 ms of container/sample-clock mismatch
    /// only when it starts inside the recording.
    /// </summary>
    public required bool WithinDuration { get; init; }

    /// <summary>
    /// Whether every segment in the cited range was shown to this model request. Null when no
    /// evidence scope was supplied or the citation does not resolve to a checkable source range.
    /// </summary>
    public bool? ShownToModel { get; init; }

    /// <summary>
    /// The bullet's verbatim quote appears in the cited span without depending on a tidy
    /// replacement, after both go through
    /// <see cref="SearchTokenizer.Normalize"/>. Null when the bullet carries no quote — and when
    /// the citation never resolved, because a quote with no span to check against was never
    /// checked: false is reserved for checked-and-failed.
    /// </summary>
    public bool? QuoteMatches { get; init; }

    /// <summary>The quote matches the cited text only when tidy replacements are included.</summary>
    public bool QuoteUsesTidyReplacement { get; init; }

    /// <summary>Everything checkable checked out. A failed quote fails this; an absent one does not.</summary>
    public bool Passes => Resolves && NonEmpty && WithinDuration && ShownToModel != false && QuoteMatches != false;
}

/// <summary>
/// A citation with what it resolved to. When <see cref="CitationCheck.Resolves"/> is false the
/// times are null and stay null: an unresolved citation is rendered as unresolved, never as a
/// time a reader might take for a real one.
/// </summary>
public sealed record ResolvedCitation
{
    public required Citation Citation { get; init; }

    public required CitationCheck Check { get; init; }

    /// <summary>The first cited segment's start, when the citation resolves.</summary>
    public TimeSpan? Start { get; init; }

    /// <summary>The last cited segment's end, when the citation resolves.</summary>
    public TimeSpan? End { get; init; }
}

/// <summary>One bullet's citations, resolved in the order the model wrote them.</summary>
public sealed record ResolvedBullet
{
    public required AnswerBullet Bullet { get; init; }

    public required IReadOnlyList<ResolvedCitation> Citations { get; init; }

    /// <summary>
    /// Whether the bullet's quote was found in at least one cited span. One quote cannot sit
    /// inside every one of up to five cited spans at once, so this — not a per-span match — is
    /// the check a multi-cite bullet honestly earns; each citation's own
    /// <see cref="CitationCheck.QuoteMatches"/> stays the per-span truth a tooltip can state.
    /// Null when there is no quote, or no resolved span to have checked it against.
    /// </summary>
    public bool? QuoteFound =>
        Citations.Any(c => c.Check.ShownToModel != false && c.Check.QuoteMatches == true) ? true
        : Citations.Any(c => c.Check.ShownToModel != false && c.Check.QuoteMatches == false) ? false
        : null;

    /// <summary>There is an apparent match in cleaned text but no genuine match in the cited evidence.</summary>
    public bool QuoteDependsOnTidyReplacement => QuoteFound == false
        && Citations.Any(c => c.Check.ShownToModel != false && c.Check.QuoteUsesTidyReplacement);
}

/// <summary>A whole answer against a transcript.</summary>
public sealed record AnswerValidation
{
    public required IReadOnlyList<ResolvedBullet> Bullets { get; init; }

    /// <summary>
    /// The overview's framing sentence, resolved exactly as a bullet is, or null when the answer
    /// had none. It goes through the same checks for the same reason it is modelled as a bullet:
    /// it makes claims about the recording, so an unchecked lead would be the one paragraph in
    /// the panel a reader could not verify.
    /// </summary>
    public ResolvedBullet? Lead { get; init; }

    /// <summary>
    /// Whether the resolving citations step forward through the recording without overlapping,
    /// or null when the answer never claimed to follow it — chronology is a property of what was
    /// asked for, not something a validator can infer from prose.
    /// </summary>
    public bool? Monotone { get; init; }

    /// <summary>
    /// Every citation on every bullet resolved to non-empty speech inside the recording, and
    /// every quote was found in at least one of its bullet's cited spans — the uncited markers
    /// aside. The quote is judged per bullet, not per span, so an honest multi-cite bullet is
    /// not failed for quoting only one of the spans it cites.
    /// </summary>
    public bool AllCitationsPass =>
        (Lead is null || Passes(Lead)) && Bullets.All(Passes);

    private static bool Passes(ResolvedBullet bullet) =>
        bullet.Citations.All(c => c.Citation.IsUncitedMarker
            || (c.Check.Resolves && c.Check.NonEmpty && c.Check.WithinDuration && c.Check.ShownToModel != false))
        && bullet.QuoteFound != false;
}

/// <summary>
/// Resolves opaque segment ids against the one transcript they are meaningful for, and runs
/// every check that is decidable without judging the prose. Under the rule that the model never
/// writes a timestamp, this is not a test run after the fact — it is the mechanism: the times a
/// reader sees are the times resolved here or nothing.
/// </summary>
public static class CitationValidator
{
    // UNPROVEN records a 21 ms AAC container/sample-clock mismatch. Allow 25 ms, including
    // millisecond export rounding; larger disagreements still fail rather than redefining the end.
    private const long DurationToleranceTicks = 25 * TimeSpan.TicksPerMillisecond;

    public static ResolvedCitation Resolve(Citation citation, TranscriptDocument transcript, string? quote = null)
    {
        ArgumentNullException.ThrowIfNull(citation);
        ArgumentNullException.ThrowIfNull(transcript);

        var resolves = citation.StartSegment is { } first
            && citation.EndSegment is { } last
            && first >= 1
            && first <= last
            && last <= transcript.Segments.Count;

        if (!resolves)
        {
            return new ResolvedCitation
            {
                Citation = citation,
                Check = new CitationCheck
                {
                    Resolves = false,
                    NonEmpty = false,
                    WithinDuration = false,
                    // An unresolved citation names no span, so the quote was never checked;
                    // false here would render as "quote not found" — an accusation of a check
                    // that never ran.
                    QuoteMatches = null,
                },
            };
        }

        var start = citation.StartSegment!.Value;
        var end = citation.EndSegment!.Value;

        var nonEmpty = false;
        for (var i = start - 1; i < end; i++)
        {
            if (!transcript.Segments[i].IsEmpty)
            {
                nonEmpty = true;
                break;
            }
        }

        var spanStart = transcript.Segments[start - 1].Start;
        var spanEnd = transcript.Segments[end - 1].End;
        var withinDuration = IsWithinDuration(spanStart, spanEnd, transcript.AudioDuration);

        var (quoteMatches, quoteUsesTidyReplacement) = CheckQuote(transcript, start, end, quote);

        return new ResolvedCitation
        {
            Citation = citation,
            Check = new CitationCheck
            {
                Resolves = true,
                NonEmpty = nonEmpty,
                WithinDuration = withinDuration,
                QuoteMatches = quoteMatches,
                QuoteUsesTidyReplacement = quoteUsesTidyReplacement,
            },
            Start = spanStart,
            End = spanEnd,
        };
    }

    private static (bool? Matches, bool UsesTidyReplacement) CheckQuote(
        TranscriptDocument transcript, int start, int end, string? quote)
    {
        if (quote is null)
        {
            return (null, false);
        }

        var hasReplacements = transcript.Segments.Skip(start - 1).Take(end - start + 1)
            .Any(segment => segment.Words.Any(word => word.IsReplacement));
        if (SpokenRuns(transcript, start, end, includeTidyReplacements: !hasReplacements)
            .Any(speech => ContainsNormalized(speech.Text, quote)))
        {
            return (true, false);
        }

        return (false, hasReplacements
            && SpokenRuns(transcript, start, end, includeTidyReplacements: true)
                .Any(speech => ContainsNormalized(speech.Text, quote)));
    }

    /// <summary>Returns a speaker only when every verified occurrence in the cited evidence has the same attribution.</summary>
    public static string? FindQuoteSpeaker(ResolvedBullet bullet, TranscriptDocument transcript)
    {
        ArgumentNullException.ThrowIfNull(bullet);
        ArgumentNullException.ThrowIfNull(transcript);
        if (bullet.Bullet.Quote is not { } quote)
        {
            return null;
        }

        string? speaker = null;
        foreach (var citation in bullet.Citations)
        {
            if (citation.Check is not { Passes: true, QuoteMatches: true }
                || citation.Citation.StartSegment is not { } first
                || citation.Citation.EndSegment is not { } last
                || first < 1 || last < first || last > transcript.Segments.Count)
            {
                continue;
            }

            foreach (var speech in SpokenRuns(transcript, first, last))
            {
                if (!ContainsNormalized(speech.Text, quote))
                {
                    continue;
                }

                if (speech.Speaker is null || (speaker is not null && speech.Speaker != speaker))
                {
                    return null;
                }

                speaker = speech.Speaker;
            }
        }

        return speaker;
    }

    internal readonly record struct SpokenRun(string Text, string? Speaker);

    internal static IEnumerable<SpokenRun> SpokenRuns(
        TranscriptDocument transcript, int start, int end, bool includeTidyReplacements = false)
    {
        var spoken = new StringBuilder();
        string? speaker = null;
        var allAttributed = true;
        for (var i = start - 1; i < end; i++)
        {
            var segment = transcript.Segments[i];
            if (segment.IsEmpty)
            {
                continue;
            }

            foreach (var (text, partSpeaker) in SegmentSpeechParts(segment, includeTidyReplacements))
            {
                if (spoken.Length > 0 && (text is null
                    || (speaker is not null && partSpeaker is not null && partSpeaker != speaker)))
                {
                    yield return EndRun();
                }

                // Unlabelled continuations can support verbatim text but do not establish a
                // speaker identity. A break discards text that cannot safely be quoted.
                speaker = partSpeaker ?? speaker;
                if (!string.IsNullOrEmpty(text))
                {
                    allAttributed &= partSpeaker is not null;
                    if (spoken.Length > 0)
                    {
                        spoken.Append(' ');
                    }

                    spoken.Append(text);
                }
            }
        }

        if (spoken.Length > 0)
        {
            yield return EndRun();
        }

        SpokenRun EndRun()
        {
            var run = new SpokenRun(spoken.ToString(), allAttributed ? speaker : null);
            spoken.Clear();
            allAttributed = true;
            return run;
        }
    }

    private static IEnumerable<(string? Text, string? Speaker)> SegmentSpeechParts(
        TranscriptSegment segment, bool includeTidyReplacements)
    {
        var segmentSpeaker = KnownSpeaker(segment.Speaker);
        var wordSpeaker = segment.Words.Select(word => KnownSpeaker(word.Speaker)).FirstOrDefault(name => name is not null);
        var hasWordSpeakerBoundaries = wordSpeaker is not null && (wordSpeaker != segmentSpeaker
            || segment.Words.Any(word => KnownSpeaker(word.Speaker) is { } name && name != wordSpeaker));
        var needsTidyBoundaries = !includeTidyReplacements && segment.Words.Any(word => word.IsReplacement);
        if (!hasWordSpeakerBoundaries && !needsTidyBoundaries)
        {
            yield return (segment.Text.Trim(), segmentSpeaker);
            yield break;
        }

        // The diariser can leave a mixed line whole if punctuation prevents an exact rebuild.
        // Quote matching already ignores punctuation, so equal normalized text can safely use
        // the word boundaries. A genuine mismatch leaves no reliable position for the split.
        var wordsText = string.Join(' ', segment.Words.Select(word => word.Text.Trim()));
        if (!string.Equals(wordsText, segment.Text.Trim(), StringComparison.Ordinal)
            && !string.Equals(SearchTokenizer.Normalize(wordsText), SearchTokenizer.Normalize(segment.Text), StringComparison.Ordinal))
        {
            yield return (null, null);
            yield break;
        }

        foreach (var word in segment.Words)
        {
            var speaker = KnownSpeaker(word.Speaker) ?? (hasWordSpeakerBoundaries ? null : segmentSpeaker);
            yield return (needsTidyBoundaries && word.IsReplacement ? null : word.Text.Trim(), speaker);
        }
    }

    private static string? KnownSpeaker(string? speaker) => string.IsNullOrWhiteSpace(speaker) ? null : speaker;

    private static bool IsWithinDuration(TimeSpan start, TimeSpan end, TimeSpan? duration)
    {
        if (duration is not { } known || end <= known)
        {
            return true;
        }

        // Both ticks are nonnegative here, so subtracting cannot overflow near TimeSpan.MaxValue.
        return known > TimeSpan.Zero
            && start >= TimeSpan.Zero
            && start < known
            && end.Ticks - known.Ticks <= DurationToleranceTicks;
    }

    /// <summary>One bullet — or a lead, which is a bullet — with its citations resolved.</summary>
    public static ResolvedBullet Resolve(AnswerBullet bullet, TranscriptDocument transcript)
    {
        ArgumentNullException.ThrowIfNull(bullet);
        ArgumentNullException.ThrowIfNull(transcript);

        return new ResolvedBullet
        {
            Bullet = bullet,
            Citations = [.. bullet.Citations.Select(c => Resolve(c, transcript, bullet.Quote))],
        };
    }

    public static AnswerValidation Validate(
        AnswerDocument answer, TranscriptDocument transcript, bool expectChronological = false,
        IReadOnlyList<TranscriptWindow>? shownEvidence = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(transcript);

        var shown = shownEvidence?.OrderBy(window => window.FirstSegment)
            .ThenBy(window => window.LastSegment).ToArray();

        var bullets = new List<ResolvedBullet>(answer.Bullets.Count);
        foreach (var bullet in answer.Bullets)
        {
            bullets.Add(ResolveForRequest(bullet));
        }

        return new AnswerValidation
        {
            Bullets = bullets,
            Lead = answer.Lead is { } lead ? ResolveForRequest(lead) : null,

            // The lead is left out of the chronology check on purpose: it frames the whole
            // recording, so it cites wherever that is established and would fail an ordering
            // the claims under it do keep.
            Monotone = expectChronological ? IsMonotone(bullets) : null,
        };

        ResolvedBullet ResolveForRequest(AnswerBullet bullet)
        {
            var resolved = Resolve(bullet, transcript);
            if (shown is null)
            {
                return resolved;
            }

            return resolved with
            {
                Citations = resolved.Citations.Select(citation =>
                {
                    bool? wasShown = citation.Check.Resolves
                        ? WasShown(citation.Citation.StartSegment!.Value, citation.Citation.EndSegment!.Value, shown)
                        : null;
                    return citation with
                    {
                        Check = citation.Check with
                        {
                            ShownToModel = wasShown,
                            // A verbatim match elsewhere in the recording does not verify a
                            // claim made from evidence that never included those words.
                            QuoteMatches = wasShown == false ? null : citation.Check.QuoteMatches,
                            QuoteUsesTidyReplacement = wasShown != false && citation.Check.QuoteUsesTidyReplacement,
                        },
                    };
                }).ToArray(),
            };
        }
    }

    private static bool WasShown(int first, int last, IReadOnlyList<TranscriptWindow> shown)
    {
        var next = first;
        foreach (var window in shown)
        {
            if (window.LastSegment < next)
            {
                continue;
            }

            if (window.FirstSegment > next)
            {
                return false;
            }

            if (window.LastSegment >= last)
            {
                return true;
            }

            next = window.LastSegment + 1;
        }

        return false;
    }

    /// <summary>
    /// The quote-substring check uses the same normalisation and token boundaries as retrieval.
    /// </summary>
    public static bool ContainsNormalized(string span, string quote) => SearchTokenizer.ContainsNormalized(span, quote);

    private static bool IsMonotone(List<ResolvedBullet> bullets)
    {
        var previousEnd = 0;
        foreach (var bullet in bullets)
        {
            foreach (var citation in bullet.Citations)
            {
                if (!citation.Check.Resolves || citation.Check.ShownToModel == false)
                {
                    continue;
                }

                if (citation.Citation.StartSegment!.Value <= previousEnd)
                {
                    return false;
                }

                previousEnd = citation.Citation.EndSegment!.Value;
            }
        }

        return true;
    }
}
