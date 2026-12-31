using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public class TranscriptLineTests
{
    [AvaloniaFact]
    public void GapsInSpeakerCoverageGetAReadOnlyMarkerWithoutCreatingAnEditableVoice()
    {
        var job = new JobViewModel("example.wav");
        var gap = new TranscriptSegment { Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(2), Text = "Maybe." };
        var document = new TranscriptDocument
        {
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "Ready?", Speaker = "Speaker 1" },
                gap,
            ],
        };
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = document,
        });

        Assert.Equal("Speaker 1: Ready? Unknown speaker: Maybe.", job.Transcript);
        Assert.Null(job.Lines[0].UnattributedLabel);
        Assert.Equal("Unknown speaker", job.Lines[1].UnattributedLabel);
        Assert.Null(job.Lines[1].Voice);
        Assert.False(job.Lines[1].HasSpeaker);
        Assert.Single(job.Speakers).Name = "Jo";
        Assert.Equal("Jo", job.Lines[0].Speaker);
        var named = job.Named();
        Assert.NotNull(named);
        Assert.Null(named.Segments[1].Speaker);
        Assert.Equal("Maybe.", JobViewModel.Render(document with { Segments = [gap] }));

        var main = WindowTests.NewViewModel(out _);
        main.Transcribe.Jobs.Add(job);
        main.Transcribe.SelectedJob = job;
        var window = new MainWindow { DataContext = main };
        window.Show();
        try
        {
            AssertMarker("TranscriptLines");
            main.SelectedTab = 4;
            main.Ask.SelectedRecording = job;
            AssertMarker("Cues");
        }
        finally
        {
            main.Transcribe.Jobs.Clear();
            window.Close();
        }

        void AssertMarker(string listName)
        {
            window.UpdateLayout();
            var list = window.GetVisualDescendants().OfType<ItemsControl>().Single(i => i.Name == listName);
            var marker = Assert.Single(list.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == "Unknown speaker");
            Assert.True(marker.Bounds.Width > 0);
        }
    }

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
