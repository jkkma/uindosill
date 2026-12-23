using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Parakeet.Core.Answers;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>
/// <see cref="IAnswerEngine"/> over a bundled <c>llama-server</c> child process — the v2
/// language-model tier as decision 1 of `docs/V2-ASK-THE-TRANSCRIPT.md` decided it: the same
/// upstream release zips vendored under `native/`, started on a loopback port with an api-key,
/// spoken to over HTTP, and killed on exit. No struct layout crosses the process boundary; the
/// REST surface is the contract, and it changes far less often than `llama.h`.
/// </summary>
/// <remarks>
/// <para>
/// The stream this yields is the model's answer text: <c>AnswerParser</c> stays the single place
/// structure comes from. All asks use template-only greedy decode unless
/// <see cref="LlamaServerOptions.UseGrammar"/> is set. When selected, the grammar constrains
/// citation ids to the supplied source windows; parser and validator checks still run afterward.
/// Thinking mode (<see cref="LlamaServerOptions.ThinkBeforeAnswer"/>) reasons first with the
/// server's parser keeping the thinking out of this stream. Grammar and thinking never combine:
/// an eager grammar was measured shaping the think block itself.
/// </para>
/// <para>
/// Ownership: disposing this is what ends the child while the host lives — there is no finalizer
/// backstop, deliberately, because a finalizer that killed a process the host might still be
/// streaming from would trade a bounded leak for a race. The kill-on-close job is the backstop
/// for a host that dies without disposing anything.
/// </para>
/// </remarks>
public sealed partial class LlamaServerAnswerEngine : IAnswerEngine
{
    private readonly LlamaServerOptions _options;
    private readonly SemaphoreSlim _loading = new(1, 1);
    private LlamaServerInstall? _install;
    private LlamaServerProcess? _server;
    private int _availableContextTokens;
    private bool _disposed;

    public LlamaServerAnswerEngine(LlamaServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>The child's ggml log tail — model, KV and compute buffer lines included — for
    /// diagnostics and for the VRAM reading decision 4 wants beside the counters.</summary>
    public string? ServerOutputTail => _server?.OutputTail;

    public AnswerEngineCapabilities Capabilities => new()
    {
        EngineName = "llama-server",
        ModelId = Path.GetFileNameWithoutExtension(_options.ModelPath),
        Backend = (_install ?? LlamaServerLocator.TryFind(_options.Backend, _options.ServerRoot))?.Backend
            ?? _options.Backend
            ?? ComputeBackend.Cpu,
        Quantisation = TryReadQuantisation(Path.GetFileName(_options.ModelPath)),
        SupportsGrammar = true,
    };

    public async ValueTask LoadAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Serialised: the check below is check-then-act, and two racing loads would each start a
        // child of which only one could ever be killed again. The second caller waits, sees the
        // first one's server, and returns.
        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-checked under the semaphore: a dispose can land between the entry check and
            // here, and a load that proceeded past it would hand its child to an engine nothing
            // will ever dispose again.
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_server is { HasExited: false })
            {
                return;
            }

            if (_server is not null)
            {
                await _server.DisposeAsync().ConfigureAwait(false);
                _server = null;
            }

            _install = LlamaServerLocator.TryFind(_options.Backend, _options.ServerRoot)
                ?? throw new InvalidOperationException(
                    _options.Backend is { } wanted
                        ? $"No {LlamaServerLocator.BackendDirectoryName(wanted)} llama-server drop is vendored. Run scripts/vendor-llm-natives.ps1 -Backends {LlamaServerLocator.BackendDirectoryName(wanted)}."
                        : "No llama-server drop is vendored at all. Run scripts/vendor-llm-natives.ps1.");

            var server = await LlamaServerProcess.StartAsync(_install, _options, ct, readContextSize: true)
                .ConfigureAwait(false);
            _availableContextTokens = server.AvailableContextTokens!.Value;
            _server = server;
        }
        finally
        {
            _loading.Release();
        }
    }

    public async IAsyncEnumerable<string> AskAsync(
        AskRequest request,
        IProgress<AskProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_server is not { } server)
        {
            throw new InvalidOperationException("Ask before load. Call LoadAsync first.");
        }

        // A loaded child that died while the panel sat idle — a driver reset, the CUDA-teardown
        // class this repository documents — is not "ask before load", and telling a user who did
        // load to call LoadAsync was a false notice with the real diagnostic dropped (found
        // 2026-08-30). The tail is the crash notice; the caller's recovery path reloads.
        if (server.HasExited)
        {
            throw new InvalidOperationException(
                "llama-server died while idle; the next question reloads it. Its last lines:\n"
                + await server.DrainedOutputTailAsync().ConfigureAwait(false));
        }

        // The abstain path is mechanical, not the model's to decide: an empty transcript, or an
        // ask handed no evidence at all — in any mode; the whole-transcript path passes windows
        // tiling the recording, and this engine builds none itself — is answered without a model
        // in the room, the same behaviour the fake promises (decision 6).
        if (request.Transcript.IsEmpty || request.Evidence.Count == 0)
        {
            yield return AnswerParser.AbstainSentinel;
            yield return "\n";
            yield break;
        }

        // The verbatim quote is retrieval's check and is dropped on the whole-transcript path —
        // the maintainer's decision, 2026-08-25, on what the two modes ask for. A retrieval bullet
        // answers a pointed question from a span, so a quote is a sentence really in it and the
        // substring check is the strongest guarantee this project has. An overview bullet is a
        // synthesis across minutes; forcing one sentence of it to be verbatim either
        // misrepresents the claim or picks a line so generic it verifies against anything, and
        // the check that passes then has checked nothing. Citation trust in this mode is
        // resolve-only: the id still names a real span the reader can click and hear.
        var requireQuote = _options.RequireQuote
            && request.Mode is not (AnswerMode.WholeTranscript or AnswerMode.Survey or AnswerMode.MapReduce);

        // Both modes open with a sentence answering the question — see AnswerPromptBuilder for
        // why retrieval gained one on 2026-08-25 — so the grammar admits one in both, since
        // prompt and grammar are two statements of one contract.
        var notesOnly = request.SummaryStage is SummaryStage.Section or SummaryStage.Reduction;
        var wantLead = !notesOnly;
        var allowAbstain = _options.AllowAbstain && !notesOnly;

        var (instruction, userContent) =
            AnswerPromptBuilder.BuildMessages(request, allowAbstain, requireQuote);

        // In thinking mode the grammar must stay home: an eager grammar constrains sampling
        // wherever the stream happens to be, and it was measured shaping the think block itself
        // — every grammar-legal token filed as reasoning, content empty (2026-08-16, re-measured
        // 2026-08-24). Citation trust in this mode is the parser's and validator's, post-hoc.
        var grammar = BuildCitationGrammar(request, _options, allowAbstain, requireQuote, wantLead);
        var maxTokens = GenerationTokenBudget(request, _options);

        // Count the same request with the model's own template and tokenizer before sending it.
        // The configured context may differ from the slot's available capacity.
        var requestBody = BuildRequestBody(instruction, userContent, grammar, maxTokens);
        var inputTokens = await LlamaServerPromptBudget.CountInputTokensAsync(server.Client, requestBody, ct)
            .ConfigureAwait(false);
        LlamaServerPromptBudget.EnsureFits(inputTokens, maxTokens, _availableContextTokens);

        // The chat endpoint, not /completion: the model's template supplies the turn structure
        // end-of-turn was trained against. The raw-prompt path was measured on 2026-08-24
        // leaving all four candidate models unable to stop — substance first, then grammar-legal
        // filler to the token cap (docs/UNPROVEN.md, the product-path gauntlet). `grammar` and
        // `return_progress` both work on this endpoint at the vendored build — probed before
        // this change, prompt_progress frames and grammar-shaped output observed.
        using var message = LlamaServerPromptBudget.JsonPost("v1/chat/completions", requestBody);

        using var response = await server.Client
            .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                && TryReadContextOverflow(body, maxTokens) is { } overflow)
            {
                throw overflow;
            }

            throw new InvalidOperationException(
                $"llama-server answered {(int)response.StatusCode} to /v1/chat/completions: {body}");
        }

        var generated = 0;
        var thinking = 0;
        var prefillTokens = 0;
        int? prefillTotal = null;
        var endedCleanly = false;
        string? finishReason = null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        // The loop advances by hand rather than await foreach so a transport failure can be told
        // apart by whether the child is still alive: a dead child's tail is the diagnostic, and a
        // raw socket exception would bury it.
        var payloads = SseReader.ReadPayloadsAsync(stream, ct).GetAsyncEnumerator(ct);
        await using var _ = payloads.ConfigureAwait(false);
        while (true)
        {
            string payload;
            try
            {
                if (!await payloads.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                payload = payloads.Current;
            }
            catch (Exception failure) when (failure is IOException or HttpRequestException && server.HasExited)
            {
                throw new InvalidOperationException(
                    "llama-server died mid-answer. Its last lines:\n"
                    + await server.DrainedOutputTailAsync().ConfigureAwait(false),
                    failure);
            }

            if (payload == "[DONE]")
            {
                endedCleanly = true;
                break;
            }

            // An empty data: line is SSE housekeeping, not a frame to parse.
            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            JsonDocument chunk;
            try
            {
                chunk = JsonDocument.Parse(payload);
            }
            catch (JsonException failure)
            {
                throw new InvalidOperationException(
                    $"llama-server sent a frame that is not JSON: '{Snippet(payload)}'.", failure);
            }

            using var parsed = chunk;
            var root = parsed.RootElement;

            // A slot-level failure — context overflow, an OOM the server survived — arrives as an
            // error frame with the process still alive, and swallowing it would parse whatever
            // came before as a truncated answer.
            if (root.TryGetProperty("error", out var error))
            {
                if (generated == 0 && LlamaServerPromptBudget.ReadOverflow(error, maxTokens) is { } overflow)
                {
                    throw overflow;
                }

                throw new InvalidOperationException(
                    $"llama-server reported an error mid-answer: {error.GetRawText()}");
            }

            // With return_progress on, prefill chunks carry how much of the prompt has been
            // processed — the wait the panel renders, 467.9 measured seconds at its worst.
            if (root.TryGetProperty("prompt_progress", out var prefill)
                && prefill.ValueKind == JsonValueKind.Object
                && prefill.TryGetProperty("processed", out var processed)
                && prefill.TryGetProperty("total", out var total))
            {
                prefillTokens = processed.GetInt32();
                prefillTotal = total.GetInt32();
                progress?.Report(new AskProgress
                {
                    PrefillTokens = prefillTokens,
                    PrefillTotalTokens = prefillTotal,
                    GeneratedTokens = generated,
                    ThinkingTokens = thinking,
                });
            }

            // Chat-completion chunks: the delta carries reasoning_content while the model
            // thinks — counted for progress, never yielded, so the panel can show activity
            // without the thinking ever reaching the parser — and content when it answers.
            // A non-null finish_reason is the clean end; [DONE] follows it.
            string? text = null;
            if (root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    if (delta.TryGetProperty("reasoning_content", out var thought)
                        && thought.ValueKind == JsonValueKind.String
                        && thought.GetString() is { Length: > 0 })
                    {
                        thinking++;
                        progress?.Report(new AskProgress
                        {
                            PrefillTokens = prefillTokens,
                            PrefillTotalTokens = prefillTotal,
                            GeneratedTokens = generated,
                            ThinkingTokens = thinking,
                        });
                    }

                    if (delta.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String
                        && content.GetString() is { Length: > 0 } piece)
                    {
                        generated++;
                        progress?.Report(new AskProgress
                        {
                            PrefillTokens = prefillTokens,
                            PrefillTotalTokens = prefillTotal,
                            GeneratedTokens = generated,
                            ThinkingTokens = thinking,
                        });
                        text = piece;
                    }
                }

                if (choice.TryGetProperty("finish_reason", out var finish)
                    && finish.ValueKind == JsonValueKind.String)
                {
                    finishReason = finish.GetString();
                    endedCleanly = true;
                }
            }

            if (text is not null)
            {
                yield return text;
            }

            if (endedCleanly)
            {
                break;
            }
        }

        if (server.HasExited)
        {
            throw new InvalidOperationException(
                "llama-server died mid-answer. Its last lines:\n"
                + await server.DrainedOutputTailAsync().ConfigureAwait(false));
        }

        // The stream closing with neither a stop chunk nor [DONE], under a child that still
        // lives, is a truncation — and a truncated stream parses as bullets, which is worse
        // than an error. What exact frames the vendored build emits around failure is still
        // the open observation docs/UNPROVEN.md owes; this only refuses the unambiguous case.
        if (!endedCleanly)
        {
            throw new InvalidOperationException(
                $"llama-server's answer stream ended before the answer did. Its last lines:\n{server.OutputTail}");
        }

        // "length" is the server saying the token cap cut the answer off, not that the answer
        // ended — and a capped stream parses as bullets, a half-sentence rendering as a complete
        // claim with no notice anywhere, which is the same failure the guard above refuses
        // (found 2026-08-30). The cap being reached by real models is in the record: the
        // product-path gauntlet's filler-to-the-cap runs.
        if (finishReason == "length")
        {
            if (notesOnly)
            {
                throw new SummaryNoteValidationException($"The note reached its {maxTokens}-token limit before it finished.");
            }

            throw new InvalidOperationException(
                $"The answer hit its {maxTokens}-token cap before it finished. A larger answer or "
                + "thinking budget is the fix; rendering the cut-off text as a complete answer is not.");
        }
    }

    private static AnswerContextExceededException? TryReadContextOverflow(string body, int generationTokens)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var error)
                ? LlamaServerPromptBudget.ReadOverflow(error, generationTokens)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first line of a payload, bounded, for an error message.</summary>
    private static string Snippet(string payload)
    {
        var line = payload.AsSpan();
        var newline = line.IndexOf('\n');
        if (newline >= 0)
        {
            line = line[..newline];
        }

        return line.Length > 160 ? string.Concat(line[..157], "…") : line.ToString();
    }

    /// <summary>
    /// Final synthesis has its own answer allowance. All other requests keep the ordinary
    /// answer cap, and thinking adds the same separately bounded allowance in either case.
    /// </summary>
    internal static int GenerationTokenBudget(AskRequest request, LlamaServerOptions options)
    {
        var answerTokens = request.SummaryStage == SummaryStage.Synthesis
            ? options.MaxSummaryTokens
            : options.MaxAnswerTokens;
        return checked(answerTokens + (options.ThinkBeforeAnswer ? options.ThinkingBudgetTokens : 0));
    }

    /// <summary>
    /// Every request retains the configured grammar preference. Explicitly constrained
    /// intermediate summary notes forbid uncited markers as well as unseen citation runs.
    /// Thinking keeps the eager grammar off because it would constrain the reasoning stream;
    /// post-hoc validation remains necessary in every mode.
    /// </summary>
    internal static string? BuildCitationGrammar(
        AskRequest request, LlamaServerOptions options,
        bool allowAbstain, bool requireQuote, bool wantLead)
    {
        if (options.ThinkBeforeAnswer || !options.UseGrammar)
        {
            return null;
        }

        return AnswerPromptBuilder.BuildGrammar(request.Evidence, allowAbstain, requireQuote, wantLead,
            allowUncited: request.SummaryStage is not (SummaryStage.Section or SummaryStage.Reduction));
    }

    /// <summary>
    /// The /v1/chat/completions request, written explicitly so the fields sent are the fields
    /// decided: <c>messages</c> because the model's template supplies the end-of-turn the
    /// raw-prompt path was measured to lack (2026-08-24), <c>cache_prompt</c> because a
    /// follow-up question re-uses the evidence prefix, and <c>return_progress</c> because the
    /// prefill wait must be drawable — its <c>prompt_progress</c> frames were probed working on
    /// this endpoint at the vendored build before the endpoint moved.
    /// </summary>
    internal static byte[] BuildRequestBody(
        string instruction, string userContent, string? grammar, int maxTokens = 1_024)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("messages");
            writer.WriteStartObject();
            writer.WriteString("role", "system");
            writer.WriteString("content", instruction);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", userContent);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteNumber("max_tokens", maxTokens);

            // **Greedy, in both modes — and the reason is now measured rather than argued.**
            //
            // Retrieval is extraction: a bullet's «…» has to be a literal substring of the cited
            // span, so diversity can only cost accuracy where the wanted output is a copy of the
            // source. Greedy is also reproducible, which is worth something in a product whose
            // promise is a checkable citation — measured 2026-08-27, two runs of thirteen
            // questions produced identical verified-quote and citation counts, and `top_k=1` at
            // temperature 0 produced byte-identical output to sending nothing at all, which is
            // the proof this is already argmax.
            //
            // **The whole-transcript mode was given the publisher's own sampling on 2026-08-27
            // and had it taken away again the same day, by the measurement that was supposed to
            // justify it.** The reason for the split was the record's "a 'give me a summary' ask
            // produced bullets of pure loop" (2026-08-25) — greedy trapped in a repetition
            // attractor. That does not reproduce on the path that ships: over four global
            // questions on a real transcript the greedy answers repeated **no 8-gram at all** and
            // cited across 97% of the recording, and three seeds of temperature 1.0 / top-p 0.95
            // / top-k 64 matched it exactly — 0.0% repetition, 97–100% coverage, every citation
            // resolving, every wall time inside the run-to-run noise. The loop the record
            // describes was seen under the grammar, which has been off by default since the day
            // it was written.
            //
            // So the split bought nothing measurable and cost determinism, and a behaviour change
            // needs evidence rather than an absent hazard. **What this does not establish** is
            // that sampling makes summaries no *better*: repetition and coverage are mechanical,
            // and how well a summary reads is not scored here or anywhere in this project.
            // docs/UNPROVEN.md carries that as the open item.
            writer.WriteNumber("temperature", 0);
            writer.WriteBoolean("stream", true);
            writer.WriteBoolean("cache_prompt", true);
            writer.WriteBoolean("return_progress", true);
            if (grammar is not null)
            {
                writer.WriteString("grammar", grammar);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The quantisation as the file name spells it — <c>Q8_0</c>, <c>UD-IQ4_XS</c>, <c>MXFP4</c> —
    /// or null when the name carries none. Provenance for the answer's provenance line, read from
    /// the one place the lab's GGUF files record it.
    /// </summary>
    internal static string? TryReadQuantisation(string fileName)
    {
        var match = QuantisationPattern().Match(fileName);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:UD-)?(?:I?Q[0-9](?:_[A-Z0-9]+)*|MXFP4(?:_MOE)?|NVFP4|BF16|F16|F32)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantisationPattern();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        // Serialised with the load, for the same reason the load serialises with itself: a
        // dispose landing mid-LoadAsync used to see no server yet, kill nothing, and dispose the
        // semaphore the loader was about to release — the started child leaked for as long as
        // the host lived, and the loader crashed on the disposed semaphore (found 2026-08-30).
        // Waiting here takes the semaphore after the loader's finally, so the child it started
        // is the one killed below.
        _disposed = true;
        await _loading.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_server is not null)
            {
                await _server.DisposeAsync().ConfigureAwait(false);
                _server = null;
            }
        }
        finally
        {
            _loading.Release();
            _loading.Dispose();
        }
    }
}
