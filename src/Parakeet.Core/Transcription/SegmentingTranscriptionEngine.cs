using System.Diagnostics;
using System.Runtime.CompilerServices;
using Parakeet.Core.Audio;
using Parakeet.Core.Segmentation;

namespace Parakeet.Core.Transcription;

/// <summary>Text a decoder produced for one audio segment, timed relative to that segment.</summary>
public sealed record DecodedSegment
{
    public required string Text { get; init; }

    /// <summary>Words with segment-relative timings. Empty when the decoder reported none.</summary>
    public IReadOnlyList<TranscriptWord> Words { get; init; } = [];
}

/// <summary>
/// Everything an engine needs around the model: read the source, cut it into pieces the model
/// handles reliably, decode in batches, lift segment-relative timings onto the file timeline,
/// and report progress. Written once here, so the real engine only has to know how to decode
/// and the fake engine exercises this whole path in CI with no weights present.
/// </summary>
public abstract class SegmentingTranscriptionEngine : ITranscriptionEngine
{
    public abstract EngineCapabilities Capabilities { get; }

    /// <summary>Segments handed to one decode call. Larger batches trade latency for throughput.</summary>
    protected virtual int BatchSize => 4;

    public abstract ValueTask LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Decodes a batch. Implementations return one entry per input segment, in order, with
    /// segment-relative word timings.
    /// </summary>
    protected abstract ValueTask<IReadOnlyList<DecodedSegment>> DecodeAsync(
        IReadOnlyList<AudioSegment> batch,
        TranscriptionOptions options,
        CancellationToken ct);

    /// <summary>
    /// Called once after the whole source has been segmented. Lets an implementation surface
    /// what segmentation saw — a file that is not silent but produced no segments is a result
    /// the user has to be told about, not an empty transcript.
    /// </summary>
    protected virtual void OnSegmentationCompleted(SegmentationReport report)
    {
        LastSegmentationReport = report;
    }

    /// <summary>Report from the most recent <see cref="TranscribeAsync"/> call, if any.</summary>
    public SegmentationReport? LastSegmentationReport { get; private set; }

    /// <summary>
    /// Time spent inside <see cref="DecodeAsync"/> over the most recent <see cref="TranscribeAsync"/>
    /// call, summed across its batches — the model's own share of the pass, as distinct from the
    /// wall-clock figure a caller takes around the whole of it.
    /// </summary>
    /// <remarks>
    /// The adapter's 16 kHz conversion counts towards decode time. Reading, mixing
    /// and cutting the source happen before the call and count towards wall time only.
    /// </remarks>
    public TimeSpan? LastDecodeDuration { get; private set; }

    public async IAsyncEnumerable<TranscriptSegment> TranscribeAsync(
        IAudioSource audio,
        TranscriptionOptions options,
        IProgress<TranscriptionProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        LastDecodeDuration = TimeSpan.Zero;

        await LoadAsync(ct).ConfigureAwait(false);

        // A requested cap can shorten the decoder's window, never extend it.
        var limit = Capabilities.MaxSingleDecodeLength;
        if (options.MaxSegmentLength > limit)
        {
            options = options with { MaxSegmentLength = limit };
        }

        var vad = options.SegmentationOptions();

        // One detector stream per recording, at the recording's own rate, closed with it: the
        // detector keeps context and state across windows, and two files sharing one stream would
        // have the second's first second judged in the light of the first's last.
        using var detectorStream = vad.Enabled ? options.SpeechDetector?.Open(audio.SampleRate) : null;
        var segmenter = new StreamingSegmenter(audio.SampleRate, vad, detectorStream);

        var batchSize = BatchSize;
        var batch = new List<AudioSegment>(batchSize);
        var segmentsDecoded = 0;

        progress?.Report(new TranscriptionProgress
        {
            Stage = TranscriptionStage.Reading,
            Total = audio.Duration,
        });

        await foreach (var segment in ReadSegmentsAsync().ConfigureAwait(false))
        {
            batch.Add(segment);
            if (batch.Count < batchSize)
            {
                continue;
            }

            await foreach (var result in DecodeBatchAsync(batch, options, audio.Duration, progress, ct).ConfigureAwait(false))
            {
                yield return result;
            }

            segmentsDecoded += batch.Count;
            batch.Clear();
        }

        var report = segmenter.CreateReport();
        OnSegmentationCompleted(report);

        if (batch.Count > 0)
        {
            await foreach (var result in DecodeBatchAsync(batch, options, audio.Duration, progress, ct).ConfigureAwait(false))
            {
                yield return result;
            }

            segmentsDecoded += batch.Count;
            batch.Clear();
        }

        progress?.Report(new TranscriptionProgress
        {
            Stage = TranscriptionStage.Finalising,
            Processed = audio.Duration ?? report.TotalAudio,
            Total = audio.Duration ?? report.TotalAudio,
            SegmentsCompleted = segmentsDecoded,
            SegmentsTotal = segmentsDecoded,
        });

        async IAsyncEnumerable<AudioSegment> ReadSegmentsAsync()
        {
            var completed = new List<AudioSegment>();
            await foreach (var block in audio.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                completed.Clear();
                segmenter.Push(block.Span, completed);
                foreach (var segment in completed)
                {
                    yield return segment;
                }
            }

            // The final partial frame can force a cap cut and leave a separate tail.
            // Feed both through the same batch limit as segments emitted during the read.
            ct.ThrowIfCancellationRequested();
            completed.Clear();
            segmenter.Flush(completed);
            foreach (var segment in completed)
            {
                yield return segment;
            }
        }
    }

    private async IAsyncEnumerable<TranscriptSegment> DecodeBatchAsync(
        List<AudioSegment> batch,
        TranscriptionOptions options,
        TimeSpan? total,
        IProgress<TranscriptionProgress>? progress,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Engines with a native abort hook also check this token during decode.
        ct.ThrowIfCancellationRequested();

        var snapshot = batch.ToArray();

        // Includes any resampling performed by the adapter on the segmented audio.
        var decodeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var decoded = await DecodeAsync(snapshot, options, ct).ConfigureAwait(false);
        LastDecodeDuration = (LastDecodeDuration ?? TimeSpan.Zero) + System.Diagnostics.Stopwatch.GetElapsedTime(decodeStarted);

        if (decoded.Count != snapshot.Length)
        {
            throw new InvalidOperationException(
                $"Engine returned {decoded.Count} results for {snapshot.Length} segments. " +
                "A batch decode that loses or invents entries silently corrupts the timeline.");
        }

        ct.ThrowIfCancellationRequested();

        for (var i = 0; i < snapshot.Length; i++)
        {
            var segment = snapshot[i];
            var result = decoded[i];
            var text = result.Text.Trim();

            if (text.Length > 0)
            {
                yield return new TranscriptSegment
                {
                    Start = segment.Start,
                    End = segment.End,
                    Text = text,
                    SourceSegmentIndex = segment.Index,
                    Words = result.Words.Count == 0
                        ? []
                        : [.. result.Words.Select(w => w.Shift(segment.Start))],
                };
            }

            progress?.Report(new TranscriptionProgress
            {
                Stage = TranscriptionStage.Decoding,
                Processed = segment.End,
                Total = total,
                SegmentsCompleted = segment.Index + 1,
            });
        }
    }

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
