using System.Net;
using System.Text.Json;
using Parakeet.Core.Answers;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer.Tests;

public sealed class SummaryTokenBudgetTests
{
    private static AskRequest Request(SummaryStage stage, AnswerMode mode = AnswerMode.MapReduce) => new()
    {
        Question = "Summarize the recording",
        Transcript = new TranscriptDocument { Segments = [] },
        SummaryStage = stage,
        Mode = mode,
    };

    [Fact]
    public void GenerationBudgetsUseTheCorrectDefaultAndRejectOverflow()
    {
        var options = new LlamaServerOptions { ModelPath = "test-model.gguf" };
        Assert.Equal(2_048, LlamaServerAnswerEngine.GenerationTokenBudget(Request(SummaryStage.Synthesis), options));
        foreach (var stage in new[] { SummaryStage.None, SummaryStage.Section, SummaryStage.Reduction })
        {
            Assert.Equal(1_024, LlamaServerAnswerEngine.GenerationTokenBudget(Request(stage), options));
        }

        var overflowingOptions = options with
        {
            MaxSummaryTokens = int.MaxValue,
            ThinkBeforeAnswer = true,
            ThinkingBudgetTokens = 1,
        };
        Assert.Throws<OverflowException>(() =>
            LlamaServerAnswerEngine.GenerationTokenBudget(Request(SummaryStage.Synthesis), overflowingOptions));
    }

    [Theory]
    [InlineData(false, 317, 613)]
    [InlineData(true, 444, 740)]
    public void ExplicitCapsReachTheRequestWithoutBeingRaisedToADefault(
        bool thinking, int expectedSummaryTokens, int expectedOtherTokens)
    {
        var options = new LlamaServerOptions
        {
            ModelPath = "test-model.gguf",
            MaxSummaryTokens = 317,
            MaxAnswerTokens = 613,
            ThinkBeforeAnswer = thinking,
            ThinkingBudgetTokens = 127,
        };
        var requests = new[]
        {
            Request(SummaryStage.None, AnswerMode.Retrieval),
            Request(SummaryStage.None, AnswerMode.WholeTranscript),
            Request(SummaryStage.None, AnswerMode.Survey),
            Request(SummaryStage.None),
            Request(SummaryStage.Section),
            Request(SummaryStage.Reduction),
            Request(SummaryStage.Synthesis),
        };
        foreach (var request in requests)
        {
            var expected = request.SummaryStage == SummaryStage.Synthesis
                ? expectedSummaryTokens : expectedOtherTokens;
            var budget = LlamaServerAnswerEngine.GenerationTokenBudget(request, options);
            Assert.Equal(expected, budget);
            using var body = JsonDocument.Parse(LlamaServerAnswerEngine.BuildRequestBody("rules", "source", null, budget));
            Assert.Equal(expected, body.RootElement.GetProperty("max_tokens").GetInt32());

            const int context = 4_096;
            var inputFits = context - budget;
            LlamaServerPromptBudget.EnsureFits(inputFits, budget, context);
            var overflow = Assert.Throws<AnswerContextExceededException>(() =>
                LlamaServerPromptBudget.EnsureFits(inputFits + 1, budget, context));
            Assert.Equal(context, overflow.AvailableTokens);
            Assert.Equal(context + 1L, overflow.RequiredTokens);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AFinalSummaryNeedsAPositiveAnswerCap(int cap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LlamaServerOptions
        {
            ModelPath = "test-model.gguf", MaxSummaryTokens = cap,
        });
    }

    [Fact]
    public async Task PromptPreflightDistinguishesTimeoutFromCallerCancellation()
    {
        var testToken = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromMilliseconds(250);
        var safety = TimeSpan.FromSeconds(5);
        var postedToTokenizer = false;
        using var client = CreateClient(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1/chat/completions/input_tokens":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/apply-template":
                    return JsonResponse("""{"prompt":"Rendered chat prompt"}""");
                case "/tokenize":
                    postedToTokenizer = true;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        Assert.Equal("Rendered chat prompt", body.RootElement.GetProperty("content").GetString());
                        Assert.True(body.RootElement.GetProperty("add_special").GetBoolean());
                        Assert.True(body.RootElement.GetProperty("parse_special").GetBoolean());
                    }
                    return JsonResponse("""{"tokens":[4,5,6]}""");
                default:
                    return await StallAsync(ct);
            }
        });

        var count = await LlamaServerPromptBudget.CountInputTokensAsync(client, [], testToken);
        Assert.Equal(3, count);
        Assert.True(postedToTokenizer);

        var startupTimeout = await Assert.ThrowsAsync<TimeoutException>(() =>
            LlamaServerProcess.CheckStartupAsync(
                    client, _ => Task.CompletedTask, true, timeout, () => "child log", testToken)
                .WaitAsync(safety, testToken));
        Assert.Contains("/props", startupTimeout.Message, StringComparison.Ordinal);
        Assert.Contains("child log", startupTimeout.Message, StringComparison.Ordinal);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalledFallback = CreateClient((request, ct) => request.RequestUri!.AbsolutePath switch
        {
            "/v1/chat/completions/input_tokens" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
            "/apply-template" => Task.FromResult(JsonResponse("""{"prompt":"Rendered chat prompt"}""")),
            _ => StallAsync(ct, entered),
        });

        var countTimeout = await Assert.ThrowsAsync<TimeoutException>(() =>
            LlamaServerPromptBudget.CountInputTokensBeforeDeadlineAsync(stalledFallback, [], timeout, testToken)
                .WaitAsync(safety, testToken));
        Assert.Contains("counting the prompt tokens", countTimeout.Message, StringComparison.Ordinal);
        Assert.True(entered.Task.IsCompletedSuccessfully);

        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        var pendingCount = LlamaServerPromptBudget.CountInputTokensAsync(stalledFallback, [], caller.Token);
        await entered.Task.WaitAsync(safety, testToken);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingCount.WaitAsync(safety, testToken));

        using var startupCaller = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        var propsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalledProps = CreateClient((_, ct) => StallAsync(ct, propsEntered));
        var pendingStartup = LlamaServerProcess.CheckStartupAsync(
            stalledProps, _ => Task.CompletedTask, true, safety, () => string.Empty, startupCaller.Token);
        await propsEntered.Task.WaitAsync(safety, testToken);
        await startupCaller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingStartup.WaitAsync(safety, testToken));
    }

    private static HttpClient CreateClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new TestHttpHandler(send))
        {
            BaseAddress = new Uri("http://127.0.0.1/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static async Task<HttpResponseMessage> StallAsync(CancellationToken ct, TaskCompletionSource? entered = null)
    {
        entered?.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("The server stalled.");
    }

    private sealed class TestHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
