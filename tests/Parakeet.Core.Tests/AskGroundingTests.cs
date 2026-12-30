using Parakeet.Core.Answers;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public class AskGroundingTests
{
    [Theory]
    [InlineData("Maria approved the budget. [S1]", false)]
    [InlineData("Maria approved the budget. [S1-S2]", true)]
    [InlineData("Maria said «the budget was approved» [S1]", false)]
    [InlineData("Maria said «the budget was approved» [S2]", true)]
    public void NarrowingACompoundRawCitationRequiresAMatchInTheNarrowedSpeech(string response, bool canAnchor)
    {
        var document = TranscriptFixtures.Transcript("Jo opened the meeting.", "Maria said the budget was approved.");
        var window = TranscriptWindowBuilder.FromRun(document, 1, 2);
        var result = CitationValidator.Validate(AnswerParser.Parse(response), document, shownEvidence: [window]);

        Assert.Equal(canAnchor, Assert.Single(Assert.Single(result.Bullets).Citations).Check.CanAnchor);
    }

    [Fact]
    public void AQuoteCannotCreateAnUnshownLabelDuringNoteReductionOrSynthesis()
    {
        var document = TranscriptFixtures.Transcript("Jo opened the meeting.", "Maria said the budget was approved.");
        var window = TranscriptWindowBuilder.FromRun(document, 1, 2);
        var note = TranscriptSummaryBuilder.CreateNote(
            "- They opened the meeting and approved the budget [S1-S2]", document, [window]);
        const string modelOutput = "- Maria said «the budget was approved» [S2]";

        Assert.Throws<SummaryNoteValidationException>(() =>
            TranscriptSummaryBuilder.CreateNote(modelOutput, document, note.Evidence, summaryNotesOnly: true));
        Assert.Throws<InvalidOperationException>(() =>
            TranscriptSummaryBuilder.ValidateFinalAnswer(AnswerParser.Parse(modelOutput), document, note.Evidence));
        TranscriptSummaryBuilder.ValidateFinalAnswer(
            AnswerParser.Parse("- Maria said «the budget was approved» [S1-S2]"), document, note.Evidence);
    }

    [Fact]
    public void OnlyOneCompleteValidRawWindowCanProvideBroaderPlayback()
    {
        var document = TranscriptFixtures.Transcript("Jo opened the meeting.", "Maria approved the budget.", "Jo ended the meeting.");
        var answer = AnswerParser.Parse("Maria approved the budget. [S2]", allowLead: true);
        var first = TranscriptWindowBuilder.FromRun(document, 1, 2);
        var second = TranscriptWindowBuilder.FromRun(document, 2, 3);

        var raw = CitationValidator.Validate(answer, document, shownEvidence: [first]);
        var citation = Assert.Single(raw.Lead!.Citations);
        Assert.False(citation.Check.CanAnchor);
        Assert.Equal((TimeSpan.Zero, TimeSpan.FromSeconds(20)), citation.FullPassage);

        var overlapping = CitationValidator.Validate(answer, document, shownEvidence: [first, second]);
        Assert.Null(Assert.Single(overlapping.Lead!.Citations).FullPassage);
        var notes = CitationValidator.Validate(answer, document, shownEvidence: [first], summaryNotesOnly: true);
        Assert.Null(Assert.Single(notes.Lead!.Citations).FullPassage);
    }

    [Fact]
    public void ExistingQ2RevenueCitationKeepsItsOriginalSourceAndOffsets()
    {
        var document = TranscriptFixtures.Transcript(
            "We had an outstanding second quarter.",
            "Consolidated revenues were 119.8 billion dollars, up 24%, or 23% in constant currency.",
            "Other cost of revenues was 29.8 billion dollars, up 22%.");
        document = document with
        {
            AudioDuration = TimeSpan.FromSeconds(3718.49),
            Segments =
            [
                document.Segments[0] with { Start = TimeSpan.FromSeconds(1271.19), End = TimeSpan.FromSeconds(1277.7) },
                document.Segments[1] with { Start = TimeSpan.FromSeconds(1277.85), End = TimeSpan.FromSeconds(1286.76) },
                document.Segments[2] with { Start = TimeSpan.FromSeconds(1297.5), End = TimeSpan.FromSeconds(1313.37) },
            ],
        };
        var answer = AnswerParser.Parse("Alphabet's consolidated revenues were $119.8 billion, representing a 24% increase or 23% in constant currency growth [S1-S3].");

        var validation = CitationValidator.Validate(answer, document,
            shownEvidence: [TranscriptWindowBuilder.FromRun(document, 1, 3)], reportedMetricQuestion: "What were consolidated revenues in Q2?");

        var citation = Assert.Single(Assert.Single(validation.Bullets).Citations);
        Assert.True(validation.AllCitationsPass);
        Assert.Equal("S1-S3", citation.Citation.Raw);
        Assert.Null(citation.ModelCitation);
        Assert.Equal(TimeSpan.FromSeconds(1271.19), citation.Start);
        Assert.Equal(TimeSpan.FromSeconds(1313.37), citation.End);
    }

    [Fact]
    public void OneReportedStatementCanSpanTwoSourceSegments()
    {
        var document = TranscriptFixtures.Transcript("The audit starts next week.",
            "Operating income was $400 million,", "up 8% in constant currency.", "The margin was up 4%.");
        var answer = AnswerParser.Parse("- Operating income was 400 million dollars, representing an 8% increase in constant currency. [S4]");

        var validation = CitationValidator.Validate(answer, document,
            shownEvidence: [TranscriptWindowBuilder.FromRun(document, 1, 4)], reportedMetricQuestion: "What was operating income?");

        var citation = Assert.Single(Assert.Single(validation.Bullets).Citations);
        Assert.True(validation.AllCitationsPass);
        Assert.Equal("S2-S3", citation.Citation.Raw);
        Assert.Equal("S4", citation.ModelCitation?.Raw);
        Assert.Equal(TimeSpan.FromSeconds(10), citation.Start);
        Assert.Equal(TimeSpan.FromSeconds(30), citation.End);
    }

    [Theory]
    [InlineData("Operating income was another 400 million dollars.", "Sales were $400 million, up 8% in constant currency.")]
    [InlineData("Operating income was $400 million, up 9% in constant currency.", "Sales were $300 million, up 8% in constant currency.")]
    [InlineData("Operating income was $400 million, up 8% in reported currency.", "Sales were $300 million, up 8% in constant currency.")]
    [InlineData("Operating income was $400 million, down 8% in constant currency.", "Sales were $300 million, up 8% in constant currency.")]
    [InlineData("Operating income was €400 million, up 8% in constant currency.", "Sales were $300 million, up 8% in constant currency.")]
    [InlineData("Rival's operating income was $400 million, up 8% in constant currency.", "Sales were $300 million, up 8% in constant currency.")]
    [InlineData("If operating income was $400 million, up 8% in constant currency, we met the target.", "The figures remain unknown.")]
    [InlineData("Operating income was $400 million, up 8% in constant currency.", "Operating income was $400 million, up 8% in constant currency.")]
    public void MissingMismatchedOrRepeatedMetricEvidenceCannotRepairANarrowCitation(string first, string second)
    {
        var document = TranscriptFixtures.Transcript(first, second, "The audit starts next week.");
        var answer = AnswerParser.Parse("- Operating income was $400 million, representing an 8% increase in constant currency. [S3]");

        var validation = CitationValidator.Validate(answer, document,
            shownEvidence: [TranscriptWindowBuilder.FromRun(document, 1, 3)], reportedMetricQuestion: "What was operating income?");

        var citation = Assert.Single(Assert.Single(validation.Bullets).Citations);
        Assert.False(validation.AllCitationsPass);
        Assert.False(citation.Check.CanAnchor);
        Assert.Equal("S3", citation.Citation.Raw);
        Assert.Null(citation.ModelCitation);
        Assert.NotNull(citation.FullPassage);
    }

    [Fact]
    public void RepairCannotUseAnUnshownOrAlteredPassageOrSummaryNotes()
    {
        var document = TranscriptFixtures.Transcript("The audit started.",
            "Operating income was $400 million, up 8% in constant currency.", "The margin was up 4%.");
        var answer = AnswerParser.Parse("- Operating income was $400 million, representing an 8% increase in constant currency. [S3]");
        var full = TranscriptWindowBuilder.FromRun(document, 1, 3);
        var partial = TranscriptWindowBuilder.FromRun(document, 1, 2);

        const string question = "What was operating income?";
        Assert.False(CitationValidator.Validate(answer, document,
            shownEvidence: [partial], reportedMetricQuestion: question).AllCitationsPass);
        Assert.False(CitationValidator.Validate(answer, document,
            shownEvidence: [full with { Text = "The figures were inconclusive." }], reportedMetricQuestion: question).AllCitationsPass);
        Assert.False(CitationValidator.Validate(answer, document,
            shownEvidence: [full], summaryNotesOnly: true, reportedMetricQuestion: question).AllCitationsPass);
        Assert.False(CitationValidator.Validate(answer, document,
            shownEvidence: [full], reportedMetricQuestion: "What date was the bank acquisition announced?").AllCitationsPass);
    }

    [Fact]
    public void ASectionNormalizesAnUnquotedPartialLabelToItsUniqueRawPassage()
    {
        var document = TranscriptFixtures.Transcript("Jo opened the meeting.", "Maria approved the budget.", "Jo ended the meeting.");
        var window = TranscriptWindowBuilder.FromRun(document, 1, 2);
        var note = TranscriptSummaryBuilder.CreateNote(
            "- Maria approved the budget [S2, S1-S2, S1]", document, [window]);

        Assert.Equal("- Maria approved the budget [S1-S2]", note.Text);
        Assert.Equal(window, Assert.Single(note.Evidence));
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Maria approved the budget [S2]", document, [window, TranscriptWindowBuilder.FromRun(document, 2, 3)]));
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- At 45:05 Maria approved the budget [S2]", document, [window]));
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(
            "- Maria said \"invented words\" [S2]", document, [window]));
    }

    [Theory]
    [InlineData("Returns fell by −5%.", "returns fell by +5%", false)]
    [InlineData("Returns fell by −5%.", "returns fell by -5%", true)]
    [InlineData("The fee is €100.", "the fee is $100", false)]
    [InlineData("The fee was 100\u00a0€.", "the fee was 100 $", false)]
    [InlineData("The fee is €100.", "the fee is € 100", true)]
    [InlineData("The target is 10.", "the target is 10%", false)]
    [InlineData("The target is 10%.", "the target is 10", false)]
    [InlineData("Ship it under ISO9001 or B2B.", "9001", false)]
    [InlineData("Ship it under ISO9001 or B2B.", "2", false)]
    [InlineData("We agreed on 1.05.", "we agreed on 1.5", false)]
    [InlineData("Wir haben's gesehen!", "wir haben s gesehen", true)]
    public void VerbatimChecksPreserveTheMeaningOfWrittenAmounts(string speech, string quote, bool matches)
    {
        var document = TranscriptFixtures.Transcript(speech);
        Assert.Equal(matches, CitationValidator.Resolve(Citation.Parse("S1"), document, quote).Check.QuoteMatches);
    }

    [Fact]
    public void MixedEvidenceSeparatesKnownAndUnknownWordTurns()
    {
        var initial = TranscriptFixtures.Transcript("I want to run. Maybe. Stop now.");
        var document = initial with
        {
            Segments =
            [
                initial.Segments[0] with
                {
                    Speaker = "Jo",
                    Words = initial.Segments[0].Text.Split(' ').Select((text, index) => new TranscriptWord
                    {
                        Start = TimeSpan.FromSeconds(index),
                        End = TimeSpan.FromSeconds(index + 1),
                        Text = text,
                        Speaker = index < 4 ? "Jo" : index == 4 ? null : "Alex",
                    }).ToArray(),
                },
            ],
        };
        var window = TranscriptWindowBuilder.FromRun(document, 1, 1);
        var answer = AnswerParser.Parse("- Alex said «Stop now.» [S1]");
        var result = CitationValidator.Validate(answer, document, shownEvidence: [window]);

        Assert.Equal("Jo: I want to run. Unknown speaker: Maybe. Alex: Stop now.", window.Text);
        Assert.Equal("Alex", CitationValidator.FindQuoteSpeaker(Assert.Single(result.Bullets), document));
    }

    [Theory]
    [InlineData("\"fabricated words\"")]
    [InlineData("“fabricated words”")]
    [InlineData("'fabricated words'")]
    [InlineData("‘fabricated words’")]
    [InlineData("'it's fabricated'")]
    public void ASectionRejectsUnverifiedQuotedText(string quotation)
    {
        var document = TranscriptFixtures.Transcript("They said the budget was approved.");
        var window = TranscriptWindowBuilder.FromRun(document, 1, 1);
        var output = $"- They said {quotation} [S1]";
        var answer = AnswerParser.Parse(output);

        Assert.True(Assert.Single(answer.Bullets).HasUncheckedQuotedText);
        Assert.Throws<SummaryNoteValidationException>(() => TranscriptSummaryBuilder.CreateNote(output, document, [window]));
    }

    [Fact]
    public void ContractionsAndPossessivesDoNotMakeNotesUnusable()
    {
        var document = TranscriptFixtures.Transcript("We can't accept the suppliers' terms. It's the reader’s decision.");
        var window = TranscriptWindowBuilder.FromRun(document, 1, 1);
        var output = "- They can't accept the suppliers' terms. It’s the reader’s decision. [S1]";
        Assert.False(Assert.Single(AnswerParser.Parse(output).Bullets).HasUncheckedQuotedText);
        Assert.Contains(output, TranscriptSummaryBuilder.CreateNote(output, document, [window]).Text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[S1]")]
    [InlineData("[?]")]
    [InlineData("- [S1].")]
    [InlineData("- [S2–S3]")]
    public void CitationOnlyOutputIsEmpty(string output)
    {
        Assert.True(AnswerParser.Parse(output, allowLead: true).IsEmpty);
    }

    [Fact]
    public void MalformedCitationAlongsideAValidGroupIsAnUnresolvedCitation()
    {
        var document = TranscriptFixtures.Transcript("We agreed.", "We left.", "We called back.");
        var result = CitationValidator.Validate(
            AnswerParser.Parse("- They agreed. [S1, S2–S3]"), document);
        var bullet = Assert.Single(result.Bullets);

        Assert.Equal("They agreed.", bullet.Bullet.Text);
        Assert.True(bullet.Citations[0].Check.CanAnchor);
        Assert.False(bullet.Citations[1].Check.CanAnchor);
        Assert.False(result.AllCitationsPass);
    }

    [Theory]
    [InlineData("45:05", true)]
    [InlineData("08:30", false)]
    public void AModelClockMustBeSpokenInItsCitedSource(string clock, bool uncheckedClock)
    {
        var document = TranscriptFixtures.Transcript("The next meeting starts at 08:30.");
        var result = CitationValidator.Validate(
            AnswerParser.Parse($"- The meeting starts at {clock}. [S1]"), document);
        Assert.Equal(uncheckedClock, Assert.Single(result.Bullets).HasUnverifiedTime);
        Assert.Equal(!uncheckedClock, result.AllCitationsPass);
    }

    [Fact]
    public void ReversedRangesHaveNoPlaybackAnchorAndIndividualSegmentsRetainTheirs()
    {
        var initial = TranscriptFixtures.Transcript("A late remark.", "An earlier remark.");
        var document = initial with
        {
            AudioDuration = TimeSpan.FromMinutes(11),
            Segments =
            [
                initial.Segments[0] with { Start = TimeSpan.FromMinutes(10), End = TimeSpan.FromSeconds(605) },
                initial.Segments[1],
            ],
        };
        Assert.True(CitationValidator.Resolve(Citation.Parse("S1"), document).Check.CanAnchor);
        Assert.True(CitationValidator.Resolve(Citation.Parse("S2"), document).Check.CanAnchor);
        var range = CitationValidator.Resolve(Citation.Parse("S1-S2"), document, "an earlier remark");
        Assert.False(range.Check.OrderedTime);
        Assert.False(range.Check.CanAnchor);
        Assert.Null(range.Check.QuoteMatches);
    }
}
