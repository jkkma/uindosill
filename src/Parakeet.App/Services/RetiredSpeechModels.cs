namespace Parakeet.App.Services;

/// <summary>Speech weights from older Uindosill builds or source previews.</summary>
internal static class RetiredSpeechModels
{
    internal const string Parakeet = "tdt-0.6b-v3-f16.gguf";
    internal const string ParakeetJapanese = "parakeet-tdt_ctc-0.6b-ja.q8_0.gguf";
    internal const string CohereF16 = "cohere-transcribe-2.0-F16.gguf";

    internal static IReadOnlyList<string> FileNames { get; } = [Parakeet, ParakeetJapanese, CohereF16];

    internal static string? LabelFor(string fileName) => fileName.ToLowerInvariant() switch
    {
        Parakeet => "Retired Parakeet speech model",
        ParakeetJapanese => "Retired Parakeet Japanese speech model",
        "cohere-transcribe-2.0-f16.gguf" => "Retired Cohere Transcribe 2 F16 speech model",
        _ => null,
    };
}
