using System.Globalization;
using System.Text;

namespace Parakeet.Core.Text;

/// <summary>Finds literal transcript text with culture-independent case and canonical equivalence.</summary>
public static class TranscriptSearch
{
    /// <summary>
    /// Finds ordered, non-overlapping matches in the original text. Offsets are UTF-16, with an
    /// exclusive end. Matches span whole text elements, including their accents. The term is
    /// trimmed. Internal whitespace runs compare as one space, and curly apostrophes compare as
    /// straight apostrophes.
    /// </summary>
    public static IEnumerable<(int Start, int End)> Find(string text, string? term)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || string.IsNullOrWhiteSpace(term))
        {
            yield break;
        }

        var needle = Normalize(term.Trim());
        var sourceOffsets = new List<int>(text.Length);
        var haystack = Normalize(text, sourceOffsets);
        sourceOffsets.Add(text.Length);

        var from = 0;
        while (from <= haystack.Length - needle.Length)
        {
            var start = haystack.IndexOf(needle, from, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                yield break;
            }

            var end = start + needle.Length;
            if (sourceOffsets[start] >= 0 && sourceOffsets[end] >= 0)
            {
                yield return (sourceOffsets[start], sourceOffsets[end]);
                from = end;
            }
            else
            {
                from = start + 1;
            }
        }
    }

    /// <summary>Checks whether the text has any match for a nonblank term.</summary>
    public static bool Contains(string text, string? term) => Find(text, term).Any();

    private static string Normalize(string text, List<int>? sourceOffsets = null)
    {
        var normalized = new StringBuilder(text.Length);
        for (var start = 0; start < text.Length;)
        {
            sourceOffsets?.Add(start);
            if (char.IsWhiteSpace(text[start]))
            {
                do
                {
                    start++;
                }
                while (start < text.Length && char.IsWhiteSpace(text[start]));

                normalized.Append(' ');
                continue;
            }

            var length = StringInfo.GetNextTextElementLength(text.AsSpan(start));
            if (length == 1 && text[start] <= '\x7f')
            {
                normalized.Append(text[start]);
            }
            else
            {
                var element = text.Substring(start, length);
                try
                {
                    element = element.Normalize(NormalizationForm.FormD);
                }
                catch (ArgumentException)
                {
                    // Keep invalid UTF-16 literal so it cannot obscure valid neighboring text.
                }

                // OrdinalIgnoreCase covers shared uppercase forms such as both Greek sigmas.
                // Lowercasing also covers shared lowercase forms such as ß and capital ẞ.
                normalized.Append(element.ToLowerInvariant());
            }

            // Mark normalized positions inside a text element as ineligible match boundaries.
            if (sourceOffsets is not null)
            {
                while (sourceOffsets.Count < normalized.Length)
                {
                    sourceOffsets.Add(-1);
                }
            }

            start += length;
        }

        return normalized.Replace('\u2018', '\'').Replace('\u2019', '\'').ToString();
    }
}
