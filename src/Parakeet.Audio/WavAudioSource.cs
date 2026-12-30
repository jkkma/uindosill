using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Parakeet.Audio.Integrity;
using Parakeet.Core.Audio;

namespace Parakeet.Audio;

public class AudioDecodeException : Exception
{
    public AudioDecodeException(string message)
        : base(message)
    {
    }

    public AudioDecodeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AudioDecodeException()
    {
    }
}

/// <summary>How the samples in a WAVE data chunk are encoded.</summary>
public enum WavSampleFormat
{
    UnsignedPcm8,
    Pcm16,
    Pcm24,
    Pcm32,
    Float32,
    Float64,
}

public sealed record WavFormat
{
    public required int SampleRate { get; init; }

    public required int Channels { get; init; }

    public required WavSampleFormat SampleFormat { get; init; }

    /// <summary>Bytes for one sample of one channel.</summary>
    public int BytesPerSample => SampleFormat switch
    {
        WavSampleFormat.UnsignedPcm8 => 1,
        WavSampleFormat.Pcm16 => 2,
        WavSampleFormat.Pcm24 => 3,
        WavSampleFormat.Pcm32 or WavSampleFormat.Float32 => 4,
        WavSampleFormat.Float64 => 8,
        _ => throw new AudioDecodeException($"Unhandled sample format {SampleFormat}."),
    };

    /// <summary>Bytes for one frame across all channels.</summary>
    public int BlockAlign => BytesPerSample * Channels;
}

/// <summary>
/// A pure-managed RIFF/WAVE reader covering RIFF, RF64 and BW64, 8/16/24/32-bit integer PCM,
/// 32- and 64-bit float, and WAVE_FORMAT_EXTENSIBLE.
/// </summary>
/// <remarks>
/// <para>The managed reader runs on every supported platform.</para>
/// <para>
/// Multi-channel input is downmixed to mono by averaging. Averaging can cancel material that
/// is out of phase between channels; the alternative — silently transcribing only the left
/// channel — loses anything panned right, which is worse and harder to notice.
/// </para>
/// </remarks>
public sealed class WavAudioSource : IAudioSource
{
    private const int ReadBufferBytes = 64 * 1024;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly long _dataOffset;
    private readonly long _declaredLength;
    private long _dataLength;
    private bool _consumed;

    private WavAudioSource(
        Stream stream, bool leaveOpen, WavFormat format, long dataOffset, long dataLength, long declaredLength)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _dataOffset = dataOffset;
        _dataLength = dataLength;
        _declaredLength = declaredLength;
        Format = format;
    }

    public WavFormat Format { get; }

    public int SampleRate => Format.SampleRate;

    public int Channels => Format.Channels;

    public TimeSpan? Duration => LengthOf(_dataLength);

    /// <summary>
    /// Set when the header states more audio than the file holds, which is how a copy or a
    /// recording that was cut off reads. Zeroed or altered samples are not detectable: any bytes
    /// are valid PCM.
    /// </summary>
    public string? Damage => AudioInspection.Describe(
        new AudioInspection
        {
            Declared = LengthOf(_declaredLength),
            Held = LengthOf(_dataLength),
            Incomplete = _declaredLength > _dataLength,
        },
        LengthOf(_dataLength));

    public string? RecordingWarning => Damage is { } reason ? $"Partial transcript. {reason}" : null;

    /// <summary>Total mono frames in the file.</summary>
    public long FrameCount => _dataLength / Format.BlockAlign;

    public static WavAudioSource Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, ReadBufferBytes, FileOptions.SequentialScan | FileOptions.Asynchronous);

        try
        {
            return Create(stream, leaveOpen: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static WavAudioSource Create(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("The WAVE reader needs a readable, seekable stream.", nameof(stream));
        }

        var (format, dataOffset, dataLength, declaredLength) = ParseHeader(stream);
        return new WavAudioSource(stream, leaveOpen, format, dataOffset, dataLength, declaredLength);
    }

    private TimeSpan LengthOf(long bytes) => AudioMath.SamplesToTime(bytes / Format.BlockAlign, Format.SampleRate);

    private static (WavFormat Format, long DataOffset, long DataLength, long DeclaredLength) ParseHeader(Stream stream)
    {
        stream.Position = 0;

        Span<byte> header = stackalloc byte[12];
        ReadExactly(stream, header, "RIFF header");

        var riffId = AudioFormatSniffer.FourCc(header[..4]);
        var isRf64 = riffId is "RF64" or "BW64";
        if (riffId != "RIFF" && !isRf64)
        {
            throw new AudioDecodeException($"Not a RIFF/WAVE file: leading chunk id is '{riffId}'.");
        }

        if (AudioFormatSniffer.FourCc(header[8..12]) != "WAVE")
        {
            throw new AudioDecodeException("RIFF container is not WAVE.");
        }

        WavFormat? format = null;
        long dataOffset = -1;
        long dataLength = -1;
        long rf64DataSize = -1;

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> ds64 = stackalloc byte[24];

        while (stream.Position + 8 <= stream.Length)
        {
            ReadExactly(stream, chunkHeader, "chunk header");
            var id = AudioFormatSniffer.FourCc(chunkHeader[..4]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            var chunkStart = stream.Position;

            switch (id)
            {
                case "ds64":
                {
                    // RF64 puts the real 64-bit sizes here because the RIFF fields max out at 4 GB.
                    if (size < ds64.Length)
                    {
                        throw new AudioDecodeException($"WAVE ds64 chunk is too short ({size} bytes).");
                    }

                    ReadExactly(stream, ds64, "ds64 chunk");
                    rf64DataSize = BinaryPrimitives.ReadInt64LittleEndian(ds64[8..16]);
                    break;
                }

                case "fmt ":
                    format = ParseFormatChunk(stream, size);
                    break;

                case "data":
                    // Resolve the placeholder before advancing the chunk walk. Applying ds64
                    // only after the walk lands inside recordings larger than 4 GiB and treats
                    // their sample bytes as chunk headers.
                    if (isRf64 && rf64DataSize >= 0 && (size == uint.MaxValue || size == 0))
                    {
                        size = rf64DataSize;
                    }

                    dataOffset = chunkStart;
                    dataLength = size;
                    break;
            }

            // A data chunk that declares no length but has bytes after it is, almost always, a
            // header a streaming writer never came back to patch — the same shape as a declared
            // 0xFFFFFFFF, and recovered the same way, as the rest of the file. Almost: a finished
            // file can hold an empty data chunk followed by metadata, so the bytes after it are
            // looked at first, and a plausible chunk header there means the chunk really is empty
            // and the walk goes on. Until 2026-08-22 a zero here was refused as "no audio frames"
            // while 0xFFFFFFFF was recovered.
            if (id == "data" && size == 0 && !(isRf64 && rf64DataSize >= 0)
                && chunkStart < stream.Length && !LooksLikeChunkHeaderAt(stream, chunkStart))
            {
                dataLength = stream.Length - chunkStart;
                break;
            }

            // Chunks are word-aligned: an odd size is followed by a pad byte that is not counted.
            // A zero-size chunk advances by nothing, and the walk reads the next header from where
            // this one's body would have been; until 2026-08-22 that case stopped the walk, so a
            // zero-size JUNK before the data chunk made a valid file "have no data chunk".
            var padding = size % 2;
            var chunkAvailable = stream.Length - chunkStart;
            // Check by subtraction before adding: ds64 can declare a size near long.MaxValue,
            // even when a cut-off recording contains only a few frames.
            if (size > chunkAvailable || padding > chunkAvailable - size)
            {
                break;
            }

            stream.Position = chunkStart + size + padding;
        }

        if (format is null)
        {
            throw new AudioDecodeException("WAVE file has no fmt chunk.");
        }

        if (dataOffset < 0)
        {
            throw new AudioDecodeException("WAVE file has no data chunk.");
        }

        // A data chunk whose declared size runs past the end of the file is common in
        // recordings that were cut off. Truncating to what is actually there recovers the
        // audio; trusting the header reads garbage past the end. The declared size is kept, so
        // that what was recovered can be reported as less than all of it.
        var available = stream.Length - dataOffset;
        var declaredLength = IsPlaceholder(dataLength) ? available : Math.Max(dataLength, 0);
        if (dataLength < 0 || dataLength > available)
        {
            dataLength = available;
        }

        dataLength -= dataLength % format.BlockAlign;

        if (dataLength <= 0)
        {
            throw new AudioDecodeException("WAVE file contains no audio frames.");
        }

        return (format, dataOffset, dataLength, Math.Max(declaredLength, dataLength));
    }

    /// <summary>
    /// True for the sizes a writer leaves when it does not know the length: a live capture, or a
    /// conversion written to a pipe. They promise nothing, so nothing is missing from them.
    /// </summary>
    /// <remarks>
    /// The all-ones value and half of it are what tools write, some after taking off the header or
    /// rounding to a block; hence ranges. No 64-bit size over a few exabytes is a length either.
    /// </remarks>
    private static bool IsPlaceholder(long size) =>
        size is (>= 0x7FFF_0000 and <= 0x8000_0000) or (>= 0xFFFF_0000 and <= uint.MaxValue) or >= 1L << 62;

    /// <summary>
    /// True when the eight bytes at <paramref name="position"/> read as a chunk header — four
    /// printable ASCII characters and a size that fits inside the file. Leaves the position where it
    /// found it.
    /// </summary>
    /// <remarks>
    /// A heuristic, and said to be one: PCM bytes can spell four printable characters and a small
    /// size by chance — under one in a thousand files — and that file is then refused as having no
    /// audio frames rather than read as audio, which is the right way round for a guess to fail.
    /// </remarks>
    private static bool LooksLikeChunkHeaderAt(Stream stream, long position)
    {
        if (position + 8 > stream.Length)
        {
            return false;
        }

        var saved = stream.Position;
        try
        {
            stream.Position = position;
            Span<byte> header = stackalloc byte[8];
            ReadExactly(stream, header, "chunk header");

            for (var i = 0; i < 4; i++)
            {
                if (header[i] is < 0x20 or > 0x7E)
                {
                    return false;
                }
            }

            long declared = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            return position + 8 + declared <= stream.Length;
        }
        finally
        {
            stream.Position = saved;
        }
    }

    /// <summary>The rest of KSDATAFORMAT_SUBTYPE_WAVEFORMATEX, after the format tag.</summary>
    private static ReadOnlySpan<byte> WaveFormatTail =>
        [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>The same for the ambisonic B-format, which holds ordinary PCM or float samples.</summary>
    private static ReadOnlySpan<byte> AmbisonicTail =>
        [0x00, 0x00, 0x21, 0x07, 0xD3, 0x11, 0x86, 0x44, 0xC8, 0xC1, 0xCA, 0x00, 0x00, 0x00];

    private static WavFormat ParseFormatChunk(Stream stream, long size)
    {
        if (size < 16)
        {
            throw new AudioDecodeException($"fmt chunk is {size} bytes; at least 16 are required.");
        }

        var buffer = new byte[Math.Min(size, 40)];
        ReadExactly(stream, buffer, "fmt chunk");
        var span = buffer.AsSpan();

        var formatTag = BinaryPrimitives.ReadUInt16LittleEndian(span[..2]);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(span[2..4]);
        var sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[4..8]);
        var bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(span[14..16]);

        const int WaveFormatExtensible = 0xFFFE;
        if (formatTag == WaveFormatExtensible)
        {
            if (buffer.Length < 40)
            {
                throw new AudioDecodeException("WAVE_FORMAT_EXTENSIBLE fmt chunk is truncated.");
            }

            // The SubFormat GUID is the real format tag followed by a fixed tail. With any other
            // tail the first two bytes are not a format tag, and reading them as one decodes some
            // other encoding as PCM noise. A tail of zeros is a writer that filled in only the tag.
            var tail = span[26..40];
            if (!tail.SequenceEqual(WaveFormatTail) && !tail.SequenceEqual(AmbisonicTail) && tail.ContainsAnyExcept((byte)0))
            {
                throw new AudioDecodeException($"Unsupported WAVE encoding: sub-format {new Guid(span[24..40])}.");
            }

            formatTag = BinaryPrimitives.ReadUInt16LittleEndian(span[24..26]);
        }

        if (channels is 0 or > 64)
        {
            throw new AudioDecodeException($"WAVE file declares {channels} channels.");
        }

        if (sampleRate is <= 0 or > 768_000)
        {
            throw new AudioDecodeException($"WAVE file declares a {sampleRate} Hz sample rate.");
        }

        const int WaveFormatPcm = 1;
        const int WaveFormatIeeeFloat = 3;

        var sampleFormat = (formatTag, bitsPerSample) switch
        {
            (WaveFormatPcm, 8) => WavSampleFormat.UnsignedPcm8,
            (WaveFormatPcm, 16) => WavSampleFormat.Pcm16,
            (WaveFormatPcm, 24) => WavSampleFormat.Pcm24,
            (WaveFormatPcm, 32) => WavSampleFormat.Pcm32,
            (WaveFormatIeeeFloat, 32) => WavSampleFormat.Float32,
            (WaveFormatIeeeFloat, 64) => WavSampleFormat.Float64,
            _ => throw new AudioDecodeException(
                $"Unsupported WAVE encoding: format tag 0x{formatTag:X4} at {bitsPerSample} bits per sample. " +
                "Compressed WAVE payloads (ADPCM, mu-law, GSM) are not handled by the managed reader."),
        };

        return new WavFormat
        {
            SampleRate = sampleRate,
            Channels = channels,
            SampleFormat = sampleFormat,
        };
    }

    public async IAsyncEnumerable<ReadOnlyMemory<float>> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_consumed)
        {
            throw new InvalidOperationException(
                "A WavAudioSource streams from a single stream position and can only be read once. Reopen the file.");
        }

        _consumed = true;
        _stream.Position = _dataOffset;

        var blockAlign = Format.BlockAlign;
        var bufferBytes = Math.Max(blockAlign, ReadBufferBytes - (ReadBufferBytes % blockAlign));
        var buffer = new byte[bufferBytes];
        var samples = new float[bufferBytes / blockAlign];

        var remaining = _dataLength;
        var carry = 0;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();

            var want = (int)Math.Min(buffer.Length - carry, remaining);
            var read = await _stream.ReadAsync(buffer.AsMemory(carry, want), ct).ConfigureAwait(false);
            if (read == 0)
            {
                // The file became shorter while it was being read.
                _dataLength -= remaining + carry;
                break;
            }

            remaining -= read;
            var available = carry + read;
            var wholeFrames = available / blockAlign;
            var usable = wholeFrames * blockAlign;

            if (wholeFrames > 0)
            {
                Downmix(buffer.AsSpan(0, usable), samples.AsSpan(0, wholeFrames));
                yield return samples.AsMemory(0, wholeFrames);
            }

            carry = available - usable;
            if (carry > 0)
            {
                buffer.AsSpan(usable, carry).CopyTo(buffer);
            }
        }
    }

    private void Downmix(ReadOnlySpan<byte> source, Span<float> destination)
    {
        var channels = Format.Channels;
        var bytesPerSample = Format.BytesPerSample;
        var scale = 1f / channels;

        for (var frame = 0; frame < destination.Length; frame++)
        {
            var offset = frame * Format.BlockAlign;
            var sum = 0f;

            for (var channel = 0; channel < channels; channel++)
            {
                sum += ReadSample(source.Slice(offset + (channel * bytesPerSample), bytesPerSample));
            }

            destination[frame] = sum * scale;
        }
    }

    private float ReadSample(ReadOnlySpan<byte> bytes) => Format.SampleFormat switch
    {
        WavSampleFormat.UnsignedPcm8 => (bytes[0] - 128) / 128f,
        WavSampleFormat.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
        WavSampleFormat.Pcm24 => ReadInt24(bytes) / 8388608f,
        WavSampleFormat.Pcm32 => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
        WavSampleFormat.Float32 => Sanitise(BinaryPrimitives.ReadSingleLittleEndian(bytes)),
        WavSampleFormat.Float64 => Sanitise((float)BinaryPrimitives.ReadDoubleLittleEndian(bytes)),
        _ => 0f,
    };

    private static int ReadInt24(ReadOnlySpan<byte> bytes)
    {
        var value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

        // Sign-extend from 24 bits.
        return (value & 0x800000) != 0 ? value | unchecked((int)0xFF000000) : value;
    }

    /// <summary>
    /// Float WAVE files from broken encoders contain NaN and infinities. One of either turns a
    /// whole mel frame into NaN and the decode returns nothing, with no error anywhere.
    /// </summary>
    private static float Sanitise(float value) => float.IsFinite(value) ? value : 0f;

    public ValueTask DisposeAsync()
    {
        if (_leaveOpen)
        {
            return ValueTask.CompletedTask;
        }

        return _stream.DisposeAsync();
    }

    private static void ReadExactly(Stream stream, Span<byte> destination, string what)
    {
        var read = stream.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);
        if (read != destination.Length)
        {
            throw new AudioDecodeException($"WAVE file ended while reading the {what}.");
        }
    }
}
