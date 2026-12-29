using System.Text.Json;
using Parakeet.Core.Tidying;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>
/// An <see cref="ITranscriptTidier"/> with its own bundled llama-server child and options.
/// </summary>
/// <remarks>
/// <para>
/// What comes back is a candidate and nothing more: <see cref="TidyContract"/> in the core is
/// what decides whether the transcript takes it, and this class has no way around that. The
/// prompt (<see cref="TidyPromptBuilder"/>) asks the model to obey the contract; the contract
/// checks that it did.
/// </para>
/// <para>
/// Several lines are in flight at once — the stage keeps <see cref="TidyOptions.Concurrency"/>
/// of them — so the child is started with that many slots
/// (<see cref="LlamaServerOptions.ParallelSlots"/>). The measurement ran four against the
/// server's own default of four; naming the number keeps the behaviour where it was measured
/// rather than where a later server build's default puts it.
/// </para>
/// <para>
/// Disposal terminates its child. A Windows kill-on-close job can guard host failure.
/// </para>
/// </remarks>
public sealed class LlamaServerTranscriptTidier : ITranscriptTidier
{
    private readonly LlamaServerOptions _options;
    private readonly LlamaServerChild _child;

    public LlamaServerTranscriptTidier(LlamaServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _child = new LlamaServerChild(options, readContextSize: false);
    }

    /// <summary>
    /// The context the tidy's child is started with: the spike's 8,192 in place of the answer
    /// engine's 16,384, shared across the slots — 2,048 per line in flight at four, against
    /// lines that measure a few hundred tokens with the instruction.
    /// </summary>
    public const int ContextSize = 8_192;

    /// <summary>
    /// A tidier over <paramref name="modelPath"/> at the flags the tidy was measured with: the
    /// engine's own arguments, the spike's context, as many slots as lines in flight, and the
    /// drafting head beside the weights when there is one — worth 1.8–2.1x on decode here, where
    /// a rewrite mostly copies its input (docs/UNPROVEN.md). One place, so the command line and
    /// the window start the same child.
    /// </summary>
    public static LlamaServerTranscriptTidier Create(
        string modelPath, ComputeBackend? backend, string? serverRoot, int concurrency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);

        return new LlamaServerTranscriptTidier(new LlamaServerOptions
        {
            ModelPath = modelPath,
            Backend = backend,
            ServerRoot = serverRoot,
            ContextSize = ContextSize,
            ParallelSlots = concurrency,
            DraftModelPath = DraftModelLocator.FindBeside(modelPath),
        });
    }

    /// <summary>The child's log tail, for diagnostics.</summary>
    public string? ServerOutputTail => _child.Server?.OutputTail;

    public TidierCapabilities Capabilities => new()
    {
        EngineName = "llama-server",
        ModelId = Path.GetFileNameWithoutExtension(_options.ModelPath),
        Backend = _child.Backend,
        Quantisation = LlamaServerAnswerEngine.TryReadQuantisation(Path.GetFileName(_options.ModelPath)),
    };

    public ValueTask LoadAsync(CancellationToken ct = default) => _child.LoadAsync(this, ct);

    public async Task<string> TidyLineAsync(string line, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(line);
        _child.ThrowIfDisposed(this);

        if (_child.Server is not { } server)
        {
            throw new InvalidOperationException("Tidy before load. Call LoadAsync first.");
        }

        if (server.HasExited)
        {
            throw new InvalidOperationException(
                "llama-server died while idle. Its last lines:\n"
                + await server.DrainedOutputTailAsync().ConfigureAwait(false));
        }

        var maxTokens = TidyPromptBuilder.MaxTokensFor(line);

        using var message = LlamaServerPromptBudget.JsonPost("v1/chat/completions", BuildRequestBody(line, maxTokens));

        HttpResponseMessage response;
        try
        {
            response = await server.Client.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException failure) when (server.HasExited)
        {
            throw new InvalidOperationException(
                "llama-server died mid-line. Its last lines:\n"
                + await server.DrainedOutputTailAsync().ConfigureAwait(false),
                failure);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"llama-server answered {(int)response.StatusCode} to /v1/chat/completions: {body}");
            }

            return ReadContent(body, maxTokens);
        }
    }

    /// <summary>
    /// The rewrite out of a non-streamed chat completion. A cap hit is refused rather than
    /// returned, because a line that ran to its cap stopped copying its input somewhere, and the
    /// half that came back would read as a tidied line.
    /// </summary>
    internal static string ReadContent(string body, int maxTokens)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(body);
        }
        catch (JsonException failure)
        {
            throw new InvalidOperationException("llama-server sent a reply that is not JSON.", failure);
        }

        using (parsed)
        {
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("llama-server's rewrite was not a JSON object.");
            }

            if (root.TryGetProperty("error", out var error))
            {
                throw new InvalidOperationException($"llama-server reported an error: {error.GetRawText()}");
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                throw new InvalidOperationException("llama-server's reply carried no choices.");
            }

            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("llama-server's rewrite choice was not a JSON object.");
            }

            if (choice.TryGetProperty("finish_reason", out var finish)
                && finish.ValueKind == JsonValueKind.String
                && finish.GetString() == "length")
            {
                throw new InvalidOperationException(
                    $"The rewrite hit its {maxTokens}-token cap before it finished, which a line that copies its input never does.");
            }

            if (!choice.TryGetProperty("message", out var reply)
                || reply.ValueKind != JsonValueKind.Object
                || !reply.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("llama-server's rewrite had no text in message.content.");
            }

            return (content.GetString() ?? string.Empty).Trim();
        }
    }

    /// <summary>
    /// The request, non-streamed: a line's rewrite is a second or two and there is nothing to
    /// draw while it arrives. Greedy, for the answer engine's reasons; <c>cache_prompt</c>
    /// because every request shares the instruction.
    /// </summary>
    internal static byte[] BuildRequestBody(string line, int maxTokens) =>
        LlamaServerAnswerEngine.BuildSharedRequestBody(TidyPromptBuilder.Instruction, line, maxTokens, stream: false);

    public ValueTask DisposeAsync() => _child.DisposeAsync();
}
