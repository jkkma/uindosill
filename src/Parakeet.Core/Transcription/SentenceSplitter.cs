namespace Parakeet.Core.Transcription;

/// <summary>
/// Cuts a transcript segment into one segment per sentence, where its word timings allow.
/// </summary>
/// <remarks>
/// <para>
/// Long recognition segments can contain several sentences. This view splits them using the
/// measured word timings and keeps the source segments available for citations.
/// </para>
/// <para>
/// <b>Every time on a piece is a time the engine reported.</b> A piece starts at its first word and
/// ends at its last, except that the first piece keeps the segment's start and the last keeps the
/// segment's end, so the pieces together span exactly what the segment did — the rule
/// <c>SpeakerAssignment</c> uses when it cuts a segment where the speaker changes, and the rule the
/// Ask tab holds itself to: the window never writes a timestamp of its own. A segment with no word
/// timings cannot be timed apart and is left whole, which is every translated segment; so is a
/// segment whose words, joined by single spaces, do not reproduce its text, because cutting text at
/// a guessed position is the silent failure this pipeline refuses everywhere else.
/// </para>
/// <para>
/// <b>What ends a sentence.</b> A word whose last character — after any closing quote or bracket —
/// is <c>.</c>, <c>!</c>, <c>?</c> or an ellipsis, when the word after it opens with an upper-case
/// letter, a digit or an uncased letter, after opening quotes or brackets. The second half
/// keeps <c>bzw. die</c> together. Question and exclamation marks and script-specific terminal
/// punctuation can also end a sentence before a lowercase word.
/// Three shapes are refused outright because their stop is not a sentence's: a single letter
/// (<c>z. B.</c>, <c>u. a.</c>), digits alone (the ordinal in <c>am 3. Oktober</c>, at the cost of
/// <c>seit 1990. Dann</c>) and a word with a stop inside it (<c>z.B.</c>, <c>d.h.</c>, <c>e.g.</c>).
/// An abbreviation before a capital or digit, such as <c>Dr. Müller</c> or <c>Nr. 5</c>,
/// can satisfy the sentence-ending heuristic and produce an extra line break.
/// </para>
/// <para>
/// Splitting never merges — it only ever makes segments smaller — and joining the pieces' texts with
/// single spaces gives the segment's text back. A segment nothing cuts comes back as itself, the
/// same object, so a caller can tell "left whole" from "cut into one".
/// </para>
/// </remarks>
public static class SentenceSplitter
{
    /// <summary>Every segment's pieces, in order.</summary>
    public static IReadOnlyList<TranscriptSegment> Split(IEnumerable<TranscriptSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var result = new List<TranscriptSegment>();
        foreach (var segment in segments)
        {
            result.AddRange(Split(segment));
        }

        return result;
    }

    /// <summary>
    /// One segment per sentence <paramref name="segment"/>'s words spell out, or the segment itself
    /// when they spell none apart — no words, words that do not reproduce the text, or one sentence.
    /// </summary>
    public static IReadOnlyList<TranscriptSegment> Split(TranscriptSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        var words = segment.Words;
        if (words.Count < 2 || !segment.WordsReproduceText())
        {
            return [segment];
        }

        var pieces = new List<TranscriptSegment>();
        var runStart = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var last = i == words.Count - 1;
            if (!last && !EndsSentence(words[i].Text, words[i + 1].Text))
            {
                continue;
            }

            if (last && runStart == 0)
            {
                // Nothing cut: one sentence, or none the rule could see. The segment, not a copy.
                return [segment];
            }

            var run = new List<TranscriptWord>(i + 1 - runStart);
            for (var j = runStart; j <= i; j++)
            {
                run.Add(words[j]);
            }

            pieces.Add(segment with
            {
                Start = runStart == 0 ? segment.Start : run[0].Start,
                End = last ? segment.End : run[^1].End,
                Text = string.Join(' ', run.Select(w => w.Text.Trim())),
                Words = run,
            });

            runStart = i + 1;
        }

        return pieces;
    }

    /// <summary>
    /// Whether <paramref name="word"/> closes a sentence that <paramref name="nextWord"/> does not
    /// continue. The rule in the class remarks, exposed so it can be held to its examples.
    /// </summary>
    internal static bool EndsSentence(string word, string nextWord)
    {
        ArgumentNullException.ThrowIfNull(word);
        ArgumentNullException.ThrowIfNull(nextWord);

        var token = word.AsSpan().Trim();

        // Judge `done."` and `fertig.«` by the mark in front of the quote.
        while (token.Length > 0 && IsClosing(token[^1]))
        {
            token = token[..^1];
        }

        if (token.Length == 0 || !IsTerminal(token[^1]))
        {
            return false;
        }

        var next = nextWord.AsSpan().Trim();
        while (next.Length > 0 && IsOpening(next[0]))
        {
            next = next[1..];
        }

        // The word without its marks: "aussieht." is "aussieht", "Naja..." is "Naja".
        var core = token;
        while (core.Length > 0 && IsTerminal(core[^1]))
        {
            core = core[..^1];
        }

        var letters = 0;
        var digits = 0;
        var stopInside = false;
        foreach (var ch in core)
        {
            if (char.IsLetter(ch))
            {
                letters++;
            }
            else if (char.IsDigit(ch))
            {
                digits++;
            }
            else if (ch == '.')
            {
                stopInside = true;
            }
        }

        // Full stops specific to these scripts and question/exclamation marks do not
        // depend on capitalization. Their preceding token can be a single character.
        if (token[^1] is not ('.' or '…'))
        {
            return letters + digits > 0 && next.Length > 0 && char.IsLetterOrDigit(next[0]);
        }

        // Marks alone end nothing; a single letter is an abbreviation; digits alone are an ordinal;
        // a stop inside the word is a z.B. — each refused rather than guessed at.
        if (letters == 0 || (letters == 1 && digits == 0) || stopInside)
        {
            return false;
        }

        // Uppercase starts a sentence in cased scripts. Uncased letters cannot
        // satisfy that heuristic, so accept their unambiguous terminal punctuation.
        return next.Length > 0 && (char.IsUpper(next[0]) || char.IsDigit(next[0])
            || char.IsLetter(next[0]) && !char.IsLower(next[0]));
    }

    private static bool IsTerminal(char ch) =>
        ch is '.' or '!' or '?' or '…' or '。' or '！' or '？' or '؟' or '۔' or '።' or '।' or '॥';

    private static bool IsClosing(char ch) => ch is '"' or '\'' or '”' or '’' or '»' or '«' or ')' or ']' or '）' or '」' or '』' or '】';

    private static bool IsOpening(char ch) => ch is '"' or '\'' or '“' or '‘' or '„' or '«' or '»' or '(' or '[' or '（' or '¿' or '¡' or '「' or '『' or '【';
}
