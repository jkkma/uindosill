using Parakeet.App.Services;
using Parakeet.Core.Diarisation;
using Parakeet.Core.Models;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Tidying;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;

namespace Parakeet.App.Tests;

/// <summary>Common provider members for tests that control loading or release.</summary>
internal abstract class TestEngineProvider(IEngineProvider? inner = null) : IEngineProvider
{
    private const string DisabledReason = "Not part of this test.";

    public virtual bool IsModelAvailable(EngineSelection selection) => inner?.IsModelAvailable(selection) ?? true;

    public virtual ITranscriptionEngine Create(EngineSelection selection) =>
        inner?.Create(selection) ?? throw new InvalidOperationException("This test provider must create its own engine.");

    public bool SupportsSpeakerLabelling => inner?.SupportsSpeakerLabelling ?? false;
    public ISpeakerLabeller? CreateSpeakerLabeller() => inner?.CreateSpeakerLabeller();
    public SpeakerLabellerLimits? SpeakerLimits => inner?.SpeakerLimits;
    public bool SupportsDiariserBatchSize => inner?.SupportsDiariserBatchSize ?? false;
    public bool DiariserRunsInTorch => inner?.DiariserRunsInTorch ?? false;
    public string? DiarisationModelDirectory => inner?.DiarisationModelDirectory;

    public Task<IReadOnlyList<string>?> AvailableDiariserProvidersAsync(CancellationToken ct = default) =>
        inner?.AvailableDiariserProvidersAsync(ct) ?? Task.FromResult<IReadOnlyList<string>?>(null);

    public string? DescribeLabeller(ISpeakerLabeller labeller) => inner?.DescribeLabeller(labeller);
    public string? DescribeTranslator(ITranscriptTranslator translator) => inner?.DescribeTranslator(translator);
    public string? DescribeUnavailable(ModelTask task) => inner is null ? DisabledReason : inner.DescribeUnavailable(task);
    public bool SupportsTranslation(ModelDescriptor? recogniser) => inner?.SupportsTranslation(recogniser) ?? false;

    public string? DescribeUnavailableTranslation(ModelDescriptor? recogniser) =>
        inner is null ? DisabledReason : inner.DescribeUnavailableTranslation(recogniser);

    public ITranscriptTranslator? CreateTranslator(ModelDescriptor? recogniser) => inner?.CreateTranslator(recogniser);
    public bool SupportsTidying => inner?.SupportsTidying ?? false;
    public ITranscriptTidier? CreateTidier() => inner?.CreateTidier();
    public bool SupportsNeuralSpeechDetection => inner?.SupportsNeuralSpeechDetection ?? false;
    public ISpeechDetector? CreateSpeechDetector() => inner?.CreateSpeechDetector();

    public virtual void ReleaseBackend() => inner?.ReleaseBackend();
}
