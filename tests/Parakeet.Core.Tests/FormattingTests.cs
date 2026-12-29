using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Formatting;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public class TimecodeTests
{
    [Theory]
    [InlineData(0, "00:00:00,000")]
    [InlineData(1.234, "00:00:01,234")]
    [InlineData(61.5, "00:01:01,500")]
    [InlineData(3661.001, "01:01:01,001")]
    public void SrtTimecodesUseCommaAndThreeDigits(double seconds, string expected) =>
        Assert.Equal(expected, Timecode.ToSrt(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void VttTimecodesUseADot() =>
        Assert.Equal("00:00:01.234", Timecode.ToVtt(TimeSpan.FromSeconds(1.234)));

    [Fact]
    public void HoursDoNotWrapAtTwentyFour()
    {
        // TimeSpan.Hours would report 1 for a 25-hour offset and produce a corrupt file.
        Assert.Equal("25:00:00,000", Timecode.ToSrt(TimeSpan.FromHours(25)));
    }

    [Fact]
    public void NegativeTimesClampRatherThanEmitAnInvalidCue() =>
        Assert.Equal("00:00:00,000", Timecode.ToSrt(TimeSpan.FromSeconds(-3)));
}

public class SubtitleCueBuilderTests
{
    private static TranscriptSegment Segment(double start, double end, string text, bool withWords = true)
    {
        var words = new List<TranscriptWord>();
        if (withWords)
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var slice = (end - start) / Math.Max(1, parts.Length);
            for (var i = 0; i < parts.Length; i++)
            {
                words.Add(new TranscriptWord
                {
                    Text = parts[i],
                    Start = TimeSpan.FromSeconds(start + (slice * i)),
                    End = TimeSpan.FromSeconds(start + (slice * (i + 1))),
                    Confidence = 0.9f,
                });
            }
        }

        return new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(start),
            End = TimeSpan.FromSeconds(end),
            Text = text,
            Words = words,
        };
    }

    [Fact]
    public void ShortSegmentBecomesOneCue()
    {
        var cues = SubtitleCueBuilder.Build([Segment(0, 2, "hello there")]);

        var cue = Assert.Single(cues);
        Assert.Equal("hello there", cue.Text);
    }

    [Theory]
    [InlineData("srt", "00:00:01,000")]
    [InlineData("vtt", "00:00:01.000")]
    [InlineData("vtt-words", "00:00:01.000")]
    public void ReadabilityPaddingStopsAtTheKnownEndOfTheRecording(string format, string timecode)
    {
        var duration = TimeSpan.FromSeconds(1);
        var segments = new[] { Segment(0.98, 1.0, "Finished.") };
        var document = new TranscriptDocument { AudioDuration = duration, Segments = segments };

        Assert.True(Assert.Single(SubtitleCueBuilder.Build(segments)).End > duration);
        Assert.Equal(duration, Assert.Single(SubtitleCueBuilder.Build(segments, audioDuration: duration)).End);

        var formatted = TranscriptFormats.Get(format).Format(document);
        Assert.Contains($" --> {timecode}", formatted, StringComparison.Ordinal);
        Assert.Contains("Finished", formatted, StringComparison.Ordinal);

        // Alignment may round the last word to the exact file boundary. Its cue still needs a
        // nonzero interval at millisecond precision, and cannot overlap the previous text.
        var nearEnd = new[] { Segment(0.9, 0.9999, "Earlier."), Segment(1.0, 1.0, "Finished.") };
        var bounded = SubtitleCueBuilder.Build(nearEnd, audioDuration: duration);
        Assert.Equal(2, bounded.Count);
        Assert.True(bounded[0].End <= bounded[1].Start);
        Assert.Equal(duration - TimeSpan.FromMilliseconds(1), bounded[1].Start);
        Assert.Equal(duration, bounded[1].End);
    }

    [Fact]
    public void LongSegmentIsSplitAtWordBoundaries()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 60));
        var cues = SubtitleCueBuilder.Build([Segment(0, 25, text)]);

        Assert.True(cues.Count > 1);
        Assert.All(cues, c => Assert.All(c.Lines, line => Assert.DoesNotContain("wor ", line, StringComparison.Ordinal)));
        Assert.Equal(60, cues.Sum(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }

    [Fact]
    public void CuesNeverOverlap()
    {
        var text = string.Join(' ', Enumerable.Repeat("something", 80));
        var cues = SubtitleCueBuilder.Build([Segment(0, 30, text), Segment(30, 60, text)]);

        AssertSplitText($"{text} {text}", cues);
        for (var i = 1; i < cues.Count; i++)
        {
            // Overlapping cues make players drop one silently, which loses text with no error.
            Assert.True(cues[i].Start >= cues[i - 1].End, $"cue {i} starts before cue {i - 1} ends");
        }
    }

    [Fact]
    public void CuesRespectTheDurationCap()
    {
        var options = SubtitleOptions.Default with { MaxCueDuration = TimeSpan.FromSeconds(4) };
        var text = string.Join(' ', Enumerable.Repeat("a", 200));
        var cues = SubtitleCueBuilder.Build([Segment(0, 30, text)], options);

        AssertSplitText(text, cues);
        Assert.All(cues, c => Assert.True(c.End - c.Start <= TimeSpan.FromSeconds(4.5)));
    }

    [Fact]
    public void SegmentWithoutWordTimestampsIsStillSplitAndTimed()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 60));
        var cues = SubtitleCueBuilder.Build([Segment(10, 40, text, withWords: false)]);

        Assert.True(cues.Count > 1);
        Assert.Equal(TimeSpan.FromSeconds(10), cues[0].Start);
        Assert.InRange(cues[^1].End.TotalSeconds, 39, 41);
    }

    [Fact]
    public void SegmentWithoutWordTimestampsRespectsTheDurationCapToo()
    {
        // The no-word path split by characters only, so a 26 s cue came out of a 30 s segment
        // against a 7 s cap that only the word-timed path enforced — and every cue of a translated
        // subtitle is on this path, because translation carries no word timings.
        var text = string.Join(' ', Enumerable.Repeat("word", 12));
        var cues = SubtitleCueBuilder.Build([Segment(10, 36, text, withWords: false)]);

        Assert.True(cues.Count >= 4, $"only {cues.Count} cue(s) for 26 s under a 7 s cap");
        Assert.All(cues, c => Assert.True(
            c.End - c.Start <= SubtitleOptions.Default.MaxCueDuration + TimeSpan.FromMilliseconds(1),
            $"a {(c.End - c.Start).TotalSeconds:0.##} s cue against a 7 s cap"));
        Assert.Equal(TimeSpan.FromSeconds(10), cues[0].Start);
        Assert.InRange(cues[^1].End.TotalSeconds, 35, 37);
    }

    [Fact]
    public void EmptySegmentsAreSkipped()
    {
        var cues = SubtitleCueBuilder.Build([Segment(0, 2, "   ", withWords: false), Segment(3, 5, "real text")]);

        var cue = Assert.Single(cues);
        Assert.Equal("real text", cue.Text);
    }

    [Fact]
    public void GreedyFillDoesNotStrandAWordAloneAtTheEndOfASegment()
    {
        // Taken from a real transcript: 167 characters at a capacity of 84 filled greedily to
        // 79 + 82 + "thing.", leaving one word flashing on screen by itself.
        const string Text =
            "And and I just want to reiterate that the trial system in that game for learning combos " +
            "is really, really well done. And I wish that other games would copy the same thing.";

        var cues = SubtitleCueBuilder.Build([Segment(0, 8, Text)]);

        Assert.True(cues.Count > 1, "the fixture should span several cues");
        Assert.True(cues[^1].Text.Length >= 16, $"last cue is a widow: '{cues[^1].Text}'");

        // Rebalancing must not lose or duplicate a single word.
        Assert.Equal(
            Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length,
            cues.Sum(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }

    [Fact]
    public void GenuinelyShortSegmentsAreLeftAlone()
    {
        // "Mm-hmm." is a real utterance, not a leftover, and must keep its own cue — written, like
        // every cue since 2026-08-23, without its sentence-final stop (TrailingStopTests has the rule).
        var cues = SubtitleCueBuilder.Build([Segment(0, 1, "Mm-hmm."), Segment(2, 3, "Um")]);

        Assert.Equal(2, cues.Count);
        Assert.Equal("Mm-hmm", cues[0].Text);
        Assert.Equal("Um", cues[1].Text);
    }

    [Fact]
    public void RebalancingWillNotStraddleALongPauseToAvoidAWidow()
    {
        // From a real podcast transcript: "...get into local." then nine seconds of laughter, then
        // "Yeah. Correct." Rebalancing on characters alone merged across the gap and produced a
        // cue on screen for 11.9 seconds. An over-long cue is worse than a short one.
        var words = new List<TranscriptWord>();
        void Add(string text, double start, double end) => words.Add(new TranscriptWord
        {
            Text = text,
            Start = TimeSpan.FromSeconds(start),
            End = TimeSpan.FromSeconds(end),
            Confidence = 0.9f,
        });

        var t = 205.0;
        foreach (var word in "you switch to like passport bro content you can just keep the name get into local".Split(' '))
        {
            Add(word, t, t + 0.25);
            t += 0.3;
        }

        Add("Yeah.", 219.0, 219.4);
        Add("Correct.", 219.5, 220.2);

        var segment = new TranscriptSegment
        {
            Start = TimeSpan.FromSeconds(205),
            End = TimeSpan.FromSeconds(220.3),
            Text = string.Join(' ', words.Select(w => w.Text)),
            Words = words,
        };

        var cues = SubtitleCueBuilder.Build([segment]);

        AssertSplitText("you switch to like passport bro content you can just keep the name get into local Yeah. Correct", cues);
        Assert.All(cues, c => Assert.True(
            c.End - c.Start <= SubtitleOptions.Default.MaxCueDuration + TimeSpan.FromMilliseconds(1),
            $"cue spans {(c.End - c.Start).TotalSeconds:0.##}s: '{c.Text}'"));
    }

    [Fact]
    public void RebalancingKeepsEveryCueWithinCapacity()
    {
        var text = string.Join(' ', Enumerable.Repeat("elephantine", 15)) + " x";
        var cues = SubtitleCueBuilder.Build([Segment(0, 20, text)]);

        AssertSplitText(text, cues);
        Assert.All(cues, c => Assert.True(c.Text.Length <= SubtitleOptions.Default.Capacity, c.Text));
    }

    [Fact]
    public void LinesStayWithinTheCharacterLimit()
    {
        var text = string.Join(' ', Enumerable.Repeat("elephant", 30));
        var cues = SubtitleCueBuilder.Build([Segment(0, 30, text)]);

        AssertSplitText(text, cues);
        Assert.All(cues, c => Assert.True(c.Lines.Count <= 2));
        Assert.All(cues, c => Assert.All(c.Lines, line => Assert.True(line.Length <= 50, line)));
    }

    private static void AssertSplitText(string text, IReadOnlyList<SubtitleCue> cues)
    {
        Assert.True(cues.Count > 1);
        Assert.Equal(text, string.Join(' ', cues.Select(cue => cue.Text)));
    }

    [Fact]
    public void EachLineKnowsExactlyWhichWordsWereWrappedIntoIt()
    {
        // The alignment the whole word-timing feature rests on. It used to be recoverable only by
        // re-splitting a finished line and trusting the tokens to still line up with the words
        // they came from; a drift there moves every timestamp onto its neighbour and leaves output
        // that reads as completely correct.
        var text = string.Join(' ', Enumerable.Repeat("elephant", 30));
        var cues = SubtitleCueBuilder.Build([Segment(0, 30, text)]);

        Assert.All(cues, cue =>
        {
            Assert.Equal(cue.Lines.Count, cue.LineWords.Count);
            for (var i = 0; i < cue.Lines.Count; i++)
            {
                Assert.Equal(cue.Lines[i], string.Join(" ", cue.LineWords[i].Select(w => w.Text.Trim())));
            }
        });

        // And nothing is lost or reordered between the segment and the cues it became.
        Assert.Equal(30, cues.Sum(c => c.Words.Count()));
        Assert.All(cues, cue => Assert.True(
            cue.Words.Zip(cue.Words.Skip(1)).All(pair => pair.Second.Start >= pair.First.Start),
            "words within a cue are out of order"));
    }

    [Fact]
    public void SegmentWithoutWordTimestampsCarriesNoWordsAtAll()
    {
        // Path B synthesises cue times from each chunk's share of the characters. There are no
        // TranscriptWord instances on that path to attach, and an empty list is the honest answer
        // — a formatter must be able to tell "no timings" from "timings at zero".
        var text = string.Join(' ', Enumerable.Repeat("word", 60));
        var cues = SubtitleCueBuilder.Build([Segment(10, 40, text, withWords: false)]);

        Assert.NotEmpty(cues);
        Assert.All(cues, cue => Assert.Empty(cue.LineWords));
        Assert.All(cues, cue => Assert.NotEmpty(cue.Lines));
    }
}

public class FormatterTests
{
    private static TranscriptDocument Document() => new()
    {
        SourceName = "meeting.wav",
        AudioDuration = TimeSpan.FromSeconds(12),
        ModelId = "parakeet-tdt-0.6b-v3-q8_0",
        Quantisation = "q8_0",
        Backend = ComputeBackend.Vulkan,
        ProcessingTime = TimeSpan.FromSeconds(1.2),
        SpeechDetector = "energy gate",
        Segments =
        [
            new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(0.5),
                End = TimeSpan.FromSeconds(3),
                Text = "first thing we should do",
                Words =
                [
                    new TranscriptWord { Text = "first", Start = TimeSpan.FromSeconds(0.5), End = TimeSpan.FromSeconds(0.9), Confidence = 0.95f },
                    new TranscriptWord { Text = "thing", Start = TimeSpan.FromSeconds(0.9), End = TimeSpan.FromSeconds(1.4), Confidence = 0.4f },
                ],
            },
            new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(5),
                End = TimeSpan.FromSeconds(8),
                Text = "and | then the second",
            },
        ],
    };

    [Fact]
    public void SrtHasNumberedCuesWithArrows()
    {
        var srt = TranscriptFormats.Srt.Format(Document());
        var lines = srt.Split('\n');

        Assert.Equal("1", lines[0]);
        Assert.Contains("-->", lines[1], StringComparison.Ordinal);
        Assert.Contains("00:00:00,500", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("\n\n", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void VttStartsWithTheSignature()
    {
        var vtt = TranscriptFormats.Vtt.Format(Document());

        Assert.StartsWith("WEBVTT\n\n", vtt, StringComparison.Ordinal);
        Assert.Contains("00:00:00.500", vtt, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonCarriesProvenanceAndWordTimings()
    {
        var json = TranscriptFormats.Json.Format(Document());
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("meeting.wav", root.GetProperty("source").GetString());
        Assert.Equal("q8_0", root.GetProperty("quantisation").GetString());
        Assert.Equal("vulkan", root.GetProperty("backend").GetString());
        Assert.Equal("energy gate", root.GetProperty("speechDetector").GetString());

        // And absent, not null, from a document that does not know — the shape a transcript had
        // before the field existed.
        var unknown = TranscriptFormats.Json.Format(Document() with { SpeechDetector = null });
        Assert.DoesNotContain("speechDetector", unknown, StringComparison.Ordinal);

        var segments = root.GetProperty("segments");
        Assert.Equal(2, segments.GetArrayLength());

        var first = segments[0];
        Assert.Equal(0.5, first.GetProperty("start").GetDouble());
        Assert.Equal("first", first.GetProperty("words")[0].GetProperty("w").GetString());
    }

    /// <summary>
    /// Every provenance field is metadata, including the ones that describe an edit made to the
    /// labels rather than the machinery that produced them.
    /// </summary>
    /// <remarks>
    /// The whole block is one switch and the speaker fields have to be inside it. A caller that
    /// asked for no metadata and got back the count somebody ran with, or the merges that count
    /// forced, would be getting provenance it had opted out of — and these two are the newest, so
    /// they are the ones most likely to be added outside the guard.
    /// </remarks>
    [Fact]
    public void SuppressingMetadataSuppressesTheSpeakerProvenanceToo()
    {
        var labelled = Document() with
        {
            SpeakerModelId = "pyannote-speaker-diarization-community-1",
            SpeakerBackend = ComputeBackend.Cuda,
            RequestedSpeakerCount = 2,
            SpeakerFolds =
            [
                new SpeakerFold
                {
                    Dropped = "SPEAKER_02",
                    Kept = "SPEAKER_00",
                    OverlapSeconds = 0.4,
                    RunnerUpSeconds = 57.6,
                },
            ],
        };

        var bare = TranscriptFormats.Json.Format(
            labelled, TranscriptFormatOptions.Default with { IncludeMetadata = false });
        using var json = JsonDocument.Parse(bare);

        Assert.False(json.RootElement.TryGetProperty("model", out _));
        Assert.False(json.RootElement.TryGetProperty("speakerModel", out _));
        Assert.False(json.RootElement.TryGetProperty("speakerBackend", out _));
        Assert.False(json.RootElement.TryGetProperty("requestedSpeakerCount", out _));
        Assert.False(json.RootElement.TryGetProperty("speakerFolds", out _));
        Assert.Equal(2, json.RootElement.GetProperty("segments").GetArrayLength());

        // And with metadata on, all four are there — otherwise this test passes on a formatter
        // that never writes them at all.
        using var full = JsonDocument.Parse(TranscriptFormats.Json.Format(labelled));
        Assert.Equal("pyannote-speaker-diarization-community-1", full.RootElement.GetProperty("speakerModel").GetString());
        Assert.Equal("cuda", full.RootElement.GetProperty("speakerBackend").GetString());
        Assert.Equal(2, full.RootElement.GetProperty("requestedSpeakerCount").GetInt32());
        Assert.Equal(1, full.RootElement.GetProperty("speakerFolds").GetArrayLength());

        var markdown = TranscriptFormats.Markdown.Format(
            labelled, TranscriptFormatOptions.Default with { IncludeMetadata = false });
        Assert.DoesNotContain("Speaker backend", markdown, StringComparison.Ordinal);
        Assert.Contains("| Speaker backend | cuda |", TranscriptFormats.Markdown.Format(labelled), StringComparison.Ordinal);
        Assert.DoesNotContain("Speaker count requested", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Speaker folds", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTranslationDecodeReachesTheJsonAndTheMarkdownProvenance()
    {
        // The graphs are pinned and the search over them is not, so a transcript that names the
        // checkpoint and the provider has named half of what produced its English. Until 2026-08-22
        // the sidecar reported the decode and only the translate verb's stderr ever showed it.
        var document = Document() with
        {
            TranslatedTo = "en",
            TranslationModelId = "opus-mt",
            TranslationBackend = ComputeBackend.WebGpu,
            TranslationDecode = "beam 6, at most 512 new tokens, length penalty 1, early stopping off",
        };

        using var json = JsonDocument.Parse(TranscriptFormats.Json.Format(document));
        Assert.Equal(
            "beam 6, at most 512 new tokens, length penalty 1, early stopping off",
            json.RootElement.GetProperty("translationDecode").GetString());

        var markdown = TranscriptFormats.Markdown.Format(document);
        Assert.Contains("| Translation decode | beam 6, at most 512 new tokens", markdown, StringComparison.Ordinal);

        // Absent when there is nothing to say, as the other translation fields are.
        using var plain = JsonDocument.Parse(TranscriptFormats.Json.Format(Document()));
        Assert.False(plain.RootElement.TryGetProperty("translationDecode", out _));
    }

    [Fact]
    public void TheDecodeTimeTravelsBesideTheWallFigureAndIsAbsentWhenUnmeasured()
    {
        // processingSec is the whole pass and every published real-time factor; decodeSec is the
        // model's own share, and is null — on the same terms as processingSec and audioDurationSec
        // — when the engine did not measure it, while the derived factor is simply absent.
        var measured = Document() with { DecodeTime = TimeSpan.FromSeconds(0.9) };

        using var json = JsonDocument.Parse(TranscriptFormats.Json.Format(measured));
        var root = json.RootElement;
        Assert.Equal(1.2, root.GetProperty("processingSec").GetDouble(), 6);
        Assert.Equal(0.9, root.GetProperty("decodeSec").GetDouble(), 6);
        Assert.Equal(0.1, root.GetProperty("realTimeFactor").GetDouble(), 4);
        Assert.Equal(0.075, root.GetProperty("decodeRealTimeFactor").GetDouble(), 4);

        var markdown = TranscriptFormats.Markdown.Format(measured);
        Assert.Contains("| Real-time factor | 0.1 |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Decode real-time factor | 0.075 |", markdown, StringComparison.Ordinal);

        using var unmeasured = JsonDocument.Parse(TranscriptFormats.Json.Format(Document()));
        Assert.Equal(JsonValueKind.Null, unmeasured.RootElement.GetProperty("decodeSec").ValueKind);
        Assert.False(unmeasured.RootElement.TryGetProperty("decodeRealTimeFactor", out _));
    }

    [Fact]
    public void JsonIsValidWhenNothingWasTranscribed()
    {
        var json = TranscriptFormats.Json.Format(TranscriptDocument.Empty);
        using var document = JsonDocument.Parse(json);

        Assert.Equal(string.Empty, document.RootElement.GetProperty("text").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("segments").GetArrayLength());
    }

    [Fact]
    public void MarkdownEscapesPipesSoTheMetadataTableSurvives()
    {
        var markdown = TranscriptFormats.Markdown.Format(Document());

        Assert.Contains("# meeting.wav", markdown, StringComparison.Ordinal);
        Assert.Contains("| Model | parakeet-tdt-0.6b-v3-q8_0 |", markdown, StringComparison.Ordinal);
        Assert.Contains("and \\| then the second", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextCanOmitTimestamps()
    {
        var text = TranscriptFormats.PlainText.Format(
            Document(), TranscriptFormatOptions.Default with { IncludeTimestamps = false });

        Assert.StartsWith("first thing we should do", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryFormatterHandlesAnEmptyDocument()
    {
        foreach (var formatter in TranscriptFormats.All)
        {
            var output = formatter.Format(TranscriptDocument.Empty);
            Assert.NotNull(output);
        }
    }

    [Fact]
    public void NewLineIsHonouredByEveryFormatter()
    {
        // With speaker turns, so the RTTM formatter — which writes nothing for a document that has
        // none — has lines whose endings can be checked like everyone else's.
        var document = Document() with
        {
            SpeakerTurns = [new SpeakerTurn { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(8), Speaker = "A" }],
        };

        foreach (var formatter in TranscriptFormats.All)
        {
            var output = formatter.Format(document, TranscriptFormatOptions.Default with { NewLine = "\r\n" });
            Assert.DoesNotContain("\n\n\n", output.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("\r\n", output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("srt", "srt")]
    [InlineData("SRT", "srt")]
    [InlineData(".srt", "srt")]
    [InlineData("markdown", "md")]
    [InlineData("text", "txt")]
    [InlineData("webvtt", "vtt")]
    public void FormatLookupAcceptsTheObviousAliases(string input, string expected)
    {
        Assert.True(TranscriptFormats.TryGet(input, out var formatter));
        Assert.Equal(expected, formatter.Id);
    }

    [Fact]
    public void UnknownFormatNamesTheKnownOnes()
    {
        var exception = Assert.Throws<ArgumentException>(() => TranscriptFormats.Get("docx"));
        Assert.Contains("srt", exception.Message, StringComparison.Ordinal);
    }
}

public class TranscriptDocumentTests
{
    [Fact]
    public void LowConfidenceWordsAreFindable()
    {
        var document = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.Zero,
                    End = TimeSpan.FromSeconds(1),
                    Text = "a b",
                    Words =
                    [
                        new TranscriptWord { Text = "a", Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(0.5), Confidence = 0.2f },
                        new TranscriptWord { Text = "b", Start = TimeSpan.FromSeconds(0.5), End = TimeSpan.FromSeconds(1), Confidence = 0.9f },
                    ],
                },
            ],
        };

        var suspect = Assert.Single(document.LowConfidenceWords(0.45f));
        Assert.Equal("a", suspect.Text);
        Assert.Equal(0.55f, document.Segments[0].MeanConfidence!.Value, 3);
    }

    [Fact]
    public void RealTimeFactorIsNullWithoutBothDurations()
    {
        Assert.Null(new TranscriptDocument { Segments = [] }.RealTimeFactor);

        var document = new TranscriptDocument
        {
            Segments = [],
            AudioDuration = TimeSpan.FromSeconds(10),
            ProcessingTime = TimeSpan.FromSeconds(2),
        };

        Assert.Null((document with { AudioDuration = null }).RealTimeFactor);
        Assert.Null((document with { ProcessingTime = null }).RealTimeFactor);
        Assert.Equal(0.2, document.RealTimeFactor!.Value, 6);
    }

    [Fact]
    public void ShiftingASegmentMovesItsWordsToo()
    {
        var segment = new TranscriptSegment
        {
            Start = TimeSpan.Zero,
            End = TimeSpan.FromSeconds(1),
            Text = "x",
            Words = [new TranscriptWord { Text = "x", Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1) }],
        };

        var shifted = segment.Shift(TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(30), shifted.Start);
        Assert.Equal(TimeSpan.FromSeconds(30), shifted.Words[0].Start);
    }
}

public class WordTimedVttFormatterTests
{
    private static TranscriptWord Word(string text, int startMs, int endMs) => new()
    {
        Text = text,
        Start = TimeSpan.FromMilliseconds(startMs),
        End = TimeSpan.FromMilliseconds(endMs),
        Confidence = 0.9f,
    };

    /// <summary>
    /// Whole milliseconds throughout, never <c>FromSeconds(1.4)</c>: a fixture whose expected
    /// output depends on how a binary fraction lands in the last millisecond digit is testing the
    /// double, not the formatter.
    /// </summary>
    private static TranscriptDocument Document() => new()
    {
        SourceName = "meeting.wav",
        AudioDuration = TimeSpan.FromSeconds(12),
        Segments =
        [
            new TranscriptSegment
            {
                Start = TimeSpan.FromMilliseconds(500),
                End = TimeSpan.FromMilliseconds(2600),
                Text = "first thing we should do",
                Words =
                [
                    Word("first", 500, 900),
                    Word("thing", 900, 1400),
                    Word("we", 1400, 1700),
                    Word("should", 1700, 2200),
                    Word("do", 2200, 2600),
                ],
            },

            // No words: the engine reported none for this segment. Real and reachable — the
            // clip JSON carries "text" and "words" as independent fields.
            new TranscriptSegment
            {
                Start = TimeSpan.FromMilliseconds(5000),
                End = TimeSpan.FromMilliseconds(8000),
                Text = "and then the second",
            },
        ],
    };

    [Fact]
    public void ThePlainVttOutputIsPinnedSoThisFeatureCannotMoveIt()
    {
        // The point of a separate format id rather than a flag: the default vtt output is
        // byte-stable across this change. Pinned here so a later refactor of the shared cue
        // builder has to notice.
        const string Expected =
            "WEBVTT\n" +
            "\n" +
            "1\n" +
            "00:00:00.500 --> 00:00:02.600\n" +
            "first thing we should do\n" +
            "\n" +
            "2\n" +
            "00:00:05.000 --> 00:00:08.000\n" +
            "and then the second\n" +
            "\n";

        Assert.Equal(Expected, TranscriptFormats.Vtt.Format(Document()));
    }

    [Fact]
    public void TheWordTimedOutputIsThePlainOneWithTagsInsertedAndNothingElse()
    {
        const string Expected =
            "WEBVTT\n" +
            "\n" +
            "1\n" +
            "00:00:00.500 --> 00:00:02.600\n" +
            "<c>first</c><00:00:00.900> <c>thing</c><00:00:01.400> <c>we</c>" +
            "<00:00:01.700> <c>should</c><00:00:02.200> <c>do</c>\n" +
            "\n" +
            "2\n" +
            "00:00:05.000 --> 00:00:08.000\n" +
            "and then the second\n" +
            "\n";

        Assert.Equal(Expected, TranscriptFormats.WordTimedVtt.Format(Document()));
    }

    [Fact]
    public void StrippingTheTagsReproducesThePlainVttByteForByte()
    {
        // Strip generated tags and compare layout, cue bounds and text with plain WebVTT.
        var document = new TranscriptDocument
        {
            Segments =
            [
                Spoken(0, "alpha bravo delta gamma sigma theta kappa omega"),
                Spoken(6000, "the quick brown fox jumped over the lazy dog and kept running for a while"),
                new TranscriptSegment
                {
                    Start = TimeSpan.FromMilliseconds(20000),
                    End = TimeSpan.FromMilliseconds(24000),
                    Text = "a segment the engine returned no word timestamps for at all",
                },
            ],
        };

        Assert.Equal(
            TranscriptFormats.Vtt.Format(document),
            StripTags(TranscriptFormats.WordTimedVtt.Format(document)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiteralMarkupAndSpeakerNamesStayTextWithAndWithoutWordTimings(bool hasWords)
    {
        const string Speaker = "<host>&amp;";
        const string Text = "<b>x</b> &amp; -->";
        var spoken = Spoken(0, Text);
        var document = new TranscriptDocument
        {
            Segments = [spoken with
            {
                Speaker = Speaker,
                Words = hasWords ? spoken.Words.Select(word => word with { Speaker = Speaker }).ToList() : [],
            }],
        };

        var plain = TranscriptFormats.Vtt.Format(document);
        var timed = TranscriptFormats.WordTimedVtt.Format(document);
        var plainPayload = Assert.Single(ParseCues(plain)).Payload;
        var timedPayload = Assert.Single(ParseCues(timed)).Payload;

        Assert.Equal("&lt;host&gt;&amp;amp;: &lt;b&gt;x&lt;/b&gt; &amp;amp; --&gt;", plainPayload);
        Assert.Equal(Speaker + ": " + Text, System.Net.WebUtility.HtmlDecode(StripTags(timedPayload)));
        Assert.Equal(plain, StripTags(timed));
        if (hasWords)
        {
            Assert.Equal(3, CountOccurrences(timedPayload, "<c>"));
            Assert.Equal(2, InlineTimestamps(timedPayload).Count);
            AssertWebVttOrdering(timed);
        }
        else
        {
            Assert.Equal(plain, timed);
        }
    }

    [Fact]
    public void ALineBreakCarriesTheTimestampOntoTheNewLineRatherThanStrandingItAtTheEnd()
    {
        var document = new TranscriptDocument { Segments = [Spoken(0, "alpha bravo delta gamma sigma theta kappa omega")] };

        var payload = Assert.Single(ParseCues(TranscriptFormats.WordTimedVtt.Format(document))).Payload;
        var lines = payload.Split('\n');

        Assert.Equal(2, lines.Length);
        Assert.StartsWith("<c>alpha</c>", lines[0], StringComparison.Ordinal);

        // The timestamp belongs to the first word of the second line, so it opens that line rather
        // than dangling off the end of the first one.
        Assert.EndsWith("<c>gamma</c>", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("<00:00:02.000><c>sigma</c>", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void NoTimestampIsEmittedBeforeTheFirstWordOfACue()
    {
        // A timestamp equal to the cue's start says nothing — the cue is already showing — and is
        // what FFmpeg's reader rejects outright. Continuation lines may start with one; the first
        // line of a cue may not.
        var vtt = TranscriptFormats.WordTimedVtt.Format(Busy());

        foreach (var cue in ParseCues(vtt))
        {
            var opening = cue.Payload.Split('\n')[0];
            Assert.False(
                opening.Length > 1 && opening[0] == '<' && char.IsAsciiDigit(opening[1]),
                $"the cue at {cue.Start} opens with a timestamp: {opening}");
        }
    }

    [Fact]
    public void EveryWordAfterTheFirstOfItsCueCarriesATimestamp()
    {
        var document = Busy();
        var cues = ParseCues(TranscriptFormats.WordTimedVtt.Format(document));
        var words = document.Segments.SelectMany(segment => segment.Words).ToArray();
        Assert.True(cues.Count > document.Segments.Count, "the fixture must split segments into multiple cues");

        var wordIndex = 0;
        foreach (var cue in cues)
        {
            var spans = Regex.Matches(cue.Payload, @"(?:<([0-9:.]+)>\s*)?<c>([^<]+)</c>");
            Assert.NotEmpty(spans);
            Assert.Equal(words[wordIndex].Start, cue.Start);

            for (var i = 0; i < spans.Count; i++)
            {
                var source = words[wordIndex++];
                Assert.Equal(source.Text.TrimEnd('.'), spans[i].Groups[2].Value);
                var timestamp = spans[i].Groups[1];
                if (i == 0)
                {
                    Assert.False(timestamp.Success);
                }
                else
                {
                    Assert.True(timestamp.Success, $"missing timestamp for {source.Text}");
                    Assert.Equal(source.Start, ParseTimecode(timestamp.Value));
                }
            }
        }

        Assert.Equal(words.Length, wordIndex);
    }

    [Fact]
    public void WordTimestampsFallStrictlyInsideTheirCueAndStrictlyIncreaseAfterTidyHasRun()
    {
        AssertWebVttOrdering(TranscriptFormats.WordTimedVtt.Format(Busy()));
    }

    [Fact]
    public void TidyMovingACueOutFromUnderItsOwnWordsDropsTagsRatherThanEmittingInvalidOnes()
    {
        // Tidy rewrites a cue's start and end for readability — a 700 ms floor and a 1 ms gap —
        // after the words are attached, and it does so with a with-expression, so the word times
        // ride along unchanged. Overlapping segments are what make the two actually disagree: the
        // one-word cue is extended to the floor, and the cue behind it is pushed past its own
        // opening words.
        var document = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.FromMilliseconds(10000),
                    End = TimeSpan.FromMilliseconds(10050),
                    Text = "Mm",
                    Words = [Word("Mm", 10000, 10050)],
                },
                new TranscriptSegment
                {
                    Start = TimeSpan.FromMilliseconds(10000),
                    End = TimeSpan.FromMilliseconds(12000),
                    Text = "and then we should go",
                    Words =
                    [
                        Word("and", 10000, 10400),
                        Word("then", 10400, 10800),
                        Word("we", 10800, 11200),
                        Word("should", 11200, 11600),
                        Word("go", 11600, 12000),
                    ],
                },
            ],
        };

        var cues = SubtitleCueBuilder.Build(document.Segments);
        var vtt = TranscriptFormats.WordTimedVtt.Format(document);

        // The premise: Tidy really has pushed the second cue past word timings it still carries.
        var second = cues[1];
        Assert.Contains(second.Words, w => w.Start <= second.Start);

        // The consequence: those tags are absent, the rest are legal, and no text is lost.
        AssertWebVttOrdering(vtt);
        Assert.Equal(TranscriptFormats.Vtt.Format(document), StripTags(vtt));
        Assert.True(
            InlineTimestamps(ParseCues(vtt)[1].Payload).Count < second.Words.Count() - 1,
            "the fixture no longer forces any tag to be dropped");
    }

    [Fact]
    public void ASegmentWithoutWordTimestampsProducesValidCuesWithNoTags()
    {
        var document = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.FromMilliseconds(10000),
                    End = TimeSpan.FromMilliseconds(40000),
                    Text = string.Join(' ', Enumerable.Repeat("word", 60)),
                },
            ],
        };

        var vtt = TranscriptFormats.WordTimedVtt.Format(document);
        var cues = ParseCues(vtt);

        Assert.True(cues.Count > 1);
        Assert.All(cues, cue => Assert.Empty(InlineTimestamps(cue.Payload)));
        Assert.DoesNotContain("<c>", vtt, StringComparison.Ordinal);
        Assert.Equal(TranscriptFormats.Vtt.Format(document), vtt);
    }

    [Fact]
    public void EveryWordIsWrappedSoThePastAndFutureSelectorsHaveSomethingToMatch()
    {
        // Bare text between two timestamps matches neither ::cue(:past) nor ::cue(:future) — the
        // WebVTT spec's own styling example is annotated "No match (no elements)". Without a span
        // per word the highlight cannot be styled, which is the entire purpose of this format.
        var vtt = TranscriptFormats.WordTimedVtt.Format(Document());
        var payload = ParseCues(vtt)[0].Payload;

        Assert.Equal(5, CountOccurrences(payload, "<c>"));
        Assert.Equal(5, CountOccurrences(payload, "</c>"));
    }

    [Fact]
    public void TheExtensionDoesNotCollideWithThePlainVttOutput()
    {
        // Both formats requested at once must not resolve to one path: under the default rename
        // policy the loser lands as "name (2).vtt" and nothing says which file is which.
        Assert.NotEqual(TranscriptFormats.Vtt.FileExtension, TranscriptFormats.WordTimedVtt.FileExtension);
        Assert.Equal(".words.vtt", TranscriptFormats.WordTimedVtt.FileExtension);
        Assert.True(TranscriptFormats.TryGet("vtt-words", out var formatter));
        Assert.Same(TranscriptFormats.WordTimedVtt, formatter);
    }

    /// <summary>
    /// Segments long enough and numerous enough that wrapping, splitting, tail rebalancing and
    /// <c>Tidy</c> all run, so the ordering assertions see the output of the whole pipeline.
    /// </summary>
    private static TranscriptDocument Busy()
    {
        var segments = new List<TranscriptSegment>();
        var start = 0;

        for (var i = 0; i < 12; i++)
        {
            var spoken = Spoken(start, string.Join(' ', Enumerable.Range(0, 20 + i).Select(n => $"word{n:00}")));
            segments.Add(spoken);

            // Gaps wide enough that segments never overlap and the 700 ms floor never has to
            // shorten anything. Overlap is a real case and it has its own test; here it would only
            // hide whether a tag went missing for the reason under test.
            start = (int)spoken.End.TotalMilliseconds + 800;

            var interjection = Spoken(start, "Mm-hmm.", msPerWord: 120);
            segments.Add(interjection);
            start = (int)interjection.End.TotalMilliseconds + 800;
        }

        return new TranscriptDocument { Segments = segments };
    }

    /// <summary>A segment whose words are evenly spaced from <paramref name="startMs"/>.</summary>
    private static TranscriptSegment Spoken(int startMs, string text, int msPerWord = 500)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = new List<TranscriptWord>(parts.Length);

        for (var i = 0; i < parts.Length; i++)
        {
            words.Add(Word(parts[i], startMs + (msPerWord * i), startMs + (msPerWord * (i + 1))));
        }

        return new TranscriptSegment
        {
            Start = TimeSpan.FromMilliseconds(startMs),
            End = TimeSpan.FromMilliseconds(startMs + (msPerWord * parts.Length)),
            Text = string.Join(' ', parts),
            Words = words,
        };
    }

    /// <summary>
    /// The rule as FFmpeg's reader enforces it: strictly greater than the cue start, strictly less
    /// than the cue end, strictly greater than the timestamp before it. A file that breaks this
    /// renders in a browser and not through FFmpeg — divergent output from identical bytes.
    /// </summary>
    private static void AssertWebVttOrdering(string vtt)
    {
        var cues = ParseCues(vtt);
        Assert.NotEmpty(cues);

        foreach (var cue in cues)
        {
            var previous = cue.Start;
            foreach (var stamp in InlineTimestamps(cue.Payload))
            {
                Assert.True(stamp > previous, $"{stamp} does not follow {previous} in the cue at {cue.Start}");
                Assert.True(stamp < cue.End, $"{stamp} is not before the end of the cue at {cue.Start}");
                previous = stamp;
            }
        }
    }

    private sealed record ParsedCue(TimeSpan Start, TimeSpan End, string Payload);

    private static List<ParsedCue> ParseCues(string vtt)
    {
        var cues = new List<ParsedCue>();

        foreach (var block in vtt.Replace("\r\n", "\n", StringComparison.Ordinal)
                                 .Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            var arrow = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (arrow < 0)
            {
                continue;
            }

            var range = lines[arrow].Split(" --> ", StringSplitOptions.None);
            cues.Add(new ParsedCue(
                ParseTimecode(range[0]),
                ParseTimecode(range[1]),
                string.Join("\n", lines[(arrow + 1)..])));
        }

        return cues;
    }

    /// <summary>Reads a tag body the way FFmpeg does: it is a timestamp only if it opens with a digit.</summary>
    private static List<TimeSpan> InlineTimestamps(string payload)
    {
        var stamps = new List<TimeSpan>();

        for (var i = 0; i < payload.Length;)
        {
            var open = payload.IndexOf('<', i);
            if (open < 0)
            {
                break;
            }

            var close = payload.IndexOf('>', open);
            if (close < 0)
            {
                break;
            }

            var body = payload[(open + 1)..close];
            if (body.Length > 0 && char.IsAsciiDigit(body[0]))
            {
                stamps.Add(ParseTimecode(body));
            }

            i = close + 1;
        }

        return stamps;
    }

    private static TimeSpan ParseTimecode(string value)
    {
        var parts = value.Trim().Split(':', '.');
        return new TimeSpan(
            0,
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture),
            int.Parse(parts[2], CultureInfo.InvariantCulture),
            int.Parse(parts[3], CultureInfo.InvariantCulture));
    }

    private static string StripTags(string vtt)
    {
        var builder = new StringBuilder(vtt.Length);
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
                // The guard above matters: a cue's own timing line is "-->", and dropping every
                // bare '>' turns it into "--" and fails the comparison for a reason that has
                // nothing to do with the formatter.
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}

/// <summary>
/// Line breaking for a script written without spaces between its words. Every assertion here is
/// about Japanese, and the first one is about Latin: the whole change is gated on the text, and
/// what English subtitles look like must not move by a byte.
/// </summary>
public class CjkSubtitleTests
{
    /// <summary>A Japanese segment as this recogniser actually reports one: one word, whole sentence.</summary>
    private static TranscriptSegment Japanese(string text, double seconds = 12.0)
    {
        return new TranscriptSegment
        {
            Start = TimeSpan.Zero,
            End = TimeSpan.FromSeconds(seconds),
            Text = text,
            Words =
            [
                new TranscriptWord
                {
                    Text = text,
                    Start = TimeSpan.Zero,
                    End = TimeSpan.FromSeconds(seconds),
                    Confidence = 0.76f,
                },
            ],
        };
    }

    private static IReadOnlyList<string> AllLines(TranscriptSegment segment) =>
        [.. SubtitleCueBuilder.Build([segment], SubtitleOptions.Default).SelectMany(c => c.Lines)];

    [Fact]
    public void LatinSubtitlesAreUntouched()
    {
        // The gate. Text with no full-width character never reaches the new path, so a plain
        // English document formats exactly as it did before any of this existed.
        var document = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.Zero,
                    End = TimeSpan.FromSeconds(8),
                    Text = "the quick brown fox jumped over the lazy dog and kept running for a while longer",
                },
            ],
        };

        // Not a golden string — the byte-level guard is the seven hundred formatting tests either
        // side of this one, which pass unchanged. What this asserts is the gate itself: English is
        // not breakable script, so it cannot reach the character path, and it still wraps at spaces
        // inside the Latin limit with every word intact.
        Assert.False(CjkLineBreaking.ContainsBreakableScript(document.Segments[0].Text));

        var lines = SubtitleCueBuilder.Build(document.Segments, SubtitleOptions.Default)
            .SelectMany(c => c.Lines)
            .ToList();

        Assert.All(lines, line => Assert.True(
            line.Length <= SubtitleOptions.Default.MaxLineLength, $"line of {line.Length}: {line}"));
        Assert.Equal(document.Segments[0].Text, string.Join(" ", lines));
    }

    [Fact]
    public void AJapaneseSentenceIsBrokenIntoLinesInsteadOfOneLongOne()
    {
        // Measured 2026-09-04: this exact sentence came out as a single 74-character SubRip line
        // running 11.52 s, because the wrap breaks at spaces and Japanese has none.
        var lines = AllLines(Japanese("バルセロナの公用語は、カタルーニャ語とスペイン語で、約半数がカタルーニャ語を好み、大多数がカタルーニャ語を理解し、ほぼ全員がスペイン語を知っています。"));

        Assert.True(lines.Count > 1, "the sentence was not broken at all");
        Assert.All(lines, line => Assert.True(
            line.Length <= SubtitleOptions.Default.MaxFullWidthCharactersPerLine,
            $"line of {line.Length} full-width characters: {line}"));
    }

    [Fact]
    public void NoLineBeginsWithAMarkThatMayNotBeginOne()
    {
        // Kinsoku shori: 。and 、and closing brackets never start a line, and neither do the small
        // kana or the long-vowel mark. A greedy break lands on one of these constantly.
        const string Text = "これは、テストです。ここで、区切ります。小さいゃゅょっも、行頭には来ません。ラーメンとコーヒーとビール。";
        var lines = AllLines(Japanese(Text));

        AssertWrappedText(Text, lines);
        const string NeverFirst = "。、）」』！？ーぁぃぅぇぉっゃゅょ";
        Assert.All(lines, line => Assert.False(
            NeverFirst.Contains(line[0], StringComparison.Ordinal),
            $"line begins with a mark that may not begin one: {line}"));
    }

    [Fact]
    public void NoLineEndsWithAMarkThatMayNotEndOne()
    {
        const string Text = "彼は「おはようございます」と言いました。それから「さようなら」と言いました。";
        var lines = AllLines(Japanese(Text));

        AssertWrappedText(Text, lines);
        const string NeverLast = "「（『【〈《";
        Assert.All(lines, line => Assert.False(
            NeverLast.Contains(line[^1], StringComparison.Ordinal),
            $"line ends with a mark that may not end one: {line}"));
    }

    [Fact]
    public void ANonBmpKanjiIsNeverSplitAcrossTwoLines()
    {
        // U+20B9F is one character and two UTF-16 code units. Breaking between its surrogates puts
        // a replacement character at the end of one line and another at the start of the next.
        var kanji = char.ConvertFromUtf32(0x20B9F);
        var text = string.Concat(Enumerable.Repeat("彼を" + kanji + "った", 6));

        var lines = AllLines(Japanese(text));
        AssertWrappedText(text, lines);
        foreach (var line in lines)
        {
            Assert.False(char.IsLowSurrogate(line[0]), "a line began on a low surrogate");
            Assert.False(char.IsHighSurrogate(line[^1]), "a line ended on a high surrogate");
        }
    }

    [Fact]
    public void HalfWidthCharactersCountAsHalfOfAFullWidthOne()
    {
        // The guide counts a half-width character as 0.5; the breaker works in columns, two per
        // full-width character. A line of digits therefore holds about twice as many.
        Assert.Equal(2, CjkLineBreaking.Columns("あ"));
        Assert.Equal(1, CjkLineBreaking.Columns("a"));
        Assert.Equal(2, CjkLineBreaking.Columns(char.ConvertFromUtf32(0x20B9F)));
        Assert.Equal(4, CjkLineBreaking.Columns("あiu"));   // 2 + 1 + 1
    }

    [Fact]
    public void TheBreakerOnlyClaimsTextItCanActuallyBreak()
    {
        Assert.False(CjkLineBreaking.ContainsBreakableScript("plain english, punctuated."));
        Assert.False(CjkLineBreaking.ContainsBreakableScript(string.Empty));
        Assert.True(CjkLineBreaking.ContainsBreakableScript("日本語"));
        Assert.True(CjkLineBreaking.ContainsBreakableScript("mixed 日本語 text"));
    }

    [Fact]
    public void AWordThatIsTheWholeSentenceEmitsNoWordTimingsRatherThanOneSpanOverEverything()
    {
        // The recogniser reports one "word" per Japanese segment, which is a segment-level timing
        // wearing a word's name. The cue keeps no per-line word list, so the word-timed writer
        // renders the cue as plain text instead of one <c> span across eleven seconds.
        const string Text = "群島や湖では、必ずしもヨットは必要ありません。";
        var segment = Japanese(Text);
        var cues = SubtitleCueBuilder.Build([segment], SubtitleOptions.Default);

        var lines = cues.SelectMany(cue => cue.Lines).ToArray();
        AssertWrappedText(Text, lines);
        Assert.All(cues, cue => Assert.Empty(cue.LineWords));
    }

    private static void AssertWrappedText(string text, IReadOnlyList<string> lines)
    {
        Assert.True(lines.Count > 1);
        Assert.Equal(text, string.Concat(lines));
        // These fixtures allow one hanging punctuation mark past the nominal line width.
        Assert.All(lines, line => Assert.InRange(
            line.EnumerateRunes().Count(), 1, SubtitleOptions.Default.MaxFullWidthCharactersPerLine + 1));
    }

    [Fact]
    public void StrippingTheTagsStillReproducesThePlainVttForJapanese()
    {
        // The invariant the whole format rests on, on the path this change added. It holds because
        // a cue with no word list is written as plain text by both formatters.
        var document = new TranscriptDocument
        {
            Segments =
            [
                Japanese("バルセロナの公用語は、カタルーニャ語とスペイン語で、約半数がカタルーニャ語を好み、大多数がカタルーニャ語を理解します。"),
            ],
        };

        Assert.Equal(
            TranscriptFormats.Vtt.Format(document),
            StripTags(TranscriptFormats.WordTimedVtt.Format(document)));
    }

    [Fact]
    public void EveryCharacterOfTheSentenceSurvivesTheWrap()
    {
        // Losing text is never a legal way to make a line fit.
        const string Sentence = "その長いあごには70本以上の鋭い歯が並び、口蓋には別の歯列があり、つまりここを通ったら逃げ道はないということになります。";

        var joined = string.Concat(AllLines(Japanese(Sentence)));
        Assert.Equal(Sentence, joined);
    }

    [Fact]
    public void AnUnreadablyNarrowLineIsRefused()
    {
        var options = SubtitleOptions.Default with { MaxFullWidthCharactersPerLine = 3 };
        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }


    [Fact]
    public void ACueFollowedBySilenceIsHeldUntilItCanBeRead()
    {
        // Eight full-width characters spoken in one second read at eight a second, twice the rate
        // the guide allows. Two seconds of silence follow, and the cue takes what it needs of them.
        var document = new TranscriptDocument
        {
            Segments =
            [
                Japanese("これは速いです。", seconds: 1.0),
                new TranscriptSegment
                {
                    Start = TimeSpan.FromSeconds(6),
                    End = TimeSpan.FromSeconds(8),
                    Text = "ゆっくり。",
                    Words =
                    [
                        new TranscriptWord
                        {
                            Text = "ゆっくり。",
                            Start = TimeSpan.FromSeconds(6),
                            End = TimeSpan.FromSeconds(8),
                            Confidence = 0.8f,
                        },
                    ],
                },
            ],
        };

        var first = SubtitleCueBuilder.Build(document.Segments, SubtitleOptions.Default)[0];

        // 8 characters at 4 a second is two seconds, and there is room for it before the next cue.
        Assert.Equal(TimeSpan.FromSeconds(2), first.End - first.Start);
    }

    [Fact]
    public void ACueFollowedImmediatelyByMoreSpeechKeepsTheDurationTheSpeechGaveIt()
    {
        // The honest limit, and the reason the option's documentation says so at length: the rate
        // is how fast the person spoke. There is no silence here to take, so nothing moves, and no
        // cue is pushed over the start of the next one.
        var document = new TranscriptDocument
        {
            Segments =
            [
                Japanese("これは速いです。", seconds: 1.0),
                new TranscriptSegment
                {
                    Start = TimeSpan.FromSeconds(1),
                    End = TimeSpan.FromSeconds(2),
                    Text = "すぐ次が来ます。",
                    Words =
                    [
                        new TranscriptWord
                        {
                            Text = "すぐ次が来ます。",
                            Start = TimeSpan.FromSeconds(1),
                            End = TimeSpan.FromSeconds(2),
                            Confidence = 0.8f,
                        },
                    ],
                },
            ],
        };

        var cues = SubtitleCueBuilder.Build(document.Segments, SubtitleOptions.Default);

        Assert.True(cues[0].End <= cues[1].Start, "a cue was pushed over the start of the next one");
        Assert.True(cues[0].End - cues[0].Start < TimeSpan.FromSeconds(2), "the cue took time that was not silent");
    }

    [Fact]
    public void TheReadingRateLeavesLatinCuesAlone()
    {
        // English has its own conventions and this project has never set one, so the rate governs
        // nothing here and every existing cue keeps its time.
        Assert.Equal(TimeSpan.Zero, SubtitleOptions.Default.ReadingTimeFor(["the quick brown fox jumped over it"]));
        Assert.True(SubtitleOptions.Default.ReadingTimeFor(["これは日本語です。"]) > TimeSpan.Zero);
    }

    [Fact]
    public void TheReadingRateIsCountedInFullWidthCharacters()
    {
        // Twelve full-width characters at four a second is three seconds; half-width characters
        // count half, so twelve of those are half the time.
        Assert.Equal(TimeSpan.FromSeconds(3), SubtitleOptions.Default.ReadingTimeFor(["あいうえおかきくけこさし"]));

        var mixed = SubtitleOptions.Default.ReadingTimeFor(["あ12"]);
        Assert.Equal(TimeSpan.FromSeconds(0.5), mixed);
    }

    [Fact]
    public void ARateOfZeroTurnsTheRuleOff()
    {
        var options = SubtitleOptions.Default with { MaxFullWidthCharactersPerSecond = 0 };
        Assert.Equal(TimeSpan.Zero, options.ReadingTimeFor(["これは日本語です。"]));
    }

    private static string StripTags(string vtt) =>
        System.Text.RegularExpressions.Regex.Replace(vtt, "<[^>]*>", string.Empty);
}
