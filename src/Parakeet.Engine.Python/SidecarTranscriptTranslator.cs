using System.Runtime.CompilerServices;
using System.Text.Json;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;

namespace Parakeet.Engine.Python;

/// <summary>How the sidecar's translator is loaded and driven.</summary>
public sealed record SidecarTranslatorOptions
{
    /// <summary>The exported checkpoint directory: two graphs, two configs, five tokenizer files.</summary>
    public required string ModelDirectory { get; init; }

    /// <summary>Catalogue id, carried into the transcript's provenance beside the ASR model's.</summary>
    public string? ModelId { get; init; }

    /// <summary>Intra-op threads for the ONNX sessions, or 0 to let ONNX Runtime choose.</summary>
    public int IntraOpThreads { get; init; }

    /// <summary>
    /// Execution provider: <c>auto</c>, <c>cpu</c>, <c>cuda</c>, <c>webgpu</c> or <c>dml</c>.
    /// </summary>
    /// <remarks>
    /// <b>This changes the English, not only the speed.</b> Measured 2026-08-21 on 32 FLEURS
    /// es_419 sentences at beam 6: WebGPU returned the CPU's own translations on 32 of 32 at 1.30×
    /// the speed, CUDA on 240 of 240, and DirectML on <b>0</b> of 32 — its decoder falls into a
    /// repetition loop — while running 21.5× slower. <c>auto</c> is resolved inside the sidecar,
    /// because the only thing that knows whether a provider will initialise is the ONNX Runtime
    /// that would have to initialise it.
    /// </remarks>
    public string Provider { get; init; } = "auto";

    /// <summary>ONNX Runtime graph optimisation level, or null for the provider's default.</summary>
    public string? GraphOptimization { get; init; }

    /// <summary>
    /// BCP-47 tags the catalogue says this checkpoint reads. Empty when unconstrained or unknown.
    /// </summary>
    /// <remarks>
    /// Passed in rather than read from the model, because it is a claim about a list and claims
    /// belong in the catalogue where a release engineer can review one. The checkpoint's own card
    /// disclaims its coverage list in as many words.
    /// </remarks>
    public IReadOnlyList<string> SourceLanguages { get; init; } = [];

    /// <summary>
    /// The target token the catalogue declares for this checkpoint — <c>&gt;&gt;eng&lt;&lt;</c> for
    /// the many-to-one family, null for a single-direction one — when a catalogue entry is what is
    /// being loaded. Meaningful only while <see cref="HasDeclaredTargetToken"/> is true.
    /// </summary>
    /// <remarks>
    /// Checked at load against what the sidecar reads off the vocabulary, and a disagreement is
    /// refused rather than decoded: a catalogue that says an entry needs the token when its
    /// vocabulary has no such piece would have the token translated as text, and one that says it
    /// needs none when it does would get fluent German. Neither is an error anything downstream
    /// would see.
    /// </remarks>
    public string? DeclaredTargetToken { get; init; }

    /// <summary>
    /// True when <see cref="DeclaredTargetToken"/> is a declaration rather than merely unset. A
    /// checkpoint loaded from a bare directory has no catalogue entry to declare one, and the
    /// sidecar's reading of the vocabulary then stands alone.
    /// </summary>
    public bool HasDeclaredTargetToken { get; init; }
}

/// <summary>
/// Whether this machine's stack reproduces the translator the published figures describe.
/// </summary>
/// <remarks>
/// <para>
/// A count and the sentences behind it, not a boolean. "Parity failed" tells a user nothing they
/// can judge; the sentence that came back instead tells them at a glance whether they are looking
/// at a word of difference or at a decoder repeating one phrase for 512 tokens.
/// </para>
/// <para>Short reference sentences check exact output. Longer or unusual inputs still need a corpus gate.</para>
/// </remarks>
public sealed record TranslationParityResult
{
    public required bool Passed { get; init; }

    /// <summary>
    /// False when the check itself could not be run — the sidecar answered the <c>parity</c>
    /// request with an error rather than a verdict; <see cref="Reason"/> carries it, and the
    /// English is unverified rather than known wrong.
    /// </summary>
    public bool Ran { get; init; } = true;

    /// <summary>
    /// The sidecar's reason when the verdict is not a count — a fixture of the wrong length — or,
    /// when <see cref="Ran"/> is false, the error the check came back with.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>How many of the fixture's sentences came back exactly as the reference has them.</summary>
    public int Identical { get; init; }

    public int Total { get; init; }

    /// <summary>Up to three of the disagreements, each as expected-against-actual.</summary>
    public IReadOnlyList<string> Differing { get; init; } = [];

    /// <summary>
    /// The first sentence a run prints about this result, or null when the check passed. The
    /// callers add what the English is and what to do about it, because those differ between a
    /// command line with a flag to recommend and a window without one.
    /// </summary>
    public string? Describe()
    {
        if (!Ran)
        {
            return "WARNING: the check that compares this machine's translator against the reference could not be " +
                   $"run: {Reason ?? "the sidecar gave no reason"}.";
        }

        if (Passed)
        {
            return null;
        }

        if (Reason is { Length: > 0 } reason)
        {
            return $"WARNING: this machine's translator does not reproduce the reference: {reason}.";
        }

        var examples = Differing.Count > 0 ? " " + string.Join(" ", Differing) : string.Empty;
        return $"WARNING: this machine's translator reproduced {Identical} of {Total} of the reference's " +
               $"translations.{examples}";
    }
}

/// <summary>
/// Translation into English by Marian, run in the bundled Python.
/// </summary>
/// <remarks>
/// <para>The sidecar owns tokenization and generation. The host marks each source, enforces
/// token limits and yields each translated segment as it arrives.</para>
/// </remarks>
public sealed class SidecarTranscriptTranslator : ITranscriptTranslator
{
    /// <summary>
    /// The token every source must carry on the many-to-one family. One vocabulary entry, id 693,
    /// not three punctuation marks and a word.
    /// </summary>
    /// <remarks>The loaded vocabulary can require a target marker; a catalogue declaration must
    /// agree with the sidecar. Until then, use the declared token or the bare-directory default.</remarks>
    public const string EnglishTargetToken = ">>eng<<";

    /// <summary>The expected tokenizer limit until the sidecar reports it at load.</summary>
    private const int DeclaredMaxSourceTokens = 512;

    private readonly SidecarTranslatorOptions _options;
    private readonly PythonSidecar _sidecar;
    private readonly bool _ownsSidecar;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private bool _loaded;
    private bool _disposed;

    public SidecarTranscriptTranslator(SidecarTranslatorOptions options, PythonSidecar? sidecar = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelDirectory);

        _options = options;
        _ownsSidecar = sidecar is null;
        // The sidecar prepares its interpreter during StartAsync; constructing an engine on the
        // window's thread must not extract the first-use bundle synchronously.
        _sidecar = sidecar ?? new PythonSidecar();

        Capabilities = new TranslatorCapabilities
        {
            EngineName = "marian-onnx-python",
            ModelId = options.ModelId,

            // Report the requested backend until the sidecar resolves it at load.
            Backend = ExecutionProviders.Parse(options.Provider),
            TargetToken = options.HasDeclaredTargetToken ? options.DeclaredTargetToken : EnglishTargetToken,

            // Never told the source: the many-to-one family is told the target and nothing else,
            // and the single-direction one is told nothing at all. Both are what makes them
            // drivable by a pipeline that cannot detect what it just transcribed.
            RequiresSourceLanguage = false,
            PreservesWordTimings = false,

            // Cancellation prevents the next request; an in-flight decode runs to completion.
            SupportsCancellation = false,
            HonoursContext = false,

            MaxSourceTokens = DeclaredMaxSourceTokens,
            SourceLanguages = options.SourceLanguages,
            TargetLanguages = [TranslationTarget.LanguageTag],
        };
    }

    public TranslatorCapabilities Capabilities { get; private set; }

    /// <summary>The decode settings reported by the sidecar, or null before load.</summary>
    public string? DecodeDescription => Capabilities.DecodeDescription;

    public async ValueTask LoadAsync(CancellationToken ct = default)
    {
        if (_loaded)
        {
            // Loaded — but the child may have died since, on the labeller's terms: said here, at
            // once, rather than by the first segment's write. Not restarted.
            _sidecar.ThrowIfFaulted();
            return;
        }

        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                _sidecar.ThrowIfFaulted();
                return;
            }

            await _sidecar.StartAsync(ct).ConfigureAwait(false);

            var reply = await _sidecar.SendAsync("load", writer =>
            {
                writer.WriteString("engine", "translator");
                writer.WriteString("path", _options.ModelDirectory);
                writer.WriteString("modelId", _options.ModelId ?? string.Empty);
                writer.WriteNumber("threads", _options.IntraOpThreads);
                writer.WriteString("provider", _options.Provider);
                if (_options.GraphOptimization is { Length: > 0 } level)
                {
                    writer.WriteString("graphOptimization", level);
                }
            }, null, ct).ConfigureAwait(false);

            Apply(reply.GetProperty("capabilities"));
            ApplyTargetToken(reply.GetProperty("capabilities"));

            // Driver-specific output differences need checking on each non-CPU load, so compare
            // a few sentences against the committed reference before translating.
            if (Capabilities.Backend != ComputeBackend.Cpu)
            {
                Parity = await CheckParityAsync(ct).ConfigureAwait(false);
            }

            _loaded = true;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// The parity check's result, or null when it was not run — which is the CPU case, since the
    /// CPU is what everything else is compared against.
    /// </summary>
    public TranslationParityResult? Parity { get; private set; }

    /// <summary>
    /// The providers <c>auto</c> tried and passed over before the one that loaded, each with the
    /// reason it did not build. Empty when the first candidate built, or when the provider was
    /// named — a named provider is never fallen back from.
    /// </summary>
    public IReadOnlyList<string> FellBackFrom { get; private set; } = [];

    private async Task<TranslationParityResult?> CheckParityAsync(CancellationToken ct)
    {
        JsonElement reply;
        try
        {
            reply = await _sidecar.SendAsync(
                "parity", writer => writer.WriteString("engine", "translator"), null, ct).ConfigureAwait(false);
        }
        catch (PythonEngineException exception)
        {
            // A failed parity request leaves the output unverified and carries its diagnostic.
            return new TranslationParityResult { Passed = false, Ran = false, Reason = exception.Message };
        }

        if (!reply.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True)
        {
            // A missing fixture leaves output unverified for the reason reported by the sidecar.
            var missing = reply.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String
                ? why.GetString()
                : "the sidecar has no parity fixture for this checkpoint";
            return new TranslationParityResult { Passed = false, Ran = false, Reason = missing };
        }

        var differing = new List<string>();
        if (reply.TryGetProperty("differing", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var expected = row.TryGetProperty("expected", out var e) ? e.GetString() : null;
                var actual = row.TryGetProperty("actual", out var a) ? a.GetString() : null;
                differing.Add($"expected \"{expected}\", got \"{actual}\"");
            }
        }

        return new TranslationParityResult
        {
            Passed = reply.TryGetProperty("passed", out var passed) && passed.ValueKind == JsonValueKind.True,
            Reason = reply.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()
                : null,
            Identical = reply.TryGetProperty("identical", out var same) && same.ValueKind == JsonValueKind.Number
                ? same.GetInt32()
                : 0,
            Total = reply.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number
                ? total.GetInt32()
                : 0,
            Differing = differing,
        };
    }

    /// <summary>
    /// What the vocabulary says about the target token, held to what the catalogue declared.
    /// </summary>
    /// <remarks>
    /// The sidecar answers <c>targetToken</c> with the token when the loaded vocabulary holds it as
    /// one piece and null when it does not. A declaration that disagrees is refused here, before a
    /// single source is built, because both wrong answers decode without complaint: a token the
    /// vocabulary lacks is tokenised as text and translated, and a token withheld from a
    /// many-to-one checkpoint returns its first declared target. A sidecar that does not answer at
    /// all — one older than the field — leaves the declaration standing, which is what it would
    /// have done anyway.
    /// </remarks>
    private void ApplyTargetToken(JsonElement capabilities)
    {
        if (!capabilities.TryGetProperty("targetToken", out var token))
        {
            return;
        }

        var reported = token.ValueKind == JsonValueKind.String ? token.GetString() : null;
        if (reported is { Length: 0 })
        {
            reported = null;
        }

        if (_options.HasDeclaredTargetToken && !string.Equals(reported, _options.DeclaredTargetToken, StringComparison.Ordinal))
        {
            var declared = _options.DeclaredTargetToken is { } d ? $"'{d}'" : "no target token";
            var found = reported is { } r ? $"'{r}'" : "no such token";
            throw new PythonSidecarException(
                $"The catalogue declares that '{Capabilities.ModelId ?? _options.ModelDirectory}' reads {declared} in " +
                $"front of every source, and the checkpoint's vocabulary has {found}. One of them is wrong, and " +
                "neither mistake produces an error: a token the vocabulary lacks is translated as text, and a " +
                "many-to-one checkpoint given none writes its first declared target. Refused rather than decoded.");
        }

        Capabilities = Capabilities with { TargetToken = reported };
    }

    private void Apply(JsonElement capabilities)
    {
        Capabilities = Capabilities with
        {
            EngineName = capabilities.TryGetProperty("engineName", out var name)
                ? name.GetString() ?? Capabilities.EngineName
                : Capabilities.EngineName,

            ModelId = capabilities.TryGetProperty("modelId", out var id) && id.GetString() is { Length: > 0 } reported
                ? reported
                : Capabilities.ModelId,

            Backend = capabilities.TryGetProperty("backend", out var backend)
                ? ExecutionProviders.Parse(backend.GetString())
                : Capabilities.Backend,

            // The tokenizer's own declared limit rather than this side's guess at it. They agree on
            // this checkpoint; a checkpoint where they did not is one to hear about, which is why
            // the sidecar's answer wins rather than being checked against a constant and dropped.
            MaxSourceTokens = capabilities.TryGetProperty("maxSourceTokens", out var max)
                              && max.ValueKind == JsonValueKind.Number
                ? max.GetInt32()
                : Capabilities.MaxSourceTokens,
        };

        var decodeDescription = Describe(capabilities);
        FellBackFrom = ExecutionProviders.ReadFellBackFrom(capabilities);

        Capabilities = Capabilities with { DecodeDescription = decodeDescription };
    }

    private static string? Describe(JsonElement capabilities)
    {
        if (!capabilities.TryGetProperty("beams", out var beams) || beams.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var maxNew = capabilities.TryGetProperty("maxNewTokens", out var m) && m.ValueKind == JsonValueKind.Number
            ? m.GetInt32()
            : 0;
        var penalty = capabilities.TryGetProperty("lengthPenalty", out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetDouble()
            : 1d;
        var early = capabilities.TryGetProperty("earlyStopping", out var e) && e.ValueKind == JsonValueKind.True;

        // Invariant: this sentence goes into run reports, and "length penalty 0,6" on a comma-decimal
        // machine is a figure a scorer elsewhere cannot parse.
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"beam {beams.GetInt32()}, at most {maxNew} new tokens, length penalty {penalty:0.##}, " +
            $"early stopping {(early ? "on" : "off")}");
    }

    public async IAsyncEnumerable<TranscriptSegment> TranslateAsync(
        IReadOnlyList<TranscriptSegment> segments,
        TranslationOptions options,
        IProgress<TranscriptionProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        await LoadAsync(ct).ConfigureAwait(false);

        // Build applies the vocabulary's target marker before the source goes to the decoder.
        // Marian only receives source text. Do not allocate or normalise history it cannot use.
        var requests = TranslationRequest.Build(segments, options with { ContextSegments = 0 }, Capabilities.TargetToken);
        var total = segments.Count > 0 ? segments[^1].End : TimeSpan.Zero;

        for (var i = 0; i < requests.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var segment = segments[i];
            var request = requests[i];

            string text;
            if (segment.Text.Trim().Length == 0)
            {
                // Nothing to translate. Yielded empty rather than dropped, and rather than handed
                // to the model, which given a bare target token would confidently write a sentence
                // nobody said.
                text = string.Empty;
            }
            else
            {
                text = await TranslateOneAsync(request, ct).ConfigureAwait(false);
            }

            yield return segment with
            {
                Text = text,

                // Translated words cannot reuse source word timings.
                Words = [],
            };

            progress?.Report(new TranscriptionProgress
            {
                Stage = TranscriptionStage.Translating,
                Processed = segment.End,
                Total = total,
                SegmentsCompleted = i + 1,
                SegmentsTotal = segments.Count,
            });
        }
    }

    /// <summary>
    /// Translates one marked source, or refuses it for being longer than the model will read.
    /// </summary>
    /// <remarks>
    /// The limit travels with the request so that a source about to be refused is not decoded
    /// first — half a second saved, and no chance of the sidecar's own truncation happening before
    /// this side gets to object. The decision is still this side's: the count comes back either
    /// way and the refusal is thrown from here.
    /// </remarks>
    private async Task<string> TranslateOneAsync(TranslationRequest request, CancellationToken ct)
    {
        var limit = Capabilities.MaxSourceTokens;

        var reply = await _sidecar.SendAsync("translate", writer =>
        {
            writer.WriteString("source", request.Source.Trim());
            if (limit is { } cap)
            {
                writer.WriteNumber("maxTokens", cap);
            }
        }, null, ct).ConfigureAwait(false);

        var tokens = reply.TryGetProperty("tokens", out var counted) && counted.ValueKind == JsonValueKind.Number
            ? counted.GetInt32()
            : 0;

        if (limit is { } bound && tokens > bound)
        {
            throw new SegmentTooLongException(request.SegmentIndex, tokens, bound);
        }

        if (!reply.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
        {
            throw new PythonSidecarException(
                $"The translator returned no text for segment {request.SegmentIndex}, and no limit it was over. " +
                "A segment that comes back with neither is one this side cannot account for, so it is not passed " +
                "off as an empty translation.");
        }

        return text.GetString() ?? string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loadGate.Dispose();

        if (_ownsSidecar)
        {
            await _sidecar.DisposeAsync().ConfigureAwait(false);
        }
    }
}
