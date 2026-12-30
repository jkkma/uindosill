using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>Matroska and WebM: nested elements, with every block of audio timestamped.</summary>
/// <remarks>
/// The elements are walked flat. A cluster and a block group are stepped into rather than over, so
/// one loop serves files whose clusters state a size and live recordings whose clusters do not. A
/// recording still being written when it stopped has no length to fall short of, and is left alone.
/// </remarks>
internal static class MatroskaInspector
{
    private const uint Segment = 0x18538067;
    private const uint Cluster = 0x1F43B675;
    private const uint BlockGroup = 0xA0;

    /// <summary>The marker of an element whose size was not known when it was written.</summary>
    private const long Unknown = -1;

    public static AudioInspection? Inspect(MediaBytes file, bool scanContent, TimeSpan? decoded, CancellationToken ct)
    {
        List<Track>? tracks = null;
        double tick = 1_000_000;
        double duration = 0;
        long clusterTime = 0;
        var isSegmentCut = false;
        var inCluster = false;
        var lostSync = false;

        for (long at = 0; at < file.Length;)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadElement(file, at) is not { } element || !IsKnown(element.Id) || (lostSync && element.Id != Cluster))
            {
                lostSync = true;
                tracks?.ForEach(track => track.Resuming = true);
                at = file.IndexOf([0x1F, 0x43, 0xB6, 0x75], at + 1, ct);
                if (at < 0)
                {
                    break;
                }

                continue;
            }

            var runsOver = element.Size != Unknown && element.Size > file.Length - element.Start;
            switch (element.Id)
            {
                case Segment:
                    isSegmentCut = runsOver;
                    at = element.Start;
                    if (runsOver && !scanContent)
                    {
                        // How much is left takes the walk; that some is missing does not.
                        return new AudioInspection { Incomplete = true };
                    }

                    continue;

                case Cluster:
                    if (!scanContent)
                    {
                        return null;
                    }

                    inCluster = true;
                    lostSync = false;
                    at = element.Start;
                    continue;

                case BlockGroup:
                    at = element.Start;
                    continue;
            }

            if (runsOver)
            {
                // Inside a cluster that is audio cut short. In the index after them it costs nothing.
                inCluster &= IsClusterChild(element.Id);
                break;
            }

            switch (element.Id)
            {
                case 0x1549A966:
                    foreach (var child in Children(file, element))
                    {
                        tick = child.Id == 0x2AD7B1 ? Number(file, child) : tick;
                        duration = child.Id == 0x4489 ? Real(file, child) : duration;
                    }

                    break;

                case 0x1654AE6B:
                    tracks = ReadTracks(file, element);
                    if (tracks.Count == 0)
                    {
                        return new AudioInspection { HasAudio = false };
                    }

                    break;

                case 0xE7:
                    clusterTime = Number(file, element);
                    break;

                case 0xA3 or 0xA1:
                    ReadBlock(file, element, tracks, clusterTime, tick / 1e9);
                    break;

                case 0xEC or 0xBF:
                    // Padding and checksums turn up at every level.
                    break;

                default:
                    inCluster &= IsClusterChild(element.Id);
                    break;
            }

            at = element.Start + Math.Max(0, element.Size);
        }

        if (tracks is null)
        {
            return new AudioInspection { Unreadable = true, Incomplete = isSegmentCut };
        }

        var length = decoded ?? TimeSpan.Zero;
        var chosen = tracks.MinBy(track => Math.Abs((track.Held - length).Ticks))!;
        TimeSpan? declared = duration > 0 ? AudioInspection.Time(duration * tick / 1e9, 1) : null;
        return chosen.Summarise(declared, isSegmentCut && inCluster, lostSync);
    }

    private static List<Track> ReadTracks(MediaBytes file, Element list)
    {
        var tracks = new List<Track>();
        foreach (var entry in Children(file, list))
        {
            if (entry.Id != 0xAE)
            {
                continue;
            }

            long number = 0, type = 0;
            var rule = UnitRule.None;
            var isEncoded = false;
            foreach (var child in Children(file, entry))
            {
                switch (child.Id)
                {
                    case 0xD7:
                        number = Number(file, child);
                        break;
                    case 0x83:
                        type = Number(file, child);
                        break;
                    case 0x86:
                        rule = RuleFor(AudioFormatSniffer.FourCc(file.Read(child.Start, (int)Math.Min(child.Size, 32))));
                        break;
                    case 0x6D80:
                        isEncoded = true;
                        break;
                }
            }

            if (type == 2)
            {
                // Blocks with their headers stripped, or encrypted, are not the codec's own bytes.
                tracks.Add(new Track(file, isEncoded ? UnitRule.None : rule) { Number = number });
            }
        }

        return tracks;
    }

    private static UnitRule RuleFor(string codec) => codec switch
    {
        _ when codec.StartsWith("A_AAC", StringComparison.Ordinal) => UnitRule.Elements,
        _ when codec.StartsWith("A_MPEG", StringComparison.Ordinal) => UnitRule.MpegSync,
        _ when codec.StartsWith("A_AC3", StringComparison.Ordinal) || codec.StartsWith("A_EAC3", StringComparison.Ordinal) => UnitRule.Ac3Sync,
        _ when codec.StartsWith("A_OPUS", StringComparison.Ordinal) || codec.StartsWith("A_VORBIS", StringComparison.Ordinal)
            || codec.StartsWith("A_FLAC", StringComparison.Ordinal) => UnitRule.NotBlank,
        _ => UnitRule.None,
    };

    private static void ReadBlock(MediaBytes file, Element block, List<Track>? tracks, long clusterTime, double secondsPerTick)
    {
        if (tracks is null || ReadNumber(file, block.Start, keepMarker: false) is not var (number, width)
            || tracks.Find(t => t.Number == number) is not { } track
            || file.Read(block.Start + width, 3) is not { Length: 3 } header)
        {
            return;
        }

        var time = (clusterTime + BinaryPrimitives.ReadInt16BigEndian(header)) * secondsPerTick;

        var isLaced = (header[2] & 0x06) != 0;
        track.Add(time, block.Start + width + 3, block.Size - width - 3, isLaced);
    }

    private static bool IsClusterChild(uint id) => id is 0xE7 or 0xA3 or 0xA1 or 0xA0 or 0xA7 or 0xAB or 0x9B or 0xFB or 0xFA or 0xA4
        or 0x8E or 0xAF or 0x75A1 or 0x75A2 or 0x5854;

    private static bool IsKnown(uint id) => IsClusterChild(id) || id is 0x1A45DFA3 or Segment or Cluster or 0x1549A966 or 0x1654AE6B
        or 0x114D9B74 or 0x1C53BB6B or 0x1254C367 or 0x1941A469 or 0x1043A770 or 0xEC or 0xBF;

    private static IEnumerable<Element> Children(MediaBytes file, Element parent)
    {
        var end = parent.Start + Math.Max(0, parent.Size);
        for (var at = parent.Start; at < end && ReadElement(file, at) is { Size: >= 0 } child && child.Size <= end - child.Start;
             at = child.Start + child.Size)
        {
            yield return child;
        }
    }

    private static Element? ReadElement(MediaBytes file, long at)
    {
        if (ReadNumber(file, at, keepMarker: true) is not var (id, idWidth) || idWidth > 4
            || ReadNumber(file, at + idWidth, keepMarker: false) is not var (size, sizeWidth))
        {
            return null;
        }

        var isUnknown = size == (1L << (7 * sizeWidth)) - 1;
        return new Element((uint)id, at + idWidth + sizeWidth, isUnknown ? Unknown : size);
    }

    /// <summary>A variable-length number, whose first set bit says how many bytes it takes.</summary>
    private static (long Value, int Width)? ReadNumber(MediaBytes file, long at, bool keepMarker)
    {
        if (file.Read(at, 1) is not [not 0 and var first])
        {
            return null;
        }

        var width = System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
        var bytes = file.Read(at, width);
        if (bytes.IsEmpty)
        {
            return null;
        }

        long value = keepMarker ? first : first & (0xFF >> width);
        foreach (var next in bytes[1..])
        {
            value = (value << 8) | next;
        }

        return (value, width);
    }

    private static long Number(MediaBytes file, Element element)
    {
        long value = 0;
        foreach (var next in file.Read(element.Start, (int)Math.Clamp(element.Size, 0, 8)))
        {
            value = (value << 8) | next;
        }

        return value;
    }

    private static double Real(MediaBytes file, Element element) => element.Size switch
    {
        4 => BitConverter.UInt32BitsToSingle(file.UInt32(element.Start)),
        8 => BitConverter.UInt64BitsToDouble(file.UInt64(element.Start)),
        _ => 0,
    };

    private readonly record struct Element(uint Id, long Start, long Size);

    private sealed class Track(MediaBytes file, UnitRule rule)
    {
        private readonly AccessUnits _units = new(file, rule);

        // Several units laced into one block have a table of sizes in front of them. All that is
        // asked of those is that they are not blank.
        private readonly AccessUnits _laced = new(file, rule == UnitRule.None ? UnitRule.None : UnitRule.NotBlank);
        private readonly DamageRuns _damage = new();
        private readonly List<DamagedSpan> _gaps = [];
        private double _first = double.NaN;
        private double _last;
        private double _step;
        private double _wideIntervals;
        private int _wideCount;

        public long Number { get; init; }

        /// <summary>Set when a hole was crossed: the next block's time says how much it covered.</summary>
        public bool Resuming { get; set; }

        // Timestamp gaps between intact blocks do not supply PCM. Keep one block per wide
        // interval. A gap across lost sync is accounted for separately as damaged audio.
        private double Pauses => _step < AudioInspection.Material.TotalSeconds ? _wideIntervals - (_wideCount * _step) : 0;

        public TimeSpan Held => AudioInspection.Time(_last + _step - _first - Pauses, 1);

        public void Add(double time, long offset, long size, bool isLaced)
        {
            if (double.IsNaN(_first))
            {
                _first = time;
            }
            else if (Resuming)
            {
                var from = _last + _step;
                if (time > from)
                {
                    _gaps.Add(new DamagedSpan(AudioInspection.Time(from - _first, 1), AudioInspection.Time(time - from, 1)));
                }
            }
            else if (time > _last)
            {
                // The narrowest spacing is one block's length. A wider one is a pause in the
                // recording, which is not damage.
                var interval = time - _last;
                if (interval >= AudioInspection.Material.TotalSeconds)
                {
                    _wideIntervals += interval;
                    _wideCount++;
                }

                _step = _step == 0 ? interval : Math.Min(_step, interval);
            }

            Resuming = false;
            _last = Math.Max(_last, time);
            _damage.Add(AudioInspection.Time(time - _first, 1), AudioInspection.Time(_step, 1), (isLaced ? _laced : _units).Check(offset, size));
        }

        public AudioInspection Summarise(TimeSpan? declared, bool isCut, bool lostSync)
        {
            var damaged = _damage.Finish();
            damaged.AddRange(_gaps);
            damaged.Sort((a, b) => a.Start.CompareTo(b.Start));
            var held = Held;
            declared -= AudioInspection.Time(Pauses, 1);
            if (lostSync && declared > held)
            {
                damaged.Add(new DamagedSpan(held, declared.Value - held));
                held = declared.Value;
            }

            return new AudioInspection
            {
                Declared = declared,
                Held = held,
                Incomplete = isCut && (declared is null || declared - held >= AudioInspection.Material),
                Damaged = damaged,
            };
        }
    }
}
