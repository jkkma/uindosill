namespace Parakeet.Audio;

/// <summary>
/// Writes a 32-bit float WAV a piece at a time, for audio that is produced as it goes and has no
/// other reason to be held whole.
/// </summary>
/// <remarks>
/// The finished file is byte for byte what <see cref="WavWriter.WriteFloat32File"/> writes for the
/// same samples. The sizes in its header are not known until the end, so <see cref="Complete"/> goes
/// back and fills them in; a file abandoned before that is not a finished WAV and is the caller's to
/// delete.
/// </remarks>
public sealed class Float32WavFileWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _sampleRate;
    private readonly int _channels;
    private long _dataLength;

    public Float32WavFileWriter(string path, int sampleRate, int channels = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);

        _sampleRate = sampleRate;
        _channels = channels;
        _stream = File.Create(path);
        try
        {
            WriteHeader();
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    /// <summary>Appends samples, interleaved when there is more than one channel.</summary>
    /// <exception cref="NotSupportedException">
    /// The file would outgrow a RIFF header's 32-bit sizes. Nothing of this piece is written.
    /// </exception>
    public void Write(ReadOnlySpan<float> samples)
    {
        var length = _dataLength + ((long)samples.Length * sizeof(float));
        WavWriter.ThrowIfTooLargeForRiff(length);
        WavWriter.WriteFloat32Samples(_stream, samples);
        _dataLength = length;
    }

    /// <summary>Records the final sizes in the header. The file is not a whole WAV until this returns.</summary>
    public void Complete()
    {
        _stream.Position = 0;
        WriteHeader();
        _stream.Position = _stream.Length;
        _stream.Flush();
    }

    public void Dispose() => _stream.Dispose();

    private void WriteHeader() =>
        WavWriter.WriteRiffHeader(_stream, _dataLength, _sampleRate, _channels, bitsPerSample: 32, formatTag: 3);
}
