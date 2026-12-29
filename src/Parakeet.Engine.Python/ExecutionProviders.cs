using System.Text.Json;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.Python;

/// <summary>
/// Maps ONNX provider and torch device names reported by the sidecar.
/// </summary>
/// <remarks>
/// <para>Both engines share the capability protocol and its backend-name mapping.</para>
/// <para>
/// An unknown name deliberately maps to CPU so it makes no claim of acceleration.
/// </para>
/// </remarks>
internal static class ExecutionProviders
{
    /// <summary>Turns a provider name from the protocol into the backend it is.</summary>
    public static ComputeBackend Parse(string? value) => value switch
    {
        "cuda" => ComputeBackend.Cuda,
        "dml" => ComputeBackend.DirectMl,
        "webgpu" => ComputeBackend.WebGpu,
        _ => ComputeBackend.Cpu,
    };

    /// <summary>
    /// The providers <c>auto</c> tried and passed over before the one that loaded, each with the
    /// reason it did not build — empty when the first candidate built or the provider was named.
    /// </summary>
    /// <remarks>Both engines report provider fallbacks in the capabilities reply.</remarks>
    public static IReadOnlyList<string> ReadFellBackFrom(JsonElement capabilities)
    {
        if (!capabilities.TryGetProperty("fellBackFrom", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var reasons = new List<string>();
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } reason)
            {
                reasons.Add(reason);
            }
        }

        return reasons;
    }
}
