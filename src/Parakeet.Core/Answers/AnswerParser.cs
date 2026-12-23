using System.Text;

namespace Parakeet.Core.Answers;

/// <summary>
/// Parses a model's raw output into an <see cref="AnswerDocument"/>. The shape it reads is the
/// one the citation grammar produces — labelled bullets, bracketed segment ids, an optional
/// <c>«…»</c> verbatim quote, <c>NOT_IN_TRANSCRIPT</c> as the whole-answer abstention — but it
/// does not assume the grammar was enforced: the post-hoc path (prompt, parse, resolve) was
/// FullCite's best-scoring configuration, and this parser is what makes it possible here.
/// </summary>
/// <remarks>
/// Tolerant of text, strict about citations. A line that is not a bullet still becomes one,
/// uncited, because dropping model output silently would hide exactly the behaviour the
/// validator exists to catch. A bracket group is taken as a citation group only when everything
/// inside it parses as ids or the <c>?</c> marker; <c>[laughs]</c> stays in the text, inert —
/// only structured citations ever render as anything clickable, so a bracket left in prose can
/// never impersonate one.
/// </remarks>
public static class AnswerParser
{
    /// <summary>The whole-answer abstention sentinel, exactly as the grammar spells it.</summary>
    public const string AbstainSentinel = "NOT_IN_TRANSCRIPT";

    /// <param name="modelOutput">The engine's stream, concatenated.</param>
    /// <param name="allowLead">
    /// Take prose ahead of the first bullet as <see cref="AnswerDocument.Lead"/> rather than as
    /// a claim among the others. On wherever the prompt asked for an opening sentence, which
    /// since 2026-08-25 is both answer modes; off leaves stray prose rendering as the uncited
    /// claim it is. The lead goes through the citation machinery either way — what this switches
    /// is only whether the shape was asked for.
    /// </param>
    public static AnswerDocument Parse(string modelOutput, bool allowLead = false) =>
        Parse(modelOutput, allowLead, preserveQuoteMarks: false);

    internal static AnswerDocument Parse(string modelOutput, bool allowLead, bool preserveQuoteMarks, bool strictNotes = false)
    {
        ArgumentNullException.ThrowIfNull(modelOutput);

        // A template that forces its think block open leaves a literal `<think>` at the front
        // of the stream under `--reasoning-format none` (measured 2026-08-16); unstripped it
        // would parse as a junk bullet and defeat the abstain match. Only the leading tag: a
        // tag deeper in the text is model output the validator should get to see.
        var output = modelOutput.TrimStart();
        if (output.StartsWith("<think>", StringComparison.Ordinal))
        {
            output = output["<think>".Length..].TrimStart();
        }

        var bullets = new List<AnswerBullet>();
        AnswerBullet? lead = null;
        var abstained = false;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var marked = TryStripBulletMarker(line, out var body);
            var isLead = allowLead && lead is null && bullets.Count == 0 && !marked;
            var bullet = ParseBullet(body, allowLabel: !isLead, preserveQuoteMarks);
            if (bullet is null)
            {
                if (strictNotes)
                {
                    throw new SummaryNoteValidationException("A summary pass returned a line without claim text.");
                }

                continue;
            }

            // The sentinel is judged on the parsed bullet, not the raw line, so the dressing a
            // post-hoc model puts on it — a marker, emphasis, punctuation, an admitted-uncited
            // [?] — comes off through the same machinery that takes it off everything else.
            // "**NOT_IN_TRANSCRIPT**." defeated the raw-line check: the period blocked the
            // asterisk trim, and the raw token rendered as the answer's framing sentence
            // (found 2026-08-30).
            if (IsSentinelBullet(bullet))
            {
                abstained = true;
                continue;
            }

            // The lead is the prose before the claims begin, and only there: once a bullet has
            // been seen, a later unmarked line is a claim the model forgot to mark, not a second
            // framing sentence. Only the first such line is taken — a model that writes three
            // paragraphs of preamble has written claims, and they are marked as claims.
            if (isLead)
            {
                lead = bullet;
                continue;
            }

            bullets.Add(bullet);
        }

        if (strictNotes && abstained && (bullets.Count > 0 || lead is not null))
        {
            throw new SummaryNoteValidationException("A summary pass returned an abstention alongside claims.");
        }

        // A sentinel beside claims is a contradiction no renderer should repeat: the claims are
        // the checkable half, so they stand and the abstention is dropped rather than the two
        // rendering together as "the recording doesn't answer that" above a list of answers.
        return new AnswerDocument
        {
            Bullets = bullets,
            Lead = lead,
            Abstained = abstained && bullets.Count == 0 && lead is null,
        };
    }

    /// <summary>
    /// The sentinel as a whole bullet, tolerating the dressing a post-hoc model puts on it — a
    /// bullet marker, bold or italic marks, terminal punctuation, an admitted-uncited <c>[?]</c> —
    /// because rendering the raw internal token as a claim is worse than reading it generously.
    /// The marks come off until none are left: bold and a period stack, and a single-pass trim
    /// stops at whichever is outermost. A sentinel <em>inside</em> prose stays inert, and one
    /// beside a real citation stands as the bullet it claims to be — the citation is the
    /// checkable half, and the validator gets to see it.
    /// </summary>
    private static bool IsSentinelBullet(AnswerBullet bullet)
    {
        if (bullet.Label is not null
            || bullet.Quote is not null
            || !bullet.Citations.All(c => c.IsUncitedMarker))
        {
            return false;
        }

        var candidate = bullet.Text;
        string before;
        do
        {
            before = candidate;
            candidate = candidate.Trim('*', '_').TrimEnd('.', '!').Trim();
        }
        while (candidate != before);

        return candidate == AbstainSentinel;
    }

    /// <summary>
    /// Strips the list marker a claim line wears, recognising the shapes an ungrammared model
    /// actually writes — <c>- </c>, <c>* </c>, <c>• </c>, <c>– </c>, <c>1. </c>, <c>1) </c> —
    /// because the lead/claim split keys on the marker: a numbered list whose marker went
    /// unrecognised had its first claim promoted to the framing sentence, and every later claim
    /// rendered with its number still on (found 2026-08-30).
    /// </summary>
    private static bool TryStripBulletMarker(string line, out string body)
    {
        if (line is "-" or "*")
        {
            body = string.Empty;
            return true;
        }

        if (line.Length >= 2 && line[1] == ' ' && line[0] is '-' or '*' or '•' or '–')
        {
            body = line[2..].TrimStart();
            return true;
        }

        // Two digits at most: the grammar caps a list at eight, and "2024. " opening a framing
        // sentence is a year, not the two-thousand-and-twenty-fourth claim.
        var digits = 0;
        while (digits < line.Length && digits < 2 && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }

        if (digits > 0
            && digits + 1 < line.Length
            && line[digits] is '.' or ')'
            && line[digits + 1] == ' ')
        {
            body = line[(digits + 2)..].TrimStart();
            return true;
        }

        body = line;
        return false;
    }

    private static AnswerBullet? ParseBullet(string body, bool allowLabel, bool preserveQuoteMarks)
    {
        var (text, citations) = ExtractCitations(body);
        var spans = FindQuoteSpans(text).ToArray();
        var verbatim = spans.Where(span => span.Verbatim)
            .Select(span => text[(span.Start + 1)..span.End].Trim()).ToArray();
        var quote = verbatim.FirstOrDefault();
        var ordinary = spans.Where(span => !span.Verbatim)
            .Select(span => text[(span.Start + 1)..span.End].Trim()).ToArray();
        var remaining = preserveQuoteMarks ? text : text.Replace('«', '“').Replace('»', '”');
        var hasUnpaired = HasUnpairedQuoteMark(text, spans);
        var (finalText, label) = allowLabel ? ExtractLabel(remaining, spans) : (remaining, null);

        if (quote is null && (string.IsNullOrWhiteSpace(finalText)
            || (label is null && citations.Count > 0 && !finalText.Any(char.IsLetterOrDigit))))
        {
            return null;
        }

        return new AnswerBullet
        {
            Label = label,
            Text = finalText,
            Quote = quote,
            AdditionalQuotes = verbatim.Skip(1).ToArray(),
            OrdinaryQuotes = ordinary,
            HasUnpairedQuoteMark = hasUnpaired,
            HasUncheckedQuotedText = hasUnpaired || ordinary.Length > 0,
            Citations = citations,
        };
    }

    /// <summary>
    /// Marks the hole a lifted citation leaves in the text, for <see cref="Collapse"/> to close.
    /// The repair used to run everywhere and ate the model's own spacing — "as .csv" rendered
    /// "as.csv" (found 2026-08-30) — so the hole is marked where it is made, and closed only
    /// there.
    /// </summary>
    private const char CitationHole = '\0';

    private static (string Text, IReadOnlyList<Citation> Citations) ExtractCitations(string body)
    {
        var citations = new List<Citation>();
        var text = new StringBuilder(body.Length);
        var i = 0;
        var quotes = FindQuoteSpans(body).ToArray();

        while (i < body.Length)
        {
            var open = body.IndexOf('[', i);
            if (open < 0)
            {
                text.Append(body, i, body.Length - i);
                break;
            }

            var quoted = quotes.FirstOrDefault(span => span.Start < open && span.End > open);
            if (quoted.End > open)
            {
                text.Append(body, i, quoted.End + 1 - i);
                i = quoted.End + 1;
                continue;
            }

            var close = body.IndexOf(']', open + 1);
            if (close < 0)
            {
                text.Append(body, i, body.Length - i);
                break;
            }

            text.Append(body, i, open - i);
            var inner = body[(open + 1)..close];
            var parts = inner.Split(',');

            if (parts.All(p => Citation.LooksLikeCitation(p) || Citation.LooksLikeMalformedCitation(p)))
            {
                foreach (var part in parts)
                {
                    citations.Add(Citation.Parse(part));
                }

                text.Append(CitationHole);
            }
            else
            {
                text.Append(body, open, close - open + 1);
            }

            i = close + 1;
        }

        return (Collapse(text.ToString()), citations);
    }

    private static (string Text, string? Label) ExtractLabel(string text, QuoteSpan[] quotes)
    {
        // The grammar's label: up to forty characters before ": ", with brackets and colons
        // excluded by construction. The quote is transcript speech and says what it likes —
        // «wait: no» opening a bullet had its own colon read as the label separator, splitting
        // the quote across the label chip and the claim (found 2026-08-30) — so the search stops
        // where the quote starts.
        var separator = text.IndexOf(": ", StringComparison.Ordinal);
        if (separator is <= 0 or > 40
            || quotes.Any(quote => separator >= quote.Start && (quote.Verbatim || separator <= quote.End)))
        {
            return (text, null);
        }

        var candidate = text[..separator];
        if (candidate.Contains('[', StringComparison.Ordinal) || candidate.Contains(']', StringComparison.Ordinal))
        {
            return (text, null);
        }

        return (text[(separator + 2)..].Trim(), candidate.Trim());
    }

    internal readonly record struct QuoteSpan(int Start, int End, bool Verbatim);

    internal static IEnumerable<QuoteSpan> FindQuoteSpans(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var opening = text[i];
            var closing = opening switch
            {
                '«' => '»',
                '“' => '”',
                '„' => '“',
                '‟' => '”',
                '「' => '」',
                '『' => '』',
                '｢' => '｣',
                '〝' => '〞',
                '‘' => '’',
                '"' or '\'' or '＂' => opening,
                _ => '\0',
            };
            if (closing == '\0' || (opening is '"' or '\'' or '‘' && HasWordBefore(text, i)))
            {
                continue;
            }

            for (var end = i + 1; end < text.Length; end++)
            {
                if (opening == '«' && text[end] == '«')
                {
                    break;
                }

                if (text[end] != closing && !(opening == '〝' && text[end] == '〟'))
                {
                    continue;
                }

                if (opening is '\'' or '‘' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1]))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(text[(i + 1)..end]))
                {
                    yield return new QuoteSpan(i, end, opening == '«');
                    i = end;
                }

                break;
            }
        }
    }

    private static bool HasWordBefore(string text, int index) =>
        index > 0 && char.IsLetterOrDigit(text[index - 1]);

    private static bool HasUnpairedQuoteMark(string text, QuoteSpan[] spans)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (spans.Any(span => i >= span.Start && i <= span.End))
            {
                continue;
            }

            if (text[i] is '«' or '»' or '“' or '”' or '„' or '‟' or '＂'
                or '「' or '」' or '『' or '』' or '｢' or '｣' or '〝' or '〞' or '〟'
                || (text[i] == '"' && (i == 0 || !char.IsDigit(text[i - 1]))))
            {
                return true;
            }
        }

        return false;
    }

    private static string Collapse(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        var pendingHole = false;
        var quotes = FindQuoteSpans(text).ToDictionary(quote => quote.Start, quote => quote.End);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == CitationHole)
            {
                // Only the marker: the space in front of a lifted citation is real whitespace
                // and sets pendingSpace itself, while a citation sitting flush in the sentence —
                // "worked[S1]!" — left no space to repair, and treating the hole as one wrote a
                // space the model never produced (found 2026-08-30).
                pendingHole = true;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                // A lifted citation can leave a space before a stop or comma. Close that
                // gap while retaining authored spaces and French spacing before ASCII ; : ! ?.
                if (!pendingHole || !ClosesCitationGap(ch))
                {
                    builder.Append(' ');
                }

                pendingSpace = false;
            }

            // A citation removed from between a comma and a full stop — "…on the PS2, [S1]." —
            // leaves ",.", which is our own damage and is not punctuation in any of them. A
            // separated citation list — "…refunds, [S1], [S2], [S3]." — leaves a run of commas
            // by the same mechanism. Punctuation the model stacked itself is left as written.
            if (pendingHole && builder.Length > 0 && IsCitationSeparator(builder[^1]))
            {
                if (IsCitationSentenceEnd(ch))
                {
                    builder.Length--;
                }
                else if (IsCitationSeparator(ch))
                {
                    continue;
                }
            }

            if (quotes.TryGetValue(i, out var end))
            {
                builder.Append(text, i, end - i + 1);
                i = end;
            }
            else
            {
                builder.Append(ch);
            }

            pendingHole = false;
        }

        // And a citation that ended the sentence leaves the comma before it dangling — but only
        // a citation does; a bullet the model itself ended on a comma keeps it.
        var collapsed = builder.ToString().TrimEnd(' ');
        return pendingHole ? collapsed.TrimEnd(' ', ',', ';', '、', '，', '；') : collapsed;
    }

    private static bool ClosesCitationGap(char ch) =>
        IsCitationSentenceEnd(ch)
        || ch is ',' or '、' or '，' or '；' or '：' or '」' or '』' or '）' or '】' or '〉' or '》' or '〕' or '］' or '｝';

    private static bool IsCitationSentenceEnd(char ch) => ch is '.' or '。' or '．' or '！' or '？';

    private static bool IsCitationSeparator(char ch) => ch is ',' or ';' or '、' or '，' or '；';
}
