using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>ISO base media (mp4, m4a, mov), whole or fragmented.</summary>
/// <remarks>
/// The sample tables give the offset, size and duration of every encoded unit, so what a cut-off
/// file is missing is known to the frame. A recording whose tables are at the end loses them with
/// the cut and does not open at all; one with them at the front opens, reports its full length and
/// decodes to a clean end of stream wherever the bytes run out.
/// </remarks>
internal static class Mp4Inspector
{
    /// <summary>Units examined before giving up: days of audio, and a bound on a hostile table.</summary>
    private const long MostUnits = 50_000_000;

    public static AudioInspection? Inspect(MediaBytes file, bool scanContent, TimeSpan? decoded, CancellationToken ct)
    {
        List<Track>? tracks = null;
        var isCut = false;
        var isCutInHeader = false;
        var fragmented = false;
        var lostSync = false;
        double indexed = 0;
        long indexedEnd = 0;

        for (long at = 0; at + 8 <= file.Length;)
        {
            ct.ThrowIfCancellationRequested();
            if (Box.At(file, at, file.Length) is not { HasPlainType: true } box)
            {
                // Bytes that are not a box. After a complete movie that is trailing junk; between
                // fragments it is a hole, and the audio resumes at the next one.
                var next = fragmented && tracks is not null ? NextFragment(file, at + 1, ct) : -1;
                lostSync |= fragmented;
                if (next < 0)
                {
                    break;
                }

                at = next;
                tracks!.ForEach(track => track.Resuming = true);
                continue;
            }

            // A media box may declare "to the end of the file", which no cut can contradict.
            isCut = box.IsCut || box.RunsToEnd;
            switch (box.Type)
            {
                case "moov" when tracks is null:
                    if (box.IsCut || ReadMovie(file, box) is not { } movie)
                    {
                        return new AudioInspection { Unreadable = true, Incomplete = box.IsCut };
                    }

                    if (movie.Count == 0)
                    {
                        return new AudioInspection { HasAudio = false };
                    }

                    tracks = movie;
                    foreach (var track in tracks)
                    {
                        if (!ReadSamples(file, track, scanContent, ct))
                        {
                            return new AudioInspection { Unreadable = true };
                        }
                    }

                    break;

                case "moof" when tracks is not null:
                    fragmented = true;
                    isCutInHeader = box.IsCut;
                    ReadFragment(file, box, tracks, scanContent, ct);
                    break;

                case "sidx":
                    isCutInHeader |= box.IsCut;
                    ReadSegmentIndex(file, box, ref indexed, ref indexedEnd);
                    break;
            }

            at = box.End;
        }

        if (tracks is null)
        {
            return new AudioInspection { Unreadable = true, Incomplete = isCut };
        }

        var chosen = decoded is { } length
            ? tracks.MinBy(track => Math.Abs((track.Held - length).Ticks))!
            : tracks.MaxBy(track => track.Total)!;
        if (!chosen.SelfContained)
        {
            return null;
        }

        return fragmented
            ? chosen.SummariseFragments(isCut || indexedEnd > file.Length, isCutInHeader, lostSync, AudioInspection.Time(indexed, 1))
            : chosen.Summarise(isCut);
    }

    private static long NextFragment(MediaBytes file, long from, CancellationToken ct)
    {
        for (var at = from; (at = file.IndexOf("moof"u8, at, ct)) >= 0; at++)
        {
            if (at - 4 >= from && file.Read(at + 8, 4).SequenceEqual("mfhd"u8))
            {
                return at - 4;
            }
        }

        return -1;
    }

    private static List<Track>? ReadMovie(MediaBytes file, Box movie)
    {
        var tracks = new List<Track>();
        var any = false;
        long scale = 0;
        foreach (var box in movie.Children(file))
        {
            switch (box.Type)
            {
                case "mvhd":
                    scale = file.UInt32(box.Start + (file.Read(box.Start, 1) is [1] ? 20 : 12));
                    break;

                case "trak":
                    any = true;
                    if (ReadTrack(file, box, scale) is { } track)
                    {
                        tracks.Add(track);
                    }

                    break;
            }
        }

        foreach (var defaults in movie.Child(file, "mvex")?.Children(file) ?? [])
        {
            if (defaults.Type == "trex" && tracks.Find(t => t.Id == file.UInt32(defaults.Start + 4)) is { } track)
            {
                track.DefaultDuration = file.UInt32(defaults.Start + 12);
                track.DefaultSize = file.UInt32(defaults.Start + 16);
            }
        }

        return any ? tracks : null;
    }

    private static Track? ReadTrack(MediaBytes file, Box trak, long movieScale)
    {
        if (trak.Child(file, "mdia") is not { } media
            || media.Child(file, "hdlr") is not { } handler
            || !file.Read(handler.Start + 8, 4).SequenceEqual("soun"u8)
            || media.Child(file, "mdhd") is not { } header
            || media.Child(file, "minf") is not { } information
            || information.Child(file, "stbl") is not { } samples)
        {
            return null;
        }

        var rule = samples.Child(file, "stsd") is { } descriptions ? RuleFor(file, descriptions) : UnitRule.None;
        var track = new Track(file, rule)
        {
            Id = trak.Child(file, "tkhd") is { } id ? file.UInt32(id.Start + (file.Read(id.Start, 1) is [1] ? 20 : 12)) : 0,
            Scale = file.UInt32(header.Start + (file.Read(header.Start, 1) is [1] ? 20 : 12)),
            Samples = samples,

            // A QuickTime reference movie's offsets point into another file.
            SelfContained = information.Child(file, "dinf")?.Child(file, "dref") is not { } references
                || (file.UInt32(references.Start + 16) & 1) == 1,
        };

        if (movieScale > 0 && trak.Child(file, "edts")?.Child(file, "elst") is { } edits
            && file.ReadTable(edits.Start, edits.End - edits.Start) is { Length: >= 8 } list)
        {
            var wide = list[0] == 1;
            var entry = wide ? 20 : 12;
            double presented = 0;
            for (var at = 8; at + entry <= list.Length; at += entry)
            {
                var length = wide ? BinaryPrimitives.ReadUInt64BigEndian(list.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(list.AsSpan(at));
                var isGap = wide
                    ? BinaryPrimitives.ReadInt64BigEndian(list.AsSpan(at + 8)) < 0
                    : BinaryPrimitives.ReadInt32BigEndian(list.AsSpan(at + 4)) < 0;
                presented += isGap ? 0 : length;
            }

            track.Presented = AudioInspection.Time(presented, movieScale);
        }

        return track;
    }

    private static UnitRule RuleFor(MediaBytes file, Box descriptions)
    {
        var codec = AudioFormatSniffer.FourCc(file.Read(descriptions.Start + 12, 4));
        switch (codec)
        {
            case "alac":
                return UnitRule.Elements;
            case "ac-3" or "ec-3":
                return UnitRule.Ac3Sync;
            case ".mp3":
                return UnitRule.MpegSync;
            case "fLaC" or "Opus":
                return UnitRule.NotBlank;
            case "mp4a":
                break;
            default:
                return UnitRule.None;
        }

        // The codec inside mp4a is named by the elementary stream descriptor, which QuickTime
        // files nest a level deeper than ISO ones: found by its name rather than by its depth.
        var entry = file.ReadTable(descriptions.Start, Math.Min(descriptions.End - descriptions.Start, 4096));
        var at = entry.AsSpan().IndexOf("esds"u8);
        if (entry is null || at < 0 || at + 8 > entry.Length)
        {
            return UnitRule.NotBlank;
        }

        var descriptor = entry.AsSpan(at + 8);
        var config = Descriptor(descriptor, 0x03, 3);
        config = config.IsEmpty ? Descriptor(descriptor, 0x04, 0) : Descriptor(config, 0x04, 0);
        if (config.Length < 13)
        {
            return UnitRule.NotBlank;
        }

        switch (config[0])
        {
            case 0x69 or 0x6B:
                return UnitRule.MpegSync;
            case 0x66 or 0x67 or 0x68:
                return UnitRule.Elements;
            case 0x40:
                // Main, LC, SSR, LTP, and LC with spectral band replication or parametric stereo.
                // The low-delay and unified profiles do not write an end tag.
                var specific = Descriptor(config[13..], 0x05, 0);
                return !specific.IsEmpty && (specific[0] >> 3) is >= 1 and <= 5 or 29 ? UnitRule.Elements : UnitRule.NotBlank;
            default:
                return UnitRule.NotBlank;
        }
    }

    /// <summary>The body of an MPEG-4 descriptor, less <paramref name="skip"/> leading bytes, or empty.</summary>
    private static ReadOnlySpan<byte> Descriptor(ReadOnlySpan<byte> bytes, byte tag, int skip)
    {
        if (bytes.IsEmpty || bytes[0] != tag)
        {
            return default;
        }

        var at = 1;
        var length = 0;
        while (at < bytes.Length && at <= 4)
        {
            var next = bytes[at++];
            length = (length << 7) | (next & 0x7F);
            if ((next & 0x80) == 0)
            {
                break;
            }
        }

        at += skip;
        length -= skip;
        return length > 0 && at < bytes.Length ? bytes.Slice(at, Math.Min(length, bytes.Length - at)) : default;
    }

    private static bool ReadSamples(MediaBytes file, Track track, bool scanContent, CancellationToken ct)
    {
        byte[]? Table(string type) =>
            track.Samples.Child(file, type) is { } box ? file.ReadTable(box.Start, box.End - box.Start) : null;

        var durations = Table("stts");
        var runs = Table("stsc");
        var sizes = Table("stsz");
        var compact = sizes is null ? Table("stz2") : null;
        var offsets = Table("stco");
        var wide = offsets is null;
        offsets ??= Table("co64");

        if (durations is not { Length: >= 8 } || runs is not { Length: >= 8 } || (sizes ?? compact) is not { Length: >= 12 } lengths
            || offsets is not { Length: >= 8 })
        {
            return false;
        }

        long total = U32(lengths, 8);
        long uniform = compact is null ? U32(lengths, 4) : 0;
        var bits = compact is null ? 32 : compact[7];
        long chunks = U32(offsets, 4);
        long runCount = U32(runs, 4);
        if (chunks > (offsets.Length - 8) / (wide ? 8 : 4) || runCount > (runs.Length - 8) / 12
            || bits is not (4 or 8 or 16 or 32)
            || (uniform == 0 && total > (lengths.Length - 12) * 8L / bits))
        {
            return false;
        }

        var clock = new SampleClock(durations);
        long sample = 0;
        var run = 0;
        for (var chunk = 0; chunk < chunks && sample < total; chunk++)
        {
            ct.ThrowIfCancellationRequested();
            while (run + 1 < runCount && U32(runs, 8 + ((run + 1) * 12)) <= chunk + 1)
            {
                run++;
            }

            var offset = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(offsets.AsSpan(8 + (chunk * 8))) : U32(offsets, 8 + (chunk * 4));
            var count = Math.Min(runCount == 0 ? 0 : U32(runs, 8 + (run * 12) + 4), total - sample);

            if (uniform > 0)
            {
                track.AddUniform(offset, uniform, count, clock, scanContent);
                sample += count;
                continue;
            }

            for (var i = 0L; i < count; i++, sample++)
            {
                long size = bits switch
                {
                    32 => U32(lengths, 12 + ((int)sample * 4)),
                    16 => BinaryPrimitives.ReadUInt16BigEndian(lengths.AsSpan(12 + ((int)sample * 2))),
                    8 => lengths[12 + (int)sample],
                    _ => (lengths[12 + (int)(sample / 2)] >> (sample % 2 == 0 ? 4 : 0)) & 0xF,
                };
                track.Add(offset, size, clock.Next(), scanContent);
                offset += size;
            }
        }

        return true;
    }

    private static void ReadFragment(MediaBytes file, Box fragment, List<Track> tracks, bool scanContent, CancellationToken ct)
    {
        // Without either flag, a track's data starts where the previous track's ended.
        var implicitBase = fragment.Offset;
        foreach (var traf in fragment.Children(file))
        {
            if (traf.Type != "traf" || traf.Child(file, "tfhd") is not { } header)
            {
                continue;
            }

            var flags = file.UInt32(header.Start) & 0xFFFFFF;
            var track = tracks.Find(t => t.Id == file.UInt32(header.Start + 4));
            var at = header.Start + 8;
            long start = (flags & 0x20000) != 0 ? fragment.Offset : implicitBase;
            if ((flags & 0x1) != 0)
            {
                start = (long)file.UInt64(at);
                at += 8;
            }

            at += (flags & 0x2) != 0 ? 4 : 0;
            long duration = track?.DefaultDuration ?? 0;
            long size = track?.DefaultSize ?? 0;
            if ((flags & 0x8) != 0)
            {
                duration = file.UInt32(at);
                at += 4;
            }

            if ((flags & 0x10) != 0)
            {
                size = file.UInt32(at);
            }

            if (track is { Resuming: true } && traf.Child(file, "tfdt") is { } decodeTime)
            {
                track.Resume(file.Read(decodeTime.Start, 1) is [1] ? (long)file.UInt64(decodeTime.Start + 4) : file.UInt32(decodeTime.Start + 4));
            }

            var offset = start;
            foreach (var run in traf.Children(file))
            {
                if (run.Type != "trun")
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                flags = file.UInt32(run.Start) & 0xFFFFFF;
                long count = file.UInt32(run.Start + 4);
                at = run.Start + 8;
                if ((flags & 0x1) != 0)
                {
                    offset = start + (int)file.UInt32(at);
                    at += 4;
                }

                at += (flags & 0x4) != 0 ? 4 : 0;
                if (at > run.End)
                {
                    continue;
                }

                var hasDuration = (flags & 0x100) != 0;
                var hasSize = (flags & 0x200) != 0;
                var entry = 4 * ((hasDuration ? 1 : 0) + (hasSize ? 1 : 0) + ((flags & 0x400) != 0 ? 1 : 0) + ((flags & 0x800) != 0 ? 1 : 0));
                if (entry > 0)
                {
                    count = Math.Min(count, (run.End - at) / entry);
                }

                if (!hasSize && !hasDuration)
                {
                    track?.AddUniform(offset, size, count, new SampleClock(duration), scanContent);
                    offset += size * count;
                    continue;
                }

                for (var i = 0L; i < count; i++, at += entry)
                {
                    var length = hasSize ? file.UInt32(at + (hasDuration ? 4 : 0)) : size;
                    track?.Add(offset, length, hasDuration ? file.UInt32(at) : duration, scanContent);
                    offset += length;
                }
            }

            implicitBase = offset;
        }
    }

    /// <summary>A segment index says how long, in time and bytes, the fragments after it should be.</summary>
    private static void ReadSegmentIndex(MediaBytes file, Box box, ref double seconds, ref long end)
    {
        if (box.IsCut || file.ReadTable(box.Start, box.End - box.Start) is not { Length: >= 24 } index
            || index[0] > 1 || (index[0] == 1 && index.Length < 32))
        {
            return;
        }

        long scale = U32(index, 8);
        var wide = index[0] == 1;
        var at = wide ? 28 : 20;
        var last = box.End + (wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(index.AsSpan(20)) : U32(index, 16));
        for (at += 4; scale > 0 && at + 12 <= index.Length; at += 12)
        {
            var reference = U32(index, at);
            last += reference & 0x7FFFFFFF;

            // The top bit marks a reference to a further index, whose own entries carry the time.
            seconds += (reference >> 31) == 0 ? U32(index, at + 4) / (double)scale : 0;
        }

        end = Math.Max(end, last);
    }

    private static uint U32(byte[] table, int at) => BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(at));

    /// <summary>One box: its type, where its contents start, and where it ends.</summary>
    private readonly record struct Box(string Type, long Offset, long Start, long End, bool IsCut, bool RunsToEnd)
    {
        /// <summary>The box at <paramref name="at"/>, or null when the bytes there are not one.</summary>
        public static Box? At(MediaBytes file, long at, long limit)
        {
            if (at + 8 > limit || file.Read(at, 8) is not { Length: 8 } header || header[4..].ContainsAnyExceptInRange((byte)0x20, (byte)0xFE))
            {
                return null;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = AudioFormatSniffer.FourCc(header[4..]);
            var start = at + 8;
            if (size == 1)
            {
                size = (long)file.UInt64(start);
                start += 8;
            }

            var runsToEnd = size == 0;
            if (!runsToEnd && size < start - at)
            {
                return null;
            }

            var isCut = !runsToEnd && size > limit - at;
            return new Box(type, at, start, runsToEnd || isCut ? limit : at + size, isCut, runsToEnd);
        }

        /// <summary>Every top-level type is letters and digits, which four overwritten bytes seldom are.</summary>
        public bool HasPlainType => Type.All(c => char.IsAsciiLetterOrDigit(c) || c == ' ');

        public IEnumerable<Box> Children(MediaBytes file)
        {
            for (var at = Start; At(file, at, End) is { } child; at = child.End)
            {
                yield return child;
            }
        }

        public Box? Child(MediaBytes file, string type)
        {
            foreach (var child in Children(file))
            {
                if (child.Type == type)
                {
                    return child;
                }
            }

            return null;
        }
    }

    /// <summary>Hands out sample durations in order, from the run-length table or a single default.</summary>
    private sealed class SampleClock
    {
        private readonly byte[]? _table;
        private int _entry;
        private long _left;
        private long _duration;

        public SampleClock(byte[] table) => _table = table;

        public SampleClock(long duration)
        {
            _duration = duration;
            _left = long.MaxValue;
        }

        /// <summary>The next sample's duration, or zero past the end of the table.</summary>
        public long Next()
        {
            if (!FindRun())
            {
                return 0;
            }

            _left--;
            return _duration;
        }

        /// <summary>The summed duration of the next <paramref name="samples"/> samples.</summary>
        public double Take(long samples)
        {
            double units = 0;
            while (samples > 0 && FindRun())
            {
                var count = Math.Min(samples, _left);
                units += (double)count * _duration;
                _left -= count;
                samples -= count;
            }

            return units;
        }

        private bool FindRun()
        {
            while (_left == 0)
            {
                var at = 8 + (_entry++ * 8);
                if (_table is null || at + 8 > _table.Length)
                {
                    _entry--;
                    return false;
                }

                _left = U32(_table, at);
                _duration = U32(_table, at + 4);
            }

            return true;
        }
    }

    private sealed class Track(MediaBytes file, UnitRule rule)
    {
        private readonly AccessUnits _units = new(file, rule);
        private readonly DamageRuns _damage = new();
        private readonly List<DamagedSpan> _gaps = [];
        private double _time;
        private double _missing;
        private double _firstMissing = -1;
        private long _examined;

        public uint Id { get; init; }

        public long Scale { get; init; }

        public Box Samples { get; init; }

        public bool SelfContained { get; init; }

        /// <summary>What an edit list plays of the track, or zero when there is none.</summary>
        public TimeSpan Presented { get; set; }

        public long DefaultDuration { get; set; }

        public long DefaultSize { get; set; }

        /// <summary>Set when a hole was crossed: the next fragment says how much time it covered.</summary>
        public bool Resuming { get; set; }

        public TimeSpan Total => Played(AudioInspection.Time(_time, Scale));

        public TimeSpan Held => Played(AudioInspection.Time(_time - _missing, Scale));

        public void Add(long offset, long size, long duration, bool scanContent)
        {
            if (offset < 0 || size > file.Length - offset)
            {
                Miss(duration);
            }
            else if (scanContent && _examined++ < MostUnits)
            {
                _damage.Add(AudioInspection.Time(_time, Scale), AudioInspection.Time(duration, Scale), _units.Check(offset, size));
            }

            _time += duration;
        }

        /// <summary>Samples of one size, which is how raw PCM is listed: hundreds of millions of them, so by arithmetic.</summary>
        public void AddUniform(long offset, long size, long count, SampleClock clock, bool scanContent)
        {
            var fits = size == 0 ? count : offset < 0 ? 0 : Math.Clamp((file.Length - offset) / size, 0, count);
            var beyond = count - fits;
            if (scanContent && rule != UnitRule.None && size > 0)
            {
                for (; fits > 0 && _examined < MostUnits; fits--, offset += size)
                {
                    Add(offset, size, clock.Next(), scanContent);
                }
            }

            _time += clock.Take(fits);
            var missing = clock.Take(beyond);
            if (missing > 0)
            {
                Miss(missing);
                _time += missing;
            }
        }

        public void Resume(long decodeTime)
        {
            Resuming = false;
            if (decodeTime > _time)
            {
                _gaps.Add(new DamagedSpan(AudioInspection.Time(_time, Scale), AudioInspection.Time(decodeTime - _time, Scale)));
                _time = decodeTime;
            }
        }

        public AudioInspection Summarise(bool isCut)
        {
            var damaged = _damage.Finish();

            // Samples past the end of a file that is all there: it is the index that is wrong.
            if (_missing > 0 && !isCut)
            {
                damaged.Add(new DamagedSpan(AudioInspection.Time(_firstMissing, Scale), AudioInspection.Time(_missing, Scale)));
            }

            return new AudioInspection
            {
                Declared = Total,
                Held = isCut ? Held : Total,
                Incomplete = isCut && _missing > 0,
                Damaged = damaged,
            };
        }

        public AudioInspection SummariseFragments(bool isCut, bool isCutInHeader, bool lostSync, TimeSpan indexed)
        {
            var damaged = _damage.Finish();
            damaged.AddRange(_gaps);
            damaged.Sort((a, b) => a.Start.CompareTo(b.Start));

            // Fragments after a hole that nothing could be found beyond.
            if (Resuming || (lostSync && indexed > Held))
            {
                var rest = indexed - Held;
                if (rest > TimeSpan.Zero)
                {
                    damaged.Add(new DamagedSpan(Held, rest));
                }
            }

            // Without a segment index the only audio known to be missing is the last fragment's.
            var missing = indexed > Held ? indexed - Held : AudioInspection.Time(_missing, Scale);
            return new AudioInspection
            {
                // A cut inside the next segment's header leaves only the preceding segments'
                // index entries. Their sum is not the duration of the whole recording.
                Declared = indexed > TimeSpan.Zero && (!isCutInHeader || indexed - Held >= AudioInspection.Material) ? indexed : null,
                Held = Held,
                Incomplete = isCutInHeader || (isCut && missing >= AudioInspection.Material),
                Damaged = damaged,
            };
        }

        private TimeSpan Played(TimeSpan length) => Presented > TimeSpan.Zero && Presented < length ? Presented : length;

        private void Miss(double duration)
        {
            _missing += duration;
            _firstMissing = _firstMissing < 0 ? _time : _firstMissing;
        }
    }
}
