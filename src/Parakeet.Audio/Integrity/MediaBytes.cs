using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>Random-access reads over a media file through one small buffer.</summary>
/// <remarks>
/// Every read is bounds-checked against the file and comes back empty rather than throwing, because
/// the offsets handed to it are read out of files that may be damaged. A returned span is valid
/// only until the next read.
/// </remarks>
internal sealed class MediaBytes
{
    /// <summary>
    /// The window is small when reads jump about, as they do between the audio chunks of a video,
    /// and grows while they follow on from one another.
    /// </summary>
    private const int SmallestWindow = 8 * 1024;
    private const int LargestWindow = 64 * 1024;

    /// <summary>The largest index table read into memory: about sixteen million entries.</summary>
    private const int MaxTableBytes = 64 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly byte[] _window = new byte[LargestWindow];
    private int _reach = SmallestWindow;
    private long _windowStart;
    private int _windowLength;

    public MediaBytes(Stream stream)
    {
        _stream = stream;
        Length = stream.Length;
    }

    public long Length { get; }

    /// <summary>The bytes at <paramref name="offset"/>, or an empty span when the file does not hold all of them.</summary>
    public ReadOnlySpan<byte> Read(long offset, int count)
    {
        if (count is <= 0 or > SmallestWindow || offset < 0 || offset > Length - count)
        {
            return default;
        }

        if (offset < _windowStart || offset + count > _windowStart + _windowLength)
        {
            var follows = offset >= _windowStart && offset <= _windowStart + _windowLength + SmallestWindow;
            _reach = follows ? Math.Min(_reach * 2, LargestWindow) : SmallestWindow;
            _windowLength = CopyTo(offset, _window.AsSpan(0, _reach));
            _windowStart = offset;
        }

        var start = (int)(offset - _windowStart);
        return start + count <= _windowLength ? _window.AsSpan(start, count) : default;
    }

    /// <summary>Fills as much of <paramref name="destination"/> as the file holds from <paramref name="offset"/>.</summary>
    public int CopyTo(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= Length)
        {
            return 0;
        }

        _stream.Position = offset;
        return _stream.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);
    }

    /// <summary>A whole table, or null when it runs past the end of the file or is implausibly large.</summary>
    public byte[]? ReadTable(long offset, long count)
    {
        if (count is < 0 or > MaxTableBytes || offset < 0 || offset > Length - count)
        {
            return null;
        }

        var table = new byte[count];
        return CopyTo(offset, table) == table.Length ? table : null;
    }

    public uint UInt32(long offset) => Read(offset, 4) is { Length: 4 } bytes ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : 0;

    public ulong UInt64(long offset) => Read(offset, 8) is { Length: 8 } bytes ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : 0;

    /// <summary>The next occurrence of <paramref name="pattern"/> at or after <paramref name="offset"/>, or -1.</summary>
    public long IndexOf(ReadOnlySpan<byte> pattern, long offset, CancellationToken ct)
    {
        var block = new byte[64 * 1024];
        while (offset <= Length - pattern.Length)
        {
            ct.ThrowIfCancellationRequested();
            var count = CopyTo(offset, block);
            var found = block.AsSpan(0, count).IndexOf(pattern);
            if (found >= 0)
            {
                return offset + found;
            }

            if (count < pattern.Length)
            {
                break;
            }

            // Overlap, so a pattern lying across two blocks is still seen whole.
            offset += count - pattern.Length + 1;
        }

        return -1;
    }
}
