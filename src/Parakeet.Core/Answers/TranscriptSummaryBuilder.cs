using System.Text;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Answers;

/// <summary>Generated notes and the original source runs their checked citations name.</summary>
public sealed record TranscriptSummaryNote(string Text, IReadOnlyList<TranscriptWindow> Evidence);

/// <summary>
/// Plans bounded passes over every cover window, and carries only checked source ids between
/// summary passes. It checks citation structure, membership and quotes, not the truth of a
/// paraphrase. Notes are generated text and must never replace transcript text in Evidence.
/// </summary>
public static class TranscriptSummaryBuilder
{
    public const int DefaultBudgetChars = 24_000;
    public const int DefaultNoteBudgetChars = 8_000;
    public const int MaximumBatches = 256;
    public const int MaximumReductionRounds = 6;

    /// <summary>
    /// Keeps every supplied cover window intact and in order, exactly once. The budget includes
    /// each rendered id and newline, and accounts for scripts that tokenize more densely.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<TranscriptWindow>> Partition(
        IReadOnlyList<TranscriptWindow> cover, int budgetChars = DefaultBudgetChars)
    {
        ArgumentNullException.ThrowIfNull(cover);
        ArgumentOutOfRangeException.ThrowIfLessThan(budgetChars, 1);
        var batches = new List<IReadOnlyList<TranscriptWindow>>();
        var current = new List<TranscriptWindow>();
        long chars = 0;
        foreach (var window in cover)
        {
            ArgumentNullException.ThrowIfNull(window);
            if (window.FirstSegment < 1 || window.LastSegment < window.FirstSegment)
            {
                throw new ArgumentException("A summary cover window has invalid segment bounds.", nameof(cover));
            }

            var size = (long)AnswerPromptSize.MeasureText(window.Text) + window.CitationId.Length + 4;
            if (size > budgetChars)
            {
                throw new InvalidOperationException(
                    $"Summary source window {window.CitationId} exceeds the estimated prompt budget. " +
                    "It cannot be summarized without splitting that source window.");
            }

            if (current.Count > 0 && chars + size > budgetChars)
            {
                batches.Add(current.ToArray());
                current.Clear();
                chars = 0;
            }

            current.Add(window);
            chars += size;
        }

        if (current.Count > 0)
        {
            batches.Add(current.ToArray());
        }

        if (batches.Count > MaximumBatches)
        {
            throw new InvalidOperationException($"This transcript needs more than {MaximumBatches} summary passes.");
        }

        return batches;
    }

    /// <summary>
    /// Normalizes all claims of a section or reduction result. Every claim must have usable
    /// text and source citations, every id must have been shown to that pass (gaps included),
    /// and explicit verbatim quotes must match an original cited span. A failed result aborts
    /// the summary; dropping a failed section would misrepresent complete source coverage.
    /// </summary>
    /// <param name="raw">The model's intermediate output.</param>
    /// <param name="document">The transcript as shown to the model, including display names.</param>
    /// <param name="shownEvidence">Original source windows shown for this pass.</param>
    /// <param name="budgetChars">The maximum size of the validated note.</param>
    /// <param name="citationTranscript">The same transcript before renaming speakers, if applicable.</param>
    /// <param name="summaryNotesOnly">This pass received prior notes with source labels, rather than raw speech.</param>
    /// <param name="speakerNames">Display names keyed by their original speaker labels.</param>
    public static TranscriptSummaryNote CreateNote(
        string raw,
        TranscriptDocument document,
        IReadOnlyList<TranscriptWindow> shownEvidence,
        int budgetChars = DefaultNoteBudgetChars,
        TranscriptDocument? citationTranscript = null, bool summaryNotesOnly = false,
        IReadOnlyDictionary<string, string>? speakerNames = null)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(shownEvidence);
        ArgumentOutOfRangeException.ThrowIfLessThan(budgetChars, 1);
        if (shownEvidence.Count == 0)
        {
            throw new InvalidOperationException("A summary pass has no source evidence to anchor its notes.");
        }

        var allowed = shownEvidence.OrderBy(w => w.FirstSegment).ThenBy(w => w.LastSegment).ToArray();
        foreach (var window in allowed)
        {
            if (window.FirstSegment < 1 || window.LastSegment < window.FirstSegment
                || window.LastSegment > document.Segments.Count
                || window != TranscriptWindowBuilder.FromRun(document, window.FirstSegment, window.LastSegment))
            {
                throw new ArgumentException("Summary evidence must contain unchanged original transcript windows.", nameof(shownEvidence));
            }
        }

        var answer = AnswerParser.Parse(raw, allowLead: true, preserveQuoteMarks: true, strictNotes: true);
        if (answer.Abstained || answer.IsEmpty)
        {
            throw new SummaryNoteValidationException("A summary pass returned no usable cited notes. The complete summary cannot continue.");
        }

        ValidateReservedMarks(raw);
        var validation = CitationValidator.Validate(answer, citationTranscript ?? document,
            shownEvidence: allowed, summaryNotesOnly: summaryNotesOnly, speakerNames: speakerNames);
        var claims = validation.Lead is { } lead
            ? validation.Bullets.Prepend(lead)
            : validation.Bullets;
        var lines = new List<string>();
        var sources = new List<TranscriptWindow>();
        var seen = new HashSet<(int First, int Last)>();
        foreach (var resolved in claims)
        {
            var claim = resolved.Bullet;
            if (claim.Citations.Count == 0 || claim.Citations.Any(c => c.IsUncitedMarker))
            {
                throw new SummaryNoteValidationException("A summary pass returned an empty or uncited claim. Its notes cannot be used as evidence.");
            }

            if (resolved.HasUnverifiedOrdinaryQuote || resolved.HasUnverifiedTime)
            {
                throw new SummaryNoteValidationException(
                    "A summary pass returned unchecked quotations or times. Use paraphrases or verified quotations in «».");
            }

            if (resolved.QuoteDependsOnTidyReplacement)
            {
                throw new SummaryNoteValidationException("A summary pass quoted wording changed by transcript cleanup. It could not be verified as spoken words.");
            }

            var claimSources = new List<TranscriptWindow>();
            foreach (var citation in resolved.Citations)
            {
                if (!citation.Check.Resolves || !citation.Check.NonEmpty
                    || !citation.Check.WithinDuration || !citation.Check.OrderedTime)
                {
                    throw new SummaryNoteValidationException("A summary pass returned a citation that does not match the original transcript.");
                }

                var first = citation.Citation.StartSegment!.Value;
                var last = citation.Citation.EndSegment!.Value;
                if (citation.FullPassage is not null)
                {
                    // A raw section included this complete window. Keep its real label and
                    // provenance rather than promoting the model's unsupported narrower time.
                    var containing = allowed.First(window => window.FirstSegment <= first && window.LastSegment >= last);
                    first = containing.FirstSegment;
                    last = containing.LastSegment;
                }
                else if (citation.Check.ShownToModel != true || !citation.Check.MatchesEvidenceLabel)
                {
                    throw new SummaryNoteValidationException(
                        $"Summary citation [{citation.Citation.Raw}] includes source segments not shown to this pass as a complete label.");
                }

                var source = TranscriptWindowBuilder.FromRun(document, first, last);
                claimSources.Add(source);
                if (seen.Add((first, last)))
                {
                    sources.Add(source);
                }
            }

            // Narrow unquoted labels could not anchor speech during initial validation.
            // Check this claim against exactly the source windows the note will carry.
            var caveat = resolved.Citations.Any(c => c.FullPassage is not null)
                ? ClaimSupport.FindCaveat(claim, claimSources.SelectMany(source => CitationValidator.SpokenRuns(
                    citationTranscript ?? document, source.FirstSegment, source.LastSegment)).ToArray(), speakerNames)
                : resolved.SupportCaveat;
            if (caveat is not null)
            {
                throw new SummaryNoteValidationException(caveat);
            }

            if (claim.Quote is not null && resolved.QuoteFound != true)
            {
                throw new SummaryNoteValidationException("A summary pass returned a quotation that does not match the original transcript.");
            }

            var line = new StringBuilder("- ");
            if (claim.Label is { } label)
            {
                line.Append(label).Append(": ");
            }

            // Keep the verified guillemets in generated notes so later passes can quote the
            // same words and have them checked again.
            line.Append(claim.Text);

            line.Append(" [").AppendJoin(", ", claimSources.Select(s => s.CitationId).Distinct(StringComparer.Ordinal)).Append(']');
            lines.Add(line.ToString());
        }

        var text = string.Join('\n', lines);
        if (AnswerPromptSize.MeasureText(text) > budgetChars)
        {
            throw new SummaryNoteValidationException(
                $"A summary pass returned more than {budgetChars} weighted characters of notes. Its claims cannot be silently truncated.");
        }

        return new TranscriptSummaryNote(text, sources.ToArray());
    }

    /// <summary>
    /// Checks a final synthesis against only the original source runs referenced by its input
    /// notes. Uncited prose and admitted-uncited markers remain for the UI to mark unverified;
    /// any supplied source citation must resolve, stay inside the shown runs, and support an
    /// explicit verbatim quote in at least one of that claim's cited spans.
    /// </summary>
    public static void ValidateFinalAnswer(
        AnswerDocument answer,
        TranscriptDocument document,
        IReadOnlyList<TranscriptWindow> shownEvidence,
        IReadOnlyDictionary<string, string>? speakerNames = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(shownEvidence);
        var validation = CitationValidator.Validate(answer, document, shownEvidence: shownEvidence,
            summaryNotesOnly: true, speakerNames: speakerNames);
        var claims = validation.Lead is { } lead
            ? validation.Bullets.Prepend(lead)
            : validation.Bullets;
        foreach (var claim in claims)
        {
            if (claim.Citations.Where(c => !c.Citation.IsUncitedMarker).Any(c => !c.Check.CanAnchor))
            {
                throw new InvalidOperationException("The final summary contains a citation that does not resolve to a shown source inside the original recording.");
            }

            if (claim.QuoteFound == false || claim.HasUnverifiedTime)
            {
                throw new InvalidOperationException("The final summary quotes words or times that do not match its cited original transcript spans.");
            }
        }
    }

    /// <summary>
    /// Combines consecutive validated notes up to the synthesis budget. Each input note appears
    /// once; original source runs are deduplicated by bounds without filling gaps between them.
    /// Call again after reducing these groups if their combined output still needs another pass.
    /// </summary>
    public static IReadOnlyList<TranscriptSummaryNote> GroupNotes(
        IReadOnlyList<TranscriptSummaryNote> notes, int budgetChars = DefaultBudgetChars)
    {
        ArgumentNullException.ThrowIfNull(notes);
        ArgumentOutOfRangeException.ThrowIfLessThan(budgetChars, 1);
        var groups = new List<TranscriptSummaryNote>();
        var current = new List<TranscriptSummaryNote>();
        long chars = 0;
        foreach (var note in notes)
        {
            ArgumentNullException.ThrowIfNull(note);
            if (string.IsNullOrWhiteSpace(note.Text) || note.Evidence.Count == 0)
            {
                throw new InvalidOperationException("A summary note is empty or has no checked source references.");
            }

            var size = AnswerPromptSize.MeasureText(note.Text);
            if (size > budgetChars)
            {
                throw new InvalidOperationException("A summary note exceeds the estimated synthesis prompt budget.");
            }

            var separator = current.Count == 0 ? 0 : 2;
            if (current.Count > 0 && chars + separator + size > budgetChars)
            {
                groups.Add(Combine(current));
                current.Clear();
                chars = 0;
                separator = 0;
            }

            current.Add(note);
            chars += separator + size;
        }

        if (current.Count > 0)
        {
            groups.Add(Combine(current));
        }

        if (groups.Count > MaximumBatches)
        {
            throw new InvalidOperationException($"The summary needs more than {MaximumBatches} synthesis passes.");
        }

        return groups;
    }

    /// <summary>Stops stalled or unbounded intermediate reductions before scheduling another round.</summary>
    public static void EnsureReductionProgress(
        IReadOnlyList<TranscriptSummaryNote> previous,
        IReadOnlyList<TranscriptSummaryNote> next,
        int round,
        int maxRounds = MaximumReductionRounds)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentOutOfRangeException.ThrowIfLessThan(round, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRounds, 1);
        if (round > maxRounds)
        {
            throw new InvalidOperationException($"The summary exceeded {maxRounds} intermediate reduction rounds.");
        }

        if (next.Count == 0 || next.Sum(n => (long)AnswerPromptSize.MeasureText(n.Text))
            >= previous.Sum(n => (long)AnswerPromptSize.MeasureText(n.Text)))
        {
            throw new InvalidOperationException("The summary reduction did not shorten its notes. Another pass would not make bounded progress.");
        }
    }

    private static TranscriptSummaryNote Combine(IReadOnlyList<TranscriptSummaryNote> notes) => new(
        string.Join("\n\n", notes.Select(n => n.Text)),
        notes.SelectMany(n => n.Evidence).DistinctBy(w => (w.FirstSegment, w.LastSegment)).ToArray());

    private static void ValidateReservedMarks(string raw)
    {
        foreach (var line in raw.Split('\n'))
        {
            var quotes = AnswerParser.FindQuoteSpans(line).ToArray();
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] is '«' or '»' && !quotes.Any(quote => quote.Start <= i && quote.End >= i))
                {
                    throw new SummaryNoteValidationException("A summary pass returned a malformed verbatim quotation.");
                }
            }

            // The forgiving display parser leaves malformed citation-like brackets as prose.
            // They cannot pass into a later prompt looking like additional checked source ids.
            var start = 0;
            while ((start = line.IndexOf('[', start)) >= 0)
            {
                var quoted = quotes.FirstOrDefault(quote => quote.Start < start && quote.End > start);
                if (quoted.End > start)
                {
                    start = quoted.End + 1;
                    continue;
                }

                var end = line.IndexOf(']', start + 1);
                var inner = end < 0 ? line[(start + 1)..] : line[(start + 1)..end];
                var parts = inner.Split(',');
                if ((parts.Any(LooksLikeReservedCitation) || inner.Contains('['))
                    && (end < 0 || !parts.All(Citation.LooksLikeCitation)))
                {
                    throw new SummaryNoteValidationException("A summary pass returned a malformed source citation.");
                }

                if (end < 0)
                {
                    break;
                }

                start = end + 1;
            }
        }
    }

    private static bool LooksLikeReservedCitation(string inner)
    {
        var text = inner.TrimStart();
        return (text.StartsWith('?') && text != "?") || (text.StartsWith('S')
            && (text.Length == 1 || char.IsDigit(text[1]) || !text.Any(char.IsWhiteSpace)));
    }

}
