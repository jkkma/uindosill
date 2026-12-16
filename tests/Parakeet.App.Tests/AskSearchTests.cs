using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public class AskSearchTests
{
    [Fact]
    public void EquivalentPhrasesCountMatchingLinesAndKeepTheOriginalText()
    {
        const string first = "L’ÉCOLE\u00a0du village and l’école  du village";
        using var ask = new AskViewModel([], new FakeMediaPlayer());
        var recording = new JobViewModel("/tmp/phrases.wav");
        recording.Complete(Result(recording, Transcript(first, "L'ecole du village", "l'e\u0301cole\tdu village")));
        ask.Recordings.Add(recording);

        const string term = "L'e\u0301cole du village";
        ask.SearchTerm = $"  {term}\t";

        Assert.Equal(2, ask.MatchCount);
        Assert.Equal("1 of 2", ask.SearchSummary);
        Assert.Same(recording.Lines[0], ask.CurrentMatch);
        Assert.Equal(first, recording.Lines[0].Marked.Text);
        Assert.Equal(term, recording.Lines[0].Marked.Term);
        Assert.Null(recording.Lines[1].SearchTerm);

        ask.NextMatchCommand.Execute(null);

        Assert.Equal("2 of 2", ask.SearchSummary);
        Assert.Equal(2, ask.CurrentMatchLineIndex);
        Assert.False(recording.Lines[0].IsCurrentMatch);
        Assert.True(recording.Lines[2].IsCurrentMatch);
    }

    [Fact]
    public void ClearingAndSteppingThroughResultsLeavePlaybackAtItsCurrentPosition()
    {
        var player = new FakeMediaPlayer();
        using var ask = new AskViewModel([], player);
        var recording = AskTabTests.Searchable();
        ask.Recordings.Add(recording);
        var position = TimeSpan.FromSeconds(14);
        player.Seek(position);

        ask.SearchTerm = "tokon";
        ask.NextMatchCommand.Execute(null);

        Assert.Equal(position, player.Position);
        Assert.False(player.IsPlaying);

        player.Play();
        ask.PreviousMatchCommand.Execute(null);

        Assert.True(ask.HasSearchTerm);
        Assert.True(ask.ClearSearchCommand.CanExecute(null));
        ask.ClearSearchCommand.Execute(null);

        Assert.Equal(string.Empty, ask.SearchTerm);
        Assert.False(ask.HasSearchTerm);
        Assert.False(ask.ClearSearchCommand.CanExecute(null));
        Assert.Null(ask.SearchSummary);
        Assert.Equal(0, ask.MatchCount);
        Assert.False(ask.NextMatchCommand.CanExecute(null));
        Assert.False(ask.PreviousMatchCommand.CanExecute(null));
        Assert.Null(ask.CurrentMatch);
        Assert.Equal(-1, ask.CurrentMatchLineIndex);
        Assert.All(recording.Lines, line =>
        {
            Assert.False(line.IsCurrentMatch);
            Assert.Null(line.SearchTerm);
        });
        Assert.Equal(position, player.Position);
        Assert.True(player.IsPlaying);
    }

    [Fact]
    public void WhitespaceCanBeClearedWithoutBecomingASearch()
    {
        using var ask = new AskViewModel([], new FakeMediaPlayer());
        ask.Recordings.Add(AskTabTests.Searchable());
        var hasTextNotifications = new List<bool>();
        ask.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AskViewModel.HasSearchTerm))
            {
                hasTextNotifications.Add(ask.HasSearchTerm);
            }
        };
        var canClearNotifications = new List<bool>();
        ask.ClearSearchCommand.CanExecuteChanged += (_, _) =>
            canClearNotifications.Add(ask.ClearSearchCommand.CanExecute(null));

        ask.SearchTerm = "\t \u00a0";

        Assert.True(ask.HasSearchTerm);
        Assert.True(ask.ClearSearchCommand.CanExecute(null));
        Assert.Null(ask.SearchSummary);
        Assert.Equal(0, ask.MatchCount);
        Assert.False(ask.CanStepMatches);

        ask.ClearSearchCommand.Execute(null);

        Assert.Equal(string.Empty, ask.SearchTerm);
        Assert.Equal([true, false], hasTextNotifications);
        Assert.Equal([true, false], canClearNotifications);
        Assert.Null(ask.SearchSummary);
    }

    [Fact]
    public void SearchFollowsTheDisplayedPaneAndKeepsItsPlaceWhenHiddenLinesChange()
    {
        using var ask = new AskViewModel([], new FakeMediaPlayer());
        var recording = new JobViewModel("/tmp/panes.wav");
        var spoken = Transcript("Tokon out loud", "Tokon again");
        var english = Transcript("English introduction", "English Tokon") with { TranslatedTo = "en" };
        var tidy = Transcript("Tokon");
        recording.Complete(Result(recording, english) with { TidiedDocument = tidy }, source: spoken);
        ask.Recordings.Add(recording);

        ask.SearchTerm = "tokon";
        ask.NextMatchCommand.Execute(null);
        recording.TidiedLines.Add(new TranscriptLineViewModel(null, "Another Tokon", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)));

        Assert.Same(recording.Lines[1], ask.CurrentMatch);
        Assert.Equal("2 of 2", ask.SearchSummary);

        ask.TranscriptPane = 1;

        Assert.Same(recording.TranslatedLines[1], ask.CurrentMatch);
        Assert.Equal(1, ask.CurrentMatchLineIndex);
        Assert.Null(recording.Lines[1].SearchTerm);
        Assert.False(recording.Lines[1].IsCurrentMatch);

        recording.TranslatedTranscript = string.Empty;

        Assert.Equal(0, ask.TranscriptPane);
        Assert.Same(recording.Lines[0], ask.CurrentMatch);
        Assert.Null(recording.TranslatedLines[1].SearchTerm);
        Assert.False(recording.TranslatedLines[1].IsCurrentMatch);

        ask.TranscriptPane = 2;

        Assert.Same(recording.TidiedLines[0], ask.CurrentMatch);
        Assert.Equal("1 of 2", ask.SearchSummary);
        Assert.Null(recording.Lines[0].SearchTerm);
    }

    [Fact]
    public void ChangingRecordingsReappliesTheQueryAsTheNewTranscriptArrives()
    {
        using var ask = new AskViewModel([], new FakeMediaPlayer());
        var first = AskTabTests.Searchable("/tmp/first.wav");
        var second = new JobViewModel("/tmp/second.wav");
        ask.Recordings.Add(first);
        ask.Recordings.Add(second);
        ask.SearchTerm = "tokon";
        ask.NextMatchCommand.Execute(null);

        ask.SelectedRecording = second;

        Assert.Equal("tokon", ask.SearchTerm);
        Assert.Equal("No matches", ask.SearchSummary);
        Assert.Null(ask.CurrentMatch);
        Assert.All(first.Lines, line =>
        {
            Assert.False(line.IsCurrentMatch);
            Assert.Null(line.SearchTerm);
        });

        second.Complete(Result(second, Transcript("Different words", "Tokon is here")));

        Assert.Equal("1 of 1", ask.SearchSummary);
        Assert.Same(second.Lines[1], ask.CurrentMatch);
        Assert.Equal(1, ask.CurrentMatchLineIndex);
    }

    private static JobResult Result(JobViewModel recording, TranscriptDocument document) => new()
    {
        Job = new TranscriptionJob { InputPath = recording.Path },
        State = JobState.Completed,
        Document = document,
    };

    private static TranscriptDocument Transcript(params string[] lines) => new()
    {
        Segments = lines.Select((text, index) => new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(index * 10),
            End = TimeSpan.FromSeconds((index + 1) * 10),
            Text = text,
        }).ToArray(),
    };
}
