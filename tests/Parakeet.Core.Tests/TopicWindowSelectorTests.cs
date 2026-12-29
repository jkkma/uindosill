using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public class TopicWindowSelectorTests
{
    [Fact]
    public void ADiscussionKeepsItsPronounOnlyElaborationAndBoundaryTurn()
    {
        // The subject is named once, followed by distinct points with no repeated keywords.
        // Other topics repeatedly say "remake" and use the question's conversational words.
        var text = Enumerable.Repeat("What did they say about the other remake?", 40).ToArray();
        text[0] = "The Silverfall remake trailer looks gorgeous.";
        text[1] = "Its surfaces are strangely moist.";
        text[2] = "His clothes have too many extraneous details.";
        text[3] = "They balance nostalgia with new visual ideas.";
        text[4] = "Their marketing focuses on lighting instead of useful information.";
        text[5] = "That is why the presentation tells us so little.";
        var cover = Cover(text);

        var selected = TopicWindowSelector.Select(cover,
            "what did they say about the Silverfall remake?", 32_000, maxWindows: 8);

        Assert.Equal(Enumerable.Range(1, 6), selected.Select(window => window.FirstSegment));
        Assert.All(selected, window => Assert.Same(cover[window.FirstSegment - 1], window));
    }

    [Fact]
    public void AOneWindowAllowanceKeepsTheDirectAnswerInsteadOfThePassageOpening()
    {
        var cover = Cover("Welcome.", "An unrelated story.", "A lengthy tangent.",
            "The Laurel cutoff is twenty dollars.", "More explanation.");

        var selected = TopicWindowSelector.Select(cover, "what is the Laurel cutoff?", 32_000, maxWindows: 1);

        Assert.Same(cover[3], Assert.Single(selected));
    }

    [Fact]
    public void AJoinedQueryTermOnlyMatchesAdjacentTranscriptWordsInOrder()
    {
        var cover = Cover("Chain supply was discussed.", "A supply or delivery chain.",
            "The supply chain stopped at the depot.");

        var selected = TopicWindowSelector.Select(cover, "supplychain", 32_000, maxWindows: 1);

        Assert.Same(cover[2], Assert.Single(selected));
        Assert.Empty(TopicWindowSelector.Select([cover[0], cover[1]], "supplychain", 32_000));
    }

    [Fact]
    public void TheHardCharacterAllowanceIncludesEveryCitationAndSeparator()
    {
        var cover = Cover("Laurel cutoff is twenty.", new string('x', 90), "Later explanation.");
        var budget = Cost(cover[0]) + Cost(cover[1]);

        var selected = TopicWindowSelector.Select(cover, "Laurel cutoff", budget);

        Assert.Equal(2, selected.Count);
        Assert.Equal(budget, selected.Sum(Cost));
        var error = Assert.Throws<InvalidOperationException>(() =>
            TopicWindowSelector.Select(cover, "Laurel cutoff", Cost(cover[0]) - 1));
        Assert.Contains("Matching transcript evidence", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => TopicWindowSelector.Select(cover, "Laurel cutoff", 0));
    }

    [Fact]
    public void AWindowThatDoesNotFitCannotBeSkippedToCreateAGapInThePassage()
    {
        var cover = Cover("Laurel cutoff.", new string('x', 2_000), "This also matters.");

        var selected = TopicWindowSelector.Select(cover, "Laurel cutoff", 100);

        Assert.Same(cover[0], Assert.Single(selected));
    }

    [Fact]
    public void NeighbouringPassagesKeepEachOriginalWindowOnlyOnceInTimeOrder()
    {
        var text = Enumerable.Repeat("A supporting explanation.", 12).ToArray();
        text[1] = "Laurel has an announcement.";
        text[6] = "Laurel has another announcement.";
        var cover = Cover(text);
        var duplicatedAndReversed = cover.Reverse().Concat(cover).ToArray();

        var selected = TopicWindowSelector.Select(duplicatedAndReversed, "Laurel", 32_000, maxWindows: 20);

        Assert.Equal(Enumerable.Range(1, 11), selected.Select(window => window.FirstSegment));
        Assert.Equal(selected.Count, selected.Select(window => window.CitationId).Distinct().Count());
    }

    [Fact]
    public void LiteralQuestionsMadeOnlyOfQuestionWordsStillFindEvidence()
    {
        var cover = Cover("The word they is a pronoun.", "We decided to ship on Friday.");

        var selected = TopicWindowSelector.Select(cover, "they", 32_000, maxWindows: 1);

        Assert.Same(cover[0], Assert.Single(selected));
        Assert.Same(cover[1], Assert.Single(
            TopicWindowSelector.Select(cover, "What did they decide?", 32_000, maxWindows: 1)));

        const string undecided = "We need to decide the schedule and that decision is hard because we decided nothing yet.";
        const string pricing = "We decided to lower pricing by ten percent.";
        foreach (var topicCover in new[] { Cover(undecided, pricing), Cover([undecided, .. Enumerable.Repeat("Break.", 9), pricing]) })
        {
            Assert.Same(topicCover[^1], Assert.Single(
                TopicWindowSelector.Select(topicCover, "What did they decide about pricing?", 32_000, maxWindows: 1)));
        }

        CheckTopicalDecisionTies();
    }

    private static void CheckTopicalDecisionTies()
    {
        const string question = "What did they decide about pricing?";
        const string approval = "Pricing will be $25 since the new rate was approved.";
        var adjacent = Cover("We must decide on a site.", "That decision was hard.",
            "She decides the schedule.", "We finally decided on transport.", approval);
        var distant = adjacent.Select((window, index) => window with
        {
            Start = TimeSpan.FromMinutes(index * 10),
            End = TimeSpan.FromMinutes(index * 10 + 1),
        }).ToArray();

        Assert.Same(adjacent[^1], Assert.Single(TopicWindowSelector.Select(adjacent, question, 32_000, maxWindows: 1)));
        Assert.Same(distant[^1], Assert.Single(TopicWindowSelector.Select(distant, question, 32_000, maxWindows: 4)));
        Assert.Equal(new[] { distant[0], distant[^1] }, TopicWindowSelector.Select(distant, question, 32_000,
            maxWindows: 2, referenceGroups: [[distant[0]]]));

        var modifiers = Cover("They ultimately and finally made a decision regarding the schedule.", approval);
        foreach (var topicalQuestion in new[] { "What decisions were made regarding pricing?",
            "What decision did they finally make on pricing?", "What did they ultimately decide about pricing?" })
        {
            Assert.Same(modifiers[1], Assert.Single(TopicWindowSelector.Select(modifiers, topicalQuestion, 32_000, maxWindows: 1)));
        }

        const string multiwordQuestion = "What did they decide concerning annual membership pricing?";
        var multiword = Cover("We explicitly decided on pricing.", "Annual membership pricing is now $25.");
        Assert.Same(multiword[1], Assert.Single(TopicWindowSelector.Select(multiword, multiwordQuestion, 32_000, maxWindows: 1)));

        CheckDecisionTopic("What pricing decision did they make on Friday?", "Lunch on Friday was pizza.",
            "We decided to lower pricing.");
        CheckDecisionTopic("What pricing decision did they make for the October rollout?", "We reviewed schedules for the October rollout.",
            "The October pricing decision lowered the fee to $25.");
        CheckDecisionTopic("What pricing decisions were made on subscriptions?", "We decided to cancel newsletter subscriptions.",
            "Annual pricing for subscriptions is $25.");
        CheckDecisionTopic("What did Bob decide about the budget?", "Alice: We decided to cut the budget.",
            "Bob: The budget is approved at $25.");

        const string silverfall = "Did they decide to ship Silverfall on Friday?";
        const string fireDrill = "On Friday we decided to hold a fire drill.";
        CheckDecisionTopic(silverfall, fireDrill, "We will ship the Silverfall patch on Friday.");
        CheckDecisionTopic(silverfall, fireDrill, "We will ship the Silverfall patch on Thursday.");

        CheckDecisionTopic("What decisions were made?", "They made sandwiches.", "The board decided on a site.");
        CheckDecisionTopic("What did they decide to make?", "The board decided on a site.", "They will make sandwiches.");
        CheckDecisionTopic("What do they make with flour?", "They debated buying flour.", "They make pastries from flour.");

        var prefix = Cover("The chair spoke about pricing.", "We reviewed the summer calendar.");
        Assert.Same(prefix[0], Assert.Single(TopicWindowSelector.Select(prefix,
            "What pricing decisions were made on subscriptions?", 32_000, maxWindows: 1)));
        Assert.Empty(TopicWindowSelector.Select(Cover("The new rate was approved at $25."), question, 32_000));
    }

    private static void CheckDecisionTopic(string question, string other, string expected)
    {
        var adjacent = Cover(other, expected);
        var distant = new[] { adjacent[0], adjacent[1] with { Start = TimeSpan.FromMinutes(10), End = TimeSpan.FromMinutes(11) } };
        foreach (var cover in new[] { adjacent, distant })
        {
            Assert.Same(cover[1], Assert.Single(TopicWindowSelector.Select(cover, question, 32_000, maxWindows: 1)));
        }
    }

    [Fact]
    public void NonEnglishQuestionsRetainTheirTerms()
    {
        var cover = Cover("讨论别的内容。", "银河计划成功。", "后来提供了更多细节。",
            "金の価格について相談しました。", "次の会議は金曜日に開きます。");

        var selected = TopicWindowSelector.Select(cover, "银河计划成功", 32_000, maxWindows: 1);

        Assert.Same(cover[1], Assert.Single(selected));
        Assert.Same(cover[4], Assert.Single(TopicWindowSelector.Select(cover, "金曜日", 32_000, maxWindows: 1)));
        Assert.Same(cover[4], Assert.Single(TopicWindowSelector.Select(cover, "次の会議はいつですか？", 32_000, maxWindows: 1)));
        Assert.Empty(new Bm25Retriever([cover[3]]).Retrieve("金曜日", 1));
    }

    [Fact]
    public void AbsentTermsAndEmptyInputsDoNotProduceUnrelatedEvidence()
    {
        var cover = Cover("Laurel explained the cutoff.");
        var missing = Cover("This evidence was not present.")[0];

        Assert.Empty(TopicWindowSelector.Select(cover, "silverfall", 32_000));
        Assert.Empty(TopicWindowSelector.Select(cover, "...", 32_000));
        Assert.Empty(TopicWindowSelector.Select([], "Laurel", 32_000));
        Assert.Empty(TopicWindowSelector.Select(cover, "Why?", 32_000, referenceGroups: [[]]));
        Assert.Empty(TopicWindowSelector.Select(cover, "Why?", 32_000, referenceGroups: [[cover[0], missing]]));
        Assert.Empty(TopicWindowSelector.Select(cover, "Why?", 32_000, additionalSpeakerWindows: [missing]));

        var literal = Cover("He asked why.");
        Assert.Same(literal[0], Assert.Single(TopicWindowSelector.Select(literal, "Why?", 32_000,
            referenceGroups: [[], [missing]], additionalSpeakerWindows: [missing])));
    }

    [Fact]
    public void ContextDoesNotJumpAcrossLongSilenceEvenWithinTheSamePassage()
    {
        var cover = new[]
        {
            new TranscriptWindow
            {
                FirstSegment = 1, LastSegment = 1,
                Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(30), Text = "Laurel cutoff.",
            },
            new TranscriptWindow
            {
                FirstSegment = 2, LastSegment = 2,
                Start = TimeSpan.FromMinutes(4), End = TimeSpan.FromMinutes(5), Text = "An unrelated later topic.",
            },
        };

        Assert.Same(cover[0], Assert.Single(TopicWindowSelector.Select(cover, "Laurel cutoff", 32_000)));

        var causal = Cover("Maria said the launch slipped because the team was understaffed.",
            "Welcome.", "An unrelated story.", "A lengthy tangent.", "A pause.",
            "June storms caused flooding on Oak Street.");
        IReadOnlyList<TranscriptWindow>[] references = [[causal[0]]];
        Assert.Same(causal[0], Assert.Single(TopicWindowSelector.Select(causal, "What caused that?",
            Cost(causal[0]), maxWindows: 1, referenceGroups: references)));
        var additional = new[] { causal[^1] };
        Assert.Same(causal[0], Assert.Single(TopicWindowSelector.Select(causal, "What else did she say?",
            32_000, maxWindows: 1, referenceGroups: references, additionalSpeakerWindows: additional)));

        var separated = Cover("The launch was delayed.", "An earlier revision.",
            "A schedule update.", "More planning.", "The date had moved.", "They postponed the launch.",
            "The supply shortage caused the launch delay.").Select((window, i) => window with
            {
                Start = TimeSpan.FromMinutes(i * 6),
                End = TimeSpan.FromMinutes(i * 6 + 1),
            }).ToArray();
        IReadOnlyList<TranscriptWindow>[] fourClaims = [[separated[0]], [separated[1]], [separated[2]], [separated[3]]];
        Assert.Contains(separated[6], TopicWindowSelector.Select(separated, "What caused that?",
            32_000, maxWindows: 4, referenceGroups: fourClaims));
        IReadOnlyList<TranscriptWindow>[] compoundClaims =
        [
            [separated[0], separated[5]],
            [separated[1], separated[2], separated[3], separated[4]],
        ];
        Assert.Equal([separated[0], separated[5], separated[6]],
            TopicWindowSelector.Select(separated, "What caused that?", 32_000, maxWindows: 4, referenceGroups: compoundClaims));
        Assert.Single(TopicWindowSelector.Select(separated, "Why?",
            32_000, maxWindows: 1, referenceGroups: compoundClaims));

        var nineWindows = Cover(Enumerable.Range(1, 9).Select(i => $"Transcript passage {i}.").ToArray());
        IReadOnlyList<TranscriptWindow>[] longClaim = [nineWindows];
        foreach (var capacity in new[] { 1, 4, 6, 8 })
        {
            Assert.Equal(nineWindows.Take(capacity), TopicWindowSelector.Select(nineWindows, "Why?",
                32_000, maxWindows: capacity, referenceGroups: longClaim));
        }

        var tightBudget = Cost(nineWindows[1]) + Cost(nineWindows[2]);
        var partial = TopicWindowSelector.Select(nineWindows, "Why?", tightBudget, maxWindows: 4,
            referenceGroups: longClaim, measureText: text => text == nineWindows[0].Text ? int.MaxValue : text.Length);
        Assert.Equal(nineWindows.Skip(1).Take(2), partial);
        Assert.Equal(tightBudget, partial.Sum(Cost));
        Assert.Empty(TopicWindowSelector.Select([], "Why?", tightBudget, maxWindows: 4, referenceGroups: longClaim));
        var oversized = Assert.Throws<InvalidOperationException>(() =>
            TopicWindowSelector.Select(nineWindows, "Why?", tightBudget, maxWindows: 4,
                referenceGroups: longClaim, measureText: _ => int.MaxValue));
        Assert.Contains("character budget", oversized.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EquallyRankedPassagesAreDeterministicAndRespectTheWindowCap()
    {
        var cover = Cover(Enumerable.Repeat("Laurel cutoff.", 30).ToArray());

        var first = TopicWindowSelector.Select(cover, "Laurel cutoff", 32_000, maxWindows: 8);
        var second = TopicWindowSelector.Select(cover, "Laurel cutoff", 32_000, maxWindows: 8);

        Assert.Equal(8, first.Count);
        Assert.Equal(first, second);
        Assert.Equal(1, first[0].FirstSegment);
    }

    [Fact]
    public void OutOfTimeOrderSegmentsDoNotTurnAnUnseenIdGapIntoACitation()
    {
        var document = new TranscriptDocument
        {
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(20), Text = "Laurel cutoff." },
                new() { Start = TimeSpan.FromMinutes(10), End = TimeSpan.FromMinutes(11), Text = "A different topic." },
                new() { Start = TimeSpan.FromSeconds(20), End = TimeSpan.FromSeconds(40), Text = "The explanation continues." },
            ],
            AudioDuration = TimeSpan.FromMinutes(11),
        };
        var cover = TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover);

        var selected = TopicWindowSelector.Select(cover, "Laurel cutoff", 32_000);

        Assert.Equal(new[] { "S1", "S3" }, selected.Select(window => window.CitationId));
        Assert.All(selected, window => Assert.Equal(window,
            TranscriptWindowBuilder.FromRun(document, window.FirstSegment, window.LastSegment)));
    }

    private static int Cost(TranscriptWindow window) => window.Text.Length + window.CitationId.Length + 4;

    private static IReadOnlyList<TranscriptWindow> Cover(params string[] text)
    {
        var document = new TranscriptDocument
        {
            Segments = text.Select((line, index) => new TranscriptSegment
            {
                Start = TimeSpan.FromMinutes(index),
                End = TimeSpan.FromMinutes(index + 1),
                Text = line,
            }).ToArray(),
            AudioDuration = TimeSpan.FromMinutes(text.Length),
        };
        return TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover);
    }
}
