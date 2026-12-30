using System.Globalization;
using System.Runtime.InteropServices;
using Parakeet.Audio;
using Parakeet.Core.Audio;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere.Interop;
using static Parakeet.Engine.Cohere.Interop.NativeMethods;

namespace Parakeet.Engine.Cohere;

public sealed record NemotronDiarisationOptions
{
    public required string ModelPath { get; init; }
    public string? ModelId { get; init; }
    /// <summary>CPU, Vulkan, or null to select a backend automatically.</summary>
    public ComputeBackend? Backend { get; init; }
    /// <summary>A companion ASR workload's backend for shared native module registration.</summary>
    public ComputeBackend? RegistrationBackend { get; init; }
    public string? NativeDirectory { get; init; }
    public int Threads { get; init; }
    public bool DisableVulkanBFloat16 { get; init; } = true;
}

/// <summary>Local Nemotron 3 Diarization through transcribe.cpp's standalone DIARIZE role.</summary>
public sealed class NemotronSpeakerLabeller : ISpeakerLabeller
{
    public const string EngineId = "nemotron3_diar";
    public const string CatalogueModelId = "nemotron-3-diarization-q8_0";
    private const string EngineName = "Nemotron 3 Diarization (transcribe.cpp)";
    private const int InputRate = 16000;

    public static SpeakerLabellerLimits DeclaredLimits { get; } = new()
    {
        Name = CatalogueModelId,
        MaxSpeakers = 8,
        SupportsCapacityRecheck = true,
    };

    private readonly NemotronDiarisationOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ModelHandle? _model;
    private SpeakerLabellerCapabilities? _capabilities;
    private bool _disposed;

    public NemotronSpeakerLabeller(NemotronDiarisationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelPath);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Threads);
        if (options.Backend is not (null or ComputeBackend.Cpu or ComputeBackend.Vulkan))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Nemotron supports auto, CPU, and Vulkan.");
        }
        _options = options;
    }

    public SpeakerLabellerCapabilities Capabilities =>
        _capabilities ?? throw new InvalidOperationException("Load the speaker model before querying its capabilities.");

    public string? DeviceDescription { get; private set; }

    public async ValueTask LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _model ??= await Task.Run(() => Load(ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ModelHandle Load(CancellationToken ct)
    {
        if (!File.Exists(_options.ModelPath))
        {
            throw new FileNotFoundException($"Model file not found: {_options.ModelPath}", _options.ModelPath);
        }

        var requested = _options.Backend
            ?? TranscribeNativeLibrary.AutoDiarisationBackend(_options.NativeDirectory, _options.RegistrationBackend);
        var allowFallback = _options.Backend is null;
        var backend = TranscribeNativeLibrary.EnsureLoaded(requested, _options.NativeDirectory, allowFallback,
            () => NativeEnvironment.ConfigureVulkanBFloat16(_options.DisableVulkanBFloat16),
            _options.RegistrationBackend);
        TranscribeNativeLibrary.CheckDiarizeAbi();

        return CohereEngine.LoadWithCpuFallback(backend, allowFallback,
            candidate => OpenModel(_options.ModelPath, candidate, "", EngineName),
            model => FinishLoad(model, ct), ct);
    }

    private void FinishLoad(ModelHandle model, CancellationToken ct)
    {
        var arch = Marshal.PtrToStringUTF8(transcribe_model_arch_string(model));
        if (arch != EngineId)
        {
            throw new CohereException($"Expected a Nemotron 3 Diarization GGUF ({EngineId}), found '{arch}'.");
        }

        var backend = CohereEngine.ParseBackend(Marshal.PtrToStringUTF8(transcribe_model_backend(model)));
        if (backend is not (ComputeBackend.Cpu or ComputeBackend.Vulkan))
        {
            throw new CohereException($"The Nemotron model loaded on an unexpected backend ({backend}).");
        }
        if (_options.Backend is { } requested && backend != requested)
        {
            throw new CohereException($"Requested {requested} for Nemotron, but the model loaded on {backend}.");
        }

        transcribe_diarize_info_init(out var info);
        CheckDiarize(transcribe_diarize_get_info(model, ref info), "query the diarization model");
        if (info.SampleRate != InputRate || info.SupportsStreaming == 0 || info.MaxSpeakers != DeclaredLimits.MaxSpeakers)
        {
            throw new CohereException("The Nemotron model's diarization capabilities do not match the supported model.");
        }
        var device = transcribe_model_device(model);
        transcribe_device_info_init(out var deviceInfo);
        CheckDiarize(transcribe_device_get_info(device, ref deviceInfo), "identify the model device");

        ct.ThrowIfCancellationRequested();
        DeviceDescription = Marshal.PtrToStringUTF8(deviceInfo.Description);
        _capabilities = new SpeakerLabellerCapabilities
        {
            EngineName = EngineName,
            ModelId = _options.ModelId ?? Path.GetFileNameWithoutExtension(_options.ModelPath),
            Backend = backend.Value,
            MaxSpeakers = info.MaxSpeakers,
            SupportsCapacityRecheck = true,
        };
    }

    public async Task<IReadOnlyList<SpeakerTurn>> LabelAsync(
        IAudioSource audio,
        SpeakerLabellingOptions options,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        progress?.Report(new TranscriptionProgress { Stage = TranscriptionStage.LabellingSpeakers });
        await LoadAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(async () =>
            {
                long samples = 0;
                var turns = await RunAsync(_model!, async feed =>
                {
                    samples = await ReadPcmAsync(audio, feed, progress, ct).ConfigureAwait(false);
                    return samples;
                }, ct).ConfigureAwait(false);
                return await NemotronCapacityRecheck.RefineAsync(turns, samples, options,
                    blocks => RunAsync(_model!, feed =>
                    {
                        long length = 0;
                        foreach (var block in blocks)
                        {
                            feed(block.Span);
                            length += block.Length;
                        }
                        return Task.FromResult(length);
                    }, ct), progress, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static async Task<long> ReadPcmAsync(IAudioSource audio, Action<ReadOnlySpan<float>> feed,
        IProgress<TranscriptionProgress>? progress, CancellationToken ct)
    {
        var resampler = new Resampler(audio.SampleRate, InputRate);
        var converted = new List<float>();
        long sampleCount = 0;
        await foreach (var block in audio.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (resampler.IsIdentity)
            {
                feed(block.Span);
                sampleCount += block.Length;
            }
            else
            {
                converted.Clear();
                resampler.Process(block.Span, converted);
                feed(CollectionsMarshal.AsSpan(converted));
                sampleCount += converted.Count;
            }

            progress?.Report(new TranscriptionProgress
            {
                Stage = TranscriptionStage.LabellingSpeakers,
                Processed = AudioMath.SamplesToTime(sampleCount, InputRate),
                Total = audio.Duration,
            });
        }

        converted.Clear();
        resampler.Complete(converted);
        feed(CollectionsMarshal.AsSpan(converted));
        return sampleCount + converted.Count;
    }

    private async Task<IReadOnlyList<SpeakerTurn>> RunAsync(
        ModelHandle model, Func<Action<ReadOnlySpan<float>>, Task<long>> read, CancellationToken ct)
    {
        transcribe_diarize_session_params_init(out var parameters);
        parameters.Threads = _options.Threads;
        CheckDiarize(transcribe_diarize_session_init(model, parameters, out var session), "create a diarization session");
        var cancellation = GCHandle.Alloc(ct);
        try
        {
            InstallCancellation(session, cancellation);
            // The default preset uses the same context as the one-shot API. One stream keeps
            // speaker labels stable across the whole file while the host reads bounded blocks.
            CheckDiarize(transcribe_diarize_stream_begin(session, 0), "start diarization");
            var sampleCount = await read(block => Feed(session, block, ct)).ConfigureAwait(false);

            var status = transcribe_diarize_stream_flush(session);
            ct.ThrowIfCancellationRequested();
            CheckDiarize(status, "finish diarization");
            return ReadTurns(session, AudioMath.SamplesToTime(sampleCount, InputRate), Capabilities.MaxSpeakers!.Value);
        }
        finally
        {
            transcribe_diarize_session_free(session);
            cancellation.Free();
        }
    }

    private static unsafe void InstallCancellation(nint session, GCHandle cancellation) =>
        transcribe_diarize_set_abort_callback(session, &ShouldAbort, GCHandle.ToIntPtr(cancellation));

    private static unsafe void Feed(nint session, ReadOnlySpan<float> samples, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (samples.IsEmpty)
        {
            return;
        }
        fixed (float* pointer = samples)
        {
            var status = transcribe_diarize_stream_feed(session, pointer, samples.Length);
            ct.ThrowIfCancellationRequested();
            CheckDiarize(status, "process diarization audio");
        }
    }

    private static IReadOnlyList<SpeakerTurn> ReadTurns(nint session, TimeSpan duration, int maxSpeakers)
    {
        var count = transcribe_diarize_n_segments(session);
        var turns = new List<SpeakerTurn>(count);
        for (var i = 0; i < count; i++)
        {
            transcribe_speaker_segment_init(out var segment);
            CheckDiarize(transcribe_diarize_get_segment(session, i, ref segment), "read a speaker turn");
            if (segment.SpeakerId < 1 || segment.SpeakerId > maxSpeakers ||
                segment.StartMs < 0 || segment.EndMs < segment.StartMs)
            {
                throw new CohereException("The Nemotron model returned an invalid speaker turn.");
            }

            var start = TimeSpan.FromMilliseconds(segment.StartMs);
            var end = TimeSpan.FromMilliseconds(segment.EndMs);
            end = end > duration ? duration : end;
            if (end > start)
            {
                turns.Add(new SpeakerTurn
                {
                    Start = start,
                    End = end,
                    Speaker = segment.SpeakerId.ToString(CultureInfo.InvariantCulture),
                });
            }
        }

        // Native rows are grouped by speaker. The application contract is chronological.
        return turns.OrderBy(turn => turn.Start).ThenBy(turn => turn.End).ToArray();
    }

    private static void CheckDiarize(int status, string operation) => Check(status, operation, EngineName);

    public async ValueTask DisposeAsync()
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
    }
}
