namespace Parakeet.Core.Retrieval;

/// <summary>Embeds one complete query or transcript passage using the same local model.</summary>
public interface IEmbeddingProvider
{
    Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct);
}
