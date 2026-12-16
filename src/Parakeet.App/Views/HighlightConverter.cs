using System.Globalization;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Parakeet.App.ViewModels;
using Parakeet.Core.Text;

namespace Parakeet.App.Views;

/// <summary>
/// Turns a line of transcript, the word being searched for and the word being spoken into the runs
/// a <c>TextBlock</c> draws — each picked out, the rest plain.
/// </summary>
/// <remarks>
/// <para>
/// This is here rather than in the view model on purpose. A highlight is made of
/// <c>Avalonia.Controls.Documents.Run</c>, and building one in a view model would put the toolkit's
/// text types into the layer this application keeps free of them — and into the tests, which then
/// assert on ink rather than on behaviour. The view model says what to mark; this says how a mark
/// is drawn.
/// </para>
/// <para>
/// It binds against <see cref="TextHighlight"/> rather than against separate values because a
/// converter is handed one thing, and because that one thing is what the line raises a change for:
/// a new term or a new word produces a new record, and only the line it happened to produces one at
/// all.
/// </para>
/// <para>
/// <b>The two marks are independent and can overlap</b>, so the converter sweeps the ordered,
/// non-overlapping ranges from <see cref="TranscriptSearch.Find"/> in one linear pass and splits
/// only spans that intersect the spoken word. Where they land on the same word the ground is the
/// spoken one — the search hit is still legible, because weight is what a hit is drawn with here
/// and weight is left alone.
/// </para>
/// <para>
/// <b>The spoken word takes a ground and never a weight</b>, and that is a layout decision rather
/// than a taste. A mark that bolded the word being said would change its width three times a
/// second, re-wrapping the paragraph under the reader while they read it; a ground is drawn behind
/// the same glyphs at the same places, so nothing moves. The search hit may be bold because a hit
/// stands still.
/// </para>
/// <para>
/// <see cref="Hit"/> and <see cref="Spoken"/> are set from the theme in XAML rather than written
/// here as colours. A hex literal in a converter is the same palette drift this design's token
/// sheet exists to prevent, and it would be a second place to change taro.
/// </para>
/// </remarks>
public sealed class HighlightConverter : IValueConverter
{
    /// <summary>The ground behind a hit. Taro, because searching a transcript is a v2 surface.</summary>
    public IBrush? Hit { get; set; }

    /// <summary>
    /// The ground behind the word being said. The token sheet's pastel yellow, which is pinned to
    /// this one job and admitted nowhere else in the system.
    /// </summary>
    public IBrush? Spoken { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not TextHighlight highlight)
        {
            return null;
        }

        var inlines = new InlineCollection();
        var text = highlight.Text;
        var term = highlight.Term;

        var spokenStart = highlight.SpokenStart;
        var hasSpoken = highlight.SpokenLength > 0
            && spokenStart >= 0
            && highlight.SpokenLength <= text.Length - spokenStart;
        var spokenEnd = hasSpoken ? spokenStart + highlight.SpokenLength : 0;

        var hasTerm = !string.IsNullOrWhiteSpace(term);

        if (!hasTerm && !hasSpoken)
        {
            // The common line, and most of a transcript is common lines: one run, no scan.
            inlines.Add(new Run(text));
            return inlines;
        }

        if (text.Length == 0)
        {
            return inlines;
        }

        // TranscriptSearch.Find yields ordered, non-overlapping UTF-16 ranges into the original
        // text, so one forward pass emits every gap and hit without materialising cuts or
        // rescanning prior matches.
        var cursor = 0;

        if (hasTerm)
        {
            var hitStart = -1;
            var hitEnd = -1;

            foreach (var (rawStart, rawEnd) in TranscriptSearch.Find(text, term))
            {
                var floor = hitStart >= 0 ? hitEnd : cursor;
                var start = Math.Max(rawStart, floor);
                var end = Math.Min(rawEnd, text.Length);

                if (end <= start)
                {
                    continue;
                }

                if (hitStart < 0)
                {
                    hitStart = start;
                    hitEnd = end;
                }
                else if (start == hitEnd)
                {
                    // Adjacent hits carry identical styling; coalesce them before splitting against
                    // the spoken word so no extra Run splits glyph shaping between touching hits.
                    hitEnd = end;
                }
                else
                {
                    EmitHitRange(inlines, text, ref cursor, hitStart, hitEnd, hasSpoken, spokenStart, spokenEnd);
                    hitStart = start;
                    hitEnd = end;
                }
            }

            if (hitStart >= 0)
            {
                EmitHitRange(inlines, text, ref cursor, hitStart, hitEnd, hasSpoken, spokenStart, spokenEnd);
            }
        }

        if (cursor < text.Length)
        {
            AppendSpan(inlines, text, cursor, text.Length, isHit: false, hasSpoken, spokenStart, spokenEnd);
        }

        return inlines;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("A highlight is drawn, not read back.");

    private void EmitHitRange(
        InlineCollection inlines,
        string text,
        ref int cursor,
        int hitStart,
        int hitEnd,
        bool hasSpoken,
        int spokenStart,
        int spokenEnd)
    {
        if (hitStart > cursor)
        {
            AppendSpan(inlines, text, cursor, hitStart, isHit: false, hasSpoken, spokenStart, spokenEnd);
        }

        AppendSpan(inlines, text, hitStart, hitEnd, isHit: true, hasSpoken, spokenStart, spokenEnd);
        cursor = hitEnd;
    }

    private void AppendSpan(
        InlineCollection inlines,
        string text,
        int start,
        int end,
        bool isHit,
        bool hasSpoken,
        int spokenStart,
        int spokenEnd)
    {
        if (!hasSpoken || end <= spokenStart || start >= spokenEnd)
        {
            inlines.Add(CreateRun(text, start, end, isHit, isSpoken: false));
            return;
        }

        if (start < spokenStart)
        {
            inlines.Add(CreateRun(text, start, spokenStart, isHit, isSpoken: false));
        }

        var overlapStart = Math.Max(start, spokenStart);
        var overlapEnd = Math.Min(end, spokenEnd);
        inlines.Add(CreateRun(text, overlapStart, overlapEnd, isHit, isSpoken: true));

        if (end > spokenEnd)
        {
            inlines.Add(CreateRun(text, spokenEnd, end, isHit, isSpoken: false));
        }
    }

    private Run CreateRun(string text, int start, int end, bool isHit, bool isSpoken)
    {
        // The text's own casing, accents, whitespace and apostrophes, never the term's: the
        // transcript is what was said, and a search for "tokon" must not rewrite "Tokon" on the
        // page to match what was typed.
        var run = new Run(text[start..end]);

        if (isSpoken || isHit)
        {
            run.Background = isSpoken ? Spoken : Hit;
        }

        if (isHit)
        {
            // Set only where it is wanted. A weight written onto every run — Normal included —
            // would override what the paragraph inherits from the control above it, so a line
            // drawn in a heavier face anywhere would silently come back Normal the moment it
            // was searched.
            run.FontWeight = FontWeight.Bold;
        }

        return run;
    }
}
