using System.Buffers;
using System.Diagnostics;
using Parakeet.Core.Audio;
using System.Runtime.InteropServices;
using Parakeet.Audio;
using Parakeet.Core.Models;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere.Interop;
using static Parakeet.Engine.Cohere.Interop.NativeMethods;

namespace Parakeet.Engine.Cohere;

public sealed class CohereException : Exception
{
    public CohereException() { }
    public CohereException(string message) : base(message) { }
    public CohereException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed record CohereOptions
{
    public required string ModelPath { get; init; }
    public string? ModelId { get; init; }
    public string? Quantisation { get; init; }
    public ComputeBackend Backend { get; init; } = ComputeBackend.Vulkan;
    public bool AllowBackendFallback { get; init; } = true;
    public string? NativeDirectory { get; init; }
    public bool DisableVulkanBFloat16 { get; init; } = true;
    public bool WarmUp { get; init; } = true;
    public int BatchSize { get; init; } = 4;
}

/// <summary>Local Cohere Transcribe 2 inference through transcribe.cpp's offline batch API.</summary>
public sealed class CohereEngine : SegmentingTranscriptionEngine
{
    public const string VulkanDisableBFloat16Variable = "GGML_VK_DISABLE_BFLOAT16";
    private readonly CohereOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ModelHandle? _model;
    private EngineCapabilities _capabilities;
    private bool _disposed;

    public CohereEngine(CohereOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1);
        _options = options;
        _capabilities = new EngineCapabilities
        {
            EngineName = "Cohere Transcribe 2 (transcribe.cpp)",
            ModelId = options.ModelId ?? Path.GetFileNameWithoutExtension(options.ModelPath),
            Quantisation = options.Quantisation,
            Backend = null,
            SupportsWordTimestamps = true,
            SupportsBatchDecode = true,
            SupportsLanguageSelection = true,
            SupportsDecodeCancellation = true,
            SupportsThreadCount = true,
            Languages = ModelCatalog.Default.Recommended!.Languages,
        };
    }

    public override EngineCapabilities Capabilities => _capabilities;
    protected override int BatchSize => _options.BatchSize;
    public TimeSpan? WarmUpDuration { get; private set; }
    public bool VulkanBFloat16WorkaroundApplied { get; private set; }

    public override async ValueTask LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_model is not null)
            {
                return;
            }

            if (!File.Exists(_options.ModelPath))
            {
                throw new FileNotFoundException($"Model file not found: {_options.ModelPath}", _options.ModelPath);
            }

            // Warm up while still holding the gate. A failed or cancelled load must never
            // publish a half-initialised session to a second caller.
            _model = await Task.Run(() => Load(ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ModelHandle Load(CancellationToken ct)
    {
        if (_options.Backend == ComputeBackend.Vulkan && _options.DisableVulkanBFloat16
            && !NativeEnvironment.IsSet(VulkanDisableBFloat16Variable))
        {
            VulkanBFloat16WorkaroundApplied = NativeEnvironment.Set(VulkanDisableBFloat16Variable, "1");
        }

        var backend = TranscribeNativeLibrary.EnsureLoaded(_options.Backend, _options.NativeDirectory, _options.AllowBackendFallback);
        transcribe_model_load_params_init(out var p);
        p.Backend = backend;
        Check(transcribe_model_load_file(_options.ModelPath, p, out var model),
            $"load '{_options.ModelPath}' as a transcribe.cpp GGUF");
        try
        {
            var arch = Marshal.PtrToStringUTF8(transcribe_model_arch_string(model));
            if (arch != "cohere_v2")
            {
                throw new CohereException($"Expected a Cohere Transcribe 2 GGUF (cohere_v2), found '{arch}'.");
            }

            var actual = ParseBackend(Marshal.PtrToStringUTF8(transcribe_model_backend(model)));
            if (!_options.AllowBackendFallback && actual != _options.Backend)
            {
                throw new CohereException($"Requested {_options.Backend}, but the model loaded on {actual}.");
            }

            ct.ThrowIfCancellationRequested();
            if (_options.WarmUp)
            {
                var samples = new float[8000];
                AudioMath.FillDither(samples);
                var clip = new AudioSegment { Index = 0, Start = TimeSpan.Zero, SampleRate = 16000, Samples = samples };
                var start = Stopwatch.GetTimestamp();
                Decode(model, [clip], TranscriptionOptions.Default, ct);
                WarmUpDuration = Stopwatch.GetElapsedTime(start);
            }

            _capabilities = _capabilities with { Backend = actual };
            return model;
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    internal static ComputeBackend? ParseBackend(string? name)
    {
        if (name?.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase) == true) return ComputeBackend.Cuda;
        if (name?.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase) == true) return ComputeBackend.Vulkan;
        return string.Equals(name, "CPU", StringComparison.OrdinalIgnoreCase) ? ComputeBackend.Cpu : null;
    }

    protected override async ValueTask<IReadOnlyList<DecodedSegment>> DecodeAsync(
        IReadOnlyList<AudioSegment> batch, TranscriptionOptions options, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var model = _model ?? throw new InvalidOperationException("Load the model before decoding.");
            return await Task.Run(() => Decode(model, batch, options, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static ReadOnlyMemory<float> ToMono16K(AudioSegment segment)
    {
        if (segment.SampleRate == 16000) return segment.Samples;
        var resampler = new Resampler(segment.SampleRate);
        var samples = new List<float>();
        resampler.Process(segment.Samples.Span, samples);
        resampler.Complete(samples);
        return samples.ToArray();
    }

    [UnmanagedCallersOnly]
    private static byte ShouldAbort(nint state) =>
        GCHandle.FromIntPtr(state).Target is CancellationToken { IsCancellationRequested: true } ? (byte)1 : (byte)0;

    private static unsafe DecodedSegment[] Decode(
        ModelHandle model, IReadOnlyList<AudioSegment> batch, TranscriptionOptions options, CancellationToken ct)
    {
        if (options.Decoder != DecoderMode.Default || options.BeamSearch is not null)
        {
            throw new NotSupportedException("Cohere Transcribe 2 does not accept decoder head or beam search overrides.");
        }

        var session = model.Session(DecodeThreadPlanner.Recommended(options.ThreadCount));
        var pins = new MemoryHandle[batch.Count];
        var pointers = new nint[batch.Count];
        var lengths = new int[batch.Count];
        var language = options.Language?.Trim().ToLowerInvariant();
        transcribe_run_params_init(out var p);
        p.Timestamps = options.WordTimestamps ? 3 : 0; // WORD or NONE
        p.TranscriptStyle = 1; // VERBATIM. The optional cleanup pass needs the original speech.
        p.Language = Marshal.StringToCoTaskMemUTF8(language is null or "" or "auto" ? null : language);
        var cancellation = GCHandle.Alloc(ct);
        try
        {
            for (var i = 0; i < batch.Count; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var pcm = ToMono16K(batch[i]);
                pins[i] = pcm.Pin();
                pointers[i] = (nint)pins[i].Pointer;
                lengths[i] = pcm.Length;
            }

            transcribe_set_abort_callback(session, &ShouldAbort, GCHandle.ToIntPtr(cancellation));
            fixed (nint* pcm = pointers)
            fixed (int* sizes = lengths)
            {
                var status = transcribe_run_batch(session, (float**)pcm, sizes, batch.Count, p);
                ct.ThrowIfCancellationRequested();
                Check(status, "decode audio");
            }

            if (transcribe_batch_n_results(session) != batch.Count)
            {
                throw new CohereException("Unexpected number of results from transcribe.cpp.");
            }

            var results = new DecodedSegment[batch.Count];
            for (var i = 0; i < batch.Count; ++i)
            {
                Check(transcribe_batch_status(session, i), $"decode segment {batch[i].Index}");
                var text = Marshal.PtrToStringUTF8(transcribe_batch_full_text(session, i)) ?? "";
                var words = options.WordTimestamps ? ReadWords(session, i, batch[i].Duration) : [];
                results[i] = Result(text, words);
            }

            return results;
        }
        finally
        {
            transcribe_set_abort_callback(session, null, 0);
            cancellation.Free();
            Marshal.FreeCoTaskMem(p.Language);
            foreach (var pin in pins) pin.Dispose();
            GC.KeepAlive(model);
        }
    }

    // The alignment head may omit unaligned text or split a space-less sentence into tokens.
    // Subtitle and tidy consumers join words with spaces. Preserve the complete decoded text
    // and use segment timing whenever that reconstruction would change the transcript.
    internal static DecodedSegment Result(string text, IReadOnlyList<TranscriptWord> words) => new()
    {
        Text = text,
        Words = TranscriptSegment.WordsReproduceText(words, text) ? words : [],
    };

    private static TranscriptWord[] ReadWords(nint session, int index, TimeSpan duration)
    {
        var words = new TranscriptWord[transcribe_batch_n_words(session, index)];
        for (var i = 0; i < words.Length; i++)
        {
            transcribe_word_init(out var word);
            Check(transcribe_batch_get_word(session, index, i, ref word), "read word timestamps");
            words[i] = TimedWord(Marshal.PtrToStringUTF8(word.Text) ?? "", word.StartMs, word.EndMs, duration);
        }

        return words;
    }

    internal static TranscriptWord TimedWord(string text, long startMs, long endMs, TimeSpan duration)
    {
        // Alignment is on a 10 ms grid. The last frame can extend past a cut by a fraction of a frame.
        var start = Math.Clamp(startMs, 0, duration.TotalMilliseconds);
        return new TranscriptWord
        {
            Text = text,
            Start = TimeSpan.FromMilliseconds(start),
            End = TimeSpan.FromMilliseconds(Math.Clamp(endMs, start, duration.TotalMilliseconds)),
        };
    }

    public override async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _model?.Dispose();
            _model = null;
        }
        finally
        {
            _gate.Release();
        }

        GC.SuppressFinalize(this);
    }
}
