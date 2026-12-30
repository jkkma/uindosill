using System.Buffers.Binary;
using System.Text;

namespace Parakeet.Audio.Tests;

/// <summary>
/// Compressed files built byte by byte: real structure around units that only look like audio.
/// </summary>
/// <remarks>
/// Nothing here decodes. What is under test reads the structure, and building it is what lets a
/// test say exactly which bytes went missing, on every platform and without a binary in the tree.
/// </remarks>
internal static class MediaFixtures
{
    public const int UnitSamples = 1024;
    public const int Rate = 44_100;

    public static TimeSpan Units(double count) => TimeSpan.FromSeconds(count * UnitSamples / Rate);

    // ── Damage ───────────────────────────────────────────────────────────────────────────────

    public static byte[] Cut(byte[] file, double share) => file[..(int)(file.Length * share)];

    public static byte[] Blank(byte[] file, double from, int count) => Overwrite(file, from, new byte[count]);

    public static byte[] Scramble(byte[] file, double from, int count)
    {
        var noise = new byte[count];
        new Random(20).NextBytes(noise);
        return Overwrite(file, from, noise);
    }

    public static byte[] Remove(byte[] file, double from, int count)
    {
        var at = (int)(file.Length * from);
        return [.. file[..at], .. file[(at + count)..]];
    }

    private static byte[] Overwrite(byte[] file, double from, byte[] with)
    {
        var copy = (byte[])file.Clone();
        with.CopyTo(copy, (int)(file.Length * from));
        return copy;
    }

    // ── AAC ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>A unit as encoders write one: a channel pair first, an end tag last, any bits as padding.</summary>
    public static byte[] AacUnit(Random random, int first = 0x21)
    {
        var unit = new byte[random.Next(150, 260)];
        random.NextBytes(unit);
        unit[0] = (byte)first;
        var padding = random.Next(8);
        var last = (0b111 << padding) | random.Next(1 << padding);
        unit[^1] = (byte)last;
        unit[^2] = (byte)((unit[^2] & ~0b11) | (last >> 8));
        return unit;
    }

    public static List<byte[]> AacUnits(int count, int seed = 7)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(_ => AacUnit(random)).ToList();
    }

    public static byte[] Adts(IEnumerable<byte[]> units)
    {
        var file = new MemoryStream();
        foreach (var unit in units)
        {
            var length = unit.Length + 7;
            file.Write([0xFF, 0xF1, 0x50, (byte)(0x80 | (length >> 11)), (byte)(length >> 3), (byte)(((length & 7) << 5) | 0x1F), 0xFC]);
            file.Write(unit);
        }

        return file.ToArray();
    }

    // ── MP4 ──────────────────────────────────────────────────────────────────────────────────

    public sealed record Mp4Track
    {
        public IReadOnlyList<byte[]> Units { get; init; } = [];

        public string Handler { get; init; } = "soun";

        public string Codec { get; init; } = "mp4a";

        /// <summary>What an edit list plays, in milliseconds, or null for no edit list.</summary>
        public uint? Edit { get; init; }

        public bool IsReference { get; init; }

        /// <summary>One size for every sample, as raw PCM is listed.</summary>
        public (int Size, int Count)? Uniform { get; init; }
    }

    public static byte[] Mp4(IReadOnlyList<byte[]> units, bool indexFirst = true) => Mp4(indexFirst, new Mp4Track { Units = units });

    /// <summary>A movie whose tracks follow one another in the media, ten units to a chunk.</summary>
    public static byte[] Mp4(bool indexFirst, params Mp4Track[] tracks)
    {
        var type = Box("ftyp", "M4A \0\0\0\0M4A "u8.ToArray());
        var media = Box("mdat", [.. tracks.SelectMany(t => t.Uniform is { } u ? new byte[u.Size * u.Count] : t.Units.SelectMany(b => b))]);

        // The index holds offsets that depend on its own size, which does not depend on them.
        byte[] Movie(int start)
        {
            var at = start;
            var boxes = new List<byte[]> { Full("mvhd", U32(0), U32(0), U32(1000), U32(0), new byte[80]) };
            for (var i = 0; i < tracks.Length; i++)
            {
                boxes.Add(Track(tracks[i], i + 1, ref at));
            }

            return Box("moov", [.. boxes]);
        }

        var start = type.Length + 8 + (indexFirst ? Movie(0).Length : 0);
        return indexFirst ? [.. type, .. Movie(start), .. media] : [.. type, .. media, .. Movie(start)];
    }

    private static byte[] Track(Mp4Track track, int id, ref int at)
    {
        const int PerChunk = 10;
        var offsets = new List<byte[]>();
        var count = track.Uniform?.Count ?? track.Units.Count;
        for (var i = 0; i < count; i += track.Uniform is null ? PerChunk : count)
        {
            offsets.Add(U32((uint)at));
            at += track.Uniform is { } all ? all.Size * all.Count : track.Units.Skip(i).Take(PerChunk).Sum(u => u.Length);
        }

        var sizes = track.Uniform is { } same
            ? Full("stsz", U32((uint)same.Size), U32((uint)same.Count))
            : Full("stsz", [U32(0), U32((uint)count), .. track.Units.Select(u => U32((uint)u.Length))]);
        var duration = track.Uniform is null ? (uint)UnitSamples : 1;
        var samples = Box("stbl",
            Full("stsd", U32(1), SampleEntry(track.Codec)),
            Full("stts", U32(1), U32((uint)count), U32(duration)),
            Full("stsc", U32(1), U32(1), U32(track.Uniform is null ? PerChunk : (uint)count), U32(1)),
            sizes,
            Full("stco", [U32((uint)offsets.Count), .. offsets]));
        var reference = Full(track.IsReference ? 0u : 1u, "url ");
        return Box("trak",
            Full("tkhd", U32(0), U32(0), U32((uint)id), new byte[68]),
            track.Edit is { } edit ? Box("edts", Full("elst", U32(1), U32(edit), U32(0), U32(0x10000))) : [],
            Box("mdia",
                Full("mdhd", U32(0), U32(0), U32(Rate), U32(0), U32(0)),
                Full("hdlr", U32(0), Encoding.ASCII.GetBytes(track.Handler), new byte[13]),
                Box("minf", Box("dinf", Full("dref", U32(1), reference)), samples)));
    }

    private static byte[] SampleEntry(string codec)
    {
        // Decoder configuration for AAC-LC, 44.1 kHz, stereo.
        byte[] descriptor = [0x03, 0x19, 0, 0, 0, 0x04, 0x11, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0x02, 0x12, 0x10, 0x06, 0x01, 0x02];
        return Box(codec, new byte[28], codec == "mp4a" ? Full("esds", descriptor) : []);
    }

    /// <summary>A fragmented movie, <paramref name="perFragment"/> units at a time.</summary>
    /// <returns>The file, and where each fragment starts.</returns>
    public static (byte[] File, List<int> Fragments) FragmentedMp4(IReadOnlyList<byte[]> units, int perFragment, bool withIndex)
    {
        var fragments = new List<byte[]>();
        for (var i = 0; i < units.Count; i += perFragment)
        {
            var part = units.Skip(i).Take(perFragment).ToList();
            byte[] Header(int offset) => Box("moof",
                Full("mfhd", U32((uint)(fragments.Count + 1))),
                Box("traf",
                    Full(0x20008, "tfhd", U32(1), U32(UnitSamples)),
                    Full("tfdt", U32((uint)(i * UnitSamples))),
                    Full(0x201, "trun", [U32((uint)part.Count), U32((uint)offset), .. part.Select(u => U32((uint)u.Length))])));
            fragments.Add([.. Header(Header(0).Length + 8), .. Box("mdat", [.. part.SelectMany(u => u)])]);
        }

        var index = withIndex
            ? Full("sidx", [U32(1), U32(Rate), U32(0), U32(0), U32((uint)fragments.Count), .. fragments.SelectMany((f, i) => new[]
            {
                U32((uint)f.Length), U32((uint)(Math.Min(perFragment, units.Count - (i * perFragment)) * UnitSamples)), U32(0x90000000),
            })])
            : [];
        var at = 0;
        byte[] opening =
        [
            .. Box("ftyp", "iso5\0\0\0\0iso5"u8.ToArray()),
            .. Box("moov",
                Full("mvhd", U32(0), U32(0), U32(1000), U32(0), new byte[80]),
                Track(new Mp4Track(), 1, ref at),
                Box("mvex", Full("trex", U32(1), U32(1), U32(UnitSamples), U32(0), U32(0)))),
            .. index,
        ];
        var starts = new List<int>();
        var file = new MemoryStream();
        file.Write(opening);
        foreach (var fragment in fragments)
        {
            starts.Add((int)file.Length);
            file.Write(fragment);
        }

        return (file.ToArray(), starts);
    }

    private static byte[] Box(string type, params byte[][] contents) =>
        [.. U32((uint)(8 + contents.Sum(c => c.Length))), .. Encoding.ASCII.GetBytes(type), .. contents.SelectMany(c => c)];

    private static byte[] Full(string type, params byte[][] contents) => Full(0, type, contents);

    private static byte[] Full(uint flags, string type, params byte[][] contents) => Box(type, [U32(flags), .. contents]);

    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    // ── MP3 ──────────────────────────────────────────────────────────────────────────────────

    public const int Mp3Samples = 1152;

    public static TimeSpan Mp3Frames(double count) => TimeSpan.FromSeconds(count * Mp3Samples / Rate);

    /// <summary>MPEG-1 layer III at 44.1 kHz, 128 kbit/s unless <paramref name="bitrateCode"/> says otherwise.</summary>
    /// <param name="frames">Frames of audio.</param>
    /// <param name="withLength">Whether an Info frame counts them.</param>
    /// <param name="bitrateCode">The four-bit code for each frame's bitrate.</param>
    public static byte[] Mp3(int frames, bool withLength, Func<int, int>? bitrateCode = null)
    {
        int[] kilobits = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        var random = new Random(3);
        var body = new MemoryStream();
        for (var i = 0; i < frames; i++)
        {
            var code = bitrateCode?.Invoke(i) ?? 9;
            var frame = new byte[144 * kilobits[code] * 1000 / Rate];
            random.NextBytes(frame);
            new byte[] { 0xFF, 0xFB, (byte)(code << 4), 0x00 }.CopyTo(frame, 0);
            body.Write(frame);
        }

        if (!withLength)
        {
            return body.ToArray();
        }

        var info = new byte[417];
        new byte[] { 0xFF, 0xFB, 0x90, 0x00 }.CopyTo(info, 0);
        "Info"u8.CopyTo(info.AsSpan(36));
        U32(3).CopyTo(info, 40);
        U32((uint)frames).CopyTo(info, 44);
        U32((uint)(body.Length + info.Length)).CopyTo(info, 48);
        return [.. info, .. body.ToArray()];
    }

    public static byte[] Id3v2(int size) => [.. "ID3"u8, 4, 0, 0, 0, (byte)(size >> 14), (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F), .. new byte[size]];

    public static byte[] Id3v1() => [.. "TAG"u8, .. new byte[125]];

    public static byte[] Ape(int size) =>
    [
        .. "APETAGEX"u8, .. LE32(2000), .. LE32((uint)(size + 32)), .. LE32(1), 0, 0, 0, 0xA0, .. new byte[8 + size],
        .. "APETAGEX"u8, .. LE32(2000), .. LE32((uint)(size + 32)), .. LE32(1), 0, 0, 0, 0x80, .. new byte[8],
    ];

    // ── Windows Media ────────────────────────────────────────────────────────────────────────

    public const int AsfPacket = 1000;

    public static byte[] Asf(int packets, TimeSpan duration, bool isBroadcast = false, bool withAudio = true, bool withVideo = false)
    {
        byte[] Object(string guid, params byte[][] contents) =>
            [.. new Guid(guid).ToByteArray(), .. LE64(24 + contents.Sum(c => c.Length)), .. contents.SelectMany(c => c)];

        var size = LE32(AsfPacket);
        var properties = Object("8CABDCA1-A947-11CF-8EE4-00C00C205365",
            new byte[16], LE64(0), LE64(0), LE64(packets), LE64((duration + TimeSpan.FromSeconds(3)).Ticks), LE64(duration.Ticks), LE64(3000),
            LE32(isBroadcast ? 1u : 2u), size, size, LE32(128_000));
        byte[] StreamProperties(string type) =>
            Object("B7DC0791-A9B7-11CF-8EE6-00C00C205365", new Guid(type).ToByteArray(), new byte[38]);
        var audio = withAudio ? StreamProperties("F8699E40-5B4D-11CF-A8FD-00805F5C442B") : [];
        var video = withVideo || !withAudio ? StreamProperties("BC19EFC0-5B4D-11CF-A8FD-00805F5C442B") : [];
        var header = Object("75B22630-668E-11CF-A6D9-00AA0062CE6C", LE32(withAudio && withVideo ? 3u : 2u), [1, 2], properties, audio, video);
        var random = new Random(9);
        var data = Enumerable.Range(0, packets).Select(_ =>
        {
            var packet = new byte[AsfPacket];
            random.NextBytes(packet);
            new byte[] { 0x82, 0, 0, 0x09, 0x5D }.CopyTo(packet, 0);
            return packet;
        });
        return [.. header, .. Object("75B22636-668E-11CF-A6D9-00AA0062CE6C", [new byte[16], LE64(packets), [1, 1], .. data])];
    }

    private static byte[] LE32(uint value) => BitConverter.GetBytes(value);

    private static byte[] LE64(long value) => BitConverter.GetBytes(value);

    // ── FLAC ─────────────────────────────────────────────────────────────────────────────────

    public const int FlacBlock = 4096;

    public static TimeSpan FlacFrames(double count) => TimeSpan.FromSeconds(count * FlacBlock / Rate);

    public static byte[] Flac(int frames, bool withLength = true)
    {
        var total = withLength ? (ulong)frames * FlacBlock : 0;
        var packed = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(packed, ((ulong)Rate << 44) | (1UL << 41) | (15UL << 36) | total);
        var file = new MemoryStream();
        file.Write([.. "fLaC"u8, 0x80, 0, 0, 34, 0x10, 0, 0x10, 0, 0, 0, 0, 0, 0, 0, .. packed, .. new byte[16]]);

        var random = new Random(4);
        for (var i = 0; i < frames; i++)
        {
            byte[] number = i < 0x80 ? [(byte)i] : [(byte)(0xC0 | (i >> 6)), (byte)(0x80 | (i & 0x3F))];
            byte[] header = [0xFF, 0xF8, 0xC9, 0x18, .. number];
            var body = new byte[random.Next(690, 710)];
            random.NextBytes(body);
            byte[] frame = [.. header, (byte)Crc(header, 8, 0x07), .. body];
            var check = Crc(frame, 16, 0x8005);
            file.Write([.. frame, (byte)(check >> 8), (byte)check]);
        }

        return file.ToArray();
    }

    private static int Crc(byte[] bytes, int width, int polynomial)
    {
        var crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value << (width - 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ (((crc >> (width - 1)) & 1) * polynomial);
            }

            crc &= (1 << width) - 1;
        }

        return crc;
    }

    // ── Matroska ─────────────────────────────────────────────────────────────────────────────

    /// <summary>AAC in Matroska, a tenth of a second to a block and ten blocks to a cluster.</summary>
    /// <returns>The file, and where the index after the clusters starts.</returns>
    public static (byte[] File, int Cues) Matroska(int blocks, bool isLive = false, int pauseMilliseconds = 0)
    {
        var random = new Random(8);
        var body = new List<byte[]>
        {
            Element("1549A966", Element("2AD7B1", [0x0F, 0x42, 0x40]), isLive ? [] : Element("4489", BigEndian(BitConverter.DoubleToInt64Bits((blocks * 100d) + pauseMilliseconds)))),
            Element("1654AE6B", Element("AE", Element("D7", [1]), Element("83", [2]), Element("86", "A_AAC"u8.ToArray()))),
        };
        for (var i = 0; i < blocks; i += 10)
        {
            var start = (i * 100L) + (i >= blocks / 2 ? pauseMilliseconds : 0);
            var children = new List<byte[]> { Element("BF", new byte[4]), Element("E7", BigEndian(start)) };
            for (var j = 0; j < Math.Min(10, blocks - i); j++)
            {
                children.Add(Element("A3", [0x81, (byte)((j * 100) >> 8), (byte)(j * 100), 0x80, .. AacUnit(random)]));
            }

            body.Add(isLive
                ? [.. Convert.FromHexString("1F43B675"), 0x01, .. Enumerable.Repeat((byte)0xFF, 7), .. children.SelectMany(c => c)]
                : Element("1F43B675", [.. children]));
        }

        byte[] opening = [.. Element("1A45DFA3", Element("4282", "matroska"u8.ToArray())), .. Convert.FromHexString("18538067")];
        var cues = Element("1C53BB6B", new byte[400]);
        var clusters = body.Sum(b => b.Length);
        byte[] size = isLive ? [0x01, .. Enumerable.Repeat((byte)0xFF, 7)] : [0x01, .. BigEndian(clusters + cues.Length)[1..]];
        return ([.. opening, .. size, .. body.SelectMany(b => b), .. isLive ? [] : cues], opening.Length + size.Length + clusters);
    }

    private static byte[] Element(string id, params byte[][] contents)
    {
        var size = contents.Sum(c => c.Length);
        return [.. Convert.FromHexString(id), (byte)(0x40 | (size >> 8)), (byte)size, .. contents.SelectMany(c => c)];
    }

    private static byte[] BigEndian(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }
}
