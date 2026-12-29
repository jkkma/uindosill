using Parakeet.Core.Segmentation;

namespace Parakeet.Core.Tests;

public class StreamingSegmenterTests
{
    internal static (List<AudioSegment> Segments, SegmentationReport Report) Run(
        float[] samples, VoiceActivityOptions? options = null, int blockSize = 4096, ISpeechDetectorStream? detector = null)
    {
        var segmenter = new StreamingSegmenter(TestAudio.SampleRate, options, detector);
        var segments = new List<AudioSegment>();

        for (var offset = 0; offset < samples.Length; offset += blockSize)
        {
            segmenter.Push(samples.AsSpan(offset, Math.Min(blockSize, samples.Length - offset)), segments);
        }

        segmenter.Flush(segments);
        return (segments, segmenter.CreateReport());
    }

    [Fact]
    public void DigitalSilenceProducesNoSegmentsAndIsReportedAsSuch()
    {
        var (segments, report) = Run(new float[TestAudio.SampleRate * 5]);

        Assert.Empty(segments);
        Assert.True(report.IsDigitalSilence);
        Assert.False(report.AnySpeechDetected);

        // The distinction matters: a digitally silent track is a recording problem to report,
        // not a transcription that happened to come back empty.
        Assert.False(report.LooksLikeMissedSpeech);
    }

    [Fact]
    public void QuietRoomToneProducesNoSegments()
    {
        var (segments, report) = Run(TestAudio.Build((4, false)));

        Assert.Empty(segments);
        Assert.False(report.IsDigitalSilence);
    }

    [Fact]
    public void SingleBurstBecomesOneSegmentWithPadding()
    {
        var samples = TestAudio.Build((1.0, false), (2.0, true), (1.5, false));
        var (segments, report) = Run(samples);

        var segment = Assert.Single(segments);
        Assert.True(report.AnySpeechDetected);

        // Starts before the onset (pre-roll) and ends after the offset (post-roll), so word
        // onsets and trailing consonants survive.
        Assert.InRange(segment.Start.TotalSeconds, 0.6, 1.0);
        Assert.InRange(segment.End.TotalSeconds, 3.0, 3.6);
    }

    [Fact]
    public void SeparateUtterancesBecomeSeparateSegments()
    {
        var samples = TestAudio.Build((0.5, false), (1.5, true), (1.5, false), (1.5, true), (0.5, false));
        var (segments, _) = Run(samples);

        Assert.Equal(2, segments.Count);
        Assert.True(segments[1].Start > segments[0].End);
        Assert.Equal(0, segments[0].Index);
        Assert.Equal(1, segments[1].Index);
    }

    [Fact]
    public void ContinuousSpeechIsCutAtTheCapAndNeverExceedsIt()
    {
        // 70 seconds with no gap: exactly the shape that makes an unsegmented product produce
        // quietly wrong text.
        var samples = TestAudio.Build((70, true));
        var options = VoiceActivityOptions.Default with { MaxSegmentLength = TimeSpan.FromSeconds(30) };
        var (segments, _) = Run(samples, options);

        Assert.True(segments.Count >= 3, $"expected at least three segments, got {segments.Count}");

        foreach (var segment in segments)
        {
            Assert.True(
                segment.Duration <= TimeSpan.FromSeconds(30.001),
                $"segment {segment.Index} is {segment.Duration.TotalSeconds:0.###}s, past the cap");
            // A forced cut inside speech still carries the detector's speech flag.
            Assert.True(segment.SpeechDetected);
        }
    }

    [Theory]
    [InlineData(5000)] // A 30 ms frame would round the cap up to 5.01 seconds.
    [InlineData(120)]  // The default onset and pre-roll together exceed this cap.
    public void ShortFixedWindowsStayWithinTheCapAndKeepEverySample(int milliseconds)
    {
        var samples = TestAudio.Build((6, true));
        var options = VoiceActivityOptions.Disabled with
        {
            MaxSegmentLength = TimeSpan.FromMilliseconds(milliseconds),
            ForcedSplitSearchWindow = TimeSpan.Zero,
        };

        var (segments, _) = Run(samples, options);

        Assert.All(segments, segment => Assert.True(segment.Duration <= options.MaxSegmentLength));
        Assert.Equal(samples.Length, segments.Sum(segment => segment.Samples.Length));
    }

    [Fact]
    public void ForcedCutsAreContiguousSoNoAudioIsLost()
    {
        var samples = TestAudio.Build((70, true));
        var (segments, _) = Run(samples);

        Assert.Equal(3, segments.Count);
        Assert.Equal(TimeSpan.Zero, segments[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(70), segments[^1].End);
        for (var i = 1; i < segments.Count; i++)
        {
            var gap = (segments[i].Start - segments[i - 1].End).Duration();
            Assert.True(
                gap < TimeSpan.FromMilliseconds(1),
                $"forced cut between {i - 1} and {i} left a {gap.TotalMilliseconds:0.##} ms hole in continuous speech");
        }
    }

    [Fact]
    public void FixedWindowModeCoversTheWholeRecording()
    {
        // The escape hatch for material the energy gate mishandles. It must decode everything.
        var samples = TestAudio.Build((45, false));
        var (segments, report) = Run(samples, VoiceActivityOptions.Disabled);

        Assert.NotEmpty(segments);

        var covered = segments.Sum(s => s.Duration.TotalSeconds);
        Assert.InRange(covered, report.TotalAudio.TotalSeconds - 0.1, report.TotalAudio.TotalSeconds + 0.1);
        Assert.Equal(TimeSpan.Zero, segments[0].Start);

        // Every frame is speech by fiat here, and the flag says so — until 2026-08-29 every emit
        // site passed true and the property's documented distinction could never be observed.
        Assert.All(segments, s => Assert.False(s.SpeechDetected));
    }

    [Fact]
    public void EveryDetectedSpeechFrameEndsUpInsideSomeSegment()
    {
        var samples = TestAudio.Build((0.4, false), (2, true), (0.8, false), (3, true), (0.6, false), (1, true));
        var (segments, report) = Run(samples);

        // Probe the middle of each synthetic burst using positions from the input fixture.
        foreach (var probe in new[] { 1.4, 4.7, 7.3 })
        {
            var at = TimeSpan.FromSeconds(probe);
            Assert.Contains(segments, segment => segment.Start <= at && at < segment.End);
        }

        var covered = TimeSpan.FromSeconds(segments.Sum(s => s.Duration.TotalSeconds));

        // Segmented audio includes padding, so it is always at least the detected speech. If it
        // is ever less, speech was dropped — the failure this whole class exists to prevent.
        Assert.True(
            covered >= report.SpeechAudio,
            $"segments cover {covered.TotalSeconds:0.###}s but {report.SpeechAudio.TotalSeconds:0.###}s was detected as speech");
    }

    [Fact]
    public void UtteranceAtEndOfFileIsStillEmitted()
    {
        // No trailing silence to close the segment: flush has to emit it or the last sentence
        // of every recording disappears.
        var samples = TestAudio.Build((0.5, false), (1.5, true));
        var (segments, _) = Run(samples);

        var segment = Assert.Single(segments);
        Assert.True(segment.End.TotalSeconds > 1.5);
    }

    [Fact]
    public void VeryShortBurstIsMergedIntoTheFollowingUtteranceRatherThanDropped()
    {
        var samples = TestAudio.Build((0.4, false), (0.2, true), (0.5, false), (1.5, true), (0.6, false));
        var (segments, _) = Run(samples);

        Assert.NotEmpty(segments);
        Assert.True(segments[0].Start.TotalSeconds < 0.6, "the short burst was dropped instead of merged");
    }

    [Theory]
    [InlineData(256)]
    [InlineData(1000)]
    [InlineData(65536)]
    public void ResultIsIndependentOfTheBlockSizeItWasFedIn(int blockSize)
    {
        var samples = TestAudio.Build((0.5, false), (2, true), (1.2, false), (2, true), (0.5, false));
        var (reference, _) = Run(samples, blockSize: 4096);
        var (actual, _) = Run(samples, blockSize: blockSize);

        Assert.Equal(reference.Count, actual.Count);
        for (var i = 0; i < reference.Count; i++)
        {
            Assert.Equal(reference[i].Start, actual[i].Start);
            Assert.Equal(reference[i].Samples.Length, actual[i].Samples.Length);
        }
    }

    [Fact]
    public void SegmentTimesAndSampleCountsAgree()
    {
        var samples = TestAudio.Build((0.5, false), (3, true), (1, false), (2, true), (0.5, false));
        var (segments, _) = Run(samples);

        Assert.Equal(2, segments.Count);
        foreach (var segment in segments)
        {
            Assert.Equal(TestAudio.SampleRate, segment.SampleRate);
            var offset = (int)Math.Round(segment.Start.TotalSeconds * TestAudio.SampleRate);
            var expected = TimeSpan.FromSeconds(segment.Samples.Length / (double)TestAudio.SampleRate);
            Assert.Equal(expected, segment.Duration);
            Assert.Equal(segment.Start + expected, segment.End);
            Assert.True(samples.AsSpan(offset, segment.Samples.Length).SequenceEqual(segment.Samples.Span),
                $"segment starting at {segment.Start} must match the input samples at offset {offset}");
        }
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(2.017)]
    [InlineData(2.033)]
    [InlineData(2.099)]
    public void NoSegmentEndsAfterTheAudioDoes(double speechSeconds)
    {
        // The final partial frame is zero-padded so its energy is comparable to every other
        // frame. That padding is measurement scaffolding, not audio: if it reaches the output
        // the transcript's last timestamp lands past the end of the file.
        var samples = TestAudio.Build((0.4, false), (speechSeconds, true));
        var (segments, report) = Run(samples);

        Assert.NotEmpty(segments);
        Assert.All(segments, s => Assert.True(
            s.End <= report.TotalAudio,
            $"segment {s.Index} ends at {s.End.TotalSeconds:0.####}s, past the {report.TotalAudio.TotalSeconds:0.####}s of audio"));
    }

    [Fact]
    public void RecordingThatStartsOnSpeechIsStillDetected()
    {
        // A clip already trimmed to the speech has no leading silence to learn the noise floor
        // from. A detector that seeds itself on the first frame returns nothing for the whole
        // file — silently, which is how a transcription tool loses somebody's recording.
        var samples = TestAudio.Build((3, true), (1, false));
        var (segments, report) = Run(samples);

        Assert.NotEmpty(segments);
        Assert.True(report.AnySpeechDetected);
        Assert.Equal(TimeSpan.Zero, segments[0].Start);
    }

    [Fact]
    public void SustainedLoudPassageDoesNotHideTheSpeechAfterIt()
    {
        var samples = TestAudio.Build((40, true), (1.5, false), (2, true), (0.5, false));
        var (segments, _) = Run(samples);

        // The last utterance must survive the forty seconds of loud audio in front of it.
        Assert.True(
            segments[^1].End.TotalSeconds > 41,
            $"the trailing utterance was swallowed; last segment ends at {segments[^1].End.TotalSeconds:0.##}s");
    }

    [Fact]
    public void SegmentCapBeyondFiveMinutesIsRejected()
    {
        var options = VoiceActivityOptions.Default with { MaxSegmentLength = TimeSpan.FromMinutes(10) };
        var exception = Record.Exception(() => new StreamingSegmenter(TestAudio.SampleRate, options));

        Assert.IsType<ArgumentOutOfRangeException>(exception);
    }

    [Fact]
    public void QuietSpeechAtTheStartOfAFileIsSegmentedFromTheFirstFrame()
    {
        // −45.6 dBFS from the first sample: a quiet talker, or a microphone too far away. With the
        // floor seeded on the absolute line the gate opened at −47 dBFS and this sat under it for
        // ten seconds, until a pause let the floor fall; seeded one margin below, the gate opens at
        // the line and the first frame is speech. (On a tone that never pauses the floor then climbs
        // toward it and gates it again after a few seconds — the adaptive gate doing its job on
        // material that is not speech — which is why three seconds and not thirty are asked for.)
        var samples = Tone(seconds: 3, dbfs: -45.6);
        var (segments, report) = Run(samples);

        Assert.NotEmpty(segments);
        Assert.Equal(TimeSpan.Zero, segments[0].Start);
        Assert.True(report.SegmentedAudio >= TimeSpan.FromSeconds(2.5), $"segmented only {report.SegmentedAudio}");
    }

    [Fact]
    public void AudibleMaterialTheGateKeptOutIsCountedAndSaidToBeMaterial()
    {
        // Loud speech, then quiet speech with no gap: the floor is capped at the ceiling by the loud
        // passage, the threshold sits at −35 dBFS, and the −46 dBFS that follows is never speech.
        // An energy gate cannot tell that from a fan, so it is not pretended to — it is counted, and
        // the report says when the count is worth a sentence. Until 2026-08-22 a partial loss like
        // this was reported nowhere: LooksLikeMissedSpeech needs an empty transcript.
        var loud = Tone(seconds: 8, dbfs: -26);
        var quiet = Tone(seconds: 6, dbfs: -46);
        var tail = TestAudio.Build((2, false));
        var (segments, report) = Run([.. loud, .. quiet, .. tail]);

        Assert.NotEmpty(segments);
        Assert.True(report.UnsegmentedAudibleAudio >= TimeSpan.FromSeconds(5), $"counted {report.UnsegmentedAudibleAudio}");
        Assert.True(report.UnsegmentedAudibleIsMaterial);

        // And an ordinary file — speech between stretches of a quiet room — has nothing to say.
        var (_, ordinary) = Run(TestAudio.Build((1, false), (2, true), (1, false)));
        Assert.Equal(TimeSpan.Zero, ordinary.UnsegmentedAudibleAudio);
        Assert.False(ordinary.UnsegmentedAudibleIsMaterial);
    }

    [Fact]
    public void FlushTrimsThePaddingOnlyFromASegmentThatContainsIt()
    {
        // Sixteen quiet frames, sixty-seven of tone, thirteen quiet and then a hundred samples. The
        // silence rule closes the segment inside the padded frame's own processing — post-roll ends
        // it at frame 93 of 97 — so the padded frame is not in it, and until 2026-08-22 the padding
        // was trimmed off it anyway: the segment ended 24 ms early and the segmented-audio figure
        // was short by the same.
        const int frame = 480;
        var samples = new float[(96 * frame) + 100];
        var random = new Random(7);
        TestAudio.FillQuiet(samples.AsSpan(0, 16 * frame), random);
        TestAudio.FillTone(samples.AsSpan(16 * frame, 67 * frame));
        TestAudio.FillQuiet(samples.AsSpan(83 * frame), random);

        var (segments, report) = Run(samples);
        var last = segments[^1];

        Assert.Equal(Parakeet.Core.Audio.AudioMath.SamplesToTime(93 * frame, TestAudio.SampleRate), last.End);
        Assert.Equal(
            segments.Sum(s => s.Samples.Length),
            (int)Math.Round(report.SegmentedAudio.TotalSeconds * TestAudio.SampleRate));
    }

    [Fact]
    public void AFragmentTooShortToEmitClosesAtItsPaddedEndWhenSilenceReachesTheCap()
    {
        // A minimum segment length past the speech-plus-padding minimum — which no shipped surface
        // sets, but the options allow — made "too short to emit" an early return that skipped the
        // cap check, so a short burst followed by a long silence grew one buffer to the end of the
        // file. Not with the defaults; reachable through the API; 88 s against a 30 s cap in the
        // reproduction.
        var options = VoiceActivityOptions.Default with
        {
            MinSegmentLength = TimeSpan.FromSeconds(2),
            MaxSegmentLength = TimeSpan.FromSeconds(5),
        };
        var samples = TestAudio.Build((0.2, true), (20, false));
        var (segments, _) = Run(samples, options);

        var segment = Assert.Single(segments);
        Assert.InRange(segment.Duration.TotalSeconds, 0.48, 0.54);
    }

    [Theory]
    [InlineData(0.12)]
    [InlineData(2)]
    public void AVadCapCutDoesNotLeaveAnExtraSegmentOfOnlySilence(double trailingSilence)
    {
        var options = VoiceActivityOptions.Default with
        {
            MaxSegmentLength = TimeSpan.FromMilliseconds(600),
            ForcedSplitSearchWindow = TimeSpan.FromMilliseconds(300),
        };
        var samples = TestAudio.Build((0.54, true), (trailingSilence, false));
        var (segments, _) = Run(samples, options);

        var segment = Assert.Single(segments);
        Assert.Equal(TimeSpan.FromMilliseconds(570), segment.End);
    }

    [Fact]
    public void ACapShorterThanTheSilenceThresholdNeverRepeatsSilentSegments()
    {
        var options = VoiceActivityOptions.Default with
        {
            MaxSegmentLength = TimeSpan.FromMilliseconds(120),
            ForcedSplitSearchWindow = TimeSpan.FromMilliseconds(60),
        };
        var samples = TestAudio.Build((0.3, true), (2, false), (0.3, true), (2, false));
        var (segments, _) = Run(samples, options);

        Assert.Contains(segments, s => s.Start < TimeSpan.FromMilliseconds(300));
        Assert.Contains(segments, s => s.Start >= TimeSpan.FromSeconds(2));
        Assert.DoesNotContain(segments, s =>
            s.Start >= TimeSpan.FromMilliseconds(420) && s.End < TimeSpan.FromSeconds(2));
        Assert.DoesNotContain(segments, s => s.Start >= TimeSpan.FromSeconds(2.72));
        Assert.All(segments, segment => Assert.True(segment.Duration <= options.MaxSegmentLength));
    }

    [Theory]
    [InlineData(0.3, 0.4)]
    [InlineData(0.05, 0)]
    public void ACapShorterThanThePreRollStillIncludesSpeechInTheFirstClip(double speech, double trailingSilence)
    {
        var samples = TestAudio.Build((0.3, false), (speech, true), (trailingSilence, false));
        // Cover every whole-frame cap the default 240 ms of pre-roll cannot fit in with speech.
        for (var capMs = 120; capMs <= 240; capMs += 30)
        {
            var options = VoiceActivityOptions.Default with
            {
                MaxSegmentLength = TimeSpan.FromMilliseconds(capMs),
                ForcedSplitSearchWindow = TimeSpan.FromMilliseconds(capMs - 30),
            };
            var (segments, _) = Run(samples, options, blockSize: 133);

            Assert.NotEmpty(segments);
            Assert.True(segments[0].Start < TimeSpan.FromMilliseconds(300));
            Assert.True(segments[0].End > TimeSpan.FromMilliseconds(300));
            Assert.All(segments, segment =>
            {
                Assert.True(segment.Duration <= options.MaxSegmentLength);
                Assert.Contains(segment.Samples.ToArray(), sample => sample != 0f);
            });
        }
    }

    [Fact]
    public void SpeechInAPartialFrameCountsOnlyRealSamples()
    {
        var (segments, report) = Run(TestAudio.Build((0.01, true)));

        Assert.Equal(TimeSpan.FromMilliseconds(10), Assert.Single(segments).Duration);
        Assert.Equal(report.TotalAudio, report.SpeechAudio);
        Assert.Equal(report.TotalAudio, report.SegmentedAudio);
    }

    /// <summary>A plain sine at a chosen RMS level, for tests about the gate's thresholds.</summary>
    internal static float[] Tone(double seconds, double dbfs)
    {
        var amplitude = (float)(Math.Pow(10, dbfs / 20) * Math.Sqrt(2));
        var samples = new float[(int)(seconds * TestAudio.SampleRate)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * 220 * i / TestAudio.SampleRate));
        }

        return samples;
    }
}
