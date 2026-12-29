using Parakeet.Core.Answers;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>
/// Where a mixture-of-experts model's expert weights are placed on the Vulkan backend.
/// </summary>
/// <remarks>
/// A dial with one measured end and one unmeasured one, which is why it is a setting rather than
/// a constant. <see cref="SystemMemory"/> is what the second machine needs — a UMA driver splits
/// its memory into two ~7.8 GiB heaps and a 26B-class mixture cannot load at all without it
/// (measured 2026-08-24, docs/UNPROVEN.md). <see cref="Device"/> is what a card with memory of
/// its own should want, and no machine here has measured it. On a dense model the override
/// matches no tensors and the choice costs nothing either way.
/// </remarks>
public enum MoeExpertPlacement
{
    /// <summary>From <see cref="VulkanDeviceProbe.Classify"/>: on a card, in system memory
    /// otherwise. What ships.</summary>
    Automatic = 0,

    /// <summary>On the GPU, whatever the loader reports.</summary>
    Device = 1,

    /// <summary>In system memory, whatever the loader reports.</summary>
    SystemMemory = 2,
}

/// <summary>How the child is started. Everything here becomes an argument or an environment.</summary>
public sealed record LlamaServerOptions
{
    /// <summary>The GGUF to load. The engine does not download models; the catalogue does.</summary>
    public required string ModelPath { get; init; }

    /// <summary>Which vendored drop to run, or null to take the best present per
    /// <see cref="LlamaServerLocator.ProbeOrder"/>.</summary>
    public ComputeBackend? Backend { get; init; }

    /// <summary>
    /// Where the server drops live, when not under the application's own directory — the lab
    /// scripts and the gated tests point this at a checkout's <c>native/win-x64/llm</c>.
    /// </summary>
    public string? ServerRoot { get; init; }

    /// <summary>
    /// The context window to allocate, in tokens. The default covers retrieval-mode evidence
    /// with room to spare; the whole-transcript path pays for what it reads in KV — the measured
    /// three-hour transcript is 51,712 tokens under the working candidate's template
    /// (docs/V2-ASK-THE-TRANSCRIPT.md, decision 2's correction block) — so the application sizes
    /// this to the open recording rather than to the largest transcript anyone might open.
    /// </summary>
    public int ContextSize { get; init; } = 16_384;

    /// <summary>Layers to offload; the default asks for all of them.</summary>
    public int GpuLayers { get; init; } = 999;

    /// <summary>
    /// The logical and physical prefill batches — <c>-b</c> and <c>-ub</c>. Larger than the
    /// server's own 2048 and 512 because prefill is where an answer's time goes.
    /// </summary>
    /// <remarks>
    /// Larger batches improved measured prefill without changing model input. Compute-buffer cost
    /// still depends on the machine and model (docs/UNPROVEN.md).
    /// </remarks>
    public int BatchSize { get; init; } = 4_096;

    /// <inheritdoc cref="BatchSize"/>
    public int PhysicalBatchSize { get; init; } = 2_048;

    /// <summary>`-fa on|off|auto`, or null for the server's own default. #26609 is why this
    /// exists: CUDA plus expert offload plus flash attention is a live crash until it closes.</summary>
    public string? FlashAttention { get; init; }

    /// <summary>
    /// A multi-token-prediction head to draft with, or null for ordinary one-token-at-a-time
    /// decoding. The file ships beside the weights it belongs to — `mtp-&lt;model&gt;.gguf` in the
    /// models folder — and <see cref="DraftModelLocator"/> is what pairs the two.
    /// </summary>
    /// <remarks>
    /// <para>The measured head accepted 71.7% of draft tokens. Prompt-lookup drafting gave no useful
    /// speedup. Drafting and slot batching can change output even under greedy decoding
    /// (docs/UNPROVEN.md and docs/GOTCHAS.md section 41).</para>
    /// <para>
    /// <b>It costs memory.</b> The head is ~0.5 GB resident, and on the second machine it took
    /// free system RAM from ~1.4 to ~0.89 GiB with the 26B loaded — still the fastest arm
    /// measured there, but the margin above the paging cliff is what it spends.
    /// </para>
    /// </remarks>
    public string? DraftModelPath { get; init; }

    /// <summary>
    /// Extra environment for the child. On Vulkan, <c>GGML_VK_DISABLE_BFLOAT16=1</c> is set by
    /// default unless this dictionary overrides it: the laptop's driver hangs at load without it
    /// (docs/UNPROVEN.md, *Upstream llama.cpp on the second machine*), a hang is strictly worse
    /// than the bf16 path being unavailable, and the child's environment costing one line is why
    /// the child-process design was chosen over in-process knobs.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Where a mixture's experts go on Vulkan. <see cref="MoeExpertPlacement.Automatic"/> asks
    /// the loader; <see cref="Environment"/> still overrides whatever this resolves to, because
    /// an explicit environment is the caller saying they know better than both.
    /// </summary>
    public MoeExpertPlacement ExpertPlacement { get; init; } = MoeExpertPlacement.Automatic;

    /// <summary>How long a load may take before it is a failure. A ~9 GB file is tens of seconds
    /// from a cold disk.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How many requests the child serves at once — <c>-np</c> — or null for the server's own
    /// default. The answer engine leaves it null: one question at a time. The tidy names four,
    /// the number its four-in-flight pass was measured against (docs/UNPROVEN.md, *Gemma 4 E4B
    /// as a transcript tidy*): the server chose four on its own that day, and naming it keeps the
    /// measured shape rather than whatever a later build's default is. The context is shared
    /// across the slots, so a tidy's 8,192 tokens is 2,048 per line in flight.
    /// </summary>
    public int? ParallelSlots { get; init; }

    /// <summary>
    /// Cap on answer tokens for ordinary requests and intermediate summary notes.
    /// Final <see cref="SummaryStage.Synthesis"/> uses <see cref="MaxSummaryTokens"/> instead.
    /// </summary>
    public int MaxAnswerTokens { get; init; } = 1_024;

    /// <summary>
    /// Positive cap on answer tokens for the final <see cref="SummaryStage.Synthesis"/> pass.
    /// A final overview combines notes across the recording and has its own allowance;
    /// section and reduction passes retain <see cref="MaxAnswerTokens"/>. The configured value
    /// is used exactly, even when smaller than <see cref="MaxAnswerTokens"/>.
    /// </summary>
    public int MaxSummaryTokens
    {
        get => _maxSummaryTokens;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxSummaryTokens = value;
        }
    }

    private readonly int _maxSummaryTokens = 2_048;

    /// <summary>
    /// Explicitly sets reasoning on or off. Thinking streams separately and cannot use an eager grammar.
    /// </summary>
    /// <remarks>The server's automatic mode can spend the answer token budget on reasoning.</remarks>
    public bool ThinkBeforeAnswer { get; init; }

    /// <summary>
    /// Nonnegative cap on reasoning tokens, sent as <c>--reasoning-budget</c> when
    /// <see cref="ThinkBeforeAnswer"/> is on. This is also added to the applicable answer cap
    /// (<see cref="MaxSummaryTokens"/> for final synthesis, otherwise <see cref="MaxAnswerTokens"/>)
    /// for the request's total generation cap, leaving room to answer after reasoning ends.
    /// Zero gives reasoning no token budget. The 2,048 default is a dial set from one measured
    /// point — the 9B closed a toy question's think block at ~550 tokens (2026-08-16) — not a
    /// measured optimum.
    /// </summary>
    public int ThinkingBudgetTokens
    {
        get => _thinkingBudgetTokens;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _thinkingBudgetTokens = value;
        }
    }

    private readonly int _thinkingBudgetTokens = 2_048;

    /// <summary>
    /// Constrain decoding to the citation grammar, applied only when
    /// <see cref="ThinkBeforeAnswer"/> is off. **Off by default — the maintainer's decision,
    /// 2026-08-25**, on the first real app sessions: under greedy decoding the grammar's
    /// free-text spans trap the model in repetition loops it cannot leave (docs/UNPROVEN.md),
    /// while the template-only configuration ran clean in every same-day measurement. Citation
    /// trust without the grammar is the parser's and validator's, post-hoc — an invented id
    /// renders unresolved instead of being unsamplable. The grammar remains the measured tool
    /// for models whose output does not terminate without it.
    /// </summary>
    public bool UseGrammar { get; init; }

    /// <summary>
    /// Admit the <c>NOT_IN_TRANSCRIPT</c> production. A measured dial, not a formality: with it
    /// a small model abstained on everything, without it it invented citations on the
    /// adversarial question. Per-model measurement decides; the honest default admits it.
    /// </summary>
    public bool AllowAbstain { get; init; } = true;

    /// <summary>Require a verbatim «quote» per bullet, for the validator's substring check.</summary>
    public bool RequireQuote { get; init; } = true;
}
