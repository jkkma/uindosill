using Parakeet.Core.Audio;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Diarisation;

public sealed record SpeakerLabellingOptions
{
    public static SpeakerLabellingOptions Default { get; } = new();

    /// <summary>
    /// The number of speakers, when the caller knows it — two hosts, no guests. Null lets the
    /// labeller estimate it. A labeller that cannot honour a fixed count says so through its
    /// capabilities rather than silently ignoring this.
    /// </summary>
    public int? SpeakerCount { get; init; }

    /// <summary>Opens the same recording for an optional acoustic recheck after the first pass fills all slots.</summary>
    public Func<IAudioSource>? ReopenAudio { get; init; }

    /// <summary>
    /// A word that no turn overlaps at all is still attributed to the nearest turn if the gap
    /// between the word's edge and the turn is at most this. Turn boundaries and word boundaries
    /// jitter against each other by tens of milliseconds; without a tolerance the first word of
    /// every turn would go unattributed.
    /// </summary>
    public TimeSpan AttributionTolerance { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The display name given to the n-th distinct voice, numbered by first appearance. Null keeps
    /// the labeller's own labels — a diariser's cluster ids, which is what a scorer wants to see.
    /// </summary>
    public string? DisplayNameFormat { get; init; } = "Speaker {0}";

    public void Validate()
    {
        if (SpeakerCount is { } count && count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(SpeakerCount), count, "Speaker count must be at least one.");
        }

        if (AttributionTolerance < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(AttributionTolerance), AttributionTolerance, "Tolerance cannot be negative.");
        }

        if (DisplayNameFormat is { } format && string.IsNullOrWhiteSpace(format))
        {
            throw new ArgumentException("The display-name format cannot be blank; use null to keep raw labels.", nameof(DisplayNameFormat));
        }
    }
}

/// <summary>
/// What is knowable about a labeller <i>before</i> it is loaded: the two limits and whose they are.
/// </summary>
/// <remarks>The count and duration limits are available before loading. Read the selected backend after loading.</remarks>
public sealed record SpeakerLabellerLimits
{
    /// <summary>
    /// The model ID when available, otherwise the engine name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>True when <see cref="SpeakerLabellingOptions.SpeakerCount"/> reaches the model.</summary>
    public bool SupportsFixedSpeakerCount { get; init; }

    /// <summary>The most distinct voices the model can keep apart, when it has such a limit.</summary>
    public int? MaxSpeakers { get; init; }

    /// <summary>Whether the model can recheck a subset of voices in fresh sessions at its per-pass limit.</summary>
    public bool SupportsCapacityRecheck { get; init; }

    /// <summary>
    /// How long a recording this labeller's output has actually been established on, when that is
    /// known. Null means no such bound has been measured — not "any length".
    /// </summary>
    public TimeSpan? ReliableUpTo { get; init; }
}

/// <summary>What a loaded speaker labeller can do and where its labels come from.</summary>
public sealed record SpeakerLabellerCapabilities
{
    public required string EngineName { get; init; }

    /// <summary>
    /// Identifier of the loaded diarisation model, carried into the transcript's provenance
    /// beside the ASR model's id — a transcript that cannot say which model named its speakers is
    /// not a result anybody can re-examine later.
    /// </summary>
    public string? ModelId { get; init; }

    public ComputeBackend Backend { get; init; } = ComputeBackend.Cpu;

    /// <summary>
    /// Which runtime the speaker embedder ran on, as <c>runtime:provider</c> — <c>torch:cpu</c> or
    /// <c>onnxruntime:webgpu</c>. Empty for a diariser that has only one.
    /// </summary>
    /// <remarks>The embedding runtime and provider can differ from the segmentation backend.</remarks>
    public string EmbeddingBackend { get; init; } = "";

    /// <summary>
    /// How many windows of audio the model batches together, for a diariser whose batching can be
    /// set. Null for one whose cannot.
    /// </summary>
    /// <remarks>Read from the loaded labeller. Null means no observed batch size was supplied.</remarks>
    public int? BatchSize { get; init; }

    /// <summary>True when <see cref="SpeakerLabellingOptions.SpeakerCount"/> reaches the model.</summary>
    public bool SupportsFixedSpeakerCount { get; init; }

    /// <summary>
    /// The most distinct voices the model can keep apart in one pass, when it has such a limit.
    /// </summary>
    /// <remarks>Null means the labeller has no architectural cap.</remarks>
    public int? MaxSpeakers { get; init; }

    public bool SupportsCapacityRecheck { get; init; }

    /// <summary>
    /// How long a recording this labeller's output has actually been established on, when that is
    /// known. Null means no such bound has been measured — which is not the same as "any length".
    /// </summary>
    /// <remarks>This empirical bound is independent of the architectural cap in <see cref="MaxSpeakers"/>.</remarks>
    public TimeSpan? ReliableUpTo { get; init; }

    /// <summary>
    /// The part of this that a caller can also learn without loading anything.
    /// </summary>
    /// <remarks>Projects the same limits for warnings before and after loading.</remarks>
    public SpeakerLabellerLimits Limits => new()
    {
        Name = ModelId ?? EngineName,
        SupportsFixedSpeakerCount = SupportsFixedSpeakerCount,
        MaxSpeakers = MaxSpeakers,
        SupportsCapacityRecheck = SupportsCapacityRecheck,
        ReliableUpTo = ReliableUpTo,
    };
}

/// <summary>
/// Says who is speaking when. The one abstraction the rest of the application knows about for
/// diarisation: no detail of sherpa-onnx, ONNX Runtime or anything else may leak through it, for
/// the same reason <see cref="ITranscriptionEngine"/> hides transcribe.cpp — the engine behind it is
/// still being chosen by measurement, and the choice must stay one project's business.
/// </summary>
/// <remarks>
/// A labeller reads the audio itself and returns turns on the file's timeline. It does not see the
/// transcript: attributing words to turns is a pure post-step (<see cref="SpeakerAssignment"/>),
/// so the ASR engine and the labeller stay independently testable and independently replaceable.
/// Both audio sources this product has are single-read, so a caller opens the file a second time
/// for the labeller — a second decode, and a cost only the opt-in pays.
/// </remarks>
public interface ISpeakerLabeller : IAsyncDisposable
{
    SpeakerLabellerCapabilities Capabilities { get; }

    /// <summary>Loads the model. Idempotent, expensive, never on a UI thread.</summary>
    ValueTask LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Labels a whole source. Returns every turn found, in time order, with the labeller's own
    /// speaker labels; overlapping turns of different speakers are expected and welcome.
    /// </summary>
    Task<IReadOnlyList<SpeakerTurn>> LabelAsync(
        IAudioSource audio,
        SpeakerLabellingOptions options,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken ct = default);
}
