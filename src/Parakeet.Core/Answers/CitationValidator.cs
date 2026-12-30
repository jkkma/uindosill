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

    /// <summary>The source timestamps are nonnegative and follow the cited order.</summary>
    public bool OrderedTime { get; init; } = true;

    /// <summary>
    /// Whether every segment in the cited range was shown to this model request. Null when no
    /// evidence scope was supplied or the citation does not resolve to a checkable source range.
    /// </summary>
    public bool? ShownToModel { get; init; }

    /// <summary>The citation uses supplied labels or a narrower raw range independently located in the supplied speech.</summary>
    public bool MatchesEvidenceLabel { get; init; } = true;

    /// <summary>The citation can supply a playback position.</summary>
    public bool CanAnchor => Resolves && NonEmpty && WithinDuration && OrderedTime
        && ShownToModel != false && MatchesEvidenceLabel;

    /// <summary>
    /// The bullet's verbatim quote appears in the cited span without depending on a tidy
    /// replacement, after both go through
    /// <see cref="VerbatimText.Normalize"/>. Null when the bullet carries no quote — and when
    /// the citation never resolved, because a quote with no span to check against was never
    /// checked: false is reserved for checked-and-failed.
    /// </summary>
    public bool? QuoteMatches { get; init; }

    /// <summary>The quote matches the cited text only when tidy replacements are included.</summary>
    public bool QuoteUsesTidyReplacement { get; init; }

    /// <summary>Everything checkable checked out. A failed quote fails this; an absent one does not.</summary>
    public bool Passes => CanAnchor && QuoteMatches != false;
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
    /// <summary>The model's original label when the app located a different supporting range.</summary>
    public Citation? ModelCitation { get; init; }

    /// <summary>The first cited segment's start, when the citation resolves.</summary>
    public TimeSpan? Start { get; init; }

    /// <summary>The latest end time among the cited segments, when the citation resolves.</summary>
    public TimeSpan? End { get; init; }

    /// <summary>The unique complete raw passage that contains an unsupported narrower citation.</summary>
    public (TimeSpan Start, TimeSpan End)? FullPassage { get; init; }
}

/// <summary>One bullet's citations, resolved in the order the model wrote them.</summary>
public sealed record ResolvedBullet
{
    public required AnswerBullet Bullet { get; init; }

    public required IReadOnlyList<ResolvedCitation> Citations { get; init; }

    /// <summary>A clock value in the prose did not occur in the cited transcript speech.</summary>
    public bool HasUnverifiedTime => UnverifiedTimes.Count > 0;

    /// <summary>A specific, deterministic reason to treat the claim as unverified.</summary>
    public string? SupportCaveat { get; init; }

    public bool HasSupportCaveat => SupportCaveat is not null;

    /// <summary>At least one ordinary quoted span lacks a match in anchored transcript speech.</summary>
    public bool HasUnverifiedOrdinaryQuote { get; init; }

    internal IReadOnlySet<string> UnverifiedTimes { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public string Text => HideUnverifiedTimes(Bullet.Text);

    public string? Label => Bullet.Label is { } label ? HideUnverifiedTimes(label) : null;

    private string HideUnverifiedTimes(string text) => HasUnverifiedTime
        ? VerbatimText.Clock().Replace(text, match => UnverifiedTimes.Contains(match.Value) ? "[unverified time]" : match.Value)
        : text;

    /// <summary>
    /// Whether every explicit verbatim quote occurs in at least one eligible cited span.
    /// Null when there is no explicit quote or no source speech to check.
    /// </summary>
    public bool? QuoteFound { get; internal init; }

    /// <summary>At least one missing quote depends on wording changed by transcript cleanup.</summary>
    public bool QuoteDependsOnTidyReplacement { get; internal init; }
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
        bullet.Citations.All(c => c.Citation.IsUncitedMarker || c.Check.CanAnchor)
        && bullet.QuoteFound != false && !bullet.HasUnverifiedOrdinaryQuote
        && !bullet.HasUnverifiedTime && !bullet.HasSupportCaveat;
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
        => ResolveCitation(citation, transcript, quote is null ? [] : [quote]);

    private static ResolvedCitation ResolveCitation(Citation citation, TranscriptDocument transcript, string[] quotes)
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
        var orderedTime = true;
        var withinDuration = true;
        var previousStart = TimeSpan.Zero;
        var spanStart = transcript.Segments[start - 1].Start;
        var spanEnd = spanStart;
        for (var i = start - 1; i < end; i++)
        {
            var segment = transcript.Segments[i];
            nonEmpty |= !segment.IsEmpty;
            orderedTime &= segment.Start >= previousStart && segment.End >= segment.Start;
            withinDuration &= IsWithinDuration(segment.Start, segment.End, transcript.AudioDuration);
            previousStart = segment.Start;
            spanEnd = segment.End > spanEnd ? segment.End : spanEnd;
        }

        var quoteChecks = orderedTime && nonEmpty && withinDuration
            ? quotes.Select(quote => CheckQuote(transcript, start, end, quote)).ToArray()
            : [];
        bool? quoteMatches = quoteChecks.Length == 0 ? null : quoteChecks.Any(check => check.Matches);
        var quoteUsesTidyReplacement = quoteChecks.Any(check => check.UsesTidyReplacement);

        return new ResolvedCitation
        {
            Citation = citation,
            Check = new CitationCheck
            {
                Resolves = true,
                NonEmpty = nonEmpty,
                WithinDuration = withinDuration,
                OrderedTime = orderedTime,
                QuoteMatches = quoteMatches,
                QuoteUsesTidyReplacement = quoteUsesTidyReplacement,
            },
            Start = spanStart,
            End = spanEnd,
        };
    }

    private static (bool Matches, bool UsesTidyReplacement) CheckQuote(
        TranscriptDocument transcript, int start, int end, string quote)
    {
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
        if (bullet.QuoteFound != true)
        {
            return null;
        }

        var quotes = bullet.Bullet.VerbatimQuotes.ToArray();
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
                if (!quotes.Any(quote => ContainsNormalized(speech.Text, quote)))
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

    internal static IEnumerable<(string? Text, string? Speaker)> SegmentSpeechParts(
        TranscriptSegment segment, bool includeTidyReplacements)
    {
        var segmentSpeaker = KnownSpeaker(segment.Speaker);
        var wordSpeaker = segment.Words.Select(word => KnownSpeaker(word.Speaker)).FirstOrDefault(name => name is not null);
        var hasWordSpeakerBoundaries = wordSpeaker is not null && (wordSpeaker != segmentSpeaker
            || segment.Words.Any(word => KnownSpeaker(word.Speaker) != wordSpeaker));
        var needsTidyBoundaries = !includeTidyReplacements && segment.Words.Any(word => word.IsReplacement);
        if (!hasWordSpeakerBoundaries && !needsTidyBoundaries)
        {
            yield return (segment.Text.Trim(), segmentSpeaker);
            yield break;
        }

        // The diariser can leave a mixed line whole if punctuation prevents an exact rebuild.
        // Quote matching ignores sentence punctuation, so equal normalized text can safely use
        // the word boundaries. A genuine mismatch leaves no reliable position for the split.
        var wordsText = string.Join(' ', segment.Words.Select(word => word.Text.Trim()));
        if (!string.Equals(wordsText, segment.Text.Trim(), StringComparison.Ordinal)
            && !string.Equals(VerbatimText.Normalize(wordsText), VerbatimText.Normalize(segment.Text), StringComparison.Ordinal))
        {
            yield return (null, null);
            yield break;
        }

        var aligned = AlignWordTexts(segment);
        for (var i = 0; i < segment.Words.Count; i++)
        {
            var word = segment.Words[i];
            var speaker = KnownSpeaker(word.Speaker) ?? (hasWordSpeakerBoundaries ? null : segmentSpeaker);
            yield return (needsTidyBoundaries && word.IsReplacement ? null : aligned?[i] ?? word.Text.Trim(), speaker);
        }
    }

    private static string[]? AlignWordTexts(TranscriptSegment segment)
    {
        // Retain sentence punctuation omitted by the word tokens when it can be located
        // unambiguously in the original segment text.
        var starts = new int[segment.Words.Count];
        var offset = 0;
        for (var i = 0; i < starts.Length; i++)
        {
            var word = segment.Words[i].Text.Trim();
            var start = segment.Text.IndexOf(word, offset, StringComparison.OrdinalIgnoreCase);
            if (start < 0 || word.Length == 0)
            {
                return null;
            }

            starts[i] = start;
            offset = start + word.Length;
        }

        var aligned = new string[starts.Length];
        for (var i = 0; i < starts.Length; i++)
        {
            var start = i == 0 ? 0 : starts[i];
            var end = i + 1 == starts.Length ? segment.Text.Length : starts[i + 1];
            aligned[i] = segment.Text[start..end].Trim();
        }

        return aligned;
    }

    private static string? KnownSpeaker(string? speaker) => string.IsNullOrWhiteSpace(speaker) ? null : speaker;

    private static bool IsWithinDuration(TimeSpan start, TimeSpan end, TimeSpan? duration)
    {
        if (duration is not { } known)
        {
            return true;
        }

        if (known <= TimeSpan.Zero || start < TimeSpan.Zero || start >= known)
        {
            return false;
        }

        return end <= known || end.Ticks - known.Ticks <= DurationToleranceTicks;
    }

    /// <summary>One bullet — or a lead, which is a bullet — with its citations resolved.</summary>
    public static ResolvedBullet Resolve(AnswerBullet bullet, TranscriptDocument transcript,
        IReadOnlyDictionary<string, string>? speakerNames = null)
    {
        ArgumentNullException.ThrowIfNull(bullet);
        ArgumentNullException.ThrowIfNull(transcript);

        var quotes = bullet.VerbatimQuotes.ToArray();
        return CompleteBullet(bullet, bullet.Citations.Select(c => ResolveCitation(c, transcript, quotes)).ToArray(), transcript, speakerNames);
    }

    public static AnswerValidation Validate(
        AnswerDocument answer, TranscriptDocument transcript, bool expectChronological = false,
        IReadOnlyList<TranscriptWindow>? shownEvidence = null, bool summaryNotesOnly = false,
        IReadOnlyDictionary<string, string>? speakerNames = null, string? reportedMetricQuestion = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(transcript);

        var shown = shownEvidence?.OrderBy(window => window.FirstSegment)
            .ThenBy(window => window.LastSegment).ToArray();

        var bullets = answer.Bullets.Select(ResolveForRequest).ToList();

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
            if (shown is null)
            {
                return Resolve(bullet, transcript, speakerNames);
            }

            var quotes = bullet.VerbatimQuotes.ToArray();
            var citations = bullet.Citations.Select(c => ResolveCitation(c, transcript, quotes)).Select(citation =>
            {
                if (!citation.Check.Resolves)
                {
                    return citation;
                }

                var first = citation.Citation.StartSegment!.Value;
                var last = citation.Citation.EndSegment!.Value;
                var wasShown = Covers(first, last, shown);
                var exact = Covers(first, last, shown.Where(w => w.FirstSegment >= first && w.LastSegment <= last));
                var independentlyLocated = !summaryNotesOnly && wasShown && citation.Check.QuoteMatches == true;
                var checkedCitation = citation with
                {
                    Check = citation.Check with
                    {
                        ShownToModel = wasShown,
                        MatchesEvidenceLabel = exact || independentlyLocated,
                        QuoteMatches = wasShown ? citation.Check.QuoteMatches : null,
                        QuoteUsesTidyReplacement = wasShown && citation.Check.QuoteUsesTidyReplacement,
                    },
                };
                if (summaryNotesOnly || !wasShown || exact || bullet.Quote is not null
                    || !citation.Check.CanAnchor || FindFullPassage(first, last) is not { } passage)
                {
                    return checkedCitation;
                }

                if (reportedMetricQuestion is not null && bullet.Citations.Count == 1
                    && TranscriptWindowBuilder.FromRun(transcript, passage.Window.FirstSegment, passage.Window.LastSegment).Text
                        == passage.Window.Text
                    && ReportedMetricCitation.Locate(bullet, reportedMetricQuestion, transcript, passage.Window) is { } supported)
                {
                    var located = ResolveCitation(supported, transcript, quotes);
                    if (located.Check.CanAnchor)
                    {
                        return located with
                        {
                            Check = located.Check with { ShownToModel = true },
                            ModelCitation = supported.StartSegment != first || supported.EndSegment != last ? citation.Citation : null,
                        };
                    }
                }

                return checkedCitation with { FullPassage = (passage.Source.Start!.Value, passage.Source.End!.Value) };
            }).ToArray();
            return CompleteBullet(bullet, citations, transcript, speakerNames);
        }

        (TranscriptWindow Window, ResolvedCitation Source)? FindFullPassage(int first, int last)
        {
            var containing = shown!.Where(window => window.FirstSegment <= first && window.LastSegment >= last)
                .DistinctBy(window => (window.FirstSegment, window.LastSegment)).Take(2).ToArray();
            if (containing is not [var window])
            {
                return null;
            }

            var passage = Resolve(new Citation
            {
                Raw = window.CitationId,
                StartSegment = window.FirstSegment,
                EndSegment = window.LastSegment,
            }, transcript);
            return passage.Check.CanAnchor ? (window, passage) : null;
        }
    }

    private static ResolvedBullet CompleteBullet(AnswerBullet bullet, ResolvedCitation[] citations,
        TranscriptDocument transcript, IReadOnlyDictionary<string, string>? speakerNames)
    {
        var anchored = citations.Where(citation => citation.Check.CanAnchor).ToArray();
        var speech = anchored.SelectMany(citation => SpokenRuns(transcript,
            citation.Citation.StartSegment!.Value, citation.Citation.EndSegment!.Value)).ToArray();
        var quotes = bullet.VerbatimQuotes.ToArray();
        var missing = quotes.Where(quote => !speech.Any(run => ContainsNormalized(run.Text, quote))).ToArray();
        var wordsWereChecked = anchored.Length > 0 || citations.Any(citation => citation.Check.QuoteMatches == false);
        bool? quoteFound = quotes.Length > 0 && wordsWereChecked ? missing.Length == 0 : null;
        var clocks = VerbatimText.Clock().Matches(bullet.Text)
            .Concat(VerbatimText.Clock().Matches(bullet.Label ?? string.Empty));
        var unverifiedTimes = clocks.Where(clock => !speech.Any(run => VerbatimText.ContainsTime(run.Text, clock)))
            .Select(clock => clock.Value).ToHashSet(StringComparer.Ordinal);
        return new ResolvedBullet
        {
            Bullet = bullet,
            Citations = citations,
            QuoteFound = quoteFound,
            QuoteDependsOnTidyReplacement = wordsWereChecked && missing.Length > 0
                && citations.Any(citation => citation.Check.QuoteUsesTidyReplacement
                    && missing.Any(quote => CheckQuote(transcript, citation.Citation.StartSegment!.Value,
                        citation.Citation.EndSegment!.Value, quote).UsesTidyReplacement)),
            HasUnverifiedOrdinaryQuote = bullet.HasUnpairedQuoteMark || (bullet.HasUncheckedQuotedText
                && (bullet.OrdinaryQuotes.Count == 0
                    || bullet.OrdinaryQuotes.Any(quote => !speech.Any(run => ContainsNormalized(run.Text, quote))))),
            UnverifiedTimes = unverifiedTimes,
            SupportCaveat = ClaimSupport.FindCaveat(bullet, speech, speakerNames),
        };
    }

    private static bool Covers(int first, int last, IEnumerable<TranscriptWindow> shown)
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
    /// Finds the quote with spoken-word boundaries and retains signs and units in numeric amounts.
    /// </summary>
    public static bool ContainsNormalized(string span, string quote) => VerbatimText.Contains(span, quote);

    private static bool IsMonotone(List<ResolvedBullet> bullets)
    {
        var previousEnd = 0;
        foreach (var bullet in bullets)
        {
            foreach (var citation in bullet.Citations)
            {
                if (!citation.Check.CanAnchor)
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
