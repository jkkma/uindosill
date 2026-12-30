using Parakeet.App.ViewModels;
using Parakeet.Core.Answers;
using Parakeet.Core.Jobs;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public partial class AskChatTests
{
    [Theory]
    [InlineData("Who approved the Orion lease at the start?", "Leila reported the opening approval. [S2]", null)]
    [InlineData("Who approved the Orion lease at the start?", "Maria approved the Orion lease. [S2]", null)]
    [InlineData("Who approved the Orion lease at the start?", "Maria approved the Orion lease. [S1]", "Maria")]
    [InlineData("Who approved the Orion lease at the start?", "Maria approved the Orion lease.\n"
        + "- Approval: Maria described her group's approval of the Orion lease. [S1]\n"
        + "- Recollection: Leila reported the opening approval. [S2]", "Maria")]
    [InlineData("Who approved the Orion lease at the start?", "Leila approved the Orion lease. [S3]", null)]
    [InlineData("Who reported that the Orion lease was approved?", "Leila reported the opening approval. [S2]", "Leila")]
    public async Task ActorFollowUpsRequireEvidenceForTheActorAndSeparateLaterReports(
        string question, string firstReply, string? expectedSpeaker)
    {
        const string followUp = "What did she say about pricing?";
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            request.Question == question ? firstReply : "The pricing sheet is ready. [S4]"));
        var chat = OpenFixture(SpeakerFixture(
            (0, "Maria", "At the start, we approved the Orion lease."),
            (300, "Leila", "The Orion lease was approved in the opening vote."),
            (600, "Leila", "I approved the new Orion lease later."),
            (900, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, question);
        Assert.False(chat.Entries[^1].Abstained);
        Assert.Contains(provider.Requests[^1].Evidence, window => window.CitationId == "S1");
        Assert.Contains(provider.Requests[^1].Evidence, window => window.CitationId == "S2");
        if (expectedSpeaker is null)
        {
            Assert.Contains("include their name", chat.Entries[^1].ReferenceNotice, StringComparison.Ordinal);
        }

        await AskAsync(chat, followUp);
        if (expectedSpeaker is null)
        {
            Assert.Single(provider.Requests);
            Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
        }
        else
        {
            var turn = provider.Requests[^1].PreviousTurn;
            Assert.Equal(expectedSpeaker, turn?.Speaker);
            Assert.Contains($"Using {expectedSpeaker}", chat.Entries[^1].ReferenceNotice, StringComparison.Ordinal);
            if (firstReply.Contains('\n'))
            {
                Assert.DoesNotContain("Maria approved the Orion lease.", turn!.Answer, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    // Checked evidence attached to an explicit attribution does not hide that attribution.
    [InlineData("- Maria approved the Orion lease. «At the start, we approved the Orion lease.» [S1]", true)]
    [InlineData("- Maria approved the Orion lease «we approved the Orion lease» «At the start» [S1]", true)]
    [InlineData("- Maria approved the Orion lease. «The Orion lease was approved in the opening vote.» [S1, S2]", true)]
    // The quote alone, or a later reporter's quote, does not say who acted.
    [InlineData("- «At the start, we approved the Orion lease.» [S1]", false)]
    [InlineData("- The Orion lease was approved. «At the start, we approved the Orion lease.» [S1]", false)]
    [InlineData("- Leila approved the Orion lease. «The Orion lease was approved in the opening vote.» [S2]", false)]
    [InlineData("- Leila approved the Orion lease. «At the start, we approved the Orion lease.» [S1]", false)]
    // The statement around the quote keeps its own condition or denial.
    [InlineData("- Maria approved the Orion lease «we approved the Orion lease» but not at the start. [S1]", false)]
    [InlineData("- If «we approved the Orion lease» Maria approved the Orion lease. [S1]", false)]
    // The speaker's own "we" supports stated involvement, not a passive report of the outcome.
    [InlineData("Maria was part of the group that approved the Orion lease. [S1]", true)]
    [InlineData("Maria and her team approved the Orion lease. [S1]\n- Members: The other members are not named. [S1]", true)]
    [InlineData("Maria stated that the group approved the Orion lease. [S1]\n- Leila later reported the vote. [S2]", true)]
    [InlineData("- Maria announced that the lease was approved. «At the start, we approved the Orion lease.» [S1]", false)]
    [InlineData("Maria's team approved the Orion lease. [S1]", false)]
    [InlineData("Maria was approved for the Orion lease. [S1]", false)]
    [InlineData("Maria said that Leila approved the Orion lease. [S1]", false)]
    [InlineData("Leila was part of the group that approved the Orion lease. [S2]", false)]
    [InlineData("Leila stated that they approved the Orion lease. [S1, S2]", false)]
    [InlineData("Maria was part of the group that approved the Orion lease. [S2]", false)]
    // Unmatched evidence and ordinary quoted wording are still refused.
    [InlineData("- Maria approved the Orion lease. «At the start, I approved the Orion lease.» [S1]", false)]
    [InlineData("- Maria approved the Orion lease. “At the start, we approved the Orion lease.” [S1]", false)]
    public async Task CheckedEvidenceQuotesNeitherHideNorReplaceTheActorStatement(string firstReply, bool resolves)
    {
        const string question = "Who approved the Orion lease at the start?";
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            request.Question == question ? firstReply : "The pricing sheet is ready. [S3]"));
        var chat = OpenFixture(SpeakerFixture(
            (0, "Maria", "At the start, we approved the Orion lease."),
            (300, "Leila", "The Orion lease was approved in the opening vote."),
            (600, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, question);
        await AskAsync(chat, "What did she say about pricing?");

        if (resolves)
        {
            Assert.Equal("Maria", provider.Requests[^1].PreviousTurn?.Speaker);
        }
        else
        {
            Assert.Single(provider.Requests);
            Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("I approved the Orion lease.", "I approved the Orion lease too.")]
    [InlineData("I approved the Orion renovation.", "The Orion lease was approved.")]
    [InlineData("I allegedly approved the Orion lease.", "The Orion lease was approved.")]
    [InlineData("Leila read the memo. “I approved the Orion lease.”", "The Orion lease was approved.")]
    [InlineData("Leila read the memo. 'I approved the Orion lease.'", "The Orion lease was approved.")]
    [InlineData("I never approved the Orion lease.", "The Orion lease was approved.")]
    public async Task CompetingOrUnsupportedActorsDoNotAcquireASpeakerReference(string first, string second)
    {
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(
            "Maria approved the Orion lease. [S1, S2]"));
        var chat = OpenFixture(SpeakerFixture((0, "Maria", first), (300, "Leila", second),
            (600, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, "Who approved the Orion lease?");
        await AskAsync(chat, "What did she say about pricing?");

        Assert.Single(provider.Requests);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitNamedTestimonyCanEstablishTheActorWithoutPromotingTheNarrator()
    {
        const string question = "Who approved the Orion lease?";
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question == question
            ? "Maria approved the Orion lease. [S1]"
            : "The pricing sheet is ready. [S2]"));
        var chat = OpenFixture(SpeakerFixture((0, "Leila", "Maria approved the Orion lease."),
            (300, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, question);
        await AskAsync(chat, "What did she say about pricing?");

        Assert.Equal("Maria", provider.Requests[^1].PreviousTurn?.Speaker);
        Assert.Contains(provider.Requests[^1].Evidence, window => window.CitationId == "S2");
    }

    [Fact]
    public async Task SomeoneElsesNamedTestimonyDoesNotSupportGroupInvolvement()
    {
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(
            "Maria stated that the group approved the Orion lease. [S1]"));
        var chat = OpenFixture(SpeakerFixture((0, "Leila", "Maria approved the Orion lease."),
            (300, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, "Who approved the Orion lease?");
        await AskAsync(chat, "What did she say about pricing?");

        Assert.Single(provider.Requests);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscussingTheUnresolvedActionDoesNotPromoteItsReporterIntoTheConversationSubject()
    {
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(request.Question switch
        {
            "What did Maria say about pricing?" => "The pricing sheet is ready. [S2]",
            "Why?" => "Leila described the opening vote. [S1]",
            _ => "Leila reported that the lease was approved. [S1]",
        }));
        var chat = OpenFixture(SpeakerFixture((0, "Leila", "The Orion lease was approved in the opening vote."),
            (300, "Maria", "The Orion pricing sheet is ready.")), provider);

        await AskAsync(chat, "What did Maria say about pricing?");
        await AskAsync(chat, "Who approved the Orion lease?");
        await AskAsync(chat, "Why?");
        Assert.Equal("Who approved the Orion lease?", provider.Requests[^1].PreviousTurn?.Question);
        Assert.Null(provider.Requests[^1].PreviousTurn?.Speaker);

        await AskAsync(chat, "What did she say about pricing?");
        Assert.Equal(3, provider.Requests.Count);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("They said «returns fell by +5%» [S1]", "returns fell by −5%")]
    [InlineData("They said 'returns fell by +5%' [S1]", "returns fell by −5%")]
    [InlineData("At 45:05 they described falling returns. [S1]", "returns fell by −5%")]
    [InlineData("They described falling returns. [S1] [S2–S3]", "returns fell by −5%")]
    public async Task UnverifiedClaimsStayOutOfTheNextAsk(string reply, string source)
    {
        var transcript = GroundingTranscript(source);
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(reply));
        var chat = OpenFixture(transcript, provider);

        await AskAsync(chat, "What did they say about returns?");
        await AskAsync(chat, "Explain that detail about returns.");

        Assert.Equal(2, provider.Requests.Count);
        Assert.Null(provider.Requests[1].PreviousTurn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnansweredNamedSpeakerChangeNeverReusesTheEarlierSpeaker(bool mentionsTom)
    {
        var transcript = SpeakerFixture(
            (0, "Maria", "The budget was approved."),
            mentionsTom ? (90, "Tom", "I checked the layoffs schedule.")
                : (90, "Maria", "The office will move."));

        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            request.Question.Contains("layoffs", StringComparison.Ordinal) ? "NOT_IN_TRANSCRIPT"
                : "The budget was approved. [S1]"));
        var chat = OpenFixture(transcript, provider);

        await EstablishMariaReference(chat, provider);
        var requestsBeforeTom = provider.Requests.Count;
        await AskAsync(chat, "What did Tom say about layoffs?");
        var tom = chat.Entries[^1];
        Assert.True(tom.Abstained);
        Assert.Null(tom.Failure);
        Assert.Equal(mentionsTom, tom.CanCopy);
        Assert.Equal(requestsBeforeTom + (mentionsTom ? 1 : 0), provider.Requests.Count);
        var requests = provider.Requests.Count;
        await AskAsync(chat, "What else did he say?");

        Assert.Equal(requests, provider.Requests.Count);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("How did Maria’s team react to her proposal?")]
    [InlineData("Why did Maria’s team reject her proposal?")]
    [InlineData("Did Maria’s team support her proposal?")]
    [InlineData("How did Maria present her proposal?")]
    [InlineData("Why did Maria schedule her proposal review?")]
    public async Task ANameAndPossessivePronounDoNotInheritAnUnrelatedSpeaker(string question)
    {
        var provider = new SectionAnswerProvider((request, _, _) => Task.FromResult(
            request.Question.Contains("spending", StringComparison.Ordinal)
                ? "Bob said spending needs to be reduced. [S1]"
                : "Maria's team liked the proposal. [S2]"));
        var chat = OpenFixture(SpeakerFixture((0, "Bob", "Spending needs to be reduced."),
            (90, "Maria", "My team liked the proposal.")), provider);

        await AskAsync(chat, "What did Bob say about spending?");
        await AskAsync(chat, question);

        var request = provider.Requests[^1];
        Assert.Null(request.PreviousTurn);
        Assert.Contains(request.Evidence, window => window.CitationId == "S2");
    }

    [Theory]
    [InlineData("abstain")]
    [InlineData("empty")]
    [InlineData("failure")]
    [InlineData("stop")]
    [InlineData("whole")]
    public async Task AnExplicitNewSpeakerReplacesTheReferenceAcrossCompletionPaths(string outcome)
    {
        const string tomQuestion = "Did Tom announce layoffs?";
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new SectionAnswerProvider(async (request, _, ct) =>
        {
            if (request.Question != tomQuestion)
            {
                return "The budget was approved. [S1]";
            }

            if (outcome == "stop")
            {
                running.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            return outcome switch
            {
                "failure" => throw new InvalidOperationException("Synthetic server failure."),
                "empty" => string.Empty,
                _ => AnswerParser.AbstainSentinel,
            };
        });
        var chat = OpenFixture(SpeakerFixture((0, "Maria", "The budget was approved."),
            (600, "Tom", "I scheduled a meeting about layoffs.")), provider);
        await EstablishMariaReference(chat, provider);

        if (outcome == "whole")
        {
            provider.ModePreference = Parakeet.App.Services.AskModePreference.WholeTranscript;
        }

        var timeout = TimeSpan.FromSeconds(5);
        chat.QuestionText = tomQuestion;
        var pending = chat.AskCommand.ExecuteAsync(null);
        try
        {
            if (outcome == "stop")
            {
                await running.Task.WaitAsync(timeout);
                chat.StopCommand.Execute(null);
            }
            await pending.WaitAsync(timeout);
        }
        finally
        {
            release.TrySetCanceled();
        }

        var tom = chat.Entries[^1];
        Assert.Equal(tomQuestion, tom.Question);
        Assert.Equal(tomQuestion, provider.Requests[^1].Question);
        Assert.Equal(outcome == "whole" ? AnswerMode.WholeTranscript : AnswerMode.Retrieval, provider.Requests[^1].Mode);
        if (outcome is "abstain" or "whole")
        {
            Assert.True(tom.Abstained);
            Assert.Null(tom.Failure);
            Assert.True(tom.CanCopy);
        }
        else
        {
            Assert.False(tom.Abstained);
            Assert.Equal(outcome switch
            {
                "failure" => "Synthetic server failure.",
                "stop" => "Stopped.",
                _ => "The model produced no answer. Ask again, or ask differently.",
            }, tom.Failure);
        }

        provider.ModePreference = Parakeet.App.Services.AskModePreference.Automatic;
        var requestCount = provider.Requests.Count;
        await AskAsync(chat, "What else did he say?");
        Assert.Equal(requestCount, provider.Requests.Count);
        Assert.Contains("Who are you asking about", chat.Entries[^1].AbstainedText, StringComparison.Ordinal);
    }

    private static async Task EstablishMariaReference(AskChatViewModel chat, SectionAnswerProvider provider)
    {
        const string opening = "What did Maria say about the budget?";
        await AskAsync(chat, opening);
        var maria = Assert.Single(chat.Entries);
        Assert.Null(maria.Failure);
        Assert.False(maria.Abstained);
        var citations = maria.Bullets.SelectMany(bullet => bullet.Citations).Concat(maria.Lead?.Citations ?? []);
        Assert.Contains(citations, chip => chip.IsResolved);

        const string probe = "What else did she say?";
        await AskAsync(chat, probe);
        var followUp = provider.Requests[^1];
        Assert.Equal(probe, followUp.Question);
        Assert.Equal(opening, followUp.PreviousTurn?.Question);
        Assert.Equal("Maria", followUp.PreviousTurn?.Speaker);
        Assert.Null(chat.Entries[^1].Failure);
        Assert.False(chat.Entries[^1].Abstained);
    }

    [Fact]
    public async Task BroaderSearchKeepsTheSelectedRowsReferenceAndWaitsForTheCurrentAsk()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new SectionAnswerProvider(async (request, _, ct) =>
        {
            if (request.Question.Contains("sales", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return "Sales were strong. [S3]";
            }

            return "The budget was approved. [S1]";
        });
        var chat = OpenFixture(SpeakerFixture((0, "Bob", "The budget was approved."),
            (600, "Bob", "We are moving offices."),
            (1200, "Maria", "Sales were strong.")), provider);
        await AskAsync(chat, "What did Bob say about the budget?");
        await AskAsync(chat, "What else did he say?");
        var earlier = chat.Entries[^1];
        Assert.True(earlier.SearchMoreCommand.CanExecute(null));

        chat.QuestionText = "What did Maria say about sales?";
        var pending = chat.AskCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(earlier.OffersBroaderSearch);
            Assert.False(earlier.SearchMoreCommand.CanExecute(null));
        }
        finally
        {
            resume.TrySetResult();
            await pending;
        }

        Assert.True(earlier.SearchMoreCommand.CanExecute(null));
        await earlier.SearchMoreCommand.ExecuteAsync(null);
        Assert.Equal("Bob", provider.Requests[^1].PreviousTurn?.Speaker);
        Assert.Equal(AnswerMode.WholeTranscript, provider.Requests[^1].Mode);
    }

    [Fact]
    public async Task ClaimSupportWarningsReachTheClipboardAndKeepContradictionsOutOfHistory()
    {
        var provider = new SectionAnswerProvider((_, index, _) => Task.FromResult(index == 1
            ? "The budget was approved unanimously despite saying «budget was rejected unanimously» [S1]"
            : "The budget was rejected. [S1]"));
        var chat = OpenFixture(GroundingTranscript("The budget was rejected unanimously."), provider);
        string? copied = null;
        chat.CopyToClipboard = text => { copied = text; return Task.CompletedTask; };

        await AskAsync(chat, "What happened to the budget?");
        var entry = Assert.Single(chat.Entries);
        Assert.True(Assert.Single(entry.Lead!.Citations).IsResolved);
        Assert.Contains("conflicts", entry.Lead.QuoteCaveat, StringComparison.Ordinal);
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.Contains("conflicts", copied, StringComparison.Ordinal);
        Assert.Contains("Question asked on", copied, StringComparison.Ordinal);

        await AskAsync(chat, "And the budget?");
        Assert.Null(provider.Requests[^1].PreviousTurn);
    }

    [Fact]
    public async Task CompoundCitationWithoutIndependentSupportDoesNotYieldAnIsolatedPlaybackTime()
    {
        var transcript = GroundingTranscript(
            "The meeting opened with the quarterly budget review.",
            "Maria presented the axolotl conservation project.");
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(
            "Maria presented the axolotl conservation project. [S1]"));
        var chat = OpenFixture(transcript, provider);
        string? copy = null;
        chat.CopyToClipboard = text =>
        {
            copy = text;
            return Task.CompletedTask;
        };

        await AskAsync(chat, "What did Maria present?");
        var entry = Assert.Single(chat.Entries);
        var chip = Assert.Single(entry.Lead!.Citations);
        Assert.Equal("S1-S2", Assert.Single(Assert.Single(provider.Requests).Evidence).CitationId);
        Assert.True(chip.SeekCommand.CanExecute(null));
        Assert.Equal("Full passage 00:00–00:20", chip.Display);
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.DoesNotContain("00:00–00:10", copy, StringComparison.Ordinal);
        Assert.Contains("unsupported part of a source label", copy, StringComparison.Ordinal);
        Assert.Contains("[full source passage 00:00–00:20]", copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportedRevenueUsesTheSupportingSpeechInsteadOfTheModelCostCitation()
    {
        var lines = new (double Start, double End, string Speaker, string Text)[]
        {
            (1430.46, 1432.44, "Speaker 5", "Over to you, Anat."),
            (1433.76, 1451.1, "Speaker 6", "I will start with the results at the alphabet level and will then cover our segment results."),
            (1451.49, 1467.39, "Speaker 6", "We had a strong third quarter, delivering our thirteenth consecutive quarter of double-digit revenue growth. Consolidated revenues were 127.6 billion dollars, up 25% in both reported and constant currency."),
            (1467.39, 1471.2, "Speaker 6", "Total cost of revenue was 51.4 billion dollars."),
            (1471.2, 1473.03, "Speaker 6", "Up 24%."),
            (1473.09, 1477.5, "Speaker 6", "Tech was 16.4 billion dollars, up 10%."),
        };
        var transcript = new TranscriptDocument
        {
            Segments = lines.Select(line => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(line.Start), End = TimeSpan.FromSeconds(line.End),
                Speaker = line.Speaker, Text = line.Text,
            }).ToArray(),
        };
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(
            "Alphabet's consolidated revenues were 127.6 billion dollars, representing a 25% increase in both reported and constant currency [S6].\n"
            + "- The growth in consolidated revenues was 25% in both reported and constant currency [S6]."));
        var chat = OpenFixture(transcript, provider);
        string? copy = null;
        chat.CopyToClipboard = text => { copy = text; return Task.CompletedTask; };

        await AskAsync(chat, "What were Alphabet's consolidated revenues and growth in Q3?");
        var entry = Assert.Single(chat.Entries);
        Assert.Contains(Assert.Single(provider.Requests).Evidence, window => window.CitationId == "S2-S6");
        var lead = Assert.IsType<AnswerBulletViewModel>(entry.Lead);
        var detail = Assert.Single(entry.Bullets);
        Assert.False(lead.IsUncited);
        Assert.False(detail.IsUncited);
        Assert.Null(lead.QuoteCaveat);
        Assert.Null(detail.QuoteCaveat);
        var leadChip = Assert.Single(lead.Citations);
        var detailChip = Assert.Single(detail.Citations);
        Assert.Equal("23:53–24:27", leadChip.Display);
        Assert.Equal("24:11–24:27", detailChip.Display);
        Assert.Contains("Located the supporting range", leadChip.Detail, StringComparison.Ordinal);
        Assert.True(detailChip.SeekCommand.CanExecute(null));
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.Contains("24:11–24:27", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("24:33", copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedAndMissingClipboardCanBeRetriedOnTheSameAnswer()
    {
        var chat = OpenFixture(GroundingTranscript("The budget was approved."),
            new SectionAnswerProvider((_, _, _) => Task.FromResult("- The budget was approved. [S1]")));
        await AskAsync(chat, "What happened to the budget?");
        var entry = Assert.Single(chat.Entries);

        await entry.CopyCommand.ExecuteAsync(null);
        Assert.NotNull(entry.CopyFailure);
        Assert.True(entry.CopyCommand.CanExecute(null));

        chat.CopyToClipboard = _ => throw new InvalidOperationException("Test clipboard error.");
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.NotNull(entry.CopyFailure);
        Assert.True(entry.CopyCommand.CanExecute(null));
        Assert.Null(entry.Failure);

        string? copy = null;
        chat.CopyToClipboard = text =>
        {
            copy = text;
            return Task.CompletedTask;
        };
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.Null(entry.CopyFailure);
        Assert.Contains("The budget was approved.", copy, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ComputeBackend.Cpu, "cpu", "original transcript")]
    [InlineData(ComputeBackend.Vulkan, "vulkan build (offload unverified)", "tidied transcript by fixture-tidier")]
    [InlineData(ComputeBackend.Cuda, "cuda build (offload unverified)", "English translation by fixture-translator")]
    public async Task CopyIdentifiesTheEvidenceVersionAndServerBuild(ComputeBackend backend, string build, string version)
    {
        var source = GroundingTranscript("The budget was approved.");
        var document = backend switch
        {
            ComputeBackend.Vulkan => source with { TidyModelId = "fixture-tidier" },
            ComputeBackend.Cuda => source with
            {
                TranslatedTo = "en", TranslationModelId = "fixture-translator", TidyModelId = "fixture-tidier",
            },
            _ => source,
        };
        var answer = AnswerParser.Parse("- The budget was approved. [S1]") with { Backend = backend };
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, CitationValidator.Validate(answer, document), [], document, _ => { });
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Contains(build, entry.ModelLine, StringComparison.Ordinal);
        Assert.Contains(version, entry.ModelLine, StringComparison.Ordinal);
        Assert.Contains(build, copy, StringComparison.Ordinal);
        Assert.Contains(version, copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyKeepsSpokenClockTextAndReplacesModelAuthoredTime()
    {
        var transcript = GroundingTranscript("The meeting starts at 08:30.");
        var answer = AnswerParser.Parse("- It starts at 08:30, mentioned at 45:05 [S1]");
        var validation = CitationValidator.Validate(answer, transcript);
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, validation, [], transcript, _ => { });
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Contains("08:30", Assert.Single(entry.Bullets).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("45:05", Assert.Single(entry.Bullets).Text, StringComparison.Ordinal);
        Assert.Contains("08:30", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("45:05", copy, StringComparison.Ordinal);
        Assert.Contains("[unverified time]", copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidCitationChipsNeverSeekOrExportPlaybackTimes()
    {
        var transcript = GroundingTranscript("Late remarks.", "Earlier remarks.", "", "Beyond the recording.");
        transcript = transcript with
        {
            AudioDuration = TimeSpan.FromSeconds(28),
            Segments =
            [
                transcript.Segments[0] with { Start = TimeSpan.FromSeconds(22), End = TimeSpan.FromSeconds(24) },
                transcript.Segments[1],
                transcript.Segments[2],
                transcript.Segments[3],
            ],
        };
        var answer = AnswerParser.Parse("- Reverse [S1-S2]\n- No speech [S3]\n- Past ending [S4]");
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript,
            _ => throw new InvalidOperationException("Invalid source sought."));
        await entry.CopyCommand.ExecuteAsync(null);

        var chips = entry.Bullets.SelectMany(bullet => bullet.Citations).ToArray();
        Assert.Equal(3, chips.Length);
        Assert.All(chips, chip =>
        {
            Assert.False(chip.SeekCommand.CanExecute(null));
            Assert.Equal("?", chip.Display);
            chip.SeekCommand.Execute(null);
        });
        Assert.DoesNotContain("00:", copy, StringComparison.Ordinal);
        Assert.Contains("invalid timestamps", copy, StringComparison.Ordinal);
        Assert.Contains("contains no transcript text", copy, StringComparison.Ordinal);
        Assert.Contains("extends past the end", copy, StringComparison.Ordinal);
    }

    private static TranscriptDocument GroundingTranscript(params string[] lines) =>
        TranscriptFixtures.Transcript(lines);
}
