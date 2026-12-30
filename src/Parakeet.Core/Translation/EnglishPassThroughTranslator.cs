using System.Runtime.CompilerServices;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Translation;

/// <summary>Copies known English segments without tokenization, rewriting or loading a model.</summary>
public sealed class EnglishPassThroughTranslator : ITranscriptTranslator
{
    public TranslatorCapabilities Capabilities { get; } = new()
    {
        EngineName = "English pass-through",
        TargetToken = null,
        PreservesWordTimings = true,
        SupportsCancellation = true,
        SourceLanguages = [TranslationTarget.LanguageTag],
    };

    public ValueTask LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<TranscriptSegment> TranslateAsync(
        IReadOnlyList<TranscriptSegment> segments,
        TranslationOptions options,
        IProgress<TranscriptionProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        await LoadAsync(ct).ConfigureAwait(false);

        foreach (var segment in segments)
        {
            ct.ThrowIfCancellationRequested();
            yield return segment;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
