using System.Globalization;
using System.Text;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Text;

namespace Parakeet.App.Tests;

public class HighlightConverterTests
{
    private static readonly IBrush HitBrush = new SolidColorBrush(Colors.MediumPurple);
    private static readonly IBrush SpokenBrush = new SolidColorBrush(Colors.Khaki);

    private static HighlightConverter CreateConverter(IBrush? hit = null, IBrush? spoken = null) =>
        new()
        {
            Hit = hit ?? HitBrush,
            Spoken = spoken ?? SpokenBrush,
        };

    private static List<Run> ConvertRuns(HighlightConverter converter, TextHighlight highlight)
    {
        var result = converter.Convert(highlight, typeof(InlineCollection), null, CultureInfo.InvariantCulture);
        var inlines = Assert.IsType<InlineCollection>(result);
        return inlines.Select(inline => Assert.IsType<Run>(inline)).ToList();
    }

    private sealed record ExpectedRun(string Text, IBrush? Background, bool IsBold);

    private static void AssertRuns(IReadOnlyList<Run> runs, string originalText, params ExpectedRun[] expected)
    {
        Assert.Equal(originalText, string.Concat(runs.Select(r => r.Text)));
        Assert.Equal(expected.Length, runs.Count);

        for (var i = 0; i < expected.Length; i++)
        {
            var actual = runs[i];
            var want = expected[i];

            Assert.Equal(want.Text, actual.Text);

            if (want.Background is null)
            {
                Assert.False(actual.IsSet(TextElement.BackgroundProperty), $"Run {i} ('{actual.Text}') should not set Background.");
            }
            else
            {
                Assert.Same(want.Background, actual.Background);
            }

            if (want.IsBold)
            {
                Assert.True(actual.IsSet(TextElement.FontWeightProperty), $"Run {i} ('{actual.Text}') should set FontWeight.");
                Assert.Equal(FontWeight.Bold, actual.FontWeight);
            }
            else
            {
                Assert.False(actual.IsSet(TextElement.FontWeightProperty), $"Run {i} ('{actual.Text}') should inherit FontWeight.");
            }
        }
    }

    [AvaloniaFact]
    public void NonHighlightValuesReturnNullAndConvertBackThrows()
    {
        var converter = CreateConverter();

        Assert.Null(converter.Convert(null, typeof(InlineCollection), null, CultureInfo.InvariantCulture));
        Assert.Null(converter.Convert("not a highlight", typeof(InlineCollection), null, CultureInfo.InvariantCulture));
        Assert.Throws<NotSupportedException>(() =>
            converter.ConvertBack(new InlineCollection(), typeof(TextHighlight), null, CultureInfo.InvariantCulture));
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n\u00a0\u2003")]
    public void BlankOrNullTermWithoutSpokenWordProducesSinglePlainRun(string? term)
    {
        var converter = CreateConverter();
        const string text = "The Tokon report is late";

        var runs = ConvertRuns(converter, new TextHighlight(text, term));

        AssertRuns(runs, text, new ExpectedRun(text, null, false));
    }

    [AvaloniaFact]
    public void EmptyTextHandlesBlankAndNonBlankTerms()
    {
        var converter = CreateConverter();

        var blankRuns = ConvertRuns(converter, new TextHighlight(string.Empty, null));
        AssertRuns(blankRuns, string.Empty, new ExpectedRun(string.Empty, null, false));

        var whitespaceRuns = ConvertRuns(converter, new TextHighlight(string.Empty, "   "));
        AssertRuns(whitespaceRuns, string.Empty, new ExpectedRun(string.Empty, null, false));

        var termRuns = ConvertRuns(converter, new TextHighlight(string.Empty, "tokon"));
        Assert.Empty(termRuns);
    }

    [AvaloniaFact]
    public void NonMatchingTermWithoutSpokenWordPreservesSinglePlainRun()
    {
        var converter = CreateConverter();
        const string text = "The Tokon report is late";

        var runs = ConvertRuns(converter, new TextHighlight(text, "absent"));

        AssertRuns(runs, text, new ExpectedRun(text, null, false));
    }

    [AvaloniaTheory]
    [InlineData(-1, 3)]
    [InlineData(0, 0)]
    [InlineData(0, -2)]
    [InlineData(5, 10)]
    [InlineData(int.MaxValue, 1)]
    public void InvalidOrOverflowingSpokenRangeIsIgnored(int spokenStart, int spokenLength)
    {
        var converter = CreateConverter();
        const string text = "Hello world";

        var runs = ConvertRuns(converter, new TextHighlight(text, null, spokenStart, spokenLength));

        AssertRuns(runs, text, new ExpectedRun(text, null, false));
    }

    [AvaloniaFact]
    public void SpokenWordWithoutHitsTakesGroundAndNeverSetsFontWeight()
    {
        var converter = CreateConverter();
        const string text = "one two three";

        AssertRuns(
            ConvertRuns(converter, new TextHighlight(text, null, 0, 3)),
            text,
            new ExpectedRun("one", SpokenBrush, false),
            new ExpectedRun(" two three", null, false));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight(text, "  \t ", 4, 3)),
            text,
            new ExpectedRun("one ", null, false),
            new ExpectedRun("two", SpokenBrush, false),
            new ExpectedRun(" three", null, false));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight(text, "missing", 8, 5)),
            text,
            new ExpectedRun("one two ", null, false),
            new ExpectedRun("three", SpokenBrush, false));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight(text, null, 0, text.Length)),
            text,
            new ExpectedRun(text, SpokenBrush, false));
    }

    [AvaloniaFact]
    public void CanonicalAccentsFlexibleWhitespaceAndApostrophesPreserveExactOriginalText()
    {
        var converter = CreateConverter();

        // Composed and decomposed accents in both directions without matching unaccented "cafe".
        const string accented = "cafe / cafe\u0301 / CAFÉ";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(accented, "café")),
            accented,
            new ExpectedRun("cafe / ", null, false),
            new ExpectedRun("cafe\u0301", HitBrush, true),
            new ExpectedRun(" / ", null, false),
            new ExpectedRun("CAFÉ", HitBrush, true));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight(accented, "CAFE\u0301")),
            accented,
            new ExpectedRun("cafe / ", null, false),
            new ExpectedRun("cafe\u0301", HitBrush, true),
            new ExpectedRun(" / ", null, false),
            new ExpectedRun("CAFÉ", HitBrush, true));

        // Canonically reordered combining marks keep the original mark order verbatim.
        const string reordered = "q\u0301\u0327 q\u0301 q";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(reordered, "Q\u0327\u0301")),
            reordered,
            new ExpectedRun("q\u0301\u0327", HitBrush, true),
            new ExpectedRun(" q\u0301 q", null, false));

        // Flexible whitespace runs and trimmed query keep original whitespace verbatim.
        const string spaced = "x one\t\r\n\u00a0\u2003two y";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(spaced, " \tONE \n TWO\u00a0\u2003")),
            spaced,
            new ExpectedRun("x ", null, false),
            new ExpectedRun("one\t\r\n\u00a0\u2003two", HitBrush, true),
            new ExpectedRun(" y", null, false));

        // Curly and straight apostrophes match interchangeably while keeping original characters.
        const string apostrophes = "don’t don't don‘t";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(apostrophes, "DON'T")),
            apostrophes,
            new ExpectedRun("don’t", HitBrush, true),
            new ExpectedRun(" ", null, false),
            new ExpectedRun("don't", HitBrush, true),
            new ExpectedRun(" ", null, false),
            new ExpectedRun("don‘t", HitBrush, true));
    }

    [AvaloniaFact]
    public void HangulEmojiAndMalformedUtf16KeepExactOriginalText()
    {
        var converter = CreateConverter();

        const string hangul = "猫한글／한글";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(hangul, "한글")),
            hangul,
            new ExpectedRun("猫", null, false),
            new ExpectedRun("한글", HitBrush, true),
            new ExpectedRun("／", null, false),
            new ExpectedRun("한글", HitBrush, true));

        const string emoji = "👩‍💻 👩 🙂🙂";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(emoji, "👩")),
            emoji,
            new ExpectedRun("👩‍💻 ", null, false),
            new ExpectedRun("👩", HitBrush, true),
            new ExpectedRun(" 🙂🙂", null, false));

        // Adjacent matching emojis coalesce into one bold hit run with exact surrogate pairs intact.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(emoji, "🙂")),
            emoji,
            new ExpectedRun("👩‍💻 👩 ", null, false),
            new ExpectedRun("🙂🙂", HitBrush, true));

        const string malformed = "\U00010000\ud800cafe\u0301";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(malformed, "café")),
            malformed,
            new ExpectedRun("\U00010000\ud800", null, false),
            new ExpectedRun("cafe\u0301", HitBrush, true));
    }

    [AvaloniaFact]
    public void SpokenWordOverlapPreservesSpokenGroundAndHitWeightInEveryGeometry()
    {
        var converter = CreateConverter();

        // 1. Exact overlap: hit == spoken.
        const string exact = "The Tokon report";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(exact, "tokon", 4, 5)),
            exact,
            new ExpectedRun("The ", null, false),
            new ExpectedRun("Tokon", SpokenBrush, true),
            new ExpectedRun(" report", null, false));

        // 2. Spoken strictly contains hit.
        const string spokenContainsHit = "unbelievable";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(spokenContainsHit, "liev", 0, spokenContainsHit.Length)),
            spokenContainsHit,
            new ExpectedRun("unbe", SpokenBrush, false),
            new ExpectedRun("liev", SpokenBrush, true),
            new ExpectedRun("able", SpokenBrush, false));

        // 3. Multi-word hit strictly contains spoken (with curly apostrophe + double space + accent).
        const string hitContainsSpoken = "Say don’t  cafe\u0301 now";
        AssertRuns(
            ConvertRuns(converter, new TextHighlight(hitContainsSpoken, "don't café", 4, 5)),
            hitContainsSpoken,
            new ExpectedRun("Say ", null, false),
            new ExpectedRun("don’t", SpokenBrush, true),
            new ExpectedRun("  cafe\u0301", HitBrush, true),
            new ExpectedRun(" now", null, false));

        // Spoken strictly inside the middle of a hit produces a 3-way split.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight("abcdefgh", "bcdefg", 3, 2)),
            "abcdefgh",
            new ExpectedRun("a", null, false),
            new ExpectedRun("bc", HitBrush, true),
            new ExpectedRun("de", SpokenBrush, true),
            new ExpectedRun("fg", HitBrush, true),
            new ExpectedRun("h", null, false));

        // 4. Spoken overlaps left edge of hit, and right edge of hit.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight("abcdef", "cde", 1, 3)),
            "abcdef",
            new ExpectedRun("a", null, false),
            new ExpectedRun("b", SpokenBrush, false),
            new ExpectedRun("cd", SpokenBrush, true),
            new ExpectedRun("e", HitBrush, true),
            new ExpectedRun("f", null, false));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight("abcdef", "bcd", 2, 3)),
            "abcdef",
            new ExpectedRun("a", null, false),
            new ExpectedRun("b", HitBrush, true),
            new ExpectedRun("cd", SpokenBrush, true),
            new ExpectedRun("e", SpokenBrush, false),
            new ExpectedRun("f", null, false));

        // 5. Spoken spans across multiple hits and gaps.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight("foo bar foo", "foo", 1, 9)),
            "foo bar foo",
            new ExpectedRun("f", HitBrush, true),
            new ExpectedRun("oo", SpokenBrush, true),
            new ExpectedRun(" bar ", SpokenBrush, false),
            new ExpectedRun("fo", SpokenBrush, true),
            new ExpectedRun("o", HitBrush, true));

        // 6. Spoken touches hit boundary with zero empty runs.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight("hello world", "world", 0, 6)),
            "hello world",
            new ExpectedRun("hello ", SpokenBrush, false),
            new ExpectedRun("world", HitBrush, true));

        AssertRuns(
            ConvertRuns(converter, new TextHighlight("hello world", "hello", 5, 6)),
            "hello world",
            new ExpectedRun("hello", HitBrush, true),
            new ExpectedRun(" world", SpokenBrush, false));

        // 7. Touching hits coalesce, then split cleanly at spoken boundary.
        AssertRuns(
            ConvertRuns(converter, new TextHighlight("banana", "an", 2, 4)),
            "banana",
            new ExpectedRun("b", null, false),
            new ExpectedRun("a", HitBrush, true),
            new ExpectedRun("nan", SpokenBrush, true),
            new ExpectedRun("a", SpokenBrush, false));
    }

    [AvaloniaFact]
    public void OverlapUsesSpokenBrushEvenWhenSpokenBrushIsNull()
    {
        var converter = new HighlightConverter { Hit = HitBrush, Spoken = null };
        const string text = "The Tokon report";

        var runs = ConvertRuns(converter, new TextHighlight(text, "tokon", 4, 5));

        Assert.Equal(text, string.Concat(runs.Select(r => r.Text)));
        Assert.Equal(3, runs.Count);
        Assert.Null(runs[1].Background);
        Assert.Equal(FontWeight.Bold, runs[1].FontWeight);
    }

    [AvaloniaFact]
    public void DenseHitsWithSpokenOverlapMatchCharacterLevelOracleAndEmitMinimalRuns()
    {
        var converter = CreateConverter();
        var builder = new StringBuilder();
        for (var i = 0; i < 600; i++)
        {
            // Mix separated hits, touching hits ("ee"), curly apostrophes and decomposed accents.
            builder.Append(i % 3 == 0 ? "don’t see cafe\u0301 " : "meet the speaker ");
        }

        var text = builder.ToString();
        const string term = "e";
        var spokenStart = text.Length / 2;
        const int spokenLength = 25;

        var runs = ConvertRuns(converter, new TextHighlight(text, term, spokenStart, spokenLength));

        // Concatenation preserves every UTF-16 code unit verbatim.
        Assert.Equal(text, string.Concat(runs.Select(r => r.Text)));

        // Every run is non-empty and differs in styling from its immediate neighbour.
        for (var i = 0; i < runs.Count; i++)
        {
            Assert.False(string.IsNullOrEmpty(runs[i].Text), $"Run {i} should not be empty.");
            if (i > 0)
            {
                var prevBold = runs[i - 1].IsSet(TextElement.FontWeightProperty) && runs[i - 1].FontWeight == FontWeight.Bold;
                var currBold = runs[i].IsSet(TextElement.FontWeightProperty) && runs[i].FontWeight == FontWeight.Bold;
                var prevBg = runs[i - 1].IsSet(TextElement.BackgroundProperty) ? runs[i - 1].Background : null;
                var currBg = runs[i].IsSet(TextElement.BackgroundProperty) ? runs[i].Background : null;
                Assert.False(
                    ReferenceEquals(prevBg, currBg) && prevBold == currBold,
                    $"Adjacent runs {i - 1} and {i} share identical styling.");
            }
        }

        // Build per-UTF-16-character oracle from TranscriptSearch.Find and spoken bounds.
        var expectedHit = new bool[text.Length];
        foreach (var (start, end) in TranscriptSearch.Find(text, term))
        {
            Array.Fill(expectedHit, true, start, end - start);
        }

        var offset = 0;
        foreach (var run in runs)
        {
            var actualBold = run.IsSet(TextElement.FontWeightProperty) && run.FontWeight == FontWeight.Bold;
            var actualBg = run.IsSet(TextElement.BackgroundProperty) ? run.Background : null;

            for (var i = 0; i < run.Text!.Length; i++)
            {
                var pos = offset + i;
                var isHit = expectedHit[pos];
                var isSpoken = pos >= spokenStart && pos < spokenStart + spokenLength;
                var expectedBg = isSpoken ? SpokenBrush : isHit ? HitBrush : null;

                Assert.Equal(isHit, actualBold);
                Assert.Same(expectedBg, actualBg);
            }

            offset += run.Text.Length;
        }

        Assert.Equal(text.Length, offset);
    }
}
