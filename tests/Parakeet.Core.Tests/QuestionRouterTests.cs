using Parakeet.Core.Answers;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

/// <summary>
/// The router the register's decision 3 sketched, against a transcript with real vocabulary in
/// it — the questions here are the ones this project actually asked of a real recording, plus the
/// shapes the decision names.
/// </summary>
public class QuestionRouterTests
{
    /// <summary>
    /// A recording with distinct subjects, so a term can be selective in it. Long enough that
    /// "half the windows" means something: twenty windows of one line each.
    /// </summary>
    private static Bm25Retriever Index()
    {
        string[] lines =
        [
            "the meeting opened with the quarterly budget review",
            "the budget came in over by about twelve percent",
            "most of the overrun is cloud spend on staging",
            "maria presented the axolotl conservation partnership",
            "the partnership gives a co-marketing slot in march",
            "legal has signed off on the partnership already",
            "the app store rejection was about the tracking prompt",
            "we resubmitted on tuesday and it went through",
            "the fire drill on wednesday took the afternoon",
            "nobody told the building manager about the demo",
            "priya owns the cloud cleanup and wants a week",
            "we agreed to meet again on friday about the date",
            "the hiring plan is paused until the next quarter",
            "two candidates withdrew after the second interview",
            "the office move is still scheduled for november",
            "parking will be the main complaint about that",
            "the customer survey came back better than expected",
            "support tickets are down for the third month",
            "the roadmap slide needs redoing before the board",
            "that is everything for today thanks everyone",
        ];

        var segments = new List<TranscriptSegment>();
        for (var i = 0; i < lines.Length; i++)
        {
            segments.Add(new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(i * 60),
                End = TimeSpan.FromSeconds((i * 60) + 60),
                Text = lines[i],
            });
        }

        var document = new TranscriptDocument
        {
            Segments = segments,
            AudioDuration = TimeSpan.FromSeconds(lines.Length * 60),
        };

        return new Bm25Retriever(TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover));
    }

    [Theory]
    [InlineData("give me a summary")]
    [InlineData("Summarise this")]
    [InlineData("summarize the recording please")]
    [InlineData("what are the main topics?")]
    [InlineData("can I get an overview")]
    [InlineData("what's the gist")]
    [InlineData("tl;dr")]
    [InlineData("key takeaways")]
    [InlineData("what did they discuss")]
    [InlineData("what is this about")]
    [InlineData("give me a recap of the whole thing")]
    public void AQuestionAboutTheWholeRecordingGoesWhole(string question)
    {
        var decision = QuestionRouter.Route(question, Index(), wholeTranscriptIsAffordable: true);

        Assert.Equal(AnswerMode.WholeTranscript, decision.Mode);
        Assert.Null(decision.Notice);
    }

    [Theory]
    [InlineData("when did they mention money?")]
    [InlineData("what did maria present")]
    [InlineData("did they talk about the fire drill")]
    [InlineData("who owns the cloud cleanup")]
    [InlineData("what happened with the app store rejection")]
    [InlineData("how much did the budget go over")]
    public void APointedQuestionGoesToRetrieval(string question)
    {
        var decision = QuestionRouter.Route(question, Index(), wholeTranscriptIsAffordable: true);

        Assert.Equal(AnswerMode.Retrieval, decision.Mode);
        Assert.Equal(RoutingBasis.Findable, decision.Basis);
        Assert.Null(decision.Notice);
    }

    [Theory]
    [InlineData("Summarize the main events across the complete recording.")]
    [InlineData("Please summarize the key highlights throughout this transcript.")]
    [InlineData("Summarize the major themes from the full video.")]
    public void GenericSummarySubjectsUseTheWholeRecordingAtBothBudgets(string question)
    {
        var index = Index();
        Assert.Equal(AnswerMode.WholeTranscript, QuestionRouter.Route(question, index, wholeTranscriptIsAffordable: true).Mode);
        Assert.Equal(AnswerMode.MapReduce, QuestionRouter.Route(question, index, wholeTranscriptIsAffordable: false).Mode);
    }

    [Theory]
    [InlineData("Summarize pricing across the complete recording.")]
    [InlineData("Please summarize the fire drill throughout this transcript.")]
    [InlineData("Summarize what they said about cloud spend across the whole recording.")]
    public void ARecordingScopeModifierDoesNotOverrideANamedSummaryTopic(string question)
    {
        var index = Index();
        Assert.Equal(AnswerMode.Retrieval, QuestionRouter.Route(question, index, wholeTranscriptIsAffordable: true).Mode);
        Assert.Equal(AnswerMode.Retrieval, QuestionRouter.Route(question, index, wholeTranscriptIsAffordable: false).Mode);
    }

    [Fact]
    public void NamingSomethingTheRecordingNeverMentionsStaysPointed()
    {
        // The case this session met for real: "did they mention Reggie?" against a transcript
        // with no Reggie in it. An absent term is not a ubiquitous one — the asker named
        // something specific, and retrieval's abstention is the honest, cheap answer. Reading
        // three hours to conclude the same thing is the expensive way to be right.
        var decision = QuestionRouter.Route(
            "did they mention reggie?", Index(), wholeTranscriptIsAffordable: true);

        Assert.Equal(AnswerMode.Retrieval, decision.Mode);
        Assert.Equal(RoutingBasis.Findable, decision.Basis);
    }

    [Fact]
    public void AQuestionOfNothingButUbiquitousWordsHasNothingToRankOn()
    {
        // The rule that needs no vocabulary: every term is present in at least half the windows,
        // so BM25's ordering over them is arbitrary and the top eight are eight arbitrary
        // minutes. That is the mechanical statement of a global question, and it fires without
        // knowing a word of English.
        var decision = QuestionRouter.Route("the the the", Index(), wholeTranscriptIsAffordable: true);

        Assert.Equal(AnswerMode.WholeTranscript, decision.Mode);
        Assert.Equal(RoutingBasis.NothingToRankOn, decision.Basis);
    }

    [Fact]
    public void ALongRecordingIsNotReadWholeWithoutBeingAsked()
    {
        // The asymmetry the router leans on: a wrong pointed answer costs seconds and is
        // obviously thin, a wrong whole-recording pass costs a prefill measured in minutes. So
        // the automatic path refuses to start one, and says so rather than answering thinly in
        // silence — otherwise the answer reads as the recording being thin.
        //
        // **What it answers instead changed on 2026-08-27**: a survey, an even sample of all of
        // it, rather than the eight windows that best matched. A global question is precisely the
        // case where the scorer has least to rank on, so the old fallback answered thoroughly
        // from a part the question never asked about. Reading every minute is still a decision
        // and still costs the measured prefill; this is the tier between.
        var decision = QuestionRouter.Route(
            "give me a summary", Index(), wholeTranscriptIsAffordable: false);

        Assert.Equal(AnswerMode.MapReduce, decision.Mode);
        Assert.Equal(RoutingBasis.GlobalButTooLong, decision.Basis);
        Assert.NotNull(decision.Notice);

        // The reader is owed both halves: that it covers all of the recording, and that it does
        // not cover every minute of it. A notice with only the first reads as completeness.
        Assert.Contains("reading it in sections", decision.Notice, StringComparison.Ordinal);
        Assert.Contains("combining the summary", decision.Notice, StringComparison.Ordinal);

        // A pointed question is unaffected by the ceiling — retrieval was where it was going.
        var pointed = QuestionRouter.Route(
            "what did maria present", Index(), wholeTranscriptIsAffordable: false);
        Assert.Equal(RoutingBasis.Findable, pointed.Basis);
        Assert.Null(pointed.Notice);
    }

    [Fact]
    public void TheCueMatchIsWholeWordsAndSurvivesCaseAndPunctuation()
    {
        // Normalised through the same tokenizer retrieval uses, so case, accents and
        // punctuation are handled once rather than three ways.
        Assert.True(QuestionRouter.AsksForTheWholeRecording("TL;DR?"));
        Assert.True(QuestionRouter.AsksForTheWholeRecording("Overall, how did it go?"));
        Assert.True(QuestionRouter.AsksForTheWholeRecording("この会議を要約してください。"));
        Assert.True(QuestionRouter.AsksForTheWholeRecording("What did they decide?"));
        Assert.False(QuestionRouter.AsksForTheWholeRecording("What did they decide about pricing?"));

        // A stem matches the start of a word, not its middle: "consummate" is not "summary".
        Assert.False(QuestionRouter.AsksForTheWholeRecording("was the deal consummated"));

        // And a phrase needs its own words, not a substring of a longer one.
        Assert.False(QuestionRouter.AsksForTheWholeRecording("who is the main topicality expert"));
        Assert.False(QuestionRouter.AsksForTheWholeRecording(string.Empty));

        foreach (var question in new[]
        {
            "Why did she not mention it?", "What did she also say?", "What did she actually say about the cutover?",
            "What did her manager say?", "What else did her manager say she should change?",
        })
        {
            Assert.Null(QuestionRouter.RequestedSpeaker(question));
            Assert.True(QuestionRouter.NeedsConversationContext(question));
        }

        Assert.Equal("bob", QuestionRouter.RequestedSpeaker("What else did Bob say she should change?"));
        Assert.Equal("maria flores", QuestionRouter.RequestedSpeaker("What did Maria Flores actually say?"));
        Assert.Equal("maria", QuestionRouter.RequestedSpeaker("What did Maria actually say?"));
        Assert.Equal("maria", QuestionRouter.RequestedSpeaker("What did Maria try to explain?"));
        Assert.Equal("maria flores", QuestionRouter.RequestedSpeaker("What did Maria Flores really want to say?"));
        Assert.Equal("bob flores", QuestionRouter.RequestedSpeaker("What did Bob Flores have to explain about her role?"));
        Assert.Null(QuestionRouter.RequestedSpeaker("When was the cutover?"));

        foreach (var question in new[]
        {
            "What did she forget to mention?", "What did she have to say?", "What did she have to add?",
            "What did she want to explain?", "What did he choose to say about the cutover?",
        })
        {
            Assert.Null(QuestionRouter.RequestedSpeaker(question));
            Assert.True(QuestionRouter.NeedsConversationContext(question));
            Assert.Equal(FollowUpSpeakerReference.SameSpeaker, QuestionRouter.SpeakerReference(question));
        }

        Assert.True(QuestionRouter.AsksForMoreFromSpeaker("What did she have to add?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("What did she have to say?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("What else did her manager have to say she should change?"));
        Assert.Equal(FollowUpSpeakerReference.RelatedPerson,
            QuestionRouter.SpeakerReference("What else did her manager have to say she should change?"));
        Assert.True(QuestionRouter.AsksForMoreFromSpeaker("What else did she say?"));
        Assert.True(QuestionRouter.AsksForMoreFromSpeaker("What did she also say?"));
        Assert.True(QuestionRouter.AsksForMoreFromSpeaker("Did she say anything else?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("What else did her manager say she should change?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("What else did Bob say she should change?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("What did she actually say about the cutover?"));
        Assert.False(QuestionRouter.AsksForMoreFromSpeaker("Why did she add that?"));
        Assert.Equal(FollowUpSpeakerReference.SameSpeaker,
            QuestionRouter.SpeakerReference("What did she actually say about the cutover?"));
        Assert.Equal(FollowUpSpeakerReference.RelatedPerson,
            QuestionRouter.SpeakerReference("What else did her manager say she should change?"));
        Assert.Equal(FollowUpSpeakerReference.None,
            QuestionRouter.SpeakerReference("What else did Bob say she should change?"));
    }

    [Fact]
    public void AnEmptyIndexNeverClaimsUbiquity()
    {
        // No windows means no evidence either way, and "every term is ubiquitous" over an empty
        // index is vacuously true — which would route every question on an empty transcript to
        // a whole-transcript pass over nothing.
        var empty = new Bm25Retriever([]);
        Assert.False(empty.EveryTermIsUbiquitous("anything at all"));

        var decision = QuestionRouter.Route("anything at all", empty, wholeTranscriptIsAffordable: true);
        Assert.Equal(AnswerMode.Retrieval, decision.Mode);
    }

    [Fact]
    public void TheRoutingVocabularyMatchesBm25DocumentFrequency()
    {
        string[] lines = ["common 東京 rare rare rare", "common 東京 海", "third 海", "fourth"];
        var document = new TranscriptDocument
        {
            Segments = lines.Select((text, i) => new TranscriptSegment
            {
                Start = TimeSpan.FromMinutes(i),
                End = TimeSpan.FromMinutes(i + 1),
                Speaker = "Speaker 1",
                Text = text,
            }).ToArray(),
        };
        var cover = TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover);

        foreach (var windows in new[] { cover, cover.Take(3).ToArray(), [] })
        {
            var bm25 = new Bm25Retriever(windows);
            var vocabulary = new QuestionRoutingVocabulary(windows);
            foreach (var question in new[] { "common", "東京", "common 海", "rare", "common absent", "speaker", "" })
            {
                Assert.Equal(bm25.EveryTermIsUbiquitous(question), vocabulary.EveryTermIsUbiquitous(question));
            }
        }
    }

    [Fact]
    public void RoutingSkipsChecksThatCannotChangeItsDecision()
    {
        var summary = QuestionRouter.Route("Summarize the recording.",
            _ => throw new InvalidOperationException("A summary cue does not need an index."),
            () => true);
        var retrieval = QuestionRouter.Route("What did they say about the revenue?",
            _ => false,
            () => throw new InvalidOperationException("Retrieval does not size the whole transcript."));

        Assert.Equal(AnswerMode.WholeTranscript, summary.Mode);
        Assert.Equal(AnswerMode.Retrieval, retrieval.Mode);
    }
}
