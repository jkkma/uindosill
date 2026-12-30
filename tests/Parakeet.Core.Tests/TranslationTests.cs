using Parakeet.Core.Formatting;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;

namespace Parakeet.Core.Tests;

/// <summary>
/// The translation seam, with nothing behind it. Every test here runs against the canned
/// translator or against a deliberately misbehaving one, because that is the whole point of the
/// seam existing before the model does: the invariants the 2026-08-19 spike settled — the target
/// token, the lost word timings, the preserved speakers — are asserted now, so the decode loop
/// arrives into a shape that already refuses to break them.
/// </summary>
public class TranslationTests
{
    private static TranscriptSegment Spoken(double start, double end, string text, string? speaker = null) =>
        new()
        {
            Start = TimeSpan.FromSeconds(start),
            End = TimeSpan.FromSeconds(end),
            Text = text,
            SourceSegmentIndex = (int)start,
            Speaker = speaker,
            Words =
            [
                new TranscriptWord
                {
                    Text = text.Split(' ')[0],
                    Start = TimeSpan.FromSeconds(start),
                    End = TimeSpan.FromSeconds(start + 0.4),
                    Speaker = speaker,
                },
            ],
        };

    private static TranscriptDocument Document(params TranscriptSegment[] segments) =>
        new() { Segments = segments, SourceName = "call.wav", ModelId = "tdt-0.6b-v3-f16" };

    [Fact]
    public async Task KnownEnglishKeepsTheSourceSegmentsAndNeverLoadsTheTranslator()
    {
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { FailOnLoad = true });
        var source = Document(Spoken(0, 1, "  Revenue rose.  It was $24.8 billion. ", "A"), Spoken(1, 2, "")) with
        {
            Language = "en-US",
        };

        var english = await TranscriptTranslation.TranslateAsync(source, translator);

        Assert.Same(source.Segments, english.Segments);
        Assert.Equal("en", english.TranslatedTo);
        Assert.Null(source.TranslatedTo);
        Assert.Null(english.TranslationBackend);
        Assert.Null(english.TranslationModelId);
        Assert.Equal(0, translator.LoadCount);
    }

    [Fact]
    public void ContextCannotExceedTheAvailableHistory()
    {
        var requests = TranslationRequest.Build(
            [Spoken(0, 1, "uno"), Spoken(1, 2, "dos"), Spoken(2, 3, "tres")],
            new TranslationOptions { ContextSegments = int.MaxValue }, targetToken: null);
        Assert.Empty(requests[0].Context);
        Assert.Equal(["uno"], requests[1].Context);
        Assert.Equal(["uno", "dos"], requests[2].Context);
    }

    [Fact]
    public async Task TranslationProvenanceUsesTheLazilyLoadedEngine()
    {
        await using var translator = new LazyTranslator();
        var output = await TranscriptTranslation.TranslateAsync(Document(Spoken(0, 1, "hola")), translator);
        Assert.Equal("loaded", output.TranslationModelId);
        Assert.Equal(ComputeBackend.WebGpu, output.TranslationBackend);
        Assert.Equal("beam 3", output.TranslationDecode);
    }

    private sealed class LazyTranslator : ITranscriptTranslator
    {
        public TranslatorCapabilities Capabilities { get; private set; } = new() { EngineName = "test", TargetToken = null };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask LoadAsync(CancellationToken ct = default)
        {
            Capabilities = Capabilities with { ModelId = "loaded", Backend = ComputeBackend.WebGpu, DecodeDescription = "beam 3" };
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<TranscriptSegment> TranslateAsync(
            IReadOnlyList<TranscriptSegment> segments, TranslationOptions options,
            IProgress<TranscriptionProgress>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await LoadAsync(ct);
            yield return segments.Single() with { Words = [], Text = "hello" };
        }
    }

    [Fact]
    public async Task TheTargetTokenIsOnEverySourceTheTranslatorIsGiven()
    {
        // The invariant the spike found the hard way: the same Spanish segments without >>eng<<
        // came back as fluent German — the checkpoint's first declared target — rather than as an
        // error. A forgotten prefix is therefore invisible downstream, so it is not a convention
        // a caller remembers; it is put on by the seam, and this is the test that says so.
        await using var translator = new FakeTranscriptTranslator();
        var document = Document(Spoken(0, 3, "hola qué tal"), Spoken(3, 6, "muy bien gracias"));

        await TranscriptTranslation.TranslateAsync(document, translator, TranslationOptions.Default);

        Assert.Equal(2, translator.Requests.Count);
        Assert.All(translator.Requests, r => Assert.StartsWith(">>eng<<", r.Source, StringComparison.Ordinal));
        Assert.Equal(">>eng<< hola qué tal", translator.Requests[0].Source);
    }

    [Fact]
    public void ASourceCannotBeBuiltWithABlankTargetToken()
    {
        // Blank is the shape a bug takes here: a translator whose target token is unset would
        // otherwise build a source that looks right and decodes without complaint.
        var segments = new[] { Spoken(0, 3, "hola") };

        Assert.Throws<ArgumentException>(() =>
            TranslationRequest.Build(segments, TranslationOptions.Default, "   "));
        Assert.Throws<ArgumentException>(() =>
            TranslationRequest.Build(segments, TranslationOptions.Default, string.Empty));
        Assert.Throws<ArgumentException>(() => TranslationRequest.Mark("hola", " "));
    }

    [Fact]
    public void ANullTargetTokenIsADeclarationAndTheSourceGoesBare()
    {
        // The Japanese checkpoint added 2026-09-04 reads one language into one and its vocabulary
        // has no >>eng<<: given the token it translates it as text. Null is how a translator says
        // it reads none, and it is the only way to get a source with nothing in front of it —
        // which is why null and blank are told apart rather than both refused or both allowed.
        var segments = new[] { Spoken(0, 3, "猫はかわいいです。"), Spoken(3, 6, "  今日は東京で会議があります。 ") };

        var requests = TranslationRequest.Build(segments, TranslationOptions.Default, null);

        Assert.Equal(["猫はかわいいです。", "今日は東京で会議があります。"], requests.Select(r => r.Source));
        Assert.True(TranslationRequest.IsMarked(requests[0].Source, null));
        Assert.Equal("猫はかわいいです。", TranslationRequest.Mark(" 猫はかわいいです。 ", null));
    }

    [Fact]
    public async Task ATranslatorThatDeclaresNoTokenIsGivenBareSourcesBySeam()
    {
        // The seam applies whatever the capabilities declare, so a translator that declares null
        // gets bare sources from TranscriptTranslation exactly as one declaring >>eng<< gets marked
        // ones — the same code path, no special case for either.
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { TargetToken = null });
        var document = Document(Spoken(0, 3, "猫はかわいいです。"));

        await TranscriptTranslation.TranslateAsync(document, translator, TranslationOptions.Default);

        Assert.Null(translator.Capabilities.TargetToken);
        Assert.Equal("猫はかわいいです。", Assert.Single(translator.Requests).Source);
    }

    [Fact]
    public async Task WordTimingsDoNotSurviveAndTheSegmentSaysSoRatherThanCarryingTheOldOnes()
    {
        await using var translator = new FakeTranscriptTranslator();
        Assert.False(translator.Capabilities.PreservesWordTimings);

        var document = Document(Spoken(0, 3, "hola qué tal"));
        Assert.NotEmpty(document.Segments[0].Words);

        var translated = await TranscriptTranslation.TranslateAsync(document, translator);

        Assert.Empty(Assert.Single(translated.Segments).Words);
    }

    [Fact]
    public async Task SpeakersAndTimesComeThroughUntouched()
    {
        // Speakers are decided by the pass before this one, from word alignment this pass destroys.
        // If translation could change them there would be no order in which both could be right.
        await using var translator = new FakeTranscriptTranslator();
        var document = Document(
            Spoken(0, 3, "hola qué tal", "Speaker 1"),
            Spoken(3, 6, "muy bien gracias", "Speaker 2"));

        var translated = await TranscriptTranslation.TranslateAsync(document, translator);

        Assert.Equal(["Speaker 1", "Speaker 2"], translated.Segments.Select(s => s.Speaker));
        Assert.Equal(TimeSpan.FromSeconds(3), translated.Segments[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(6), translated.Segments[1].End);
        Assert.Equal([0, 3], translated.Segments.Select(s => s.SourceSegmentIndex));
        Assert.Equal("[en] muy bien gracias", translated.Segments[1].Text);
    }

    [Fact]
    public async Task ASegmentOfSeveralSentencesIsTranslatedASentenceAtATimeAndEachEnglishSentenceKeepsItsOwnTimes()
    {
        // Asked for with two screenshots on 2026-08-23: three German lines at 02:43, 02:48 and
        // 02:53 and one English line at 02:43 holding all three. The translator is given the
        // sentences the transcript's word timings cut the segment into, so the English pairs with
        // those — first piece keeps the segment's start, last keeps its end, the cut between them
        // is a word's — and carries the source index and the speaker through. Units() is that same
        // split, which is what a caller comparing source against English has to compare against.
        await using var translator = new FakeTranscriptTranslator();
        var segment = new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(163),
            End = TimeSpan.FromSeconds(175),
            Text = "Die erste Zeit hat er geweint. Und ich stand hier. Meine Augen brennen",
            SourceSegmentIndex = 41,
            Speaker = "Speaker 2",
            Words =
            [
                Word("Die", 163.2, 163.4), Word("erste", 163.4, 163.8), Word("Zeit", 163.8, 164.1),
                Word("hat", 164.1, 164.3), Word("er", 164.3, 164.5), Word("geweint.", 164.5, 165.0),
                Word("Und", 168.0, 168.2), Word("ich", 168.2, 168.4), Word("stand", 168.4, 168.7), Word("hier.", 168.7, 169.1),
                Word("Meine", 173.0, 173.3), Word("Augen", 173.3, 173.7), Word("brennen", 173.7, 174.2),
            ],
        };
        var document = Document(Spoken(0, 3, "hola qué tal"), segment);

        var translated = await TranscriptTranslation.TranslateAsync(document, translator);

        Assert.Equal(4, translator.Requests.Count);
        Assert.Equal(">>eng<< Die erste Zeit hat er geweint.", translator.Requests[1].Source);
        Assert.Equal(">>eng<< Und ich stand hier.", translator.Requests[2].Source);
        Assert.Equal(">>eng<< Meine Augen brennen", translator.Requests[3].Source);

        Assert.Equal(4, translated.Segments.Count);
        var english = translated.Segments.Skip(1).ToList();
        Assert.Equal(
            [(163.0, 165.0), (168.0, 169.1), (173.0, 175.0)],
            english.Select(s => (Math.Round(s.Start.TotalSeconds, 3), Math.Round(s.End.TotalSeconds, 3))));
        Assert.All(english, s => Assert.Equal(41, s.SourceSegmentIndex));
        Assert.All(english, s => Assert.Equal("Speaker 2", s.Speaker));
        Assert.All(english, s => Assert.Empty(s.Words));
        Assert.Equal("[en] Und ich stand hier.", english[1].Text);

        // And the units the caller compares against are exactly what was sent.
        var units = TranscriptTranslation.Units(document);
        Assert.Equal(translated.Segments.Count, units.Count);
        Assert.Equal(units.Select(u => u.Start), translated.Segments.Select(s => s.Start));
        Assert.Null(TranslationNumerals.Describe(units, translated.Segments));

        static TranscriptWord Word(string text, double start, double end) =>
            new() { Text = text, Start = TimeSpan.FromSeconds(start), End = TimeSpan.FromSeconds(end) };
    }

    [Fact]
    public async Task TheDocumentRecordsWhatTranslatedItAndIntoWhat()
    {
        // A backend the fake does not default to, so the assertion below tells a provenance read
        // off the loaded translator from one defaulted into the document.
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { Backend = ComputeBackend.WebGpu });
        var document = Document(Spoken(0, 3, "hola"));

        Assert.False(document.IsTranslated);

        var translated = await TranscriptTranslation.TranslateAsync(document, translator);

        Assert.True(translated.IsTranslated);
        Assert.Equal("en", translated.TranslatedTo);
        Assert.Equal("fake-translator", translated.TranslationModelId);
        Assert.Equal(ComputeBackend.WebGpu, translated.TranslationBackend);

        // And the search, which until 2026-08-22 the sidecar reported and no transcript carried.
        Assert.Equal("canned, beam 1", translated.TranslationDecode);

        // The ASR provenance is not overwritten by the translator's: both models are on the page.
        Assert.Equal("tdt-0.6b-v3-f16", translated.ModelId);
    }

    [Fact]
    public async Task ContextIsTheOnlyLeverAndItReachesTheTranslator()
    {
        await using var translator = new FakeTranscriptTranslator();
        var document = Document(
            Spoken(0, 3, "uno"),
            Spoken(3, 6, "dos"),
            Spoken(6, 9, "tres"));

        await TranscriptTranslation.TranslateAsync(document, translator, new TranslationOptions { ContextSegments = 2 });

        Assert.Empty(translator.Requests[0].Context);
        Assert.Equal(["uno"], translator.Requests[1].Context);
        Assert.Equal(["uno", "dos"], translator.Requests[2].Context);

        // Zero is the default, because nothing has measured what context buys.
        Assert.Equal(0, TranslationOptions.Default.ContextSegments);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationOptions { ContextSegments = -1 }.Validate());
    }

    [Fact]
    public async Task AnOverLongSegmentIsRefusedRatherThanTruncated()
    {
        // A truncated source translates fluently and says nothing about the half it dropped, which
        // is the failure this whole contract exists to avoid. The fake counts whitespace tokens
        // instead of SentencePiece ones; what is under test is the refusal, not the count.
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { MaxSourceTokens = 4 });
        var document = Document(Spoken(0, 3, "uno dos"), Spoken(3, 6, "uno dos tres cuatro cinco"));

        var refused = await Assert.ThrowsAsync<SegmentTooLongException>(
            () => TranscriptTranslation.TranslateAsync(document, translator));

        Assert.Equal(1, refused.SegmentIndex);
        Assert.Equal(4, refused.Limit);
        Assert.Equal(6, refused.Tokens);   // five words plus the target token
    }

    [Fact]
    public async Task ATranslatorThatKeepsTheOldWordTimingsIsRefused()
    {
        // The one failure that produces a file which looks entirely correct: new text, old times,
        // and a player highlighting a word nobody said at that moment.
        await using var translator = new MisbehavingTranslator(MisbehavingTranslator.Fault.KeepsWords);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TranscriptTranslation.TranslateAsync(Document(Spoken(0, 3, "hola")), translator));

        Assert.Contains("lie with timestamps on it", thrown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MisbehavingTranslator.Fault.DropsASegment, "loses transcript")]
    [InlineData(MisbehavingTranslator.Fault.MovesASegment, "belongs to the audio")]
    [InlineData(MisbehavingTranslator.Fault.ChangesTheSpeaker, "changed who said segment")]
    public async Task ATranslatorThatChangesAnythingButTheTextIsRefused(MisbehavingTranslator.Fault fault, string expected)
    {
        await using var translator = new MisbehavingTranslator(fault);
        var document = Document(Spoken(0, 3, "hola", "Speaker 1"), Spoken(3, 6, "adiós", "Speaker 1"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TranscriptTranslation.TranslateAsync(document, translator));

        Assert.Contains(expected, thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATranslatorThatNeedsToldTheSourceLanguageCannotBeDriven()
    {
        // Nothing in this pipeline detects one: the transcript's language field records what was
        // requested rather than what was heard, and the hint is inert on this checkpoint. So a
        // one-to-one translator is refused up front instead of being handed a guess.
        await using var translator = new MisbehavingTranslator(MisbehavingTranslator.Fault.NeedsTheSourceLanguage);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TranscriptTranslation.TranslateAsync(Document(Spoken(0, 3, "hola")), translator));

        Assert.Contains("many-to-one", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptySegmentComesBackEmptyRatherThanDroppedOrPrefixed()
    {
        await using var translator = new FakeTranscriptTranslator();
        var document = new TranscriptDocument
        {
            Segments =
            [
                Spoken(0, 3, "hola"),
                new TranscriptSegment { Start = TimeSpan.FromSeconds(3), End = TimeSpan.FromSeconds(6), Text = "  " },
            ],
        };

        var translated = await TranscriptTranslation.TranslateAsync(document, translator);

        Assert.Equal(2, translated.Segments.Count);
        Assert.True(translated.Segments[1].IsEmpty);
    }

    [Fact]
    public async Task APreCancelledPassPropagatesCancellationAndAdvertisesSupport()
    {
        await using var translator = new FakeTranscriptTranslator();

        Assert.True(translator.Capabilities.SupportsCancellation);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => TranscriptTranslation.TranslateAsync(
                Document(Spoken(0, 3, "hola")), translator, ct: cancellation.Token));
    }

    [Fact]
    public async Task TheFakeLoadsOnceAndReportsProgressThroughTheTranslationStage()
    {
        await using var translator = new FakeTranscriptTranslator();
        var reports = new List<TranscriptionProgress>();
        var document = Document(Spoken(0, 3, "uno"), Spoken(3, 6, "dos"));

        await TranscriptTranslation.TranslateAsync(
            document, translator, progress: new ImmediateProgress<TranscriptionProgress>(reports.Add));

        await translator.LoadAsync();
        Assert.Equal(1, translator.LoadCount);
        Assert.NotEmpty(reports);
        Assert.All(reports, r => Assert.Equal(TranscriptionStage.Translating, r.Stage));
        Assert.Equal(2, reports[^1].SegmentsCompleted);
    }

    [Fact]
    public async Task TheEnglishIsMarkedInEveryFormatThatCanCarryItAndTheRestAreUnchanged()
    {
        await using var translator = new FakeTranscriptTranslator(new FakeTranslatorOptions { Backend = ComputeBackend.WebGpu });
        var source = Document(Spoken(0, 3, "hola qué tal"));
        var translated = await TranscriptTranslation.TranslateAsync(source, translator);

        var json = TranscriptFormats.Json.Format(translated);
        Assert.Contains("\"translatedTo\": \"en\"", json, StringComparison.Ordinal);
        Assert.Contains("\"translationModel\": \"fake-translator\"", json, StringComparison.Ordinal);
        Assert.Contains("\"translationBackend\": \"webgpu\"", json, StringComparison.Ordinal);

        var markdown = TranscriptFormats.Markdown.Format(translated);
        Assert.Contains("| Translated into | en |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Translation model | fake-translator |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Translation backend | webgpu |", markdown, StringComparison.Ordinal);

        var vtt = TranscriptFormats.Vtt.Format(translated);
        Assert.Contains("NOTE Translated into en by fake-translator.", vtt, StringComparison.Ordinal);

        // SubRip has no comment syntax and plain text has no header, so neither says anything the
        // provenance would change: for those two the .en in the file name is the whole of the
        // marker, which is why the writer puts it there.
        var unmarked = translated with { TranslatedTo = null, TranslationModelId = null };
        Assert.Equal(TranscriptFormats.Srt.Format(unmarked), TranscriptFormats.Srt.Format(translated));
        Assert.Equal(TranscriptFormats.PlainText.Format(unmarked), TranscriptFormats.PlainText.Format(translated));

        // And an untranslated document is byte-identical to what it always was.
        Assert.DoesNotContain("translatedTo", TranscriptFormats.Json.Format(source), StringComparison.Ordinal);
        Assert.DoesNotContain("translationBackend", TranscriptFormats.Json.Format(source), StringComparison.Ordinal);
        Assert.DoesNotContain("Translated into", TranscriptFormats.Markdown.Format(source), StringComparison.Ordinal);
        Assert.DoesNotContain("Translation backend", TranscriptFormats.Markdown.Format(source), StringComparison.Ordinal);
        Assert.StartsWith("WEBVTT\n\n1\n", TranscriptFormats.Vtt.Format(source), StringComparison.Ordinal);
    }

    [Fact]
    public void TheWordTimedAndPlainWebVttStayIdenticalOnceTheTagsAreStripped()
    {
        // The note has to be in both or the invariant that catches a misplaced word timing breaks
        // on exactly the documents the note exists for.
        var document = new TranscriptDocument
        {
            Segments = [Spoken(0, 3, "hello there")],
            TranslatedTo = "en",
            TranslationModelId = "fake-translator",
        };

        var words = TranscriptFormats.WordTimedVtt.Format(document);
        var stripped = new string(Strip(words).ToArray());

        Assert.Contains("NOTE Translated into en", words, StringComparison.Ordinal);
        Assert.Equal(TranscriptFormats.Vtt.Format(document), stripped);

        static IEnumerable<char> Strip(string vtt)
        {
            var inTag = false;
            foreach (var c in vtt)
            {
                if (c == '<')
                {
                    inTag = true;
                }
                else if (c == '>' && inTag)
                {
                    inTag = false;
                }
                else if (!inTag)
                {
                    yield return c;
                }
            }
        }
    }

    /// <summary>
    /// A translator that breaks exactly one clause of the contract, so the driver's refusals are
    /// held by something that really does the wrong thing rather than by a comment.
    /// </summary>
    public sealed class MisbehavingTranslator : ITranscriptTranslator
    {
        public enum Fault
        {
            KeepsWords,
            DropsASegment,
            MovesASegment,
            ChangesTheSpeaker,
            NeedsTheSourceLanguage,
        }

        private readonly Fault _fault;

        public MisbehavingTranslator(Fault fault) => _fault = fault;

        public TranslatorCapabilities Capabilities => new()
        {
            EngineName = "misbehaving",
            ModelId = "misbehaving",
            TargetToken = ">>eng<<",
            RequiresSourceLanguage = _fault == Fault.NeedsTheSourceLanguage,
            PreservesWordTimings = false,
            SupportsCancellation = true,
        };

        public ValueTask LoadAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<TranscriptSegment> TranslateAsync(
            IReadOnlyList<TranscriptSegment> segments,
            TranslationOptions options,
            IProgress<TranscriptionProgress>? progress = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();

            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];

                if (_fault == Fault.DropsASegment && i == segments.Count - 1)
                {
                    yield break;
                }

                var wellBehaved = segment with { Text = "translated", Words = [] };

                yield return _fault switch
                {
                    Fault.KeepsWords => segment with { Text = "translated" },
                    Fault.MovesASegment => wellBehaved with { Start = segment.Start + TimeSpan.FromSeconds(1) },
                    Fault.ChangesTheSpeaker => wellBehaved with { Speaker = "Speaker 9" },
                    _ => wellBehaved,
                };
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// The flag that says a translated segment lost a number.
/// </summary>
/// <remarks>
/// Two failure modes to hold apart, and the second is the one that decides whether a flag is worth
/// having. It has to fire when a date or a quantity really did go missing, and it has to stay quiet
/// when the English merely wrote the number differently — as words, with a different separator, or
/// with the digits regrouped. A flag that fires on every sentence with a number in it is a flag
/// nobody reads by the second file.
/// </remarks>
public class TranslationNumeralsTests
{
    [Fact]
    public void ANumberTheEnglishDoesNotCarryIsReported()
    {
        // The measured failure, after GermanNumberWords has done its half: the source now says 1929
        // and the English still says a century.
        Assert.Equal(
            ["1929"],
            TranslationNumerals.Missing(
                "Ralf Dahrendorf wurde 1929 in Hamburg geboren.",
                "Ralf Dahrendorf was born in Hamburg in the nineteenth century."));
    }

    [Fact]
    public void TheSourceIsCheckedAsTheTranslatorReadIt()
    {
        // The trap, and the one this pair of features exists for. The recogniser writes the year as
        // a word; TranslationRequest.Mark turns it into 1929 before the model sees it. If this
        // compared the RAW source instead, there would be no numeral in it to be missing, and the
        // exact failure being guarded against would be the one case the flag could never fire on.
        Assert.Equal(
            ["1929"],
            TranslationNumerals.Missing(
                "Ralf Dahrendorf wurde neunzehnhundertneunundzwanzig in Hamburg geboren.",
                "Ralf Dahrendorf was born in Hamburg in the nineteenth century."));

        // And when the translation gets it right, nothing is said.
        Assert.Empty(TranslationNumerals.Missing(
            "Ralf Dahrendorf wurde neunzehnhundertneunundzwanzig in Hamburg geboren.",
            "Ralf Dahrendorf was born in Hamburg in 1929."));
    }

    [Fact]
    public void ANumberSpelledOutInEnglishIsNotAMissingNumber()
    {
        // This is the whole reason the English side goes through the word-error-rate normaliser
        // first. Without it every small number in every transcript would be flagged, and the one
        // that matters would be somewhere in the noise.
        Assert.Empty(TranslationNumerals.Missing("Es waren 12 Personen.", "There were twelve people."));
        Assert.Empty(TranslationNumerals.Missing("252 Meter", "two hundred and fifty two metres"));
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("[", "]")]
    [InlineData("<", ">")]
    public void LosingABracketedSourceNumberIsReported(string open, string close)
    {
        Assert.Equal(
            ["500"],
            TranslationNumerals.Missing($"Es kostete {open}500 Euro{close}.", "It cost some money."));

        // The same number elsewhere cannot account for a lost parenthetical repetition.
        Assert.Equal(
            ["500"],
            TranslationNumerals.Missing($"500 Euro {open}500 Euro{close}", "500 euros"));
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("[", "]")]
    [InlineData("<", ">")]
    public void BracketsOnEitherSideDoNotHideAPreservedNumber(string open, string close)
    {
        Assert.Empty(TranslationNumerals.Missing("500 Euro", $"{open}500 euros{close}"));
        Assert.Empty(TranslationNumerals.Missing($"{open}500 Euro{close}", "500 euros"));
        Assert.Empty(TranslationNumerals.Missing($"{open}500 Euro{close}", $"{open}500 euros{close}"));
    }

    [Theory]
    [InlineData("(five hundred euros)", "500")]
    [InlineData("[two hundred and fifty-two metres]", "252")]
    [InlineData("<three point two million>", "3,2")]
    [InlineData("(1,000 metres)", "1.000")]
    public void BracketedEnglishKeepsNumberWordAndSeparatorNormalization(string translated, string source)
    {
        Assert.Empty(TranslationNumerals.Missing(source, translated));
    }

    [Fact]
    public void SeparatorsAreNotDifferences()
    {
        // German writes a thousand as 1.000 and a decimal as 3,2; English does the opposite. Neither
        // is a lost number, and a flag that could not tell the two apart would fire on every large
        // figure in every European language.
        Assert.Empty(TranslationNumerals.Missing("1.000 Meter", "1,000 metres"));
        Assert.Empty(TranslationNumerals.Missing("3,2 Millionen", "3.2 million"));
    }

    [Fact]
    public void RepeatsAreCountedRatherThanSetified()
    {
        // "5 people in 5 rooms" losing one of the fives is a loss, and present-or-absent would
        // report nothing.
        Assert.Equal(
            ["5"],
            TranslationNumerals.Missing("5 Personen in 5 Räumen", "5 people in several rooms"));
    }

    [Fact]
    public void ANumberTheEnglishAddedIsNotReported()
    {
        // One-directional on purpose. Invention is a different defect from loss, it has not been
        // observed, and a rule written for it would be a rule nothing calibrated.
        Assert.Empty(TranslationNumerals.Missing("einige Personen", "about 6 people"));
    }

    [Fact]
    public void TextWithNoNumbersIsNeverFlagged()
    {
        Assert.Empty(TranslationNumerals.Missing(
            "Esto parece tener sentido.", "This seems to make sense."));
    }

    [Fact]
    public void TheDescriptionNamesTheSegmentsAndSummarisesTheRest()
    {
        var source = Enumerable.Range(0, 8).Select(i => new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(i * 10),
            End = TimeSpan.FromSeconds((i * 10) + 9),
            Text = $"Im Jahr {1900 + i} geschah etwas.",
        }).ToList();

        var translated = source.Select(s => s with { Text = "Something happened that year." }).ToList();

        var description = TranslationNumerals.Describe(source, translated);

        Assert.NotNull(description);
        Assert.Contains("8 segments carry a number the English does not", description, StringComparison.Ordinal);
        Assert.Contains("[00:00] 1900", description, StringComparison.Ordinal);
        Assert.Contains("[00:40] 1904", description, StringComparison.Ordinal);   // the fifth, at the limit
        Assert.DoesNotContain("1905", description, StringComparison.Ordinal);     // past it
        Assert.Contains("and 3 more", description, StringComparison.Ordinal);

        // Nothing lost, nothing said.
        Assert.Null(TranslationNumerals.Describe(source, source));
    }

    [Fact]
    public void AnHourIntoAFileTheTimestampCarriesTheHour()
    {
        var source = new List<TranscriptSegment>
        {
            new() { Start = TimeSpan.FromMinutes(93), End = TimeSpan.FromMinutes(94), Text = "Im Jahr 1929." },
        };
        var translated = new List<TranscriptSegment>
        {
            source[0] with { Text = "That year." },
        };

        var description = TranslationNumerals.Describe(source, translated);
        Assert.NotNull(description);
        Assert.Contains("[01:33:00]", description, StringComparison.Ordinal);
    }
}
