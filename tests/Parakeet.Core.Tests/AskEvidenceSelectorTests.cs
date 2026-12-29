using Parakeet.Core.Answers;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public sealed class AskEvidenceSelectorTests
{
    private const string AtlasQuestion = "What was the Atlas rollout decision and its cost?";

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void SeparateFactsAreReservedBeforeExpandingTheFirstRegion(int depth)
    {
        var cover = Atlas();
        var ranked = AskEvidenceSelector.SelectRanked(cover, AtlasQuestion, depth);
        var prompt = AskEvidenceSelector.Select(cover, AtlasQuestion, depth);

        Assert.Equal(["S1", "S7"], ranked.Take(2).Select(window => window.CitationId).Order());
        Assert.Equal(["S1", "S2", "S7"], prompt.Select(window => window.CitationId));
        Assert.Equal(prompt, ranked.OrderBy(window => window.Start));

        var budget = new[] { cover[0], cover[6] }.Sum(window => window.Text.Length + window.CitationId.Length + 4);
        var tight = TopicWindowSelector.Select(cover, AtlasQuestion, budget, depth);
        Assert.Equal(["S1", "S7"], tight.Select(window => window.CitationId));
    }

    [Fact]
    public void AReversalAndAnEarlierProposalSurviveNearbyRepeatedMentions()
    {
        var cover = Cover(
            (0, "The Cedar supplier proposal will replace Willow.", null),
            (65, "Cedar supplier proposal, draft two.", null),
            (130, "Cedar supplier proposal, draft three.", null),
            (195, "Cedar supplier proposal, draft four.", null),
            (940, "We rejected Cedar and kept Willow.", null),
            (1800, "Willow is still the supplier.", null));
        var ranked = AskEvidenceSelector.SelectRanked(cover, "Did the Cedar supplier proposal replace Willow?", 4);

        Assert.Contains(cover[0], ranked);
        Assert.Contains(cover[4], ranked);
        Assert.Contains(cover[5], ranked);
    }

    [Fact]
    public void CloselyRelatedTurnsOnEitherSideOfFiveMinutesAreKept()
    {
        var cover = Cover(
            (100, "An isolated pricing announcement.", null),
            (289, "The Bluebird pricing proposal was withdrawn.", null),
            (304, "Instead we approved the revised rate.", null),
            (500, "Everyone leaves.", null));

        var selected = AskEvidenceSelector.Select(cover, "What Bluebird pricing proposal was approved?", 2);
        Assert.Equal([cover[1], cover[2]], selected);
    }

    [Fact]
    public void DisplayLabelsNeverBecomeSpokenWordsOrDigitsButExplicitNamesRemainSearchable()
    {
        var cover = Cover(
            (0, "Welcome.", "Speaker 1"),
            (12, "Good afternoon.", null),
            (300, "Another item.", "SPEAKER_02"),
            (620, "The launch was cancelled.", "Amelia"),
            (980, "The host will join.", "3"));

        Assert.Equal("Speaker 1: Welcome. Unknown speaker: Good afternoon.", cover[0].Text);
        foreach (var query in new[] { "What did the speaker say about unicorns?", "1", "02", "3", "unknown" })
        {
            Assert.Empty(AskEvidenceSelector.Select(cover, query));
        }

        Assert.Equal("S4", Assert.Single(AskEvidenceSelector.Select(cover, "What did Amelia say?")).CitationId);
        Assert.Equal("S1-S2", Assert.Single(AskEvidenceSelector.Select(cover, "What did Speaker 1 say?")).CitationId);
        Assert.Empty(AskEvidenceSelector.Select(cover, "What did Speaker 1 say about unicorns?"));
        Assert.Empty(AskEvidenceSelector.Select(cover, "What did Amelia say about unicorns?"));
        var index = new Bm25Retriever(cover);
        foreach (var term in new[] { "speaker", "1", "02", "unknown", "3" })
        {
            Assert.Equal(0, index.DocumentFrequency(term));
        }
        Assert.Equal(1, index.DocumentFrequency("amelia"));

        var spoken = Cover((0, "The speaker cost 1 dollar.", "Speaker 2"));
        Assert.Single(AskEvidenceSelector.Select(spoken, "1"));
        Assert.Single(AskEvidenceSelector.Select(spoken, "speaker"));
        Assert.Equal(1, new Bm25Retriever(spoken).DocumentFrequency("speaker"));
        Assert.Single(AskEvidenceSelector.Select(Cover((0, "The vote is tomorrow.", "Will")), "What did Will say?"));
    }

    [Theory]
    [InlineData("¿Qué dijo el ponente sobre los unicornios?", "El orador dijo que el presupuesto fue aprobado.")]
    [InlineData("Qu’a dit le locuteur sur les licornes ?", "Le locuteur a dit que les prix changent.")]
    [InlineData("Was hat der Sprecher über Einhörner gesagt?", "Der Sprecher hat etwas über die Zahlen gesagt.")]
    [InlineData("Wat zei de spreker over eenhoorns?", "De spreker zei iets over de begroting.")]
    [InlineData("Τι είπε ο ομιλητής για μονόκερους;", "Ο ομιλητής είπε κάτι για το έργο.")]
    [InlineData("Co powiedział mówca o jednorożcach?", "Mówca powiedział coś o planie.")]
    [InlineData("Người nói đã nói gì về kỳ lân?", "Họ đã nói về dự án.")]
    [InlineData("ユニコーンについて何と言いましたか？", "予算について話しました。明日です。")]
    [InlineData("他们关于独角兽说了什么？", "他们关于预算说了什么？")]
    [InlineData("화자는 유니콘에 대해 무엇이라고 말했나요?", "화자는 예산에 대해 말했나요?")]
    public void SharedMultilingualQuestionScaffoldingDoesNotCreateHits(string question, string unrelated)
    {
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, unrelated, null)), question));
    }

    [Theory]
    [InlineData("What risks did they mention?", "A supply risk remained.")]
    [InlineData("When was it shipped?", "We plan to ship Friday.")]
    [InlineData("Which policies changed?", "The first policy was unpopular.")]
    [InlineData("What is the rollout?", "We roll out the package Tuesday.")]
    [InlineData("Was the roll out delayed?", "The rollout begins today.")]
    [InlineData("Where is the greenhouse?", "The green house is empty.")]
    [InlineData("Which Silverfall?", "We will discuss Silvrfall first.")]
    [InlineData("What about Silverfall?", "The Silvefrall remake is out.")]
    [InlineData("¿Qué dijo sobre la migración?", "La migracion fue aprobada.")]
    [InlineData("What did Jose say?", "José approved the purchase.")]
    public void ConservativeVariantsFindSpeechWithoutRelaxingVerbatimChecks(string question, string speech)
    {
        Assert.Single(AskEvidenceSelector.Select(Cover((0, speech, null)), question));
        Assert.False(SearchTokenizer.ContainsNormalized("The green house", "greenhouse"));
        Assert.False(SearchTokenizer.ContainsNormalized("José", "Jose"));
    }

    [Fact]
    public void ConservativeVariantsRequireAnUnambiguousMatch()
    {
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, "The shop closed.", null)), "ship"));
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, "The limit is 199999.", null)), "199998"));
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, "The labels are starling and starting.", null)), "starring"));
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, "Si vuelves.", null)), "sí"));
        var explicitHit = Cover((0, "The label is starling.", null), (600, "The label is starring.", null));
        Assert.Equal(explicitHit[1], Assert.Single(AskEvidenceSelector.Select(explicitHit, "starring")));

        var compounds = Cover((0, "Chain supply was discussed.", null),
            (600, "A supply or delivery chain.", null), (1200, "The supply chain stopped at the depot.", null));
        Assert.Same(compounds[2], Assert.Single(AskEvidenceSelector.Select(compounds, "supplychain", maxWindows: 1)));
        Assert.Empty(AskEvidenceSelector.Select([compounds[0], compounds[1]], "supplychain"));
    }

    [Fact]
    public void QuestionFramingDoesNotCreateARemoteMatch()
    {
        var cover = Cover((0, "I met with the project leads.", null),
            (600, "The tooling rollout was paused.", null));
        Assert.Equal(cover[1], Assert.Single(AskEvidenceSelector.Select(cover, "What happened with the tooling rollout?")));
        // A semantic paraphrase with no shared content should be left to the opt-in ranker.
        Assert.Empty(AskEvidenceSelector.Select(Cover((0, "The coach departed at sunrise.", null)),
            "When did the bus leave?"));
    }

    [Fact]
    public async Task EmbeddingsAreIndexedOnceAndOnlyStrongHitsParticipateInRankFusion()
    {
        var cover = Cover((0, "The budget.", "Speaker 1"), (700, "Budget and cost.", null),
            (1300, "The approved spending limit is ten dollars.", null), (1900, "The meeting closed.", null));
        var provider = new TestProvider([[0, 1], [8, 2], [10, 0], [-1, 0]], [2, 0]);
        var ct = TestContext.Current.CancellationToken;
        var index = await SemanticWindowIndex.CreateAsync(provider, cover, ct);
        var semantic = await index.RetrieveAsync("budget", 4, ct);
        Assert.Equal([cover[2], cover[1]], semantic);
        Assert.Equal([cover[2], cover[1]], await index.RetrieveAsync("spending", 4, ct));
        Assert.Equal(4, provider.Passages.Count);
        Assert.Equal("The budget.", provider.Passages[0]);
        Assert.Equal(["budget", "spending"], provider.Questions);

        var ranked = AskEvidenceSelector.SelectRanked(cover, "budget", 4, semanticMatches: semantic);
        Assert.Same(cover[1], ranked[0]); // Both rankers agree.
        Assert.Contains(cover[2], ranked); // Semantic-only match.
        Assert.DoesNotContain(cover[3], ranked);
        Assert.Single(AskEvidenceSelector.SelectRanked(cover, "expense", 4, semanticMatches: [cover[2]]));
        Assert.Empty(AskEvidenceSelector.SelectRanked(cover, "expense", 4, semanticMatches: [Atlas()[0]]));
    }

    [Fact]
    public async Task WeakOrInvalidVectorsDoNotSupplyEvidence()
    {
        var cover = Cover((0, "The meeting closed.", null));
        var ct = TestContext.Current.CancellationToken;
        var index = await SemanticWindowIndex.CreateAsync(new TestProvider([[0, 1]], [1, 0]), cover, ct);
        Assert.Empty(await index.RetrieveAsync("unicorns", 1, ct));
        foreach (var query in new float[][] { [0, 0], [float.NaN, 1], [float.PositiveInfinity, 0], [1] })
        {
            index = await SemanticWindowIndex.CreateAsync(new TestProvider([[0, 1]], query), cover, ct);
            await Assert.ThrowsAsync<InvalidDataException>(() => index.RetrieveAsync("unicorns", 1, ct));
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SemanticWindowIndex.CreateAsync(new TestProvider([], []), cover, cancelled.Token));
    }

    private sealed class TestProvider(float[][] passages, float[] query) : IEmbeddingProvider
    {
        public List<string> Passages { get; } = [];
        public List<string> Questions { get; } = [];

        public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct)
        {
            if (isQuery)
            {
                Questions.Add(text);
                return Task.FromResult(query);
            }
            Passages.Add(text);
            return Task.FromResult(passages[Passages.Count - 1]);
        }
    }

    private static IReadOnlyList<TranscriptWindow> Atlas() => Cover(
        (0, "Project Atlas: the rollout decision was to ship Tuesday.", null),
        (66, "Atlas rollout planning and release checklist.", null),
        (126, "Coffee was served.", null),
        (186, "The weather was pleasant.", null),
        (246, "Everybody had lunch.", null),
        (315, "We took a break.", null),
        (650, "The Atlas migration cost is forty thousand dollars.", null),
        (810, "New office supplies arrived.", null),
        (1260, "The meeting adjourned.", null));

    private static IReadOnlyList<TranscriptWindow> Cover(params (int Start, string Text, string? Speaker)[] lines) =>
        TranscriptWindowBuilder.Build(new TranscriptDocument
        {
            Segments = lines.Select(line => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(line.Start),
                End = TimeSpan.FromSeconds(line.Start + 10),
                Text = line.Text,
                Speaker = line.Speaker,
            }).ToArray(),
        }, TranscriptWindowOptions.Cover);
}
