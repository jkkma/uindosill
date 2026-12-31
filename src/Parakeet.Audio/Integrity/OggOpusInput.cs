using System.Buffers.Binary;
using Parakeet.Core.Audio;

namespace Parakeet.Audio.Integrity;

internal static class OggOpusInput
{
    private const int HeaderSize = 27;
    private const int MaxPageSize = HeaderSize + 255 + (255 * 255);
    private const int MaxConcurrentStreams = 256;
    private const byte Continued = 1;
    private const byte StartOfStream = 2;
    private const byte EndOfStream = 4;
    private static readonly uint[] CrcTable = CreateCrcTable();

    /// <summary>Recognizes the Opus identification packet and estimates duration from the last page.</summary>
    public static bool TryProbe(string path, int sampleRate, out TimeSpan? duration)
    {
        duration = null;
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[HeaderSize + 255 + 19];
        var read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (read < HeaderSize + 1 + 19 || header[4] != 0 || (header[5] & (Continued | StartOfStream)) != StartOfStream
            || header[26] == 0 || header[27] < 19)
        {
            return false;
        }

        var startOfPacket = HeaderSize + header[26];
        if (read < startOfPacket + 19)
        {
            return false;
        }

        var identification = header[startOfPacket..];
        if (!header.StartsWith("OggS"u8) || !identification.StartsWith("OpusHead"u8))
        {
            return false;
        }

        var serial = Serial(header);
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(identification[10..]);
        var tail = new byte[(int)Math.Min(input.Length, MaxPageSize)];
        input.Seek(-tail.Length, SeekOrigin.End);
        input.ReadExactly(tail);
        var end = tail.AsSpan();
        int start;
        while ((start = end.LastIndexOf("OggS"u8)) >= 0)
        {
            var page = tail.AsSpan(start);
            if (page.Length >= HeaderSize && page[4] == 0 && (page[5] & EndOfStream) != 0
                && GetPageSize(page) == page.Length && Serial(page) == serial && ValidChecksum(page))
            {
                var granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
                if (granule > preSkip)
                {
                    var frames = granule - preSkip;
                    // AudioMath multiplies the count by ticks per second. Guard data from the header
                    // before passing it through; this ceiling is well beyond an actual recording.
                    if (frames <= (long.MaxValue - sampleRate / 2) / TimeSpan.TicksPerSecond)
                    {
                        duration = AudioMath.SamplesToTime(frames, sampleRate);
                    }
                }

                break;
            }

            end = end[..start];
        }

        return true;
    }

    /// <summary>
    /// Sends verified complete pages to the decoder. A page-aligned truncation can look like a
    /// successful decode to FFmpeg because it saw a complete final packet without an EOS page.
    /// </summary>
    public static async Task<string?> CopyAsync(Stream input, Stream output, CancellationToken ct)
    {
        var page = new byte[MaxPageSize];
        var nextSequence = new Dictionary<uint, uint>();
        while (true)
        {
            var header = page.AsMemory(0, HeaderSize);
            var read = await input.ReadAtLeastAsync(header, HeaderSize, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return nextSequence.Count == 0 ? null : "The Ogg recording ends before its end-of-stream page.";
            }

            if (read < HeaderSize)
            {
                return "The Ogg recording ends in the middle of a page.";
            }

            if (!header.Span.StartsWith("OggS"u8) || page[4] != 0 || (page[5] & 0xF8) != 0)
            {
                return "The Ogg recording has an invalid page header.";
            }

            int entries = page[26];
            read = await input.ReadAtLeastAsync(page.AsMemory(HeaderSize, entries), entries,
                throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read < entries)
            {
                return "The Ogg recording ends in the middle of a page.";
            }

            var size = GetPageSize(page);
            var bodySize = size - HeaderSize - entries;
            read = await input.ReadAtLeastAsync(page.AsMemory(HeaderSize + entries, bodySize), bodySize,
                throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read < bodySize)
            {
                return "The Ogg recording ends in the middle of a page.";
            }

            var serial = Serial(page);
            var sequence = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(18));
            var starting = (page[5] & StartOfStream) != 0;
            if (!ValidChecksum(page.AsSpan(0, size)))
            {
                return "The Ogg recording has a damaged page (checksum mismatch).";
            }

            if (nextSequence.TryGetValue(serial, out var expected)
                    ? starting || sequence != expected
                    : !starting || sequence != 0 || (page[5] & Continued) != 0
                        || nextSequence.Count >= MaxConcurrentStreams)
            {
                return "The Ogg recording has missing or out-of-order pages.";
            }

            if ((page[5] & EndOfStream) != 0)
            {
                nextSequence.Remove(serial);
            }
            else
            {
                nextSequence[serial] = unchecked(sequence + 1);
            }

            await output.WriteAsync(page.AsMemory(0, size), ct).ConfigureAwait(false);
        }
    }

    private static uint Serial(ReadOnlySpan<byte> page) => BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);

    private static int GetPageSize(ReadOnlySpan<byte> page)
    {
        var headerLength = HeaderSize + page[26];
        if (page.Length < headerLength)
        {
            return -1;
        }

        var size = headerLength;
        foreach (var lacing in page[HeaderSize..headerLength])
        {
            size += lacing;
        }

        return size;
    }

    private static bool ValidChecksum(ReadOnlySpan<byte> page)
    {
        var stored = BinaryPrimitives.ReadUInt32LittleEndian(page[22..]);
        var checksum = UpdateChecksum(0, page[..22]);
        for (int i = 0; i < 4; i++)
        {
            checksum = (checksum << 8) ^ CrcTable[checksum >> 24];
        }

        return UpdateChecksum(checksum, page[26..]) == stored;
    }

    private static uint UpdateChecksum(uint checksum, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
        {
            checksum = (checksum << 8) ^ CrcTable[(checksum >> 24) ^ value];
        }

        return checksum;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i << 24;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value << 1) ^ ((value & 0x80000000u) == 0 ? 0 : 0x04C11DB7u);
            }

            table[i] = value;
        }

        return table;
    }
}
