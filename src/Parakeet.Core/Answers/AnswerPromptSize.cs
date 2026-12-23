using System.Globalization;
using System.Text;

namespace Parakeet.Core.Answers;

/// <summary>Estimates prompt size before the model's tokenizer is available.</summary>
public static class AnswerPromptSize
{
    /// <summary>
    /// Returns English-character equivalents for initial context sizing, evidence selection
    /// and summary notes. Script weights estimate typical text density. Capital and titlecase
    /// Greek and Cyrillic letters keep the heavier allowance because uppercase runs tokenize
    /// more densely in the reference model.
    /// The model's tokenizer checks the rendered prompt before generation.
    /// </summary>
    public static int MeasureText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        long size = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            size += rune.Value switch
            {
                <= 0x00FF => 1,
                >= 0x0370 and <= 0x052F or >= 0x1F00 and <= 0x1FFF
                    when Rune.GetUnicodeCategory(rune) is UnicodeCategory.LowercaseLetter
                        or UnicodeCategory.OtherLetter or UnicodeCategory.ModifierLetter => 2,
                >= 0x0590 and <= 0x05FF when Rune.IsLetter(rune) => 3,
                >= 0x0600 and <= 0x06FF when Rune.IsLetter(rune) => 2,
                _ => 4,
            };
        }

        return (int)Math.Min(size, int.MaxValue);
    }
}
