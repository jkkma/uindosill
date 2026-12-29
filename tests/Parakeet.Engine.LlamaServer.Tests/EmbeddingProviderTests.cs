using System.Net;
using System.Text.Json;

namespace Parakeet.Engine.LlamaServer.Tests;

public class EmbeddingProviderTests
{
    [Fact]
    public void EmbeddingLaunchIsOfflineBoundToLoopbackAndSeparateFromChat()
    {
        var options = new LlamaServerOptions { ModelPath = "local.gguf" };
        var arguments = LlamaServerProcess.BuildArguments(options, 3456, "private.key", embeddings: true).ToList();

        Assert.Contains("--embedding", arguments);
        Assert.Contains("--offline", arguments);
        Assert.Contains("--no-webui", arguments);
        Assert.Equal("last", arguments[arguments.IndexOf("--pooling") + 1]);
        Assert.Equal("127.0.0.1", arguments[arguments.IndexOf("--host") + 1]);
        Assert.Equal("private.key", arguments[arguments.IndexOf("--api-key-file") + 1]);
        Assert.DoesNotContain("--jinja", arguments);
        Assert.DoesNotContain("--reasoning", arguments);
        Assert.DoesNotContain("--embedding", LlamaServerProcess.BuildArguments(options, 3456, "private.key"));
    }

    [Theory]
    [InlineData("model.gguf")]
    [InlineData("https://example.invalid/model.gguf")]
    [InlineData("//example.invalid/share/model.gguf")]
    [InlineData(@"\\example.invalid\share\model.gguf")]
    public async Task RejectsNonLocalAndRelativeInputsBeforeLookingForAFile(string model)
    {
        // A relative file may exist and even be readable. Locality is decided before probing it.
        var lookedUp = false;
        Assert.Throws<FileNotFoundException>(() => LlamaServerEmbeddingProvider.RequireLocalFile(model, _ =>
        {
            lookedUp = true;
            return true;
        }));
        Assert.False(lookedUp);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            LlamaServerEmbeddingProvider.StartAsync(model, null, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyTheQueryGetsTheInstruction()
    {
        var handler = new Handler("""{"data":[{"index":0,"embedding":[0.1,-0.3]}]}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8000/") };
        var passage = await LlamaServerEmbeddingProvider.RequestAsync(client, "Speech.", false, CancellationToken.None);
        Assert.Equal([0.1f, -0.3f], passage);
        Assert.Equal("Speech.", handler.Input);
        await LlamaServerEmbeddingProvider.RequestAsync(client, "Question?", true, CancellationToken.None);
        Assert.StartsWith("Instruct:", handler.Input, StringComparison.Ordinal);
        Assert.EndsWith("\nQuery: Question?", handler.Input, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"index":1,"embedding":[1]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[]}]}""")]
    public async Task RejectsMissingOrMismatchedResponses(string json)
    {
        using var client = new HttpClient(new Handler(json)) { BaseAddress = new Uri("http://127.0.0.1:8000/") };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LlamaServerEmbeddingProvider.RequestAsync(client, "Text", false, CancellationToken.None));
    }

    // Explicitly gated. This proves local model serving and protocol interoperability only.
    [Fact]
    public async Task LocalModelCanEmbedPassagesAndQuestionsWhenProvided()
    {
        var model = Environment.GetEnvironmentVariable("UINDOSILL_TEST_EMBEDDING_MODEL");
        if (string.IsNullOrEmpty(model))
        {
            Assert.Skip("Set UINDOSILL_TEST_EMBEDDING_MODEL to a local GGUF to test the real embedding server.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var provider = await LlamaServerEmbeddingProvider.StartAsync(model,
            Environment.GetEnvironmentVariable("UINDOSILL_TEST_EMBEDDING_SERVER"), timeout.Token);
        var passage = await provider.EmbedAsync("The train departs at noon.", false, timeout.Token);
        var query = await provider.EmbedAsync("When does the train leave?", true, timeout.Token);
        Assert.Equal(passage.Length, query.Length);
        Assert.True(passage.Length > 1);
        Assert.All(passage.Concat(query), value => Assert.True(float.IsFinite(value)));
        Assert.Contains(passage, value => value != 0);
        Assert.Contains(query, value => value != 0);
        Assert.NotEqual(passage, query);
    }

    private sealed class Handler(string json) : HttpMessageHandler
    {
        public string? Input { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/embeddings", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Input = body.RootElement.GetProperty("input").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
