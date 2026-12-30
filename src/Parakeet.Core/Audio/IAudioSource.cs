namespace Parakeet.Core.Audio;

/// <summary>
/// A source of mono float32 PCM. Serves files today and live microphone capture later:
/// the only difference a consumer sees is that <see cref="Duration"/> is null when the
/// end is not known in advance.
/// </summary>
public interface IAudioSource : IAsyncDisposable
{
    /// <summary>Sample rate of the samples yielded by <see cref="ReadAsync"/>.</summary>
    /// <remarks>
    /// Audio sources preserve their native rate. Engines resample to their own input rate.
    /// </remarks>
    int SampleRate { get; }

    /// <summary>Total duration when known, or null for an open-ended source.</summary>
    /// <remarks>
    /// Before the source is read this is what the file says of itself, and it can be wrong. Once
    /// <see cref="ReadAsync"/> has finished it is the length of the audio that was read.
    /// </remarks>
    TimeSpan? Duration { get; }

    /// <summary>
    /// What kept the recording from being read in full, as sentences for the user, or null when
    /// nothing did. Settled once <see cref="ReadAsync"/> has finished.
    /// </summary>
    /// <remarks>
    /// Damage is not an exception, because the audio around it is worth having. It is not nothing
    /// either: a consumer that reports a finished file has to report this beside it.
    /// </remarks>
    string? Damage => null;

    /// <summary>Safe to include in a shared transcript. Keep paths and raw decoder errors out of this message.</summary>
    string? RecordingWarning => Damage is null ? null : "Partial transcript. Some of the recording could not be read.";

    /// <summary>
    /// Reads the source as a sequence of mono float32 blocks, nominally in the range [-1, 1]:
    /// a floating-point recording can exceed it, and is passed on as recorded.
    /// Block sizes are an implementation detail and must not be relied upon.
    /// </summary>
    IAsyncEnumerable<ReadOnlyMemory<float>> ReadAsync(CancellationToken ct = default);
}
