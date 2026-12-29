using System.Text;
using System.Text.RegularExpressions;
using Parakeet.Core.Retrieval;

namespace Parakeet.Core.Answers;

/// <summary>Compares spoken text while retaining the signs, units and punctuation in amounts.</summary>
internal static partial class VerbatimText
{
    [GeneratedRegex(@"(?:[+\-−]\s*(?:\p{Sc}\s*)?|\p{Sc}\s*(?:[+\-−]\s*)?|(?<![\p{L}\p{M}\p{Nd}])|(?<=[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]))\p{Nd}+(?:[.,:/\u00A0\u202F]\p{Nd}+)*(?:\s*[%٪‰‱\p{Sc}]|[\p{L}\p{M}]+)?",
        RegexOptions.CultureInvariant)]
    internal static partial Regex Amount();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}:：])(?:"
        + @"(?<h>\p{Nd}+)[：:](?<m>\p{Nd}{2})(?:[：:](?<s>\p{Nd}{2}))?(?:[.．](?<fraction>\p{Nd}+))?"
        + @"(?:\s*(?<meridiem>[ap])(?:[.．]m[.．]?|m)(?=\W|$))?|"
        + @"(?:(?<hours>\p{Nd}+)\s*h(?:r|our)?s?\s*,?\s*(?:and\s+)?)?"
        + @"(?<minutes>\p{Nd}+)\s*m(?:in(?:ute)?s?\.?)?\s*,?\s*(?:and\s+)?"
        + @"(?<seconds>\p{Nd}+)\s*s(?:ec(?:ond)?s?)?)(?![\p{L}\p{Nd}:：])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    internal static partial Regex Clock();

    private static string CanonicalTime(Match match)
    {
        string Digits(string group)
        {
            var value = FoldWidth(match.Groups[group].Value).TrimStart('0');
            return value.Length > 0 ? value : "0";
        }

        if (match.Groups["minutes"].Success)
        {
            return $"{Digits("hours")}h{Digits("minutes")}m{Digits("seconds")}s";
        }

        var hour = Digits("h");
        var minute = Digits("m");
        var seconds = match.Groups["s"].Success ? ":" + Digits("s") : "";
        var fraction = match.Groups["fraction"].Success
            ? "." + FoldWidth(match.Groups["fraction"].Value).TrimEnd('0') : "";
        if (fraction == ".")
        {
            fraction = "";
        }

        var meridiem = match.Groups["meridiem"].Value.ToLowerInvariant();
        if (meridiem.Length > 0 && int.TryParse(hour, out var hourNumber) && hourNumber is >= 1 and <= 12)
        {
            hour = ((hourNumber % 12) + (meridiem == "p" ? 12 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            meridiem = "";
        }

        return $"{hour}:{minute}{seconds}{fraction}{meridiem}";
    }

    internal static bool ContainsTime(string span, Match time)
    {
        var expected = CanonicalTime(time);
        return Clock().Matches(span).Any(candidate => CanonicalTime(candidate) == expected);
    }

    internal static string FoldWidth(string text) => string.Create(text.Length, text, static (target, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            target[i] = ch is >= '！' and <= '～' ? (char)(ch - 0xFEE0) : ch;
        }
    });

    public static string Normalize(string text) => Normalize(text, includeEastAsianSuffix: false);

    private static string Normalize(string text, bool includeEastAsianSuffix)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = FoldWidth(text);
        var normalized = new StringBuilder();
        var offset = 0;
        foreach (Match amount in Amount().Matches(text))
        {
            normalized.Append(SearchTokenizer.Normalize(text[offset..amount.Index])).Append(' ');
            var length = amount.Length;
            if (includeEastAsianSuffix)
            {
                // In digit-free quotes only, let a CJK phrase after an attached numeric
                // counter use normal character boundaries. The strict path keeps complete
                // numeric expressions such as 3万円 together.
                var firstLetter = Array.FindIndex(amount.Value.ToCharArray(), IsQuoteSuffixLetter);
                if (firstLetter >= 0)
                {
                    length = firstLetter;
                }
            }

            foreach (var ch in amount.Value.AsSpan(0, length))
            {
                if (!char.IsWhiteSpace(ch))
                {
                    normalized.Append(ch switch
                    {
                        '−' => '-',
                        _ => char.ToLowerInvariant(ch),
                    });
                }
            }

            normalized.Append(' ');
            offset = amount.Index + length;
        }

        normalized.Append(SearchTokenizer.Normalize(text[offset..]));
        return string.Join(' ', normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool Contains(string span, string quote)
    {
        var quoted = Normalize(quote);
        if (quoted.Length == 0)
        {
            return false;
        }

        var includeEastAsianSuffix = quote.Any(IsQuoteSuffixLetter) && !quote.Any(char.IsDigit);
        var source = Normalize(span, includeEastAsianSuffix);
        return (" " + source + " ").Contains(" " + quoted + " ", StringComparison.Ordinal);
    }

    private static bool IsQuoteSuffixLetter(char ch) => IsEastAsianLetter(ch)
        || ch is >= '\u1100' and <= '\u11ff' or >= '\u3130' and <= '\u318f'
            or >= '\ua960' and <= '\ua97f' or >= '\uac00' and <= '\ud7ff';

    internal static bool IsEastAsianLetter(char ch) =>
        ch is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff';
}
