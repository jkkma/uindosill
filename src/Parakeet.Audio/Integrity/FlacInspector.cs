using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>FLAC, whose frames are numbered and carry a checksum each.</summary>
/// <remarks>
/// The one format here in which any changed byte shows. A frame is taken as sound when the checksum
/// over it comes out right at the header of the next; the header pattern alone turns up by chance in
/// the audio of a long recording, so after damage a frame is only believed once its own checksum has
/// confirmed it.
/// </remarks>
internal static class FlacInspector
{
    private static readonly ushort[] Crc16 = BuildCrc16();
    private static readonly byte[] Crc8 = BuildCrc8();

    public static AudioInspection? Inspect(MediaBytes file, bool scanContent, CancellationToken ct)
    {
        if (file.Read(4, 38) is not { Length: 38 } information || (information[0] & 0x7F) != 0)
        {
            return new AudioInspection { Unreadable = true };
        }

        var packed = BinaryPrimitives.ReadUInt64BigEndian(information[14..]);
        var format = new Format(
            BlockSize: BinaryPrimitives.ReadUInt16BigEndian(information[4..]),
            Rate: (int)(packed >> 44),
            Total: (long)(packed & 0xF_FFFF_FFFF));
        if (format.Rate == 0)
        {
            return new AudioInspection { Unreadable = true };
        }

        // Zero is the format's own way of saying the length was not known when it was written.
        TimeSpan? declared = format.Total > 0 ? AudioInspection.Time(format.Total, format.Rate) : null;
        if (!scanContent)
        {
            return new AudioInspection { Declared = declared };
        }

        long at = 4;
        for (var last = false; !last; at += 4 + (file.UInt32(at) & 0xFFFFFF))
        {
            if (file.Read(at, 4).IsEmpty)
            {
                return new AudioInspection { Declared = declared, Unreadable = true, Incomplete = true };
            }

            last = (file.Read(at, 1)[0] & 0x80) != 0;
        }

        return Scan(file, at, format, declared, ct);
    }

    private static AudioInspection Scan(MediaBytes file, long at, Format format, TimeSpan? declared, CancellationToken ct)
    {
        var damaged = new List<DamagedSpan>();
        Frame? current = null;
        Frame? candidate = null;
        ushort currentCrc = 0;
        ushort candidateCrc = 0;
        long heard = 0;
        long currentAt = at;

        void Lose(long from, long to) =>
            damaged.Add(new DamagedSpan(AudioInspection.Time(from, format.Rate), AudioInspection.Time(to - from, format.Rate)));

        var block = new byte[64 * 1024];
        for (int count; (count = file.CopyTo(at, block)) > 0; at += count)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0, next; i < count; i = next)
            {
                var step = block.AsSpan(i, count - i).IndexOf((byte)0xFF);
                next = step == 0 ? i + 1 : step < 0 ? count : i + step;
                if (step == 0 && TryFrame(file, at + i, format) is { } frame)
                {
                    if (current is { } previous && currentCrc == 0)
                    {
                        if (frame.First >= previous.End)
                        {
                            if (frame.First > previous.End)
                            {
                                Lose(previous.End, frame.First);
                            }

                            (current, currentCrc, candidate, currentAt) = (frame, 0, null, at + i);
                            heard = frame.End;
                        }
                    }
                    else if (candidate is { } confirmed && candidateCrc == 0 && frame.First == confirmed.End)
                    {
                        // Everything from the last frame that checked out up to this one.
                        var from = current?.First ?? 0;
                        if (confirmed.First > from)
                        {
                            Lose(from, confirmed.First);
                        }

                        (current, currentCrc, candidate, currentAt) = (frame, 0, null, at + i);
                        heard = frame.End;
                    }
                    else if (frame.First >= (current?.First ?? 0))
                    {
                        (candidate, candidateCrc) = (frame, 0);
                    }
                }

                var bytes = block.AsSpan(i, next - i);
                currentCrc = current is null ? (ushort)0 : Checksum(currentCrc, bytes);
                candidateCrc = candidate is null ? (ushort)0 : Checksum(candidateCrc, bytes);
            }
        }

        if (current is null && candidate is { } only && candidateCrc == 0)
        {
            (current, heard) = (only, only.End);
        }

        if (current is null)
        {
            return new AudioInspection { Declared = declared, Unreadable = true };
        }

        // Bytes that go on well past the last sound frame are damage; a file that stops is a cut.
        var isCut = file.Length - currentAt <= LargestFrame(format);
        var missing = format.Total - heard;
        if (missing > 0 && !isCut)
        {
            Lose(heard, format.Total);
            heard = format.Total;
        }

        return new AudioInspection
        {
            Declared = declared,
            Held = AudioInspection.Time(heard, format.Rate),
            Incomplete = missing > 0 && isCut,
            Damaged = damaged,
        };
    }

    /// <summary>No frame is larger than its samples stored raw: eight channels of 32 bits, and a header.</summary>
    private static long LargestFrame(Format format) => (Math.Max(4096L, format.BlockSize) * 32) + 64;

    private static Frame? TryFrame(MediaBytes file, long at, Format format)
    {
        // Sixteen bytes is the longest header; the last frame of a file may leave fewer.
        var header = file.Read(at, (int)Math.Min(16, file.Length - at));
        if (header.Length < 6 || (header[1] & 0xFE) != 0xF8 || (header[3] & 1) != 0)
        {
            return null;
        }

        var sizeCode = header[2] >> 4;
        var rateCode = header[2] & 0xF;
        if (sizeCode == 0 || rateCode == 15 || header[3] >> 4 > 10)
        {
            return null;
        }

        // The frame or sample number, in the extended UTF-8 the format borrows.
        var lead = header[4];
        var extra = lead < 0x80 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)(byte)~lead) - 24 - 1;
        var tail = (sizeCode is 6 ? 1 : sizeCode is 7 ? 2 : 0) + (rateCode is 12 ? 1 : rateCode is 13 or 14 ? 2 : 0);
        var length = 5 + extra + tail;
        if (extra is < 0 or > 6 || (lead >= 0x80 && extra == 0) || header.Length <= length)
        {
            return null;
        }

        long number = extra == 0 ? lead : lead & (0x3F >> extra);
        for (var i = 0; i < extra; i++)
        {
            if ((header[5 + i] & 0xC0) != 0x80)
            {
                return null;
            }

            number = (number << 6) | (header[5 + i] & 0x3FL);
        }

        byte crc = 0;
        foreach (var value in header[..length])
        {
            crc = Crc8[crc ^ value];
        }

        if (crc != header[length])
        {
            return null;
        }

        var size = sizeCode switch
        {
            1 => 192,
            <= 5 => 576 << (sizeCode - 2),
            6 => header[5 + extra] + 1,
            7 => BinaryPrimitives.ReadUInt16BigEndian(header[(5 + extra)..]) + 1,
            _ => 256 << (sizeCode - 8),
        };

        // A fixed-size stream numbers its frames, a variable one its samples.
        var first = (header[1] & 1) == 1 ? number : number * format.BlockSize;
        return format.Total > 0 && first >= format.Total ? null : new Frame(first, first + size);
    }

    private static ushort Checksum(ushort crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
        {
            crc = (ushort)((crc << 8) ^ Crc16[(crc >> 8) ^ value]);
        }

        return crc;
    }

    private static ushort[] BuildCrc16()
    {
        var table = new ushort[256];
        for (var i = 0; i < table.Length; i++)
        {
            var crc = i << 8;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ ((crc & 0x8000) != 0 ? 0x8005 : 0);
            }

            table[i] = (ushort)crc;
        }

        return table;
    }

    private static byte[] BuildCrc8()
    {
        var table = new byte[256];
        for (var i = 0; i < table.Length; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ ((crc & 0x80) != 0 ? 0x07 : 0);
            }

            table[i] = (byte)crc;
        }

        return table;
    }

    private readonly record struct Format(int BlockSize, int Rate, long Total);

    /// <summary>A frame by the samples it covers.</summary>
    private readonly record struct Frame(long First, long End);
}
