using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>Bare MPEG frames: MP3 (and layers I and II), and AAC in ADTS.</summary>
/// <remarks>
/// <para>
/// Each frame states its own length, so a sound file is a chain in which every frame starts where
/// the last one ended. A hole breaks the chain, and the decoder's answer to that is to skip to the
/// next frame it finds: the audio in the hole is dropped without a word and everything after it
/// moves earlier.
/// </para>
/// <para>
/// Nothing in the format says where the stream should end. Only an encoder's own frame count — the
/// Xing, Info or VBRI header an MP3 usually opens with — can show that one was cut short, so a file
/// without it is not accused of being incomplete, even when it stops in the middle of a frame:
/// that is how every capture of a live stream ends.
/// </para>
/// </remarks>
internal static class MpegAudioInspector
{
    private const int HeaderBytes = 7;

    /// <summary>Consecutive frames that must agree before bytes are taken for a stream.</summary>
    private const int Confirmations = 3;

    // Opening happens synchronously when a recording is queued. A sparse file must not send
    // each sample point searching all the way to EOF. Only the final inspection does that.
    private const int OpeningSearch = 1024 * 1024;
    private const int SampleSearch = 128 * 1024;

    /// <summary>A shorter run of zeros after the last frame is padding.</summary>
    private static readonly TimeSpan LongestPadding = TimeSpan.FromSeconds(5);

    public static AudioInspection? Inspect(MediaBytes file, bool scanContent, CancellationToken ct)
    {
        long from = 0;
        if (!scanContent)
        {
            // Album artwork can dwarf the search window. Seek over leading ID3 tags by size.
            for (var i = 0; i < 16 && file.Read(from, 3).SequenceEqual("ID3"u8); i++)
            {
                var size = TagLength(file, from);
                if (size == 0 || size > file.Length - from)
                {
                    break;
                }

                from += size;
            }
        }

        var first = FindFrame(file, from, null, ct, scanContent ? long.MaxValue : OpeningSearch);
        if (first < 0)
        {
            return new AudioInspection { Unreadable = scanContent || file.Length - from <= OpeningSearch, IsFrameStream = true };
        }

        TryFrame(file, first, out var opening);
        var header = ReadLengthHeader(file, first, opening);
        return scanContent
            ? Walk(file, first, opening, header, ct)
            : Estimate(file, first, opening, header, ct);
    }

    /// <summary>A length without reading the whole file, or none when the bitrate moves about too much to give one.</summary>
    private static AudioInspection Estimate(MediaBytes file, long first, Frame opening, LengthHeader? header, CancellationToken ct)
    {
        if (header is { } known)
        {
            // The header also counts the bytes the frames took, so what a cut file holds follows.
            var share = known.Bytes > 0 ? Math.Min(1, (file.Length - first) / (double)known.Bytes) : 1;
            var whole = AudioInspection.Time((double)known.Frames * opening.Samples, opening.Rate);
            return new AudioInspection { Declared = whole, Held = whole * share, IsFrameStream = true };
        }

        const int Places = 8;
        const int FramesPerPlace = 48;
        double least = double.MaxValue, most = 0, bytes = 0, seconds = 0;
        for (var place = 0; place < Places; place++)
        {
            var from = first + ((file.Length - first) / Places * place);
            var at = place == 0 ? first : FindFrame(file, from, opening.Signature, ct, SampleSearch);
            if (at < 0 && file.Length - from >= Confirmations * opening.Length)
            {
                // A sampled region contains no frames. Extrapolating from the remaining
                // regions would count a preallocated, unwritten tail as audio.
                return new AudioInspection { IsFrameStream = true };
            }

            double placeBytes = 0, placeSeconds = 0;
            for (var i = 0; i < FramesPerPlace && at >= 0 && TryFrame(file, at, out var frame) && frame.Signature == opening.Signature; i++)
            {
                placeBytes += frame.Length;
                placeSeconds += frame.Samples / (double)frame.Rate;
                at += frame.Length;
            }

            if (placeSeconds > 0)
            {
                least = Math.Min(least, placeBytes / placeSeconds);
                most = Math.Max(most, placeBytes / placeSeconds);
                bytes += placeBytes;
                seconds += placeSeconds;
            }
        }

        // A constant bitrate still wobbles by a padding byte in MP3 and by a bit reservoir in AAC.
        var steady = most > 0 && most <= least * 1.1;
        return new AudioInspection
        {
            Held = steady ? AudioInspection.Time(file.Length - first, bytes / seconds) : null,
            IsFrameStream = true,
        };
    }

    private static AudioInspection Walk(MediaBytes file, long first, Frame opening, LengthHeader? header, CancellationToken ct)
    {
        var holes = new List<(TimeSpan At, long Bytes)>();
        var signature = opening.Signature;
        var at = first;
        double seconds = 0;
        double frameBytes = 0;
        long tail = 0;
        var tailIsBlank = false;
        var isCut = false;

        // The frame that carries the length header holds no audio of its own.
        if (header is not null)
        {
            at += opening.Length;
        }

        while (at < file.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (TryFrame(file, at, out var frame) && (frame.Signature == signature || IsStream(file, at, null)))
            {
                signature = frame.Signature;
                if (frame.Length > file.Length - at)
                {
                    isCut = true;
                    break;
                }

                seconds += frame.Samples / (double)frame.Rate;
                frameBytes += frame.Length;
                at += frame.Length;
                continue;
            }

            if (TagLength(file, at) is > 0 and var tag)
            {
                at += tag;
                continue;
            }

            var next = FindFrame(file, at + 1, null, ct);
            if (next < 0)
            {
                tail = file.Length - at;
                tailIsBlank = IsBlank(file, at, ct);
                isCut = tail < HeaderBytes;
                break;
            }

            holes.Add((AudioInspection.Time(seconds, 1), next - at));
            at = next;
        }

        // What a hole held is judged by its size against the average frame: the lengths of the
        // frames in it are lost with them.
        var secondsPerByte = frameBytes > 0 ? seconds / frameBytes : 0;
        var damaged = new List<DamagedSpan>();
        double lost = 0;
        foreach (var (when, bytes) in holes)
        {
            damaged.Add(new DamagedSpan(when + AudioInspection.Time(lost, 1), AudioInspection.Time(bytes * secondsPerByte, 1)));
            lost += bytes * secondsPerByte;
        }

        var held = AudioInspection.Time(seconds + lost, 1);
        TimeSpan? declared = header is { } known ? AudioInspection.Time((double)known.Frames * opening.Samples, opening.Rate) : null;
        var shortfall = declared - held ?? TimeSpan.Zero;
        var padding = AudioInspection.Time(tail * secondsPerByte, 1);
        if (!isCut && (tailIsBlank && padding >= LongestPadding || tail > 0 && shortfall >= AudioInspection.Material))
        {
            // The file is its full size but stops being audio: a download that reserved its space
            // and never filled it.
            var rest = declared is null ? padding : shortfall;
            damaged.Add(new DamagedSpan(held, rest));
            held += rest;
        }

        return new AudioInspection
        {
            Declared = declared,
            Held = held,

            // A file that ends on a whole frame short of its count was more likely trimmed by an
            // editor that left the count alone than cut off exactly there.
            Incomplete = isCut && shortfall >= AudioInspection.Material,
            Damaged = damaged,
            IsFrameStream = true,
        };
    }

    /// <summary>The next place where several frames follow on from one another, or -1.</summary>
    private static long FindFrame(MediaBytes file, long from, int? signature, CancellationToken ct, long budget = long.MaxValue)
    {
        var block = new byte[64 * 1024];
        while (budget > 0 && from < file.Length)
        {
            ct.ThrowIfCancellationRequested();
            var count = file.CopyTo(from, block.AsSpan(0, (int)Math.Min(block.Length, budget)));
            if (count == 0)
            {
                break;
            }

            var bytes = block.AsSpan(0, count);
            for (int at = 0, step; (step = bytes[at..].IndexOf((byte)0xFF)) >= 0;)
            {
                at += step;
                if ((at + 1 == count || (bytes[at + 1] & 0xE0) == 0xE0) && IsStream(file, from + at, signature))
                {
                    return from + at;
                }

                at++;
            }

            from += count;
            budget -= count;
        }

        return -1;
    }

    private static bool IsStream(MediaBytes file, long at, int? signature)
    {
        for (var i = 0; i < Confirmations; i++)
        {
            if (!TryFrame(file, at, out var frame) || (signature ??= frame.Signature) != frame.Signature)
            {
                // A stream may be shorter than the confirmation, but not one frame long.
                return i >= 2 && (at >= file.Length - HeaderBytes || TagLength(file, at) > 0);
            }

            at += frame.Length;
        }

        return true;
    }

    private static bool TryFrame(MediaBytes file, long at, out Frame frame)
    {
        frame = default;
        if (file.Read(at, HeaderBytes) is not { Length: HeaderBytes } header || header[0] != 0xFF || (header[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        return ((header[1] >> 1) & 3) == 0 ? TryAdts(header, out frame) : TryMpeg(header, out frame);
    }

    private static bool TryAdts(ReadOnlySpan<byte> header, out Frame frame)
    {
        ReadOnlySpan<int> rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        frame = default;
        var rate = (header[2] >> 2) & 0xF;
        var length = ((header[3] & 3) << 11) | (header[4] << 3) | (header[5] >> 5);
        if ((header[1] & 0xF0) != 0xF0 || rate >= rates.Length || length <= HeaderBytes)
        {
            return false;
        }

        // Version, profile, rate and channels: fixed for the life of a stream.
        var signature = ((header[1] & 0xFE) << 16) | ((header[2] & 0xFD) << 8) | (header[3] & 0xC0);
        frame = new Frame(length, 1024 * ((header[6] & 3) + 1), rates[rate], signature, 0);
        return true;
    }

    private static bool TryMpeg(ReadOnlySpan<byte> header, out Frame frame)
    {
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        frame = default;
        var version = (header[1] >> 3) & 3;      // 0: 2.5, 2: 2, 3: 1
        var layer = 4 - ((header[1] >> 1) & 3);  // 1, 2, 3
        var bitrate = header[2] >> 4;
        var rate = (header[2] >> 2) & 3;
        if (version == 1 || bitrate is 0 or 15 || rate == 3)
        {
            return false;
        }

        ReadOnlySpan<int> kilobits = (version == 3, layer) switch
        {
            (true, 1) => [32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448],
            (true, 2) => [32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
            (true, _) => [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
            (false, 1) => [32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],
            _ => [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
        };

        var hertz = rates[rate] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        var padding = (header[2] >> 1) & 1;
        var samples = layer == 1 ? 384 : layer == 3 && version != 3 ? 576 : 1152;
        var length = layer == 1
            ? ((12 * kilobits[bitrate - 1] * 1000 / hertz) + padding) * 4
            : (samples / 8 * kilobits[bitrate - 1] * 1000 / hertz) + padding;
        var isMono = header[3] >> 6 == 3;
        var sideInformation = version == 3 ? (isMono ? 17 : 32) : isMono ? 9 : 17;
        frame = new Frame(length, samples, hertz, (version << 8) | (layer << 4) | rate, sideInformation);
        return true;
    }

    /// <summary>The frame and byte counts an encoder leaves in the first frame, when it left them.</summary>
    private static LengthHeader? ReadLengthHeader(MediaBytes file, long first, Frame frame)
    {
        if (frame.SideInformation == 0)
        {
            return null;
        }

        var xing = file.Read(first + 4 + frame.SideInformation, 16);
        if (xing.StartsWith("Xing"u8) || xing.StartsWith("Info"u8))
        {
            var flags = BinaryPrimitives.ReadUInt32BigEndian(xing[4..]);
            return (flags & 1) == 0 ? null : new LengthHeader(
                BinaryPrimitives.ReadUInt32BigEndian(xing[8..]),
                (flags & 2) == 0 ? 0 : BinaryPrimitives.ReadUInt32BigEndian(xing[12..]));
        }

        var vbri = file.Read(first + 36, 18);
        return vbri.StartsWith("VBRI"u8)
            ? new LengthHeader(BinaryPrimitives.ReadUInt32BigEndian(vbri[14..]), BinaryPrimitives.ReadUInt32BigEndian(vbri[10..]))
            : null;
    }

    /// <summary>The length of a tag that taggers and concatenation leave between or after frames, or zero.</summary>
    private static long TagLength(MediaBytes file, long at)
    {
        if (file.Read(at, 3).SequenceEqual("ID3"u8) && file.Read(at, 10) is { Length: 10 } id3)
        {
            return 10 + ((id3[5] & 0x10) != 0 ? 10 : 0)
                + ((id3[6] & 0x7FL) << 21 | (id3[7] & 0x7FL) << 14 | (id3[8] & 0x7FL) << 7 | (id3[9] & 0x7FL));
        }

        if (file.Read(at, 3).SequenceEqual("TAG"u8))
        {
            return file.Read(at, 4) is [.., (byte)'+'] ? 227 : 128;
        }

        if (file.Read(at, 8).SequenceEqual("APETAGEX"u8) && file.Read(at, 24) is { Length: 24 } ape)
        {
            // The size covers the items and the footer. A header, when that is what this is, adds itself.
            var isHeader = (ape[23] & 0x20) != 0;
            return isHeader ? 32L + BinaryPrimitives.ReadUInt32LittleEndian(ape[12..]) : 32;
        }

        // Lyrics3 states its size only at its end, and only ever sits in front of an ID3v1 tag.
        return file.Read(at, 11).SequenceEqual("LYRICSBEGIN"u8) ? file.Length - at : 0;
    }

    private static bool IsBlank(MediaBytes file, long at, CancellationToken ct)
    {
        var block = new byte[64 * 1024];
        for (int count; (count = file.CopyTo(at, block)) > 0; at += count)
        {
            ct.ThrowIfCancellationRequested();
            if (block.AsSpan(0, count).ContainsAnyExcept((byte)0))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct Frame(int Length, int Samples, int Rate, int Signature, int SideInformation);

    private readonly record struct LengthHeader(long Frames, long Bytes);
}
