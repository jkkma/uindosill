using Parakeet.Core.Answers;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public class TranscriptSummaryBuilderTests
{
    private static TranscriptDocument Transcript(params string[] text) => new()
    {
        Segments = text.Select((words, i) => new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(i * 10),
            End = TimeSpan.FromSeconds((i + 1) * 10),
            Text = words,
        }).ToArray(),
        AudioDuration = TimeSpan.FromSeconds(text.Length * 10),
    };

    private static IReadOnlyList<TranscriptWindow> Windows(TranscriptDocument document) =>
        Enumerable.Range(1, document.Segments.Count)
            .Select(i => TranscriptWindowBuilder.FromRun(document, i, i)).ToArray();

    [Fact]
    public void PartitionKeepsEveryWindowOnceAndChargesIdsAndNewlines()
    {
        var cover = Windows(Transcript("alpha", "beta", "gamma", "delta"));
        var batches = TranscriptSummaryBuilder.Partition(cover, budgetChars: 21);

        Assert.Equal(3, batches.Count);
        Assert.Equal(2, batches[0].Count);
        Assert.Equal(cover, batches.SelectMany(b => b));
        foreach (var batch in batches)
        {
            Assert.InRange(batch.Sum(w => $"[{w.CitationId}] {w.Text}\n".Length), 1, 21);
        }

        Assert.Same(cover[0], batches[0][0]);
        Assert.Same(cover[^1], batches[^1][^1]);

        var dense = Windows(Transcript("金曜日", "予算案", "開発者"));
        var denseBatches = TranscriptSummaryBuilder.Partition(dense, budgetChars: 25);
        Assert.Equal(dense, denseBatches.Select(batch => Assert.Single(batch)));
    }

    [Fact]
    public void CompleteCoverIncludesSpeechWhoseTimesAreOutOfSegmentOrder()
    {
        var document = Transcript("first", "later", "middle") with
        {
            Segments =
            [
                new() { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10), Text = "first" },
                new() { Start = TimeSpan.FromSeconds(180), End = TimeSpan.FromSeconds(190), Text = "later" },
                new() { Start = TimeSpan.FromSeconds(70), End = TimeSpan.FromSeconds(80), Text = "middle" },
            ],
            AudioDuration = TimeSpan.FromSeconds(190),
        };
        var cover = TranscriptWindowBuilder.Build(document, TranscriptWindowOptions.Cover);
        var batches = TranscriptSummaryBuilder.Partition(cover, budgetChars: 20);

        Assert.Equal(cover, batches.SelectMany(b => b));
        Assert.Equal(new[] { 1, 2, 3 }, batches.SelectMany(b => b).Select(w => w.FirstSegment).Order());
    }

    [Fact]
    public void EmptyPlanningProducesNoPasses()
    {
        Assert.Empty(TranscriptSummaryBuilder.Partition([]));
        Assert.Empty(TranscriptSummaryBuilder.GroupNotes([]));
    }

    [Fact]
    public void OversizeSourceWindowFailsWithoutTruncation()
    {
        var cover = Windows(Transcript("alpha"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            TranscriptSummaryBuilder.Partition(cover, budgetChars: 10));

        Assert.Contains("S1", error.Message);
        Assert.Equal("alpha", cover[0].Text);
    }

    [Fact]
    public void ExcessivePassCountFailsExplicitly()
    {
        var cover = Windows(Transcript(Enumerable.Repeat(new string('x', 20),
            TranscriptSummaryBuilder.MaximumBatches + 1).ToArray()));

        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.Partition(cover, 30));
    }

    [Fact]
    public void InvalidBudgetFailsBeforePlanning()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TranscriptSummaryBuilder.Partition([], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TranscriptSummaryBuilder.GroupNotes([], 0));
    }

    [Fact]
    public void NoteRetainsEveryCitedClaimAndOnlyTheCitedOriginalRuns()
    {
        var document = Transcript("a gorgeous forest", "wet looking models", "a later topic");
        var note = TranscriptSummaryBuilder.CreateNote(
            "They discuss a trailer [S1-S2]\n- Forest: it looks attractive «a gorgeous forest» [S1]\n- Models: they look wet [S2]",
            document, Windows(document));

        Assert.Equal(3, note.Text.Split('\n').Length);
        Assert.Contains("«a gorgeous forest» [S1]", note.Text);
        Assert.Equal(1, note.Text.Split("a gorgeous forest", StringSplitOptions.None).Length - 1);
        Assert.Equal(new[] { "S1-S2", "S1", "S2" }, note.Evidence.Select(w => w.CitationId));
        Assert.All(note.Evidence, window => Assert.Equal(
            TranscriptWindowBuilder.FromRun(document, window.FirstSegment, window.LastSegment), window));
        Assert.True(CitationValidator.Validate(AnswerParser.Parse(note.Text), document).AllCitationsPass);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NOT_IN_TRANSCRIPT")]
    [InlineData("A fluent but uncited summary")]
    [InlineData("- A guess [?]")]
    [InlineData("- [S1]")]
    [InlineData("- Alpha [S1]\n- [S99]")]
    [InlineData("- Alpha [S1]\nNOT_IN_TRANSCRIPT")]
    [InlineData("- Alpha [S1], [see [S99]]")]
    [InlineData("- Alpha [S1, junk] [S2]")]
    [InlineData("- Wrong id [S99]")]
    [InlineData("- Reversed [S2-S1]")]
    [InlineData("- Malformed [Sbad] [S1]")]
    [InlineData("- Unclosed [S1] [S2")]
    [InlineData("- Wrong quote «invented words» [S1]")]
    [InlineData("- Unclosed quote «alpha [S1]")]
    [InlineData("- Multiple quotes «alpha» and «invented» [S1-S2]")]
    public void MalformedOrUnusableSummaryCannotBePromoted(string raw)
    {
        var document = Transcript("alpha", "beta");
        Assert.Throws<SummaryNoteValidationException>(() =>
            TranscriptSummaryBuilder.CreateNote(raw, document, Windows(document)));
    }

    [Fact]
    public void VerifiedTitlesAndMultipleQuotesStayInValidatedNotes()
    {
        var document = Transcript("The [S2] option, The Hobbit.", "a new chapter");
        var note = TranscriptSummaryBuilder.CreateNote(
            "- Topic: “The Hobbit” has «The [S2] option» and «a new chapter» [S1, S2]",
            document, Windows(document));
        Assert.Contains("“The Hobbit”", note.Text, StringComparison.Ordinal);
        Assert.Contains("«The [S2] option» and «a new chapter» [S1, S2]", note.Text, StringComparison.Ordinal);
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Topic: “Invented title” [S1]", document, Windows(document)));
    }

    [Fact]
    public void NotesUseTheSameWeightedBudgetAsSynthesis()
    {
        var document = Transcript("参加した");
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- 参加した [S1]", document, Windows(document), budgetChars: 15));
    }

    [Theory]
    [InlineData("aé9", 3)]
    [InlineData("αἀжѳ", 8)]
    [InlineData("ΩᾈЖ", 12)]
    [InlineData("سلام", 8)]
    [InlineData("שלום", 12)]
    [InlineData("\u0661\u064E\u05B0", 12)]
    [InlineData("ā\u0301界한😀", 20)]
    public void PromptSizeUsesConservativeWeightsForLettersAndOtherScalars(string text, int size)
    {
        Assert.Equal(size, AnswerPromptSize.MeasureText(text));
    }

    [Theory]
    [InlineData('я')]
    [InlineData('ω')]
    [InlineData('م')]
    public void MultilingualNotesFitAtTheDefaultBudgetAndFailAboveIt(char letter)
    {
        var speech = new string(letter, 3_996);
        var document = Transcript(speech);
        var windows = Windows(document);
        var exact = $"- {speech}. [S1]";

        Assert.Equal(8_000, AnswerPromptSize.MeasureText(exact));
        Assert.Equal(exact, TranscriptSummaryBuilder.CreateNote(exact, document, windows).Text);
        Assert.Throws<SummaryNoteValidationException>(() =>
            TranscriptSummaryBuilder.CreateNote($"- {speech}.. [S1]", document, windows));
    }

    [Theory]
    [InlineData('ω', 'Ω')]
    [InlineData('я', 'Я')]
    public void UppercaseTextNearTheNoteLimitKeepsItsHigherWeight(char lower, char upper)
    {
        var speech = new string(lower, 3_995);
        var document = Transcript(speech);
        var windows = Windows(document);
        var exact = $"- {upper}{speech}. [S1]";

        Assert.Equal(8_002, AnswerPromptSize.MeasureText(exact));
        Assert.Throws<SummaryNoteValidationException>(() =>
            TranscriptSummaryBuilder.CreateNote(exact, document, windows));
        Assert.Equal(8_000, AnswerPromptSize.MeasureText($"- {lower}{speech}. [S1]"));
        Assert.Equal($"- {lower}{speech}. [S1]",
            TranscriptSummaryBuilder.CreateNote($"- {lower}{speech}. [S1]", document, windows).Text);
    }

    [Fact]
    public void MultilingualSectionAndSynthesisGroupingUseTheCalibratedBoundaries()
    {
        var document = Transcript("Αα", "аб");
        var windows = Windows(document);

        Assert.Single(TranscriptSummaryBuilder.Partition(windows, budgetChars: 22));
        Assert.Equal(2, TranscriptSummaryBuilder.Partition(windows, budgetChars: 21).Count);

        var first = TranscriptSummaryBuilder.CreateNote("- Αα [S1]", document, windows);
        var second = TranscriptSummaryBuilder.CreateNote("- аб [S2]", document, windows);
        Assert.Equal(first.Text + "\n\n" + second.Text,
            Assert.Single(TranscriptSummaryBuilder.GroupNotes([first, second], budgetChars: 26)).Text);
        Assert.Equal(new[] { first.Text, second.Text },
            TranscriptSummaryBuilder.GroupNotes([first, second], budgetChars: 25).Select(group => group.Text));
    }

    [Theory]
    [InlineData("Speaker 1", null)]
    [InlineData("Maria", "Maria")]
    public void SpeakerAttributionAndEquivalentQuantitiesSurviveSummaryNotes(string asserted, string? displayedName)
    {
        var original = Transcript("The budget rose 20%.");
        original = original with { Segments = [original.Segments[0] with { Speaker = "Speaker 1" }] };
        var names = displayedName is null ? null : new Dictionary<string, string> { ["Speaker 1"] = displayedName };
        var displayed = original.WithSpeakerNames(names);
        var raw = $"- {asserted} said the budget rose 20 percent. [S1]";
        var note = TranscriptSummaryBuilder.CreateNote(raw, displayed, Windows(displayed),
            citationTranscript: original, speakerNames: names);

        Assert.Equal(raw, note.Text);
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Speaker 2 said the budget rose 20 percent. [S1]", displayed, Windows(displayed),
            citationTranscript: original, speakerNames: names));
    }

    [Fact]
    public void MixedUncitedClaimFailsRatherThanSilentlyDroppingSectionContent()
    {
        var document = Transcript("alpha");
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- First: alpha [S1]\n- Second: speculation [?]", document, Windows(document)));
    }

    [Fact]
    public void CitationOfRealButUnshownSegmentFails()
    {
        var document = Transcript("alpha", "beta", "gamma");
        var error = Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Hidden topic [S2]", document, [Windows(document)[0], Windows(document)[2]]));

        Assert.Contains("not shown", error.Message);
    }

    [Fact]
    public void CitationCannotBridgeAnUnshownGap()
    {
        var document = Transcript("alpha", "beta", "gamma");
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- All topics [S1-S3]", document, [Windows(document)[0], Windows(document)[2]]));
    }

    [Fact]
    public void CitationCanSpanAdjacentShownWindows()
    {
        var document = Transcript("alpha", "beta");
        var note = TranscriptSummaryBuilder.CreateNote("- Both topics [S1-S2]", document, Windows(document));

        Assert.Equal("S1-S2", Assert.Single(note.Evidence).CitationId);
    }

    [Fact]
    public void QuoteNeedOnlyMatchOneOfItsMultipleCitations()
    {
        var document = Transcript("alpha", "beta");
        var note = TranscriptSummaryBuilder.CreateNote(
            "- Both topics, including «alpha» [S1, S2]", document, Windows(document));

        Assert.Equal(2, note.Evidence.Count);
    }

    [Fact]
    public void ModifiedEvidenceCannotStandInForOriginalTranscriptText()
    {
        var document = Transcript("alpha");
        var forged = Windows(document)[0] with { Text = "invented evidence" };
        Assert.Throws<ArgumentException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Topic [S1]", document, [forged]));
    }

    [Fact]
    public void VerifiedInlineQuoteStaysInItsSentenceOnce()
    {
        var document = Transcript("the models look wet");
        var note = TranscriptSummaryBuilder.CreateNote(
            "- Models: they said the models «look wet» throughout the trailer [S1]", document, Windows(document));

        Assert.Equal("- Models: they said the models «look wet» throughout the trailer [S1]", note.Text);
        Assert.Equal(1, note.Text.Split("look wet", StringSplitOptions.None).Length - 1);

        var original = Transcript("We will not", "ship on Friday.");
        original = original with
        {
            Segments =
            [
                original.Segments[0] with { Speaker = "Speaker 1" },
                original.Segments[1] with { Speaker = "Speaker 2" },
            ],
        };
        var named = original.WithSpeakerNames(new Dictionary<string, string>
        {
            ["Speaker 1"] = "Sam",
            ["Speaker 2"] = "Sam",
        });
        var evidence = Windows(named);
        var genuine = TranscriptSummaryBuilder.CreateNote(
            "- Topic: they said «ship on Friday» [S2]", named, evidence, citationTranscript: original);
        Assert.Equal("Sam: ship on Friday.", Assert.Single(genuine.Evidence).Text);
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Topic: a fabricated quote «not ship on Friday» [S1-S2]", named, evidence, citationTranscript: original));

        var tidied = Transcript("approved", "approved");
        tidied = tidied with
        {
            Segments =
            [
                tidied.Segments[0] with
                {
                    Words =
                    [
                        new TranscriptWord
                        {
                            Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(10),
                            Text = "approved", ReplacedFrom = "opposed",
                        },
                    ],
                },
                tidied.Segments[1],
            ],
        };
        var cleanedEvidence = Windows(tidied);
        var error = Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Topic: «approved» [S1]", tidied, cleanedEvidence));
        Assert.Contains("wording changed by transcript cleanup", error.Message, StringComparison.Ordinal);
        var verifiedNote = TranscriptSummaryBuilder.CreateNote("- Topic: «approved» [S1, S2]", tidied, cleanedEvidence);
        Assert.Contains("«approved» [S1, S2]", verifiedNote.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FinalSummaryAllowsUncitedLeadAndUnverifiedProse()
    {
        var document = Transcript("alpha");
        var answer = AnswerParser.Parse(
            "This recording covers several topics.\n- Alpha [S1]\n- An unverified claim [?]\n- Another uncited statement",
            allowLead: true);

        TranscriptSummaryBuilder.ValidateFinalAnswer(answer, document, Windows(document));
        Assert.True(answer.Lead!.IsUncited);
        Assert.True(answer.Bullets[^1].IsUncited);
    }

    [Fact]
    public void FinalSummaryAllowsValidOriginalCitationAndMatchingQuote()
    {
        var document = Transcript("alpha words", "beta words");
        var answer = AnswerParser.Parse("- Both topics, including «beta words» [S1, S2]");

        TranscriptSummaryBuilder.ValidateFinalAnswer(answer, document, Windows(document));
    }

    [Theory]
    [InlineData("- Hidden topic [S2]")]
    [InlineData("- Hidden span [S1-S3]")]
    public void FinalSummaryCannotCiteAnExistingButUnshownSource(string raw)
    {
        var document = Transcript("alpha", "beta", "gamma");
        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.ValidateFinalAnswer(
            AnswerParser.Parse(raw), document, [Windows(document)[0], Windows(document)[2]]));
    }

    [Theory]
    [InlineData("- Missing source [S99]")]
    [InlineData("- Reversed source [S2-S1]")]
    [InlineData("- Wrong quotation «not what they said» [S1]")]
    public void FinalSummaryRejectsInvalidSourceCitationsAndQuotes(string raw)
    {
        var document = Transcript("alpha", "beta");
        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.ValidateFinalAnswer(
            AnswerParser.Parse(raw), document, Windows(document)));
    }

    [Fact]
    public void FinalSummaryRejectsCitationsBeyondTheKnownRecordingDuration()
    {
        var document = Transcript("alpha", "beta") with { AudioDuration = TimeSpan.FromSeconds(10) };
        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.ValidateFinalAnswer(
            AnswerParser.Parse("- Too late [S2]"), document, Windows(document)));
    }

    [Fact]
    public void EmptyEvidenceCannotAnchorNotes()
    {
        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Topic [S1]", Transcript("alpha"), []));
    }

    [Fact]
    public void OversizeNotesFailWithoutDiscardingClaims()
    {
        var document = Transcript("alpha");
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- This is a long but cited claim [S1]", document, Windows(document), budgetChars: 15));
    }

    [Fact]
    public void ReductionCannotInventAnIdAbsentFromItsInputNotes()
    {
        var document = Transcript("alpha", "beta");
        var map = TranscriptSummaryBuilder.CreateNote("- Alpha [S1]", document, Windows(document));
        var group = Assert.Single(TranscriptSummaryBuilder.GroupNotes([map]));

        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Beta [S2]", document, group.Evidence));
    }

    [Fact]
    public void GroupingKeepsEveryNoteInOrderAndPreservesSourceGaps()
    {
        var document = Transcript("alpha", "beta", "gamma");
        var first = TranscriptSummaryBuilder.CreateNote("- Alpha [S1]", document, Windows(document));
        var last = TranscriptSummaryBuilder.CreateNote("- Gamma [S3]", document, Windows(document));
        var budget = first.Text.Length + last.Text.Length + 2;
        var groups = TranscriptSummaryBuilder.GroupNotes([first, last, first], budget);

        Assert.Equal(2, groups.Count);
        Assert.Equal(first.Text + "\n\n" + last.Text, groups[0].Text);
        Assert.Equal(first.Text, groups[1].Text);
        Assert.Equal(new[] { "S1", "S3" }, groups[0].Evidence.Select(w => w.CitationId));
        Assert.All(groups, group => Assert.True(group.Text.Length <= budget));

        var denseFirst = first with { Text = "- 金曜日の会議 [S1]" };
        var denseLast = last with { Text = "- 予算案のお話 [S3]" };
        var denseGroups = TranscriptSummaryBuilder.GroupNotes(
            [denseFirst, denseLast], budgetChars: AnswerPromptSize.MeasureText(denseFirst.Text) + 1);
        Assert.Equal(new[] { denseFirst.Text, denseLast.Text }, denseGroups.Select(group => group.Text));
    }

    [Fact]
    public void OversizeSingleNoteCannotBeSilentlyTruncatedForReduction()
    {
        var document = Transcript("alpha");
        var note = TranscriptSummaryBuilder.CreateNote("- Alpha [S1]", document, Windows(document));
        Assert.Throws<InvalidOperationException>(() => TranscriptSummaryBuilder.GroupNotes([note], 5));
    }

    [Fact]
    public void IntermediateReductionMustShrinkAndStopAtTheRoundLimit()
    {
        var evidence = Windows(Transcript("alpha"));
        var before = new TranscriptSummaryNote("longer notes", evidence);
        var after = new TranscriptSummaryNote("short", evidence);
        TranscriptSummaryBuilder.EnsureReductionProgress([before], [after], round: 1);

        Assert.Throws<InvalidOperationException>(() =>
            TranscriptSummaryBuilder.EnsureReductionProgress([before], [before], round: 1));
        Assert.Throws<InvalidOperationException>(() =>
            TranscriptSummaryBuilder.EnsureReductionProgress([before], [], round: 1));
        Assert.Throws<InvalidOperationException>(() =>
            TranscriptSummaryBuilder.EnsureReductionProgress([before], [after], round: 7));
    }

    [Theory]
    [InlineData(SummaryStage.Section, 2)]
    [InlineData(SummaryStage.Reduction, 2)]
    [InlineData(SummaryStage.Synthesis, 3)]
    public async Task FakeSummaryPassSupportsMultipleBulletsWithoutItsUncitedDisplayFixture(SummaryStage stage, int lines)
    {
        var document = Transcript("alpha words", "beta words");
        var windows = Windows(document);
        await using var engine = new FakeAnswerEngine();
        await engine.LoadAsync();
        var chunks = new List<string>();
        await foreach (var chunk in engine.AskAsync(new AskRequest
        {
            Question = "Summarize this section",
            Transcript = document,
            Evidence = windows,
            Mode = AnswerMode.MapReduce,
            SummaryStage = stage,
        }))
        {
            chunks.Add(chunk);
        }

        var note = TranscriptSummaryBuilder.CreateNote(string.Concat(chunks), document, windows);
        Assert.Equal(lines, note.Text.Split('\n').Length);
        Assert.DoesNotContain("«", note.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[?]", note.Text);
        Assert.Equal(2, note.Evidence.Count);
    }

    [Theory]
    [InlineData("The total was 999", "number or amount")]
    [InlineData("Speaker 2 said the total was 20", "speaker differs")]
    public void WideningACitationStillChecksTheClaimAgainstItsOriginalPassage(string claim, string reason)
    {
        var document = Transcript("We reviewed the invoice.", "The total was 20.");
        document = document with { Segments = document.Segments.Select(s => s with { Speaker = "Speaker 1" }).ToArray() };
        var shown = new[] { TranscriptWindowBuilder.FromRun(document, 1, 2) };

        foreach (var label in new[] { "S1-S2", "S2" })
        {
            var error = Assert.Throws<SummaryNoteValidationException>(() =>
                TranscriptSummaryBuilder.CreateNote($"- {claim} [{label}]", document, shown));
            Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
        }

        const string Correct = "- Speaker 1 said the total was 20 [S2]";
        var note = TranscriptSummaryBuilder.CreateNote(Correct, document, shown);
        Assert.Equal("- Speaker 1 said the total was 20 [S1-S2]", note.Text);
        Assert.Throws<SummaryNoteValidationException>(() =>
            TranscriptSummaryBuilder.CreateNote(Correct, document, shown, summaryNotesOnly: true));
    }

    [Fact]
    public void UnverifiedOrdinaryQuotationFailsTheAggregateEvenWithAValidLabel()
    {
        var doc = Transcript("We reviewed the invoice.");
        var answer = AnswerParser.Parse("- They said “fabricated words” [S1]");
        var validation = CitationValidator.Validate(answer, doc);
        Assert.True(Assert.Single(validation.Bullets).HasUnverifiedOrdinaryQuote);
        Assert.False(validation.AllCitationsPass);
    }

    [Fact]
    public void KoreanCounterSuffixCanBeQuotedWithoutWeakeningTheAmount()
    {
        Assert.True(VerbatimText.Contains("3만원", "만원"));
        Assert.True(VerbatimText.Contains("3만원", "3만원"));
        Assert.False(VerbatimText.Contains("3만원", "4만원"));
        Assert.False(VerbatimText.Contains("3만원", "3"));
    }
}
