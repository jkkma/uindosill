using System.Text;
using System.Text.RegularExpressions;
using Parakeet.Core.Retrieval;

namespace Parakeet.Core.Answers;

/// <summary>Compares spoken text while retaining the signs, units and punctuation in amounts.</summary>
internal static partial class VerbatimText
{
    [GeneratedRegex(@"(?:[+\-−]\s*(?:\p{Sc}\s*)?|\p{Sc}\s*(?:[+\-−]\s*)?|(?<![\p{L}\p{M}\p{Nd}]))\p{Nd}+(?:[.,:/\u00A0\u202F]\p{Nd}+)*(?:\s*[%％٪‰‱\p{Sc}]|[\p{L}\p{M}]+)?",
        RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}:])\p{Nd}+:\p{Nd}{2}(?::\p{Nd}{2})?(?:\.\p{Nd}+)?(?:\s*[ap]\.?m\b\.?)?(?![\p{Nd}:])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    internal static partial Regex Clock();

    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = new StringBuilder();
        var offset = 0;
        foreach (Match amount in Amount().Matches(text))
        {
            normalized.Append(SearchTokenizer.Normalize(text[offset..amount.Index])).Append(' ');
            foreach (var ch in amount.Value)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    normalized.Append(ch switch
                    {
                        '−' => '-',
                        '％' => '%',
                        _ => char.ToLowerInvariant(ch),
                    });
                }
            }

            normalized.Append(' ');
            offset = amount.Index + amount.Length;
        }

        normalized.Append(SearchTokenizer.Normalize(text[offset..]));
        return string.Join(' ', normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool Contains(string span, string quote)
    {
        var source = Normalize(span);
        var quoted = Normalize(quote);
        return quoted.Length > 0 && (" " + source + " ").Contains(" " + quoted + " ", StringComparison.Ordinal);
    }
}
