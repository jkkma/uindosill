using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Parakeet.Engine.LlamaServer;

/// <summary>The requested prompt and response exceed the server's available context.</summary>
public sealed class AnswerContextExceededException(int inputTokens, int generationTokens, int availableTokens)
    : InvalidOperationException(
        $"This request needs {inputTokens:N0} input tokens and room for {generationTokens:N0} generated tokens. " +
        $"The model has {availableTokens:N0} tokens available. Try Automatic mode, fewer evidence windows, or a shorter question.")
{
    public int AvailableTokens { get; } = availableTokens;
    public long RequiredTokens { get; } = (long)inputTokens + generationTokens;
}

internal static class LlamaServerPromptBudget
{
    internal static async Task<int> ReadContextSizeAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("props", ct).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, "read its available context", ct).ConfigureAwait(false);
        if (json.RootElement.TryGetProperty("default_generation_settings", out var settings)
            && ReadPositiveNumber(settings, "n_ctx") is { } context)
        {
            return context;
        }

        throw new InvalidOperationException("llama-server did not report its available context. Update the answering engine.");
    }

    internal static Task<int> CountInputTokensAsync(HttpClient client, byte[] requestBody, CancellationToken ct) =>
        CountInputTokensBeforeDeadlineAsync(client, requestBody, TimeSpan.FromSeconds(30), ct);

    internal static Task<int> CountInputTokensBeforeDeadlineAsync(
        HttpClient client, byte[] requestBody, TimeSpan timeout, CancellationToken ct) =>
        LlamaServerProcess.RunWithDeadlineAsync(
            deadline => CountInputTokensCoreAsync(client, requestBody, deadline),
            timeout, () => "llama-server timed out while counting the prompt tokens.", ct);

    private static async Task<int> CountInputTokensCoreAsync(HttpClient client, byte[] requestBody, CancellationToken ct)
    {
        using var request = JsonPost("v1/chat/completions/input_tokens", requestBody);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
        {
            using var json = await ReadJsonAsync(response, "count the prompt tokens", ct).ConfigureAwait(false);
            return ReadPositiveNumber(json.RootElement, "input_tokens")
                ?? throw new InvalidOperationException("llama-server did not return a prompt token count.");
        }

        // Older builds can still render the exact chat template and tokenize its prompt.
        using var templateRequest = JsonPost("apply-template", requestBody);
        using var templateResponse = await client.SendAsync(templateRequest, ct).ConfigureAwait(false);
        using var template = await ReadJsonAsync(templateResponse, "apply the model's chat template", ct)
            .ConfigureAwait(false);
        if (!template.RootElement.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("llama-server did not return a rendered chat prompt.");
        }

        using var tokenResponse = await client.PostAsJsonAsync("tokenize",
            new { content = prompt.GetString(), add_special = true, parse_special = true }, ct).ConfigureAwait(false);
        using var tokens = await ReadJsonAsync(tokenResponse, "tokenize the rendered chat prompt", ct).ConfigureAwait(false);
        if (!tokens.RootElement.TryGetProperty("tokens", out var array) || array.ValueKind != JsonValueKind.Array
            || array.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("llama-server did not return the rendered prompt's tokens.");
        }

        return array.GetArrayLength();
    }

    internal static void EnsureFits(int inputTokens, int generationTokens, int availableTokens)
    {
        if ((long)inputTokens + generationTokens > availableTokens)
        {
            throw new AnswerContextExceededException(inputTokens, generationTokens, availableTokens);
        }
    }

    internal static AnswerContextExceededException? ReadOverflow(JsonElement error, int generationTokens) =>
        error.ValueKind == JsonValueKind.Object
        && error.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.GetString() == "exceed_context_size_error"
        && ReadPositiveNumber(error, "n_prompt_tokens") is { } inputTokens
        && ReadPositiveNumber(error, "n_ctx") is { } availableTokens
            ? new AnswerContextExceededException(inputTokens, generationTokens, availableTokens)
            : null;

    internal static HttpRequestMessage JsonPost(string path, byte[] body)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new ByteArrayContent(body),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return message;
    }

    private static int? ReadPositiveNumber(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var amount) && amount > 0
            ? amount : null;

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"llama-server could not {operation} (HTTP {(int)response.StatusCode}). Check or update the answering engine.");
        }

        return await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
    }
}
