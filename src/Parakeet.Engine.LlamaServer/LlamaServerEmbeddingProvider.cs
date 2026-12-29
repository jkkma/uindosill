using System.Net.Http.Json;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>
/// Experimental Qwen3-Embedding adapter. The model and optional server are trusted local files,
/// never URLs or hub identifiers. This owns a separate child for one retrieval run.
/// </summary>
public sealed class LlamaServerEmbeddingProvider : IEmbeddingProvider, IAsyncDisposable
{
    private readonly LlamaServerProcess _server;

    private LlamaServerEmbeddingProvider(LlamaServerProcess server) => _server = server;

    public static async Task<LlamaServerEmbeddingProvider> StartAsync(
        string modelPath, string? serverPath, CancellationToken ct)
    {
        RequireLocalFile(modelPath, File.Exists);
        if (!string.Equals(Path.GetExtension(modelPath), ".gguf", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Expected a local embedding GGUF.", nameof(modelPath));
        }

        LlamaServerInstall install;
        if (string.IsNullOrWhiteSpace(serverPath))
        {
            install = LlamaServerLocator.TryFind()
                ?? throw new FileNotFoundException("No bundled llama-server was found.");
        }
        else
        {
            RequireLocalFile(serverPath, File.Exists);
            install = new LlamaServerInstall
            {
                ExecutablePath = serverPath,
                Directory = Path.GetDirectoryName(serverPath)!,
                Backend = ComputeBackend.Cpu,
            };
        }

        var options = new LlamaServerOptions
        {
            ModelPath = modelPath,
            ContextSize = 4096,
            BatchSize = 4096,
            PhysicalBatchSize = 4096,
            GpuLayers = install.Backend == ComputeBackend.Cpu ? 0 : 999,
        };
        var server = await LlamaServerProcess.StartAsync(install, options, ct, embeddings: true).ConfigureAwait(false);
        return new LlamaServerEmbeddingProvider(server);
    }

    public async Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        return await RequestAsync(_server.Client, text, isQuery, timeout.Token).ConfigureAwait(false);
    }

    internal static async Task<float[]> RequestAsync(HttpClient client, string text, bool isQuery, CancellationToken ct)
    {
        var input = isQuery
            ? "Instruct: Given a question, retrieve transcript passages that answer the question\nQuery: " + text
            : text;
        using var response = await client.PostAsJsonAsync("v1/embeddings",
            new { input, encoding_format = "float" }, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(ct).ConfigureAwait(false);
        return result?.Data is [{ Index: 0, Embedding: { Length: > 0 } vector }]
            ? vector
            : throw new InvalidDataException("Expected exactly one embedding.");
    }

    internal static void RequireLocalFile(string path, Func<string, bool> exists)
    {
        // Reject UNC and URI paths before invoking any filesystem APIs.
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal) || !exists(path))
        {
            throw new FileNotFoundException("An absolute local file path is required.");
        }
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private sealed record EmbeddingResponse(EmbeddingItem[]? Data);
    private sealed record EmbeddingItem(int? Index, float[]? Embedding);
}
