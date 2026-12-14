namespace Parakeet.Core.Answers;

/// <summary>Estimates prompt size before the model's tokenizer is available.</summary>
public static class AnswerPromptSize
{
    /// <summary>
    /// Returns English-character equivalents for initial context sizing and evidence selection.
    /// Latin-1 text keeps its existing allowance. Other Unicode scalars get the space of about
    /// one token so that scripts such as Japanese do not inherit the English density estimate.
    /// The model's tokenizer checks the rendered prompt before generation.
    /// </summary>
    public static int MeasureText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        long size = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            size += rune.Value <= 0xff ? 1 : 4;
        }

        return (int)Math.Min(size, int.MaxValue);
    }
}
