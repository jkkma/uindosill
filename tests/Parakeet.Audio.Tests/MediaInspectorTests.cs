using Parakeet.Audio.Integrity;
using static Parakeet.Audio.Tests.MediaFixtures;

namespace Parakeet.Audio.Tests;

/// <summary>
/// What a compressed file's own structure gives away about it. Each container is held to both
/// halves: the damage that has to be found, and the sound files that must not be accused of any.
/// </summary>
public class MediaInspectorTests
{
    private const int Hole = 8 * 1024;

    private static readonly TimeSpan Close = TimeSpan.FromMilliseconds(150);

    private static AudioInspection? Scan(byte[] file, AudioContainer container, TimeSpan? decoded = null) =>
        MediaInspector.Inspect(new MemoryStream(file), container, scanContent: true, decoded);

    private static AudioInspection? Index(byte[] file, AudioContainer container) =>
        MediaInspector.Inspect(new MemoryStream(file), container, scanContent: false);

    private static void AssertNear(TimeSpan expected, TimeSpan actual, TimeSpan within) =>
        Assert.InRange(actual, expected - within, expected + within);

    private static void AssertSound(AudioInspection? file, TimeSpan length)
    {
        Assert.NotNull(file);
        Assert.Null(AudioInspection.Describe(file, length));
        Assert.False(file.Unreadable);
        AssertNear(length, file.Held!.Value, Close);
    }

    /// <summary>A hole's worth of audio reported missing, about where the hole is.</summary>
    private static void AssertHole(AudioInspection? file, TimeSpan at, TimeSpan length, TimeSpan? within = null)
    {
        Assert.NotNull(file);
        Assert.False(file.Incomplete);
        var span = Assert.Single(file.Damaged);
        AssertNear(at, span.Start, within ?? Close);
        AssertNear(length, span.Length, within ?? Close);
    }

    // ── MP4 ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWholeMp4IsSound(bool indexFirst) =>
        AssertSound(Scan(Mp4(AacUnits(1000), indexFirst), AudioContainer.Mp4), Units(1000));

    [Theory]
    [InlineData(0.04)]
    [InlineData(0.5)]
    [InlineData(0.95)]
    public void AnMp4CutShortSaysHowMuchOfItIsThere(double share)
    {
        var cut = Cut(Mp4(AacUnits(1000)), share);
        foreach (var file in new[] { Index(cut, AudioContainer.Mp4)!, Scan(cut, AudioContainer.Mp4)! })
        {
            Assert.True(file.Incomplete);
            Assert.Empty(file.Damaged);
            AssertNear(Units(1000), file.Declared!.Value, Close);
            AssertNear(Units(1000 * share), file.Held!.Value, TimeSpan.FromSeconds(0.6));
        }
    }

    [Fact]
    public void AnMp4WithAHoleSaysWhereItIs()
    {
        var whole = Mp4(AacUnits(1000));
        var length = Units(Hole / 205d);

        AssertHole(Scan(Blank(whole, 0.5, Hole), AudioContainer.Mp4), Units(490), length, TimeSpan.FromSeconds(0.4));
        AssertHole(Scan(Scramble(whole, 0.5, Hole), AudioContainer.Mp4), Units(490), length, TimeSpan.FromSeconds(0.4));
    }

    [Fact]
    public void AnMp4WithAPieceMissingIsDamagedFromThereOn()
    {
        // Everything after the gap is where the index does not expect it.
        var file = Scan(Remove(Mp4(AacUnits(1000)), 0.5, Hole), AudioContainer.Mp4)!;

        Assert.True(file.Incomplete);
        var span = Assert.Single(file.Damaged);
        AssertNear(Units(490), span.Start, TimeSpan.FromSeconds(0.4));
        Assert.True(span.Length > Units(400));
    }

    [Fact]
    public void AFileFilledWithZerosPastTheMiddleIsDamagedToTheEnd()
    {
        // The full size and half the bytes: a download that reserved its space and stopped.
        var whole = Mp4(AacUnits(1000));
        var file = Blank(whole, 0.5, whole.Length - (int)(whole.Length * 0.5));

        AssertHole(Scan(file, AudioContainer.Mp4), Units(490), Units(510), TimeSpan.FromSeconds(0.4));
    }

    [Fact]
    public void AnMp4WhoseIndexWasAtTheEndLosesItWithTheCut()
    {
        var whole = Mp4(AacUnits(1000), indexFirst: false);

        Assert.Equivalent(new { Unreadable = true, Incomplete = true, HasAudio = true }, Index(Cut(whole, 0.5), AudioContainer.Mp4));
        Assert.Equivalent(new { Unreadable = true, Incomplete = true, HasAudio = true }, Index(whole[..^500], AudioContainer.Mp4));
    }

    [Fact]
    public void AnIndexThatPointsPastAWholeFileIsDamageAndNotACut()
    {
        var file = Mp4(AacUnits(1000));
        var sizes = file.AsSpan().IndexOf("stsz"u8) + 16;
        new Random(1).NextBytes(file.AsSpan(sizes + 2000, 2000));

        var inspection = Index(file, AudioContainer.Mp4)!;
        Assert.False(inspection.Incomplete);
        Assert.True(inspection.IsDamaged);
    }

    [Fact]
    public void EncodersThatDoNotKeepToTheRuleAreNotAccused()
    {
        var random = new Random(6);

        // No end tag and no fixed opening: a profile this does not know, or an encoder of its own mind.
        var free = Enumerable.Range(0, 1000).Select(_ =>
        {
            var unit = new byte[200];
            random.NextBytes(unit);
            return unit;
        }).ToList();
        AssertSound(Scan(Mp4(free), AudioContainer.Mp4), Units(1000));

        // FFmpeg's encoder slips a filler element in front of every 255th unit.
        var filler = Enumerable.Range(0, 1000).Select(i => AacUnit(random, i % 255 == 0 ? 0xDE : 0x21)).ToList();
        AssertSound(Scan(Mp4(filler), AudioContainer.Mp4), Units(1000));

        // Two recordings joined, stereo then mono.
        var joined = Enumerable.Range(0, 1000).Select(i => AacUnit(random, i < 600 ? 0x21 : 0x01)).ToList();
        AssertSound(Scan(Mp4(joined), AudioContainer.Mp4), Units(1000));
    }

    [Fact]
    public void SilenceIsNotDamage()
    {
        // What encoders write for silence: a few bytes, the same every time, and never all zeros.
        byte[] silence = [0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C];
        AssertSound(Scan(Mp4(Enumerable.Repeat(silence, 1000).ToList()), AudioContainer.Mp4), Units(1000));

        // Raw samples may be anything, zeros included.
        var pcm = Mp4(indexFirst: true, new Mp4Track { Codec = "sowt", Uniform = (4, Rate * 2) });
        AssertSound(Scan(pcm, AudioContainer.Mp4), TimeSpan.FromSeconds(2));

        var cut = Scan(Cut(pcm, 0.5), AudioContainer.Mp4)!;
        Assert.True(cut.Incomplete);
        AssertNear(TimeSpan.FromSeconds(1), cut.Held!.Value, Close);
    }

    [Fact]
    public void AVideoWithNoSoundIsSaidToHaveNone() =>
        Assert.False(Index(Mp4(true, new Mp4Track { Handler = "vide", Codec = "avc1", Units = AacUnits(50) }), AudioContainer.Mp4)!.HasAudio);

    [Fact]
    public void OnlyTheAudioOfAVideoCounts()
    {
        var sound = new Mp4Track { Units = AacUnits(300) };
        var picture = new Mp4Track { Handler = "vide", Codec = "avc1", Units = AacUnits(300, seed: 2) };

        // The cut takes pictures and no sound.
        AssertSound(Scan(Cut(Mp4(true, sound, picture), 0.7), AudioContainer.Mp4), Units(300));
    }

    [Fact]
    public void TheTrackThatWasDecodedIsTheOneJudged()
    {
        var file = Mp4(true, new Mp4Track { Units = AacUnits(400) }, new Mp4Track { Units = AacUnits(700, seed: 2) });

        AssertSound(Scan(file, AudioContainer.Mp4, Units(400)), Units(400));
        AssertSound(Scan(file, AudioContainer.Mp4, Units(700)), Units(700));
    }

    [Fact]
    public void AnEditListShortensWhatIsExpected() =>
        AssertSound(Scan(Mp4(true, new Mp4Track { Units = AacUnits(1000), Edit = 5000 }), AudioContainer.Mp4), TimeSpan.FromSeconds(5));

    [Fact]
    public void AMovieThatPointsAtAnotherFileIsLeftAlone() =>
        Assert.Null(Scan(Mp4(true, new Mp4Track { Units = AacUnits(100), IsReference = true }), AudioContainer.Mp4));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWholeFragmentedMp4IsSound(bool withIndex) =>
        AssertSound(Scan(FragmentedMp4(AacUnits(1000), 50, withIndex).File, AudioContainer.Mp4), Units(1000));

    [Fact]
    public void AFragmentedMp4CutShortIsIncomplete()
    {
        var (plain, _) = FragmentedMp4(AacUnits(1000), 50, withIndex: false);
        var file = Scan(Cut(plain, 0.5), AudioContainer.Mp4)!;
        Assert.True(file.Incomplete);
        Assert.Null(file.Declared);
        AssertNear(Units(500), file.Held!.Value, TimeSpan.FromSeconds(0.6));

        // With a segment index the total is known, even for a cut between two fragments.
        var (indexed, starts) = FragmentedMp4(AacUnits(1000), 50, withIndex: true);
        file = Scan(indexed[..starts[10]], AudioContainer.Mp4)!;
        Assert.True(file.Incomplete);
        AssertNear(Units(1000), file.Declared!.Value, Close);
        AssertNear(Units(500), file.Held!.Value, Close);
    }

    [Fact]
    public void APartialWideSegmentIndexLeavesThePreviousFragmentsReadable()
    {
        var (whole, _) = FragmentedMp4(AacUnits(300), 50, withIndex: true);
        byte[] index = [0, 0, 0, 52, .. "sidx"u8, 1, .. new byte[43]];
        for (var payload = 0; payload < 44; payload++)
        {
            byte[] cut = [.. whole, .. index[..(8 + payload)]];
            foreach (var file in new[] { Index(cut, AudioContainer.Mp4)!, Scan(cut, AudioContainer.Mp4)! })
            {
                Assert.True(file.Incomplete);
                AssertNear(Units(300), file.Held!.Value, Close);
                Assert.StartsWith("The file is incomplete", AudioInspection.Describe(file, Units(300)), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void AShortCodecDescriptorDoesNotPreventReadingTheSampleTable()
    {
        var file = Mp4(AacUnits(300));
        var at = file.AsSpan().IndexOf("stsd"u8);
        var end = at - 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at - 4));
        file.AsSpan(file.AsSpan().IndexOf("esds"u8), 4).Clear();
        "esds"u8.CopyTo(file.AsSpan(end - 4));
        AssertSound(Scan(file, AudioContainer.Mp4), Units(300));
    }

    [Fact]
    public void AHoleAcrossFragmentsIsMeasuredByTheNextOnesClock()
    {
        var (whole, starts) = FragmentedMp4(AacUnits(1000), 20, withIndex: false);
        var file = (byte[])whole.Clone();
        Array.Clear(file, starts[20], starts[23] - starts[20]);

        AssertHole(Scan(file, AudioContainer.Mp4), Units(400), Units(60));
    }

    // ── MP3 and ADTS ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWholeMp3IsSound(bool withLength)
    {
        var file = Mp3(1000, withLength);
        AssertSound(Scan(file, AudioContainer.Mp3), Mp3Frames(1000));
        AssertNear(Mp3Frames(1000), Index(file, AudioContainer.Mp3)!.Held!.Value, Close);
    }

    [Fact]
    public void AnMp3CutShortIsIncompleteWhenItCountedItsFrames()
    {
        var cut = Cut(Mp3(1000, withLength: true), 0.5);
        AssertNear(Mp3Frames(500), Index(cut, AudioContainer.Mp3)!.Held!.Value, Close);

        var file = Scan(cut, AudioContainer.Mp3)!;
        Assert.True(file.Incomplete);
        AssertNear(Mp3Frames(1000), file.Declared!.Value, Close);
        AssertNear(Mp3Frames(500), file.Held!.Value, Close);
    }

    [Fact]
    public void AStreamThatNeverStatedItsLengthIsNotCalledIncomplete()
    {
        // A capture of a broadcast ends mid-frame, and is all there is.
        AssertSound(Scan(Mp3(500, withLength: false)[..^100], AudioContainer.Mp3), Mp3Frames(499));
        AssertSound(Scan(Adts(AacUnits(500))[..^100], AudioContainer.Aac), Units(499));
    }

    [Fact]
    public void AnMp3TrimmedOnAFrameByAnEditorIsNotCalledIncomplete()
    {
        // Whole frames to the end, and a count nobody updated.
        var trimmed = Mp3(1000, withLength: true)[..(417 * 601)];
        AssertSound(Scan(trimmed, AudioContainer.Mp3), Mp3Frames(600));
    }

    [Fact]
    public void AVariableBitrateWithNoLengthHasNoneUntilItIsRead()
    {
        // The opening bitrate is a quarter of the rest's, as after a silent start. A length worked
        // out from it would be several times too long.
        var file = Mp3(1000, withLength: false, i => i < 200 ? 1 : 9 + (i % 3));
        Assert.Null(Index(file, AudioContainer.Mp3)!.Held);
        AssertSound(Scan(file, AudioContainer.Mp3), Mp3Frames(1000));
    }

    [Fact]
    public void OpeningASparseStreamDoesNotReadOrExtrapolateOverItsTail()
    {
        var file = new byte[2 * 1024 * 1024];
        Mp3(25, withLength: false).CopyTo(file, 0);
        using var stream = new MeteredStream(file);
        var index = MediaInspector.Inspect(stream, AudioContainer.Mp3, scanContent: false);
        Assert.Null(index!.Held);
        Assert.True(stream.BytesRead < 512 * 1024);
        Assert.NotEmpty(Scan(file, AudioContainer.Mp3)!.Damaged);
    }

    [Fact]
    public void TheOpeningSearchSkipsLargeTagsAndTheFinalSearchCanGoFurther()
    {
        var tag = Id3v2(1_500_000);
        var steady = Mp3(1000, withLength: false);
        using var stream = new MeteredStream([.. tag, .. steady]);
        var index = MediaInspector.Inspect(stream, AudioContainer.Mp3, scanContent: false);
        AssertNear(Mp3Frames(1000), index!.Held!.Value, Close);
        Assert.True(stream.BytesRead < tag.Length);

        var variable = Mp3(1000, withLength: false, i => i < 200 ? 1 : 9 + (i % 3));
        Assert.Null(Index([.. tag, .. variable], AudioContainer.Mp3)!.Held);
        AssertSound(Scan([.. tag, .. variable], AudioContainer.Mp3), Mp3Frames(1000));
        AssertNear(Mp3Frames(1000), Index([.. tag, .. Mp3(1000, true)], AudioContainer.Mp3)!.Held!.Value, Close);

        // Unknown leading data cannot be skipped by size. Import stops, final inspection continues.
        byte[] delayed = [.. new byte[tag.Length], .. steady];
        Assert.Null(Index(delayed, AudioContainer.Mp3)!.Held);
        AssertSound(Scan(delayed, AudioContainer.Mp3), Mp3Frames(1000));
        using var cancellation = new CancellationTokenSource();
        using var slow = new MeteredStream(delayed, cancellation);
        Assert.Throws<OperationCanceledException>(() =>
            MediaInspector.Inspect(slow, AudioContainer.Mp3, scanContent: true, ct: cancellation.Token));
        Assert.True(slow.BytesRead < tag.Length);
    }

    private sealed class MeteredStream(byte[] data, CancellationTokenSource? cancel = null) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            BytesRead += count;
            cancel?.Cancel();
            return count;
        }
    }

    [Fact]
    public void TagsAndJoinsBetweenFramesAreNotDamage()
    {
        byte[] file =
        [
            .. Id3v2(3000), .. Mp3(300, withLength: false), .. Id3v1(),
            .. Id3v2(500), .. Mp3(300, withLength: false, _ => 5), .. Ape(700), .. Id3v1(), .. new byte[2000],
        ];
        AssertSound(Scan(file, AudioContainer.Mp3), Mp3Frames(600));
    }

    [Fact]
    public void AHoleInBareFramesIsMeasuredByItsSize()
    {
        var length = Mp3Frames((Hole + 417) / 417d);
        AssertHole(Scan(Blank(Mp3(1000, true), 0.5, Hole), AudioContainer.Mp3), Mp3Frames(500), length);
        AssertHole(Scan(Scramble(Mp3(1000, false), 0.5, Hole), AudioContainer.Mp3), Mp3Frames(500), length);
        AssertHole(Scan(Scramble(Adts(AacUnits(1000)), 0.5, Hole), AudioContainer.Aac), Units(500), Units(Hole / 212d));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnMp3FilledWithZerosPastTheMiddleIsDamagedToTheEnd(bool withLength)
    {
        var whole = Mp3(1000, withLength);
        var file = Blank(whole, 0.5, whole.Length - (int)(whole.Length * 0.5));
        AssertHole(Scan(file, AudioContainer.Mp3), Mp3Frames(500), Mp3Frames(500));
    }

    [Fact]
    public void NoiseIsNotAStreamOfFrames()
    {
        var noise = new byte[200_000];
        new Random(2).NextBytes(noise);
        Assert.True(Index(noise, AudioContainer.Mp3)!.Unreadable);
    }

    // ── Windows Media ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void WindowsMediaVideoMayOutlastItsAudio()
    {
        var video = Asf(1000, TimeSpan.FromSeconds(10), withVideo: true);
        var audio = TimeSpan.FromSeconds(4);
        Assert.Null(AudioInspection.Describe(Scan(video, AudioContainer.Asf), audio));

        var cut = Scan(Cut(video, 0.5), AudioContainer.Asf)!;
        Assert.True(cut.Incomplete);
        Assert.Null(cut.Declared);
        Assert.NotEmpty(Scan(Blank(video, 0.2, 50_000), AudioContainer.Asf)!.Damaged);
    }

    [Fact]
    public void WindowsMediaIsMeasuredInPackets()
    {
        var length = TimeSpan.FromSeconds(100);
        var whole = Asf(1000, length);
        AssertSound(Scan(whole, AudioContainer.Asf), length);

        var cut = Scan(Cut(whole, 0.5), AudioContainer.Asf)!;
        Assert.True(cut.Incomplete);
        AssertNear(length, cut.Declared!.Value, Close);
        AssertNear(length / 2, cut.Held!.Value, Close);

        AssertHole(Scan(Blank(whole, 0.5, Hole), AudioContainer.Asf), length / 2, TimeSpan.FromSeconds(0.8), TimeSpan.FromSeconds(0.2));
        AssertHole(Scan(Scramble(whole, 0.5, Hole), AudioContainer.Asf), length / 2, TimeSpan.FromSeconds(0.8), TimeSpan.FromSeconds(0.2));

        Assert.Null(Scan(Cut(Asf(1000, length, isBroadcast: true), 0.5), AudioContainer.Asf));
        Assert.False(Index(Asf(10, length, withAudio: false), AudioContainer.Asf)!.HasAudio);
    }

    // ── FLAC ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FlacIsCheckedFrameByFrame()
    {
        var whole = Flac(400);
        AssertSound(Scan(whole, AudioContainer.Flac), FlacFrames(400));
        AssertSound(Scan([.. whole, .. Id3v1()], AudioContainer.Flac), FlacFrames(400));

        var cut = Scan(Cut(whole, 0.5), AudioContainer.Flac)!;
        Assert.True(cut.Incomplete);
        AssertNear(FlacFrames(200), cut.Held!.Value, FlacFrames(3));

        AssertHole(Scan(Blank(whole, 0.5, Hole), AudioContainer.Flac), FlacFrames(200), FlacFrames(13), FlacFrames(3));
        AssertHole(Scan(Scramble(whole, 0.5, Hole), AudioContainer.Flac), FlacFrames(200), FlacFrames(13), FlacFrames(3));

        // One bit, which no other format here would show.
        var flipped = (byte[])whole.Clone();
        flipped[whole.Length / 2] ^= 0x10;
        Assert.NotEmpty(Scan(flipped, AudioContainer.Flac)!.Damaged);
    }

    [Fact]
    public void AFlacThatDoesNotKnowItsLengthIsNotCalledIncomplete() =>
        AssertSound(Scan(Cut(Flac(400, withLength: false), 0.5), AudioContainer.Flac), FlacFrames(200));

    // ── Matroska ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void MatroskaPausesAreNotDecodedSamples()
    {
        var (whole, _) = Matroska(100, pauseMilliseconds: 3000);
        var file = Scan(whole, AudioContainer.Matroska)!;
        AssertSound(file, TimeSpan.FromSeconds(10));
        Assert.StartsWith("Decoding stopped", AudioInspection.Describe(file, TimeSpan.FromSeconds(6)), StringComparison.Ordinal);

        var cut = Scan(Cut(whole, 0.8), AudioContainer.Matroska)!;
        Assert.True(cut.Incomplete);
        AssertNear(TimeSpan.FromSeconds(10), cut.Declared!.Value, Close);
    }

    [Fact]
    public void MatroskaIsMeasuredByItsTimestamps()
    {
        var length = TimeSpan.FromSeconds(60);
        var (whole, cues) = Matroska(600);
        AssertSound(Scan(whole, AudioContainer.Matroska), length);

        // The index after the audio is no loss.
        AssertSound(Scan(whole[..(cues + 100)], AudioContainer.Matroska), length);

        var cut = Scan(Cut(whole, 0.5), AudioContainer.Matroska)!;
        Assert.True(cut.Incomplete);
        AssertNear(length, cut.Declared!.Value, Close);
        AssertNear(length / 2, cut.Held!.Value, TimeSpan.FromSeconds(1));

        // The walk picks up at the next cluster, so up to a cluster more than the hole is lost.
        foreach (var file in new[] { Blank(whole, 0.5, Hole), Scramble(whole, 0.5, Hole) })
        {
            var span = Assert.Single(Scan(file, AudioContainer.Matroska)!.Damaged);
            AssertNear(length / 2, span.Start, TimeSpan.FromSeconds(1));
            Assert.InRange(span.Length, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public void ALiveMatroskaRecordingIsNotCalledIncomplete()
    {
        var (whole, _) = Matroska(600, isLive: true);
        AssertSound(Scan(whole, AudioContainer.Matroska), TimeSpan.FromSeconds(60));
        AssertSound(Scan(whole[..^90], AudioContainer.Matroska), TimeSpan.FromSeconds(59.9));
    }

    // ── Anything ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void NoFileMakesAnInspectorThrow()
    {
        (AudioContainer Container, byte[] File)[] files =
        [
            (AudioContainer.Mp4, Mp4(AacUnits(300))), (AudioContainer.Mp4, FragmentedMp4(AacUnits(300), 20, true).File),
            (AudioContainer.Mp3, Mp3(300, true)), (AudioContainer.Aac, Adts(AacUnits(300))),
            (AudioContainer.Asf, Asf(100, TimeSpan.FromSeconds(10))), (AudioContainer.Flac, Flac(100)),
            (AudioContainer.Matroska, Matroska(200).File),
        ];
        foreach (var (container, whole) in files)
        {
            var random = new Random(11);
            for (var round = 0; round < 150; round++)
            {
                var file = (byte[])whole.Clone();
                var reach = random.Next(2) == 0 ? file.Length : Math.Min(file.Length, 2048);
                for (var changes = 1 << random.Next(7); changes > 0; changes--)
                {
                    file[random.Next(reach)] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
                }

                if (random.Next(3) == 0)
                {
                    file = file[..random.Next(file.Length)];
                }

                AudioInspection.Describe(Index(file, container), TimeSpan.Zero);
                AudioInspection.Describe(Scan(file, container, TimeSpan.FromSeconds(3)), TimeSpan.FromSeconds(3));
            }
        }
    }
}
