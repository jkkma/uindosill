using System.Text;

namespace Parakeet.Core.Retrieval;

/// <summary>
/// Culture-invariant words for retrieval and citation checks. Han, kana and Hangul use character
/// boundaries because a space need not separate a cited phrase from the rest of its sentence.
/// Punctuation separates tokens, so <c>year-over-year</c> matches <c>year over year</c>.
/// </summary>
/// <remarks>
/// Deliberately not <c>Text.TranscriptNormalizer</c>: that class defines how word error rates
/// were scored, keeps mid-word apostrophes, rewrites number words and drops fillers — rules that
/// exist to compare a model against a human transcript, not to find a window. Unstemmed on
/// purpose: the register's decision 3 wants stemming's contribution to recall to be a measurement
/// rather than an assumption, so the first index is built without it. Lower-casing is invariant
/// so the machine's locale can never change what retrieval finds.
/// </remarks>
public static class SearchTokenizer
{
    public static IReadOnlyList<string> Tokenize(string text) => Tokenize(text, TokenKind.Normalized);

    // Index adjacent characters as well as single ones. A multi-character query asks for the
    // adjacent pairs, so one shared kanji or particle cannot anchor it in an unrelated passage.
    internal static IReadOnlyList<string> IndexTerms(string text) => Tokenize(text, TokenKind.Index);

    internal static IReadOnlyList<string> QueryTerms(string text) => Tokenize(text, TokenKind.Query);

    private static IReadOnlyList<string> Tokenize(string text, TokenKind kind)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Composed first: in NFD, "señor" is n + a combining tilde, and a combining mark is not
        // a letter to Rune.IsLetterOrDigit — the word would tokenize as two fragments and every
        // accented comparison would silently fail whenever the two sides' forms diverge.
        try
        {
            if (!text.IsNormalized(NormalizationForm.FormC))
            {
                text = text.Normalize(NormalizationForm.FormC);
            }
        }
        catch (ArgumentException)
        {
            // A lone surrogate — hand-edited JSON can encode one — cannot be normalised;
            // EnumerateRunes below reads it as U+FFFD either way.
        }

        var tokens = new List<string>();
        var current = new StringBuilder();
        Span<char> encoded = stackalloc char[2];
        string? previousCharacter = null;
        var hasPair = false;

        foreach (var rune in text.EnumerateRunes())
        {
            if (IsEastAsianLetter(rune))
            {
                FlushWord();
                var character = rune.ToString();
                if (kind != TokenKind.Query)
                {
                    tokens.Add(character);
                }

                if (kind != TokenKind.Normalized && previousCharacter is not null)
                {
                    tokens.Add(previousCharacter + character);
                    hasPair = true;
                }

                previousCharacter = character;
                continue;
            }

            FlushCharacters();
            if (Rune.IsLetterOrDigit(rune))
            {
                var lowered = Rune.ToLowerInvariant(rune);
                var length = lowered.EncodeToUtf16(encoded);
                current.Append(encoded[..length]);
            }
            else
            {
                FlushWord();
            }
        }

        FlushWord();
        FlushCharacters();
        return tokens;

        void FlushWord()
        {
            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        void FlushCharacters()
        {
            if (kind == TokenKind.Query && previousCharacter is not null && !hasPair)
            {
                tokens.Add(previousCharacter);
            }

            previousCharacter = null;
            hasPair = false;
        }
    }

    private static bool IsEastAsianLetter(Rune rune) =>
        Rune.IsLetter(rune) && rune.Value is
            >= 0x1100 and <= 0x11FF       // Hangul jamo
            or >= 0x3040 and <= 0x30FF    // Hiragana and katakana
            or >= 0x3130 and <= 0x318F    // Hangul compatibility jamo
            or >= 0x31F0 and <= 0x31FF    // Katakana phonetic extensions
            or >= 0x3400 and <= 0x4DBF    // CJK extension A
            or >= 0x4E00 and <= 0x9FFF    // CJK unified ideographs
            or >= 0xA960 and <= 0xA97F    // Hangul jamo extended A
            or >= 0xAC00 and <= 0xD7FF    // Hangul syllables and extended jamo B
            or >= 0xF900 and <= 0xFAFF    // CJK compatibility ideographs
            or >= 0xFF66 and <= 0xFF9F    // Half-width katakana
            or >= 0x1AFF0 and <= 0x1B16F  // Supplementary kana
            or >= 0x20000 and <= 0x2FA1F  // Supplementary CJK extensions and compatibility
            or >= 0x30000 and <= 0x3347F; // Tertiary CJK extensions

    /// <summary>
    /// Tokens joined by single spaces: the normalised form the quote-substring check compares in.
    /// <c>«Wir haben's gesehen!»</c> and <c>wir haben s gesehen</c> normalise identically.
    /// </summary>
    public static string Normalize(string text) => string.Join(' ', Tokenize(text));

    /// <summary>Finds a contiguous run of normalized tokens without matching partial words.</summary>
    public static bool ContainsNormalized(string span, string quote)
    {
        ArgumentNullException.ThrowIfNull(span);
        ArgumentNullException.ThrowIfNull(quote);

        var normalizedQuote = Normalize(quote);
        return normalizedQuote.Length > 0 &&
            (" " + Normalize(span) + " ").Contains(" " + normalizedQuote + " ", StringComparison.Ordinal);
    }

    private enum TokenKind { Normalized, Index, Query }
}
