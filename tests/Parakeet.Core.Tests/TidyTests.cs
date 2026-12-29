using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using Parakeet.Core.Tidying;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

/// <summary>
/// The delete-only contract every tidied line is held to (docs/PHASES.md, decided 2026-09-01),
/// and the stage that runs it beside the recogniser.
/// </summary>
public class TidyContractTests
{
    /// <summary>A timed segment: one word per second, each with a confidence.</summary>
    private static TranscriptSegment Spoken(string text, params float[] confidences)
    {
        var tokens = text.Split(' ');
        var words = new List<TranscriptWord>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            words.Add(new TranscriptWord
            {
                Text = tokens[i],
                Start = TimeSpan.FromSeconds(i),
                End = TimeSpan.FromSeconds(i + 1),
                Confidence = i < confidences.Length ? confidences[i] : 0.9f,
            });
        }

        return new TranscriptSegment
        {
            Start = TimeSpan.Zero,
            End = TimeSpan.FromSeconds(tokens.Length),
            Text = text,
            Words = words,
            SourceSegmentIndex = 3,
            Speaker = "Speaker 1",
        };
    }

    [Fact]
    public void DeletionsAreAcceptedAndEveryKeptWordKeepsTheTimeItWasSpokenAt()
    {
        var spoken = Spoken("um so the the cat sat sat on the mat");

        var outcome = TidyContract.Apply(spoken, "So the cat sat on the mat.", 0.45f);

        Assert.True(outcome.Accepted, outcome.Refusal);
        Assert.Equal("So the cat sat on the mat.", outcome.Segment.Text);
        Assert.True(outcome.Segment.WordsReproduceText());

        // The timeline, the source index and the speaker are the spoken segment's.
        Assert.Equal(spoken.Start, outcome.Segment.Start);
        Assert.Equal(spoken.End, outcome.Segment.End);
        Assert.Equal(3, outcome.Segment.SourceSegmentIndex);
        Assert.Equal("Speaker 1", outcome.Segment.Speaker);

        // "So" came from "so" at second 1, "the" from the second "the" — the alignment keeps the
        // later of two equal words when the earlier is what was dropped — "cat" from second 4.
        var words = outcome.Segment.Words;
        Assert.Equal(7, words.Count);
        Assert.Equal("So", words[0].Text);
        Assert.Equal(TimeSpan.FromSeconds(1), words[0].Start);
        Assert.Equal("cat", words[2].Text);
        Assert.Equal(TimeSpan.FromSeconds(4), words[2].Start);
        Assert.Equal("mat.", words[6].Text);
        Assert.Equal(TimeSpan.FromSeconds(9), words[6].Start);
        Assert.Equal(TimeSpan.FromSeconds(10), words[6].End);

        // No word is a replacement, and the deletions are the visible ones: "the", "sat" — the
        // filler "um" is invisible to the normaliser and is not counted.
        Assert.All(words, w => Assert.Null(w.ReplacedFrom));
        Assert.Empty(outcome.Replacements);
        Assert.Equal(2, outcome.DeletedWords);
    }

    [Fact]
    public void PunctuationAndCasingChangesOnKeptWordsPass()
    {
        var spoken = Spoken("its a new level");

        var outcome = TidyContract.Apply(spoken, "It's a new level.", 0.45f);

        // "it's" and "its" both normalise to tokens the harness scores alike? They do not —
        // the apostrophe is kept between letters — so this is a substitution and is refused.
        Assert.False(outcome.Accepted);
        Assert.Same(spoken, outcome.Segment);
        Assert.Contains("changed 'its' to 'It's'", outcome.Refusal, StringComparison.Ordinal);

        // Casing and terminal punctuation alone pass.
        var cased = TidyContract.Apply(spoken, "Its a new level.", 0.45f);
        Assert.True(cased.Accepted, cased.Refusal);
        Assert.Equal("Its a new level.", cased.Segment.Text);
    }

    [Fact]
    public void AHyphenationSpansTheTwoSpokenWordsItJoins()
    {
        var spoken = Spoken("micro behaviors matter");

        var outcome = TidyContract.Apply(spoken, "Micro-behaviors matter.", 0.45f);

        Assert.True(outcome.Accepted, outcome.Refusal);
        var words = outcome.Segment.Words;
        Assert.Equal(2, words.Count);
        Assert.Equal("Micro-behaviors", words[0].Text);
        Assert.Equal(TimeSpan.FromSeconds(0), words[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(2), words[0].End);
        Assert.Equal(0, outcome.DeletedWords);
    }

    [Fact]
    public void BracketedInsertionsCannotBypassAlignmentWhileExistingAnnotationsRemainValid()
    {
        var spoken = Spoken("we agreed");
        foreach (var rewrite in new[] { "we [never] agreed", "we (never) agreed", "we <never> agreed", "we[never] agreed" })
        {
            var outcome = TidyContract.Apply(spoken, rewrite, 0.45f);
            Assert.False(outcome.Accepted);
            Assert.Same(spoken, outcome.Segment);
        }

        var annotated = Spoken("we [laugh] agreed");
        Assert.True(TidyContract.Apply(annotated, "We [laugh] agreed.", 0.45f).Accepted);
        Assert.True(TidyContract.Apply(annotated, "We agreed.", 0.45f).Accepted);
        Assert.True(TidyContract.Apply(spoken, "We (agreed).", 0.45f).Accepted);
    }

    [Theory]
    [InlineData("well-knon", "well-known")]
    [InlineData("wll-knon", "well-known")]
    public void AHyphenatedReplacementCarriesEachSpokenWordOnce(string original, string candidate)
    {
        var outcome = TidyContract.Apply(Spoken(original, 0.2f), candidate, 0.45f);
        Assert.True(outcome.Accepted, outcome.Refusal);
        Assert.Equal(original, Assert.Single(outcome.Segment.Words).ReplacedFrom);
        Assert.Equal(original, Assert.Single(outcome.Replacements).Spoken);
    }

    [Fact]
    public void RepetitionsLookPastOtherDroppedWordsButStillCountTowardsTheRunCeiling()
    {
        var outcome = TidyContract.Apply(Spoken("I I I I I"), "I", 0.45f);
        Assert.True(outcome.Accepted, outcome.Refusal);
        Assert.Equal(4, outcome.DeletedWords);
        Assert.True(TidyContract.Apply(Spoken("y y y y you"), "You", 0.45f).Accepted);
        Assert.False(TidyContract.Apply(Spoken("I I I I I I"), "I", 0.45f).Accepted);
        Assert.False(TidyContract.Apply(Spoken("I had a blue car"), "I", 0.45f).Accepted);
    }

    [Theory]
    [InlineData("not ever notify", "Notify.", TidyOptions.DefaultMaxDeletedFraction)]
    [InlineData("not really notice", "Notice.", TidyOptions.DefaultMaxDeletedFraction)]
    [InlineData("no no notify", "Notify.", TidyOptions.DefaultMaxDeletedFraction)]
    [InlineData("we did not ever notify", "We did notify.", 0.3)]
    [InlineData("we did not really notice", "We did notice.", 0.3)]
    [InlineData("we go home go", "We go.", 0.3)]
    public void ADeletionExemptionNeedsAnUninterruptedRepetitionOrFalseStart(
        string text, string candidate, double fraction)
    {
        var spoken = Spoken(text);
        var result = TidyContract.Apply(spoken, candidate, 0.45f, maxDeletedFraction: fraction);
        Assert.False(result.Accepted);
        Assert.Same(spoken, result.Segment);
        Assert.Contains("past the ceiling", result.Refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("w wo wor words", "Words.")]
    [InlineData("no no no no", "No.")]
    [InlineData("y um y you", "You.")]
    public void AChainOfNearbyFragmentsAndExactRepetitionsStillTidies(string text, string candidate)
    {
        var result = TidyContract.Apply(Spoken(text), candidate, 0.45f);
        Assert.True(result.Accepted, result.Refusal);
        Assert.Equal(candidate, result.Segment.Text);
    }

    [Fact]
    public void AnInsertedWordIsRefusedAndTheSpokenLineIsKept()
    {
        var spoken = Spoken("gonna have to worry about it");

        var outcome = TidyContract.Apply(spoken, "Going to have to worry about it.", 0.45f);

        Assert.False(outcome.Accepted);
        Assert.Same(spoken, outcome.Segment);
        Assert.NotNull(outcome.Refusal);
    }

    [Fact]
    public void ASubstitutionIsRefusedWhenTheRecogniserWasSureAndAcceptedThroughTheDoorWhenItWasNot()
    {
        // "objec" at 0.30: below the threshold, so the model's "object" may replace it.
        var doubted = Spoken("the objec is heavy", 0.9f, 0.30f, 0.9f, 0.9f);
        var accepted = TidyContract.Apply(doubted, "The object is heavy.", 0.45f);

        Assert.True(accepted.Accepted, accepted.Refusal);
        var replacement = Assert.Single(accepted.Replacements);
        Assert.Equal(1, replacement.SpokenWordIndex);
        Assert.Equal("objec", replacement.Spoken);
        Assert.Equal("object", replacement.Replacement);
        Assert.Equal(0.30f, replacement.Confidence);

        // The replacement keeps the spoken word's span and says what it replaced; nothing else does.
        var word = accepted.Segment.Words[1];
        Assert.Equal("object", word.Text);
        Assert.Equal("objec", word.ReplacedFrom);
        Assert.True(word.IsReplacement);
        Assert.Equal(TimeSpan.FromSeconds(1), word.Start);
        Assert.Equal(TimeSpan.FromSeconds(2), word.End);
        Assert.Single(accepted.Segment.Words, w => w.IsReplacement);

        // The same word at 0.80: the recogniser was sure, and the line is kept as spoken.
        var sure = Spoken("the objec is heavy", 0.9f, 0.80f, 0.9f, 0.9f);
        var refused = TidyContract.Apply(sure, "The object is heavy.", 0.45f);
        Assert.False(refused.Accepted);
        Assert.Same(sure, refused.Segment);

        // At the threshold itself the door is shut: "below", not "at or below".
        var edge = Spoken("the objec is heavy", 0.9f, 0.45f, 0.9f, 0.9f);
        Assert.False(TidyContract.Apply(edge, "The object is heavy.", 0.45f).Accepted);

        // And a threshold of zero shuts it for every word — the contract without the door.
        Assert.False(TidyContract.Apply(doubted, "The object is heavy.", 0f).Accepted);
    }

    [Fact]
    public void AWordWithoutAConfidenceNeverGoesThroughTheDoor()
    {
        var spoken = Spoken("the objec is heavy");
        spoken = spoken with { Words = spoken.Words.Select(word => word with { Confidence = null }).ToList() };

        Assert.False(TidyContract.Apply(spoken, "The object is heavy.", 0.45f).Accepted);
    }

    [Fact]
    public void AnEmptyRewriteIsRefusedForALineWithWordsAndAcceptedForALineOfFiller()
    {
        var words = Spoken("we should go");
        var refused = TidyContract.Apply(words, string.Empty, 0.45f);
        Assert.False(refused.Accepted);
        Assert.Contains("came back empty", refused.Refusal, StringComparison.Ordinal);

        // Fifteen of the two hundred measured lines were only "Um" or "Uh" and came back empty,
        // which the record calls right.
        var filler = Spoken("Um uh");
        var accepted = TidyContract.Apply(filler, string.Empty, 0.45f);
        Assert.True(accepted.Accepted);
        Assert.True(accepted.Segment.IsEmpty);
        Assert.Empty(accepted.Segment.Words);
    }

    [Fact]
    public void ALineLosingMoreThanHalfItsWordsIsRefusedAndTheCeilingIsSettable()
    {
        // Deleting is the one thing the contract lets a rewrite do, and until this ceiling it
        // could do it without bound. Five of eight is past half, so the spoken line is kept.
        var spoken = Spoken("other thing that just happened somebody was there");
        var refused = TidyContract.Apply(spoken, "Somebody was there.", 0.45f);
        Assert.False(refused.Accepted);
        Assert.Contains("5 of the line's 8 spoken words", refused.Refusal, StringComparison.Ordinal);

        // The same rewrite passes when the ceiling is opened, so it is the ceiling refusing it
        // and not the alignment.
        Assert.True(TidyContract.Apply(spoken, "Somebody was there.", 0.45f, maxDeletedFraction: 1d, maxConsecutiveDeletedWords: 8).Accepted);
    }

    [Fact]
    public void AStutterCollapsedIntoTheWordItRepeatsIsInsideTheFractionCeiling()
    {
        // The fraction ceiling asks what share of a line went, and a stutter makes that share
        // large for a rewrite that lost nothing: three of these five words are the word the
        // rewrite keeps. Counting them refused the one disfluency a tidy exists to remove — and
        // a refusal takes the whole joined run with it, so the cost was up to seven lines.
        var stammer = Spoken("i i i i think");
        var accepted = TidyContract.Apply(stammer, "I think.", 0.45f);
        Assert.True(accepted.Accepted, accepted.Refusal);

        // DeletedWords still counts what actually went: the exemption narrows the ceiling's
        // numerator and not the transcript's report.
        Assert.Equal(3, accepted.DeletedWords);

        // A false start is the same thing unfinished, and the fragment is a prefix of the word
        // that follows rather than a copy of the word before. Two of three is past the ceiling
        // on the raw count.
        var falseStart = Spoken("y y you");
        var startAccepted = TidyContract.Apply(falseStart, "You.", 0.45f);
        Assert.True(startAccepted.Accepted, startAccepted.Refusal);
        Assert.Equal(2, startAccepted.DeletedWords);
    }

    [Fact]
    public void AShortLineLosingWordsThatRepeatNothingIsStillRefused()
    {
        // The exemption is for repetitions only. Four of six here repeat nothing the rewrite
        // kept, so the fraction still refuses — this is the failure the ceiling was added for,
        // on a line short enough that the run ceiling alone would not have caught it.
        var spoken = Spoken("the whole point was never that");
        var refused = TidyContract.Apply(spoken, "The point.", 0.45f);

        Assert.False(refused.Accepted);
        Assert.Contains("not counting repetitions", refused.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void AClauseOfFiveWordsInARowIsRefusedWhereTheSameCountScatteredIsNot()
    {
        // The measured shape of the failure: a clause is contiguous, a stutter is not, and the
        // fraction cannot tell them apart because both can be the same share of the line.
        var clause = Spoken("we anyone who passes away we own everything on that account today");
        var refusedClause = TidyContract.Apply(clause, "We own everything on that account today.", 0.45f);
        Assert.False(refusedClause.Accepted);
        Assert.Contains("5 spoken words in a row", refusedClause.Refusal, StringComparison.Ordinal);

        // Five words again, the same line length, but never more than two together.
        var stutter = Spoken("i i think that that the design the the forcing you you to show it");
        var accepted = TidyContract.Apply(stutter, "I think that the design forcing you to show it.", 0.45f);
        Assert.True(accepted.Accepted, accepted.Refusal);
        Assert.Equal(5, accepted.DeletedWords);
    }

    [Fact]
    public void AFillerRunIsTransparentToTheConsecutiveCeiling()
    {
        // A filler is invisible to the normaliser and neither breaks nor lengthens the run.
        // Five content words in a row with an "um" among them: the run is five, not the two
        // and three it would be if the filler broke it, and five of eleven is inside the
        // fraction — so only the consecutive ceiling can be what refuses this.
        var spoken = Spoken("so anyone who um passes away then we own it and that");
        var outcome = TidyContract.Apply(spoken, "So we own it and that.", 0.45f);

        Assert.False(outcome.Accepted);
        Assert.Contains("5 spoken words in a row", outcome.Refusal, StringComparison.Ordinal);

        // And it is the run refusing it: opened on that ceiling alone, the line passes.
        var opened = TidyContract.Apply(spoken, "So we own it and that.", 0.45f, maxConsecutiveDeletedWords: 5);
        Assert.True(opened.Accepted, opened.Refusal);
    }

    [Fact]
    public void ASegmentWithoutVerifiedWordTimingsGetsATidyWithNone()
    {
        // No words at all: the text is what is compared, and the tidy carries no timings — the
        // rule the English pane set, that where a line has no verified word timings there is no
        // mark and nothing is guessed.
        var untimed = new TranscriptSegment
        {
            Start = TimeSpan.Zero,
            End = TimeSpan.FromSeconds(3),
            Text = "um so we we go",
        };

        var outcome = TidyContract.Apply(untimed, "So we go.", 0.45f);
        Assert.True(outcome.Accepted, outcome.Refusal);
        Assert.Equal("So we go.", outcome.Segment.Text);
        Assert.Empty(outcome.Segment.Words);

        // And with no confidence to read, the door is shut.
        Assert.False(TidyContract.Apply(untimed, "So we went.", 0.45f).Accepted);

        // Words that do not reproduce the text are the same case: the text is the authority.
        var mismatched = Spoken("so we go") with { Text = "um so we we go" };
        var fromText = TidyContract.Apply(mismatched, "So we go.", 0.45f);
        Assert.True(fromText.Accepted, fromText.Refusal);
        Assert.Empty(fromText.Segment.Words);
    }

    [Fact]
    public void ARewriteWordTheNormaliserCannotSeeBorrowsANeighboursTime()
    {
        // A dash the model put between two kept words is not a word anybody said; it takes the
        // time of the word before it so the words still spell the text and none is untimed.
        var spoken = Spoken("we went home");

        var outcome = TidyContract.Apply(spoken, "We went — home.", 0.45f);

        Assert.True(outcome.Accepted, outcome.Refusal);
        Assert.True(outcome.Segment.WordsReproduceText());
        var dash = outcome.Segment.Words[2];
        Assert.Equal("—", dash.Text);
        Assert.Equal(TimeSpan.FromSeconds(1), dash.Start);
        Assert.Null(dash.ReplacedFrom);
    }

    [Fact]
    public void AnOutOfRangeThresholdIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TidyContract.Apply(Spoken("a b"), "a", 1.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TidyOptions { LowConfidenceThreshold = -0.1f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new TidyOptions { Concurrency = 0 }.Validate());
    }
}

public class TidyStageTests
{
    private static TranscriptSegment Segment(int i, string text) => new()
    {
        Start = TimeSpan.FromSeconds(i * 2),
        End = TimeSpan.FromSeconds((i * 2) + 2),
        Text = text,
        SourceSegmentIndex = i,
    };

    [Fact]
    public async Task OutcomesComeBackInEnqueueOrderWhateverOrderTheModelFinishesThemIn()
    {
        const string FirstLine = "um line 0 0";
        await using var tidier = new GatedTidier(FirstLine);
        var laterLanded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var landed = new System.Collections.Concurrent.ConcurrentQueue<int>();

        await using var stage = new TidyStage(
            tidier,
            new TidyOptions { Concurrency = 4 },
            (index, _) =>
            {
                landed.Enqueue(index);
                if (index == 1)
                {
                    laterLanded.SetResult();
                }
            });

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(i, stage.Enqueue(Segment(i, $"um line {i} {i}")));
        }

        var completion = stage.CompleteAsync();
        await tidier.WaitForRequestAsync(FirstLine);
        await laterLanded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(0, landed);
        tidier.Release(FirstLine);

        var outcomes = await completion;

        Assert.Equal(20, outcomes.Count);
        Assert.Equal(0, stage.Pending);
        for (var i = 0; i < 20; i++)
        {
            Assert.True(outcomes[i].Accepted, outcomes[i].Refusal);
            Assert.Equal($"Line {i}", outcomes[i].Segment.Text);
            Assert.Equal(i, outcomes[i].Segment.SourceSegmentIndex);
        }

        // Every index landed exactly once, through the callback.
        Assert.Equal(Enumerable.Range(0, 20), landed.Order());
        Assert.Equal(20, tidier.Lines.Count);
    }

    [Fact]
    public async Task AnEmptySegmentPassesThroughWithoutARequest()
    {
        await using var tidier = new FakeTranscriptTidier();
        await using var stage = new TidyStage(tidier);

        stage.Enqueue(Segment(0, string.Empty));
        stage.Enqueue(Segment(1, "uh hello"));
        var outcomes = await stage.CompleteAsync();

        Assert.True(outcomes[0].Segment.IsEmpty);
        Assert.Equal("Hello", outcomes[1].Segment.Text);
        Assert.Single(tidier.Lines);
    }

    [Fact]
    public async Task AFailureOnOneLineSurfacesFromCompleteAndNothingMoreCanBeEnqueued()
    {
        await using var tidier = new FakeTranscriptTidier(new FakeTidierOptions { FailOnTidy = true });
        await using var stage = new TidyStage(tidier, new TidyOptions { Concurrency = 2 });

        stage.Enqueue(Segment(0, "a"));
        stage.Enqueue(Segment(1, "b"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(stage.CompleteAsync);
        Assert.Contains("configured to fail on every line", failure.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => stage.Enqueue(Segment(2, "c")));
    }

    [Fact]
    public async Task AFailedRequestStopsItsBlockedPeerBeforeTheNextUnit()
    {
        await using var tidier = new BlockingTidier();
        await using var stage = new TidyStage(tidier, new TidyOptions { Unit = TidyUnitKind.Segment, Concurrency = 2 });
        stage.Enqueue(Segment(0, "wait"));
        stage.Enqueue(Segment(1, "fail"));
        stage.Enqueue(Segment(2, "later"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stage.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("failed request", failure.Message);
        Assert.True(tidier.Cancelled);
        Assert.False(tidier.StartedLater);
    }

    private sealed class BlockingTidier : ITranscriptTidier
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }
        public bool StartedLater { get; private set; }
        public TidierCapabilities Capabilities { get; } = new() { EngineName = "test", ModelId = "test" };
        public ValueTask LoadAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<string> TidyLineAsync(string line, CancellationToken ct = default)
        {
            if (line == "wait")
            {
                _waiting.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    Cancelled = ct.IsCancellationRequested;
                }
            }
            else if (line == "fail")
            {
                await _waiting.Task.WaitAsync(ct);
                throw new InvalidOperationException("failed request");
            }
            else
            {
                StartedLater = true;
            }

            return line;
        }
    }

    [Fact]
    public async Task AStaleWordListDoesNotDetermineTheTraceCount()
    {
        await using var tidier = new FakeTranscriptTidier();
        await using var stage = new TidyStage(tidier);
        stage.Enqueue(Segment(0, "we decided to go home") with
        {
            Words = [new TranscriptWord { Text = "stale", Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1) }],
        });
        var result = Assert.Single(await stage.CompleteAsync());
        Assert.True(result.Accepted, result.Refusal);
        Assert.Empty(result.Segment.Words);
        Assert.Equal(5, Assert.Single(stage.Trace).Words);
    }

    [Fact]
    public async Task CancellationStopsTheLinesInFlight()
    {
        await using var tidier = new FakeTranscriptTidier(new FakeTidierOptions { PerLineDelay = TimeSpan.FromSeconds(10) });
        using var cancel = new CancellationTokenSource();
        await using var stage = new TidyStage(tidier, ct: cancel.Token);

        stage.Enqueue(Segment(0, "slow"));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(stage.CompleteAsync);
    }
}

public class TranscriptTidyTests
{
    private static TranscriptDocument Document() => new()
    {
        Segments =
        [
            new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(2), Text = "um so we we went", SourceSegmentIndex = 0 },
            new TranscriptSegment { Start = TimeSpan.FromSeconds(2), End = TimeSpan.FromSeconds(4), Text = string.Empty, SourceSegmentIndex = 1 },
            new TranscriptSegment { Start = TimeSpan.FromSeconds(4), End = TimeSpan.FromSeconds(6), Text = "and then home", SourceSegmentIndex = 2, Speaker = "Speaker 2" },
        ],
        SourceName = "a.wav",
        ModelId = "asr",
    };

    [Fact]
    public async Task ThePassTidiesEverySegmentAndStampsItsProvenance()
    {
        await using var tidier = new FakeTranscriptTidier(new FakeTidierOptions { Backend = ComputeBackend.Vulkan });
        var progress = new SynchronousProgress();

        var spoken = Document();
        var (tidied, summary) = await TranscriptTidy.TidyAsync(spoken, tidier, progress: progress);

        Assert.Equal(["So we went", "", "And then home"], tidied.Segments.Select(s => s.Text));
        Assert.Equal("Speaker 2", tidied.Segments[2].Speaker);
        Assert.True(tidied.IsTidied);
        Assert.Equal("fake-tidier", tidied.TidyModelId);
        Assert.Equal(ComputeBackend.Vulkan, tidied.TidyBackend);
        Assert.Equal(0, tidied.TidyRefusedSegments);

        // The spoken document is untouched and keeps its own provenance.
        Assert.Equal("asr", tidied.ModelId);
        Assert.NotSame(spoken, tidied);
        Assert.Equal("asr", spoken.ModelId);
        Assert.Null(spoken.TidyModelId);
        Assert.Null(spoken.TidyBackend);
        Assert.Null(spoken.TidyRefusedSegments);
        Assert.Equal(["um so we we went", "", "and then home"], spoken.Segments.Select(s => s.Text));

        Assert.Equal(3, summary.Segments);
        Assert.Equal(0, summary.Refused);
        Assert.Equal(1, summary.DeletedWords);
        Assert.Equal(0, summary.ReplacedWords);
        Assert.Null(summary.Describe());

        // Four workers report at once, so the reports are a set and not a sequence: there is no
        // last one to ask about the total, and what the stage guarantees is one report per segment,
        // each carrying a distinct count from the driver's Interlocked increment.
        var reports = progress.Reported;
        Assert.Equal(3, reports.Count);
        Assert.All(reports, r => Assert.Equal(TranscriptionStage.Tidying, r.Stage));
        Assert.All(reports, r => Assert.Equal(3, r.SegmentsTotal));
        Assert.Equal([1, 2, 3], reports.Select(r => r.SegmentsCompleted).Order());
    }

    [Fact]
    public async Task ARewriteThatBreaksTheContractLeavesTheLineAsSpokenAndIsCounted()
    {
        await using var tidier = new FakeTranscriptTidier(new FakeTidierOptions { Insert = "Well," });

        var (tidied, summary) = await TranscriptTidy.TidyAsync(Document(), tidier);

        Assert.Equal(["um so we we went", "", "and then home"], tidied.Segments.Select(s => s.Text));
        Assert.Equal(2, tidied.TidyRefusedSegments);
        Assert.Equal(2, summary.Refused);
        Assert.Equal("Tidy: 2 of 3 lines kept as spoken because the rewrite was refused.", summary.Describe());
    }

    [Fact]
    public void AssembleRefusesTheWrongNumberOfOutcomesAndAMovedSegment()
    {
        var document = Document();
        var capabilities = new FakeTranscriptTidier().Capabilities;

        Assert.Throws<InvalidOperationException>(() => TranscriptTidy.Assemble(document, [], capabilities));

        var moved = document.Segments.Select(s => new TidyOutcome { Accepted = true, Segment = s }).ToList();
        moved[0] = moved[0] with { Segment = moved[0].Segment with { Start = TimeSpan.FromSeconds(1) } };
        Assert.Throws<InvalidOperationException>(() => TranscriptTidy.Assemble(document, moved, capabilities));
    }

    [Fact]
    public async Task TheTidyPassFailsLikeTheOtherOptInsWithTheTranscriptHandedBackWhole()
    {
        var document = Document();
        await using var tidier = new FakeTranscriptTidier(new FakeTidierOptions { FailOnTidy = true });

        var (result, failure) = await OptInPass.Tidy.RunAsync(
            document,
            async () => (await TranscriptTidy.TidyAsync(document, tidier)).Document);

        Assert.Same(document, result);
        Assert.NotNull(failure);
        Assert.StartsWith(
            "Tidying failed for this file, so the transcript was written without the tidied version:",
            failure!.Describe(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheTidyProvenanceAndTheReplacedWordSurviveTheJsonRoundTrip()
    {
        var document = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.Zero,
                    End = TimeSpan.FromSeconds(2),
                    Text = "the object",
                    Words =
                    [
                        new TranscriptWord { Text = "the", Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Confidence = 0.9f },
                        new TranscriptWord { Text = "object", Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(2), Confidence = 0.3f, ReplacedFrom = "objec" },
                    ],
                },
            ],
            TidyModelId = "gemma-4-E4B-it-qat-UD-Q4_K_XL",
            TidyBackend = ComputeBackend.Vulkan,
            TidyRefusedSegments = 2,
        };

        var json = TranscriptFormats.Json.Format(document);
        Assert.Contains("\"tidyModel\"", json, StringComparison.Ordinal);
        Assert.Contains("\"replacedFrom\": \"objec\"", json, StringComparison.Ordinal);

        var read = JsonTranscriptReader.Read(json);
        Assert.Equal("gemma-4-E4B-it-qat-UD-Q4_K_XL", read.TidyModelId);
        Assert.Equal(ComputeBackend.Vulkan, read.TidyBackend);
        Assert.Equal(2, read.TidyRefusedSegments);
        Assert.Equal("objec", read.Segments[0].Words[1].ReplacedFrom);
        Assert.Single(read.ReplacedWords);

        // A document nobody tidied writes none of it.
        var plain = TranscriptFormats.Json.Format(document with { TidyModelId = null, TidyBackend = null, TidyRefusedSegments = null });
        Assert.DoesNotContain("tidy", plain, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheWebVttAndMarkdownHeadersSayTheTextWasTidied()
    {
        var document = Document() with { TidyModelId = "fake-tidier", TidyBackend = ComputeBackend.Cpu };

        Assert.Contains("NOTE Tidied by fake-tidier", TranscriptFormats.Vtt.Format(document), StringComparison.Ordinal);
        var markdown = TranscriptFormats.Markdown.Format(document);
        Assert.Contains("Tidied by", markdown, StringComparison.Ordinal);
        Assert.Contains("fake-tidier", markdown, StringComparison.Ordinal);
    }

    /// <summary>
    /// <see cref="Progress{T}"/> posts to a captured synchronisation context, and a test without
    /// one gets its reports late or never; this records them on the spot. The lock is not
    /// belt-and-braces: <see cref="TidyStage"/> calls its <c>onTidied</c> on a worker thread and
    /// runs four at once, so a bare <c>List.Add</c> here drops reports under load — which is what
    /// made the pass test flaky. What comes back is a snapshot, in landing order.
    /// </summary>
    private sealed class SynchronousProgress : IProgress<TranscriptionProgress>
    {
        private readonly List<TranscriptionProgress> _reported = [];

        public IReadOnlyList<TranscriptionProgress> Reported
        {
            get
            {
                lock (_reported)
                {
                    return [.. _reported];
                }
            }
        }

        public void Report(TranscriptionProgress value)
        {
            lock (_reported)
            {
                _reported.Add(value);
            }
        }
    }
}

internal sealed class GatedTidier(params string[] blockedLines) : ITranscriptTidier
{
    private readonly FakeTranscriptTidier _inner = new();
    private readonly Dictionary<string, RequestGate> _gates =
        blockedLines.ToDictionary(line => line, _ => new RequestGate(), StringComparer.Ordinal);

    public TidierCapabilities Capabilities => _inner.Capabilities;
    public IReadOnlyList<string> Lines => _inner.Lines;
    public ValueTask LoadAsync(CancellationToken ct = default) => _inner.LoadAsync(ct);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public Task WaitForRequestAsync(string line) =>
        _gates[line].Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

    public void Release(string line) => _gates[line].Released.SetResult();

    public async Task<string> TidyLineAsync(string line, CancellationToken ct = default)
    {
        if (_gates.TryGetValue(line, out var gate))
        {
            gate.Started.SetResult();
            await gate.Released.Task.WaitAsync(ct);
        }

        return await _inner.TidyLineAsync(line, ct);
    }

    private sealed class RequestGate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
