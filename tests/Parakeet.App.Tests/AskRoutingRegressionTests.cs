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

        // This fake echoes the source and cannot answer who acted. Start with an explicit
        // speaker so this test isolates how the follow-up ranks that voice's new evidence.
        await AskChatTests.AskAsync(chat, "What did Maria say about the budget?");
        await AskChatTests.AskAsync(chat, "What did she say about pricing?");
        var topical = provider.LastCreated!.LastRequest!;
        Assert.Equal("What did she say about pricing?", topical.Question);
        Assert.Equal("Maria", topical.PreviousTurn?.Speaker);
        Assert.Contains(topical.Evidence, window => window.CitationId == "S13");

        await AskChatTests.AskAsync(chat, "What did Maria say about the budget?");
        await AskChatTests.AskAsync(chat, "What else did they say?");
        var more = provider.LastCreated!.LastRequest!;
        Assert.Equal("What else did they say?", more.Question);
        Assert.Equal(["S1", "S13"], more.Evidence.Select(window => window.CitationId));
    }

    [Fact]
    public async Task AskShowsTheSameSparseBudgetEvidenceAsStandaloneCliRetrieval()
    {
        var (chat, provider) = Open("en", Segment(0, "Budget."),
            Segment(240, "Budget proposal due tomorrow."), Segment(600, "The meeting ended."));

        await AskChatTests.AskAsync(chat, "What did they say about the budget?");

        Assert.Equal(["S1", "S2"], provider.LastCreated!.LastRequest!.Evidence.Select(window => window.CitationId));
    }

    [Fact]
    public async Task LeadingAndKeepsExplicitGlobalQuestionsWhilePronounsContinueTheAnswer()
    {
        var (chat, provider) = Open("en", Segment(0, "I approved the budget.", "Maria"),
            Segment(600, "The meeting ended.", "Bob"), Segment(1200, "They adopted the new timeline.", "Bob"));

        foreach (var question in new[] { "And what are the main topics?", "And what did they decide?" })
        {
            await AskChatTests.AskAsync(chat, "What did Maria say about the budget?");
            await AskChatTests.AskAsync(chat, question);
            var request = provider.LastCreated!.LastRequest!;
            Assert.Equal(AnswerMode.WholeTranscript, request.Mode);
            Assert.Null(request.PreviousTurn);
            Assert.Equal(3, request.Evidence.Count);
        }

        await AskChatTests.AskAsync(chat, "What did Maria say about the budget?");
        await AskChatTests.AskAsync(chat, "And why is that?");
        Assert.Equal(AnswerMode.Retrieval, provider.LastCreated!.LastRequest!.Mode);
        Assert.NotNull(provider.LastCreated!.LastRequest!.PreviousTurn);
    }

    [Theory]
    [InlineData("What did they discuss about pricing?", "en", "We set pricing at $25.", AnswerMode.Retrieval)]
    [InlineData("Summarize what they said about pricing", "en", "We set pricing at $25.", AnswerMode.Retrieval)]
    [InlineData("Summarize pricing", "en", "We set pricing at $25.", AnswerMode.Retrieval)]
    [InlineData("Summarize pricing across the complete recording.", "en", "We set pricing at $25.", AnswerMode.Retrieval)]
    [InlineData("Resume la grabación.", "es", "Aprobamos el presupuesto.", AnswerMode.WholeTranscript)]
    [InlineData("Dame un resumen.", "es", "Aprobamos el presupuesto.", AnswerMode.WholeTranscript)]
    [InlineData("What problems came up?", "en", "The problem was an overrun.", AnswerMode.Retrieval)]
    [InlineData("What are the next steps?", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    [InlineData("What are our next steps?", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    [InlineData("Summarize what was said", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    [InlineData("Summarize what was said in this recording", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    [InlineData("Summarize what everyone said", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    [InlineData("Give me a summary about this meeting", "en", "Maria will send the approval by Friday.", AnswerMode.WholeTranscript)]
    public async Task TheQuestionGetsTheRightEvidenceScope(string question, string language, string relevant, AnswerMode mode)
    {
        var (chat, provider) = Open(language, Segment(0, "We came up with that plan last week."), Segment(600, relevant));

        await AskChatTests.AskAsync(chat, question);

        var request = provider.LastCreated!.LastRequest!;
        Assert.Equal(mode, request.Mode);
        Assert.Equal(mode == AnswerMode.Retrieval ? ["S2"] : new[] { "S1", "S2" },
            request.Evidence.Select(window => window.CitationId));
    }

    [Theory]
    [InlineData("Summarize what he said")]
    [InlineData("Summarize his points")]
    [InlineData("Summarize what he talked about")]
    [InlineData("Vat samen wat hij zei")]
    [InlineData("Συνόψισε τι είπε")]
    [InlineData("Podsumuj, co powiedział")]
    [InlineData("Tóm tắt những gì anh ấy nói")]
    public async Task AScopedSpeakerSummaryContinuesTheLatestGroundedSpeaker(string question)
    {
        var (chat, provider) = Open("en", Segment(0, "I approved the budget.", "Bob"),
            Segment(600, "I rescheduled the launch.", "Bob"),
            Segment(1200, "We changed the travel policy.", "Maria"));
        await AskChatTests.AskAsync(chat, "What did Bob say about the budget?");
        await AskChatTests.AskAsync(chat, question);

        var request = provider.LastCreated!.LastRequest!;
        Assert.Equal(question, request.Question);
        Assert.Equal(AnswerMode.Retrieval, request.Mode);
        Assert.Equal("Bob", request.PreviousTurn?.Speaker);
        Assert.Equal(["S1", "S2"], request.Evidence.Select(window => window.CitationId));
        Assert.Contains("Bob", chat.Entries[^1].ReferenceNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptySearchCanBeBroadenedWithoutLoadingAModelFirst()
    {
        var (chat, provider) = Open("en", Segment(0, "The budget was approved."),
            Segment(600, "Maria will send the approval Friday."));
        await AskChatTests.AskAsync(chat, "What was the deadline?");
        var entry = Assert.Single(chat.Entries);
        Assert.True(entry.Abstained);
        Assert.Equal(0, provider.Created);
        Assert.Contains("local search", entry.AbstainedText, StringComparison.Ordinal);
        Assert.True(entry.CanSearchMore);

        await entry.SearchMoreCommand.ExecuteAsync(null);

        var retried = provider.LastCreated!.LastRequest!;
        Assert.Equal(entry.Question, retried.Question);
        Assert.Equal(AnswerMode.WholeTranscript, retried.Mode);
        Assert.Equal(["S1", "S2"], retried.Evidence.Select(window => window.CitationId));
    }

    [Fact]
    public async Task OriginalTranscriptChoiceClearsTranslatedEvidenceAndKeepsTheSourceLanguage()
    {
        var provider = new FakeAnswerEngineProvider();
        var chat = new AskChatViewModel(provider, null, null, null);
        var original = new TranscriptDocument
        {
            Language = "es",
            AudioDuration = TimeSpan.FromSeconds(10),
            Segments = [Segment(0, "Aprobamos el presupuesto.")],
        };
        var job = new JobViewModel("/tmp/translated-routing.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = original with { TranslatedTo = "en", Segments = [Segment(0, "The budget was approved.")] },
        }, source: original);
        chat.SetRecording(job);

        await AskChatTests.AskAsync(chat, "¿Cuál fue el presupuesto?");
        Assert.Contains("English translation", Assert.Single(chat.Entries).AbstainedText, StringComparison.Ordinal);
        chat.UseOriginalTranscript = true;
        Assert.Empty(chat.Entries);
        Assert.Contains("evidence transcript changed", chat.ConversationNotice, StringComparison.Ordinal);

        await AskChatTests.AskAsync(chat, "¿Cuál fue el presupuesto?");
        var request = provider.LastCreated!.LastRequest!;
        Assert.Equal("es", request.Language);
        Assert.False(request.Transcript.IsTranslated);
        Assert.Contains("presupuesto", Assert.Single(request.Evidence).Text, StringComparison.Ordinal);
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
