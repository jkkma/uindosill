using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;
using Parakeet.Audio.Integrity;
using Parakeet.Core.Audio;

namespace Parakeet.Audio.Tests;

/// <summary>What a reader does with a damaged recording: keep what can be read, and say what could not.</summary>
public class DamagedAudioTests
{
    private const int Rate = 16_000;

    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);

    private static async Task<long> ReadAsync(IAudioSource source, CancellationToken ct = default)
    {
        long samples = 0;
        await foreach (var block in source.ReadAsync(ct))
        {
            samples += block.Length;
        }

        return samples;
    }

    // ── The sentences ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ASoundFileHasNothingSaidAboutIt()
    {
        Assert.Null(AudioInspection.Describe(null, Seconds(60)));
        Assert.Null(AudioInspection.Describe(new AudioInspection(), Seconds(60)));

        // Header and decoder rarely agree to the sample. Neither do a few lost frames matter.
        Assert.Null(AudioInspection.Describe(new AudioInspection { Declared = Seconds(3600), Held = Seconds(3600) }, Seconds(3599.2)));
        Assert.Null(AudioInspection.Describe(new AudioInspection { Declared = Seconds(60), Held = Seconds(59.9), Incomplete = true }, Seconds(59.9)));
        Assert.Null(AudioInspection.Describe(new AudioInspection { Held = Seconds(60), Damaged = [new(Seconds(5), Seconds(0.1))] }, Seconds(60)));
        Assert.Null(AudioInspection.Describe(new AudioInspection { Held = Seconds(60) }, Seconds(75)));
    }

    [Fact]
    public void WhatIsMissingIsSaidInAudioTime()
    {
        Assert.Equal(
            "The file is incomplete: it holds 00:02:26 of a 01:03:52 recording.",
            AudioInspection.Describe(new AudioInspection { Declared = Seconds(3832.9), Held = Seconds(146.2), Incomplete = true }, Seconds(146.2)));
        Assert.Equal(
            "The file is incomplete: the last 38.8 s of its audio is missing.",
            AudioInspection.Describe(new AudioInspection { Declared = Seconds(3832.9), Held = Seconds(3794.1), Incomplete = true }, Seconds(3794.1)));
        Assert.Equal(
            "The file is incomplete: it ends partway through its audio, after 00:02:30.",
            AudioInspection.Describe(new AudioInspection { Incomplete = true }, Seconds(150)));
    }

    [Fact]
    public void AHoleTheDecoderSkippedMovesEverythingAfterIt()
    {
        var file = new AudioInspection { Held = Seconds(300), Damaged = [new(Seconds(150), Seconds(16.4))] };
        const string Damaged = "The file is damaged: about 16.4 s of its audio, from 00:02:30, could not be read.";

        Assert.Equal(Damaged, AudioInspection.Describe(file, Seconds(300)));
        Assert.Equal(Damaged + " Times after that may be up to 16.4 s early.", AudioInspection.Describe(file, Seconds(283.6)));
        Assert.Equal(Damaged + " Decoding stopped at 00:02:30 of 00:05:00.", AudioInspection.Describe(file, Seconds(150)));

        Assert.Equal(
            "The file is damaged: about 00:01:20 of its audio could not be read, in 2 places from 00:00:10.",
            AudioInspection.Describe(
                new AudioInspection { Held = Seconds(300), Damaged = [new(Seconds(10), Seconds(20)), new(Seconds(90), Seconds(60))] },
                Seconds(300)));
    }

    // ── The decoder's reader ─────────────────────────────────────────────────────────────────

    /// <summary>A decoder that produces so many seconds and then ends, or fails.</summary>
    private sealed class Decoder(double seconds, Exception? failure = null) : ISampleProvider, IDisposable
    {
        private int _left = (int)(seconds * Rate);

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var read = Math.Min(count, _left);
            _left -= read;
            Array.Fill(buffer, 0.1f, offset, read);
            return read > 0 || failure is null ? read : throw failure;
        }

        public void Dispose()
        {
        }
    }

    private static MediaFoundationAudioSource Source(Decoder decoder, AudioInspection? file) =>
        new(decoder, decoder, "call.m4a", Seconds(60), (_, _) => file);

    [Fact]
    public async Task ACleanEndOfStreamIsNotTakenAtItsWord()
    {
        await using var source = Source(new Decoder(12), new AudioInspection { Declared = Seconds(60), Held = Seconds(12), Incomplete = true });
        Assert.Null(source.Damage);

        Assert.Equal(12 * Rate, await ReadAsync(source));

        Assert.Equal(Seconds(12), source.Duration);
        Assert.Equal("The file is incomplete: the last 48.0 s of its audio is missing.", source.Damage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADecoderThatFailsPartwayKeepsWhatItHadProduced(bool isComFailure)
    {
        Exception failure = isComFailure
            ? new COMException("The data in the stream is corrupt.", unchecked((int)0xC00D36CB))
            : new InvalidOperationException("The data in the stream is corrupt.");
        await using var source = Source(new Decoder(12, failure), file: null);

        Assert.Equal(12 * Rate, await ReadAsync(source));

        Assert.Equal(Seconds(12), source.Duration);
        Assert.Equal("Decoding stopped at 00:00:12: The data in the stream is corrupt.", source.Damage);
    }

    [Fact]
    public async Task ADamagedFileThatYieldsNothingIsAFailure()
    {
        await using var source = Source(new Decoder(0, new COMException("No more.", unchecked((int)0xC00D36E5))), file: null);

        var error = await Assert.ThrowsAsync<AudioDecodeException>(() => ReadAsync(source));

        Assert.Contains("No audio could be read from 'call.m4a'", error.Message, StringComparison.Ordinal);
        Assert.IsType<COMException>(error.InnerException);
    }

    [Fact]
    public async Task ASoundFileWithNoAudioInItIsNotAFailure()
    {
        await using var source = Source(new Decoder(0), new AudioInspection { Held = TimeSpan.Zero });

        Assert.Equal(0, await ReadAsync(source));
        Assert.Null(source.Damage);
    }

    [Fact]
    public async Task CancellingIsNotDamage()
    {
        using var cancellation = new CancellationTokenSource();
        await using var source = Source(new Decoder(12), file: null);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(source, cancellation.Token));
        Assert.Null(source.Damage);
    }

    [Fact]
    public void TheLengthAtOpenIsTheFilesRatherThanItsHeaders()
    {
        var header = Seconds(3832.9);
        Assert.Equal(header, MediaFoundationAudioSource.OpeningDuration(header, null));
        Assert.Equal(header, MediaFoundationAudioSource.OpeningDuration(header, new AudioInspection { Held = Seconds(3833) }));

        // Cut short, the header goes on stating the whole.
        Assert.Equal(Seconds(146), MediaFoundationAudioSource.OpeningDuration(header, new AudioInspection { Held = Seconds(146), Incomplete = true }));

        // A bare stream has no header, and the decoder's figure is a guess from its first frame.
        Assert.Null(MediaFoundationAudioSource.OpeningDuration(header, new AudioInspection { IsFrameStream = true }));

        // Fragments of unstated length come out as zero, which is not a length.
        Assert.Equal(Seconds(150), MediaFoundationAudioSource.OpeningDuration(TimeSpan.Zero, new AudioInspection { Held = Seconds(150) }));
        Assert.Null(MediaFoundationAudioSource.OpeningDuration(TimeSpan.Zero, null));
    }

    // ── Files that do not open ───────────────────────────────────────────────────────────────

    private const int UnsupportedByteStream = unchecked((int)0xC00D36C4);

    private static AudioDecodeException Explain(
        AudioInspection? file, int code = UnsupportedByteStream, AudioContainer container = AudioContainer.Mp4, long length = 5000) =>
        MediaFoundationAudioSource.ExplainOpenFailure("call.m4a", length, container, file, new COMException("Refused.", code));

    [Fact]
    public void ADamagedFileIsNotBlamedOnAMissingDecoder()
    {
        var incomplete = Explain(new AudioInspection { Unreadable = true, Incomplete = true });
        Assert.Contains("incomplete", incomplete.Message, StringComparison.Ordinal);
        var damaged = Explain(new AudioInspection { Unreadable = true });
        Assert.Contains("damaged", damaged.Message, StringComparison.Ordinal);
        var silent = Explain(new AudioInspection { HasAudio = false });
        Assert.Contains("no audio track", silent.Message, StringComparison.Ordinal);
        var empty = Explain(null, length: 0, container: AudioContainer.Unknown);
        Assert.Contains("is empty", empty.Message, StringComparison.Ordinal);

        foreach (var error in new[] { incomplete, damaged, silent, empty })
        {
            Assert.IsNotType<UnsupportedAudioFormatException>(error);
            Assert.DoesNotContain("no decoder", error.Message, StringComparison.Ordinal);
            Assert.IsType<COMException>(error.InnerException);
        }
    }

    [Fact]
    public void AMissingDecoderIsStillSaidToBeMissing()
    {
        foreach (var file in new[] { null, new AudioInspection { Held = Seconds(60) } })
        {
            var error = Assert.IsType<UnsupportedAudioFormatException>(Explain(file, unchecked((int)0xC00D36B4)));
            Assert.Contains("no decoder", error.Message, StringComparison.Ordinal);
        }

        // Neither damage nor a codec: nothing is claimed beyond what Windows said.
        var other = Explain(new AudioInspection(), unchecked((int)0x80004005));
        Assert.IsNotType<UnsupportedAudioFormatException>(other);
        Assert.DoesNotContain("no decoder", other.Message, StringComparison.Ordinal);
        Assert.Contains("Refused.", other.Message, StringComparison.Ordinal);
    }

    // ── WAVE ─────────────────────────────────────────────────────────────────────────────────

    private static byte[] Wave(int seconds)
    {
        var path = TestTemp.NewPath("tone.wav");
        WavWriter.WriteFile(path, Enumerable.Repeat(0.25f, seconds * Rate).ToArray(), Rate);
        return File.ReadAllBytes(path);
    }

    private static int DataSizeAt(byte[] wave) => wave.AsSpan().IndexOf("data"u8) + 4;

    [Fact]
    public async Task AWaveCutShortIsReadAndReported()
    {
        var whole = Wave(120);
        await using var sound = WavAudioSource.Create(new MemoryStream(whole));
        Assert.Null(sound.Damage);

        await using var source = WavAudioSource.Create(new MemoryStream(whole[..(whole.Length / 2)]));
        Assert.Equal(60, await ReadAsync(source) / (double)Rate, 0.01);
        Assert.Equal("The file is incomplete: it holds 00:01:00 of a 00:02:00 recording.", source.Damage);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(uint.MaxValue)]
    [InlineData(uint.MaxValue - 44)]
    [InlineData(0x7FFF_FFFFu)]
    [InlineData(0x7FFF_FFFFu - 36)]
    [InlineData(0x8000_0000u)]
    public async Task AWaveWrittenBeforeItsLengthWasKnownIsWhole(uint placeholder)
    {
        var wave = Wave(3);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(DataSizeAt(wave)), placeholder);

        await using var source = WavAudioSource.Create(new MemoryStream(wave));

        Assert.Equal(3 * Rate, await ReadAsync(source));
        Assert.Null(source.Damage);
    }

    [Fact]
    public async Task ASizeThatCountsTheHeaderTooIsNotACut()
    {
        var wave = Wave(3);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(DataSizeAt(wave)), (uint)wave.Length);

        await using var source = WavAudioSource.Create(new MemoryStream(wave));
        Assert.Null(source.Damage);
    }

    [Fact]
    public async Task AWaveThatShrinksWhileItIsReadEndsWhereItEnds()
    {
        var stream = new MemoryStream();
        stream.Write(Wave(120));
        await using var source = WavAudioSource.Create(stream);

        long samples = 0;
        await foreach (var block in source.ReadAsync())
        {
            samples += block.Length;
            stream.SetLength(stream.Length / 2);
        }

        Assert.Equal(AudioMath.SamplesToTime(samples, Rate), source.Duration);
        Assert.StartsWith("The file is incomplete", source.Damage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00000001-0000-0010-8000-00aa00389b71", true)]
    [InlineData("00000001-0721-11d3-8644-c8c1ca000000", true)]
    [InlineData("00000001-0000-0000-0000-000000000000", true)]
    [InlineData("00000001-1234-5678-9abc-def012345678", false)]
    [InlineData("00000092-0000-0010-8000-00aa00389b71", false)]
    public void AnExtensibleWaveIsReadByItsWholeSubFormat(string subFormat, bool isReadable)
    {
        var wave = WavFixtures.Extensible(frames: 128).ToArray();
        new Guid(subFormat).ToByteArray().CopyTo(wave, 44);

        if (isReadable)
        {
            Assert.Equal(128, WavAudioSource.Create(new MemoryStream(wave)).FrameCount);
        }
        else
        {
            var error = Assert.Throws<AudioDecodeException>(() => WavAudioSource.Create(new MemoryStream(wave)));
            Assert.Contains("Unsupported WAVE encoding", error.Message, StringComparison.Ordinal);
        }
    }

    // ── Real files, through Windows ──────────────────────────────────────────────────────────

    [Fact]
    public async Task RealFilesAreDecodedAndJudgedOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Media Foundation is part of Windows.");

        var (m4a, mp3) = EncodeTone(seconds: 60);
        Assert.SkipWhen(m4a is null || mp3 is null, "This Windows has no AAC or MP3 encoder.");

        async Task<(TimeSpan Length, string? Damage)> DecodeAsync(string name, byte[] file)
        {
            var path = TestTemp.NewPath(name);
            await File.WriteAllBytesAsync(path, file);
            await using var source = AudioSources.Open(path);
            await ReadAsync(source);
            return (source.Duration!.Value, source.Damage);
        }

        foreach (var (name, whole) in new[] { ("tone.m4a", m4a!), ("tone.mp3", mp3!) })
        {
            var sound = await DecodeAsync(name, whole);
            Assert.Null(sound.Damage);
            Assert.InRange(sound.Length, Seconds(59.5), Seconds(60.5));

            var hole = await DecodeAsync(name, MediaFixtures.Blank(whole, 0.5, whole.Length / 10));
            Assert.StartsWith("The file is damaged: about ", hole.Damage, StringComparison.Ordinal);
        }

        var cut = await DecodeAsync("tone.m4a", MediaFixtures.Cut(m4a!, 0.5));
        Assert.InRange(cut.Length, Seconds(28), Seconds(32));
        Assert.StartsWith("The file is incomplete: the last ", cut.Damage, StringComparison.Ordinal);

        // As the encoder leaves it, with the index last, the same cut cannot be opened at all.
        var headless = TestTemp.NewPath("tone.m4a");
        await File.WriteAllBytesAsync(headless, m4a![..600]);
        var error = Assert.Throws<AudioDecodeException>(() => AudioSources.Open(headless));
        Assert.Contains("incomplete", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A minute of tone as AAC, its index moved to the front as a download's is, and as MP3.</summary>
    private static (byte[]? M4a, byte[]? Mp3) EncodeTone(int seconds)
    {
        var format = new WaveFormat(44_100, 16, 2);
        var pcm = new byte[seconds * format.AverageBytesPerSecond];
        for (var i = 0; i < pcm.Length / 4; i++)
        {
            var value = (short)(8000 * Math.Sin(i * 0.05) * Math.Sin(i * 0.0007));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), value);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * 4) + 2), value);
        }

        var m4a = TestTemp.NewPath("encoded.m4a");
        var mp3 = TestTemp.NewPath("encoded.mp3");
        try
        {
            MediaFoundationEncoder.EncodeToAac(new RawSourceWaveStream(new MemoryStream(pcm), format), m4a);
            MediaFoundationEncoder.EncodeToMp3(new RawSourceWaveStream(new MemoryStream(pcm), format), mp3);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException)
        {
            return (null, null);
        }

        return (MoveIndexToFront(File.ReadAllBytes(m4a)), File.ReadAllBytes(mp3));
    }

    private static byte[] MoveIndexToFront(byte[] file)
    {
        var boxes = new List<(string Type, int At, int Size)>();
        for (var at = 0; at < file.Length;)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            boxes.Add((System.Text.Encoding.ASCII.GetString(file, at + 4, 4), at, size));
            at += size;
        }

        var index = boxes.Single(b => b.Type == "moov");
        var media = boxes.Single(b => b.Type == "mdat");
        if (index.At < media.At)
        {
            return file;
        }

        var moved = file.AsSpan(index.At, index.Size).ToArray();
        var offsets = moved.AsSpan().IndexOf("stco"u8) + 8;
        for (var i = BinaryPrimitives.ReadInt32BigEndian(moved.AsSpan(offsets)); i > 0; i--)
        {
            var entry = moved.AsSpan(offsets + (i * 4));
            BinaryPrimitives.WriteInt32BigEndian(entry, BinaryPrimitives.ReadInt32BigEndian(entry) + index.Size);
        }

        return [.. file[..media.At], .. moved, .. file[media.At..index.At]];
    }
}
