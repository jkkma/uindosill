using Parakeet.App.ViewModels;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public class TranscriptLineTests
{
    [Theory]
    [InlineData("你好世界", "你好", "世界", 0, 2)]
    [InlineData("𠮷野さん", "𠮷野", "さん", 0, 3)]
    [InlineData("within in end", "in", "end", 7, 10)]
    public void LocatesUnspacedWordsWithoutMatchingInsideLatinWords(
        string text, string first, string second, int firstStart, int secondStart)
    {
        var words = new[]
        {
            new TranscriptWord { Text = first, Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1) },
            new TranscriptWord { Text = second, Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(2) },
        };
        var line = new TranscriptLineViewModel(null, text, TimeSpan.Zero, TimeSpan.FromSeconds(2), words);

        line.SpokenWord = line.WordAt(TimeSpan.FromSeconds(0.5));
        Assert.Equal(firstStart, line.Marked.SpokenStart);
        Assert.Equal(first.Length, line.Marked.SpokenLength);

        line.SpokenWord = line.WordAt(TimeSpan.FromSeconds(1.5));
        Assert.Equal(secondStart, line.Marked.SpokenStart);
        Assert.Equal(second.Length, line.Marked.SpokenLength);
    }

    [Fact]
    public void ALineIsDrawnWithoutItsFinalFullStopAndItsLastWordStillLightsUp()
    {
        // Asked for on 2026-08-23: the line reads "Das ist gut", the way a subtitle does, while the
        // document still says "Das ist gut." — and the word that carried the stop is located without
        // it, so the mark lands on "gut" when it is spoken rather than never landing at all.
        var words = new List<TranscriptWord>
        {
            new() { Text = "Das", Start = TimeSpan.FromSeconds(0.0), End = TimeSpan.FromSeconds(0.3) },
            new() { Text = "ist", Start = TimeSpan.FromSeconds(0.3), End = TimeSpan.FromSeconds(0.5) },
            new() { Text = "gut.", Start = TimeSpan.FromSeconds(0.5), End = TimeSpan.FromSeconds(0.9) },
        };
        var line = new TranscriptLineViewModel(null, "Das ist gut.", TimeSpan.Zero, TimeSpan.FromSeconds(1), words);

        Assert.Equal("Das ist gut", line.Text);
        Assert.True(line.HasWordTimings);

        line.SpokenWord = line.WordAt(TimeSpan.FromSeconds(0.6));
        Assert.Equal(2, line.SpokenWord);
        Assert.Equal(8, line.Marked.SpokenStart);
        Assert.Equal(3, line.Marked.SpokenLength);

        // A question keeps its mark, and an ellipsis its trailing-off.
        Assert.Equal("Wirklich?", new TranscriptLineViewModel(null, "Wirklich?", TimeSpan.Zero, TimeSpan.FromSeconds(1)).Text);
        Assert.Equal("Naja...", new TranscriptLineViewModel(null, "Naja...", TimeSpan.Zero, TimeSpan.FromSeconds(1)).Text);
    }
}
