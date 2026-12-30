using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>Windows Media (wma, asf, wmv): a header, then packets of one fixed size.</summary>
internal static class AsfInspector
{
    private const int LargestHeader = 16 * 1024 * 1024;

    private static ReadOnlySpan<byte> FileProperties => [0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65];

    private static ReadOnlySpan<byte> AudioMedia => [0x40, 0x9E, 0x69, 0xF8, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B];

    private static ReadOnlySpan<byte> VideoMedia => [0xC0, 0xEF, 0x19, 0xBC, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B];

    private static ReadOnlySpan<byte> Data => [0x36, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];

    public static AudioInspection? Inspect(MediaBytes file, bool scanContent, CancellationToken ct)
    {
        var size = file.Read(16, 8) is { Length: 8 } length ? BinaryPrimitives.ReadInt64LittleEndian(length) : 0;
        if (size > file.Length)
        {
            return new AudioInspection { Unreadable = true, Incomplete = true };
        }

        var header = size is > 30 and <= LargestHeader ? file.ReadTable(0, size) : null;
        var at = header.AsSpan().IndexOf(FileProperties);
        if (header is null || at < 0 || at + 100 > header.Length)
        {
            return new AudioInspection { Unreadable = true };
        }

        if (header.AsSpan().IndexOf(AudioMedia) < 0)
        {
            return new AudioInspection { HasAudio = false };
        }

        var properties = header.AsSpan(at);
        var total = BinaryPrimitives.ReadInt64LittleEndian(properties[56..]);
        var played = BinaryPrimitives.ReadInt64LittleEndian(properties[64..]) / (double)TimeSpan.TicksPerSecond;
        var preroll = BinaryPrimitives.ReadInt64LittleEndian(properties[80..]) / 1000d;
        var isBroadcast = (properties[88] & 1) != 0;
        long packet = BinaryPrimitives.ReadUInt32LittleEndian(properties[92..]);
        var isFixed = packet == BinaryPrimitives.ReadUInt32LittleEndian(properties[96..]);
        var declared = AudioInspection.Time(played - preroll, 1);

        // A broadcast is written before its length is known, and says so.
        if (isBroadcast || !isFixed || packet < 16 || total <= 0 || declared <= TimeSpan.Zero)
        {
            return null;
        }

        if (!file.Read(size, 16).SequenceEqual(Data))
        {
            return new AudioInspection { Declared = declared, Unreadable = true, Incomplete = file.Length < size + 50 };
        }

        var first = size + 50;
        var present = Math.Min(total, (file.Length - first) / packet);
        var runs = new DamageRuns();
        if (scanContent && file.Read(first, 1) is [var opening])
        {
            for (var i = 0L; i < present; i++)
            {
                ct.ThrowIfCancellationRequested();
                var start = file.Read(first + (i * packet), 16);

                // Every packet opens with the same flags. The parity packets of old streaming files
                // do not, but those come one at a time.
                runs.Add(
                    declared * (i / (double)total),
                    declared / total,
                    !start.ContainsAnyExcept((byte)0) ? UnitState.Blank : start[0] != opening ? UnitState.Broken : UnitState.Sound);
            }
        }

        // ASF's play duration and packet count cover every stream. In WMV the picture may
        // continue after the last audio packet, so neither figure gives an audio duration.
        var hasVideo = header.AsSpan().IndexOf(VideoMedia) >= 0;
        return new AudioInspection
        {
            Declared = hasVideo ? null : declared,
            Held = hasVideo ? null : declared * (present / (double)total),
            Incomplete = present < total,
            Damaged = runs.Finish(),
        };
    }
}
