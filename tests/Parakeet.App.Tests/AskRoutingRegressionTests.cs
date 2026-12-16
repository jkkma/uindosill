using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.Core.Answers;
using Parakeet.Core.Jobs;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public class AskRoutingRegressionTests
{
    [Fact]
    public async Task ATopicalPronounKeepsTheRelevantSpeakerWhenAnotherVoiceDominatesTheResults()
    {
        var (chat, provider) = Open("en",
        [
            Segment(0, "I approved the budget.", "Maria"),
            .. Enumerable.Range(1, 11).Select(i => Segment(i * 310, "Pricing update.", "Bob")),
            Segment(12 * 310, "I set pricing to twenty-five dollars. " + new string('x', 1_000), "Maria"),
        ]);

        await Ask(chat, "Who approved the budget?");
        await Ask(chat, "What did she say about pricing?");
        var topical = provider.LastCreated!.LastRequest!;
        Assert.Equal("What did she say about pricing?", topical.Question);
        Assert.Equal("Maria", topical.PreviousTurn?.Speaker);
        Assert.Contains(topical.Evidence, window => window.CitationId == "S13");

        await Ask(chat, "Who approved the budget?");
        await Ask(chat, "What else did they say?");
        var more = provider.LastCreated!.LastRequest!;
        Assert.Equal("What else did they say?", more.Question);
        Assert.Equal(["S1", "S13"], more.Evidence.Select(window => window.CitationId));
    }

    [Fact]
    public async Task AskShowsTheSameSparseBudgetEvidenceAsStandaloneCliRetrieval()
    {
        var (chat, provider) = Open("en", Segment(0, "Budget."),
            Segment(240, "Budget proposal due tomorrow."), Segment(600, "The meeting ended."));

        await Ask(chat, "What did they say about the budget?");

        Assert.Equal(["S1", "S2"], provider.LastCreated!.LastRequest!.Evidence.Select(window => window.CitationId));
    }

    [Fact]
    public async Task LeadingAndKeepsExplicitGlobalQuestionsWhilePronounsContinueTheAnswer()
    {
        var (chat, provider) = Open("en", Segment(0, "I approved the budget.", "Maria"),
            Segment(600, "The meeting ended.", "Bob"), Segment(1200, "They adopted the new timeline.", "Bob"));

        foreach (var question in new[] { "And what are the main topics?", "And what did they decide?" })
        {
            await Ask(chat, "What did Maria say about the budget?");
            await Ask(chat, question);
            var request = provider.LastCreated!.LastRequest!;
            Assert.Equal(AnswerMode.WholeTranscript, request.Mode);
            Assert.Null(request.PreviousTurn);
            Assert.Equal(3, request.Evidence.Count);
        }

        await Ask(chat, "What did Maria say about the budget?");
        await Ask(chat, "And why is that?");
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);
        Assert.NotNull(provider.LastCreated!.LastRequest!.PreviousTurn);
    }

    [Theory]
    [InlineData("What did they discuss about pricing?", "en", "We set pricing at $25.", AnswerMode.Retrieval)]
    [InlineData("Resume la grabación.", "es", "Aprobamos el presupuesto.", AnswerMode.WholeTranscript)]
    [InlineData("Dame un resumen.", "es", "Aprobamos el presupuesto.", AnswerMode.WholeTranscript)]
    [InlineData("What problems came up?", "en", "The problem was an overrun.", AnswerMode.Retrieval)]
    public async Task TheQuestionGetsTheRightEvidenceScope(string question, string language, string relevant, AnswerMode mode)
    {
        var (chat, provider) = Open(language, Segment(0, "We came up with that plan last week."), Segment(600, relevant));

        await Ask(chat, question);

        var request = provider.LastCreated!.LastRequest!;
        Assert.Equal(mode, request.Mode);
        Assert.Equal(mode == AnswerMode.Retrieval ? ["S2"] : new[] { "S1", "S2" },
            request.Evidence.Select(window => window.CitationId));
    }

    private static Task Ask(AskChatViewModel chat, string question)
    {
        chat.QuestionText = question;
        return chat.AskCommand.ExecuteAsync(null);
    }

    private static (AskChatViewModel Chat, FakeAnswerEngineProvider Provider) Open(string language, params TranscriptSegment[] segments)
    {
        var provider = new FakeAnswerEngineProvider();
        var chat = new AskChatViewModel(provider, null, null, null);
        var job = new JobViewModel("/tmp/ask-routing.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument { AudioDuration = segments[^1].End, Segments = segments, Language = language },
        });
        chat.SetRecording(job);
        return (chat, provider);
    }

    private static TranscriptSegment Segment(int start, string text, string? speaker = null) => new()
    {
        Start = TimeSpan.FromSeconds(start), End = TimeSpan.FromSeconds(start + 10), Text = text, Speaker = speaker,
    };
}
