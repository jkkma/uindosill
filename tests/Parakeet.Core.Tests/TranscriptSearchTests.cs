using Parakeet.Core.Text;

namespace Parakeet.Core.Tests;

public class TranscriptSearchTests
{
    [Fact]
    public void FindsComposedAndDecomposedAccentsInBothDirections()
    {
        const string text = "cafe / cafe\u0301 / CAFÉ";
        (int Start, int End)[] expected = [(7, 12), (15, 19)];

        Assert.Equal(expected, TranscriptSearch.Find(text, "café"));
        Assert.Equal(expected, TranscriptSearch.Find(text, "CAFE\u0301"));
        Assert.Equal([(0, 4)], TranscriptSearch.Find(text, "cafe"));
    }

    [Fact]
    public void MatchesCanonicallyReorderedMarksAndRejectsPartialAccents()
    {
        const string text = "q\u0301\u0327 q\u0301 q";

        Assert.Equal([(0, 3)], TranscriptSearch.Find(text, "Q\u0327\u0301"));
        Assert.Equal([(4, 6)], TranscriptSearch.Find(text, "q\u0301"));
        Assert.Equal([(7, 8)], TranscriptSearch.Find(text, "q"));
        Assert.Empty(TranscriptSearch.Find(text, "\u0301"));
    }

    [Fact]
    public void PreservesOffsetsForHangulAndFindsSubstringsInUnspacedText()
    {
        Assert.Equal([(1, 3), (4, 10)], TranscriptSearch.Find("猫한글／한글", "한글"));
        Assert.Equal([(1, 3)], TranscriptSearch.Find("東京都", "京都"));
    }

    [Fact]
    public void IgnoresCaseAcrossScriptsAndLeavesDottedIAccented()
    {
        Assert.Equal([(0, 6)], TranscriptSearch.Find("ПрИвЕт", "привет"));
        Assert.Equal([(0, 3)], TranscriptSearch.Find("ΦΏΣ", "φώς"));
        Assert.Equal([(0, 2), (2, 4)], TranscriptSearch.Find("\U00010400\U00010428", "\U00010428"));
        Assert.Equal([(0, 6)], TranscriptSearch.Find("STRAẞE", "straße"));
        Assert.Equal([(0, 6)], TranscriptSearch.Find("Straße", "STRAẞE"));
        Assert.Equal([(2, 3)], TranscriptSearch.Find("İ I", "i"));
    }

    [Fact]
    public void TrimsQueryAndMatchesWhitespaceRunsIncludingLineBreaks()
    {
        const string text = "x one\t\r\n\u00a0\u2003two y";

        Assert.Equal([(2, 13)], TranscriptSearch.Find(text, " \tONE \n TWO\u00a0\u2003"));
        Assert.Equal([(2, 13)], TranscriptSearch.Find(text, "one two"));
        Assert.Equal([(0, 7)], TranscriptSearch.Find("one two", "one\t\r\ntwo"));
        Assert.Empty(TranscriptSearch.Find(text, "onetwo"));
    }

    [Fact]
    public void MatchesStraightAndCurlyApostrophes()
    {
        const string text = "don’t don't don‘t";
        (int Start, int End)[] expected = [(0, 5), (6, 11), (12, 17)];

        Assert.Equal(expected, TranscriptSearch.Find(text, "DON'T"));
        Assert.Equal(expected, TranscriptSearch.Find(text, "don’t"));
        Assert.Equal(expected, TranscriptSearch.Find(text, "don‘t"));
    }

    [Fact]
    public void TreatsPunctuationLiterallyAndKeepsCompatibilityCharactersDistinct()
    {
        Assert.Equal([(1, 3)], TranscriptSearch.Find("a.*b axxb", ".*"));
        Assert.Equal([(2, 4)], TranscriptSearch.Find("ﬁ fi", "fi"));
        Assert.Empty(TranscriptSearch.Find("a‐b", "a-b"));
    }

    [Fact]
    public void KeepsEmojiWholeAndContinuesAfterARejectedPartialMatch()
    {
        const string text = "👩‍💻 👩 🙂🙂";

        Assert.Equal([(0, 5)], TranscriptSearch.Find(text, "👩‍💻"));
        Assert.Equal([(6, 8)], TranscriptSearch.Find(text, "👩"));
        Assert.Equal([(9, 11), (11, 13)], TranscriptSearch.Find(text, "🙂"));
        Assert.Empty(TranscriptSearch.Find(text, "\ud83d"));
    }

    [Fact]
    public void KeepsMalformedUtf16LiteralAndFindsValidAdjacentText()
    {
        const string text = "\U00010000\ud800cafe\u0301";

        Assert.Equal([(2, 3)], TranscriptSearch.Find(text, "\ud800"));
        Assert.Equal([(3, 8)], TranscriptSearch.Find(text, "café"));
    }

    [Fact]
    public void ReportsNonOverlappingMatchesInOrder()
    {
        Assert.Equal([(0, 2), (2, 4)], TranscriptSearch.Find("aaaaa", "aa"));
    }

    [Fact]
    public void ContainsAgreesWithFindForMatchingAndNonmatchingTerms()
    {
        const string text = "don’t\tcafe\u0301 👩‍💻";

        Assert.True(TranscriptSearch.Contains(text, " don't café "));
        Assert.False(TranscriptSearch.Contains(text, "cafe"));
        foreach (var term in new[] { "cafe", "café", "don't café", "👩", "👩‍💻" })
        {
            Assert.Equal(TranscriptSearch.Find(text, term).Any(), TranscriptSearch.Contains(text, term));
        }

        foreach (var blank in new[] { null, "", "\t\u00a0\u2003" })
        {
            Assert.Empty(TranscriptSearch.Find(text, blank));
            Assert.False(TranscriptSearch.Contains(text, blank));
        }

        Assert.Empty(TranscriptSearch.Find(string.Empty, "text"));
        Assert.False(TranscriptSearch.Contains(string.Empty, "text"));
    }
}
