using System.Text.Json;
using Parakeet.Core.Answers;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Engine.LlamaServer;

namespace Parakeet.App.Services;

/// <summary>Where an answer is drawn from, as the person has asked for it to be decided.</summary>
public enum AskModePreference
{
    /// <summary>The question decides, through <see cref="Parakeet.Core.Answers.QuestionRouter"/>.</summary>
    Automatic = 0,

    /// <summary>Always the parts that matched — the fast tier, and the only one with acceptable
    /// prefill on integrated graphics at length.</summary>
    Retrieval = 1,

    /// <summary>Always the whole recording, however long it is.</summary>
    WholeTranscript = 2,
}

/// <summary>
/// How many retrieved windows the retrieval tier hands the model — the dominant term in how long
/// an answer takes, and the one dial where speed is bought with something other than precision.
/// </summary>
/// <remarks>Fewer evidence windows can reduce latency at the cost of recall. See docs/UNPROVEN.md.</remarks>
public enum AskEvidenceDepth
{
    /// <summary>Eight evidence windows.</summary>
    Thorough = 0,

    /// <summary>Six evidence windows.</summary>
    Balanced = 1,

    /// <summary>Four evidence windows.</summary>
    Fast = 2,
}

/// <summary>The handful of choices that outlive a run of the application.</summary>
public sealed record AppSettings
{
    /// <summary>
    /// Whether to check GitHub Releases for updates on launch. Defaults to true.
    /// </summary>
    public bool CheckForUpdatesOnLaunch { get; init; } = true;

    /// <summary>
    /// The compute backend the user last chose, or null when they never have.
    /// </summary>
    /// <remarks>
    /// Null is not a synonym for CPU or for Vulkan — it means "nobody has said", which is what lets
    /// <see cref="Parakeet.App.ViewModels.MainWindowViewModel"/> pick the best backend actually
    /// present on disk instead. A stored value always wins over that, including when it is the
    /// slower one: someone who selected CPU because the GPU path misbehaves on their machine has
    /// said something, and having the application quietly reinstate the GPU on the next launch
    /// would be the setting mattering least exactly when it matters most.
    /// </remarks>
    public ComputeBackend? Backend { get; init; }

    /// <summary>
    /// Whether the ask model thinks before answering. Off as shipped: thinking runs at the
    /// model's own generation speed, which on integrated graphics turns a half-minute answer
    /// into several minutes — the measured 2026-08-24 basis is in docs/UNPROVEN.md — and the
    /// grammar-constrained default answered no worse in the same session's comparison.
    /// </summary>
    public bool AskThinking { get; init; }

    /// <summary>
    /// Where answers are drawn from. <see cref="AskModePreference.Automatic"/> as shipped — the
    /// question decides, which is the register's decision 3 router — because the alternative is
    /// a person having to know that "summarise this" and "when did they mention X" are served by
    /// different tiers. The two fixed settings stay for anyone who would rather decide once.
    /// </summary>
    public AskModePreference AskMode { get; init; } = AskModePreference.Automatic;

    /// <summary>
    /// How many windows retrieval includes. See <see cref="AskEvidenceDepth"/>.
    /// </summary>
    public AskEvidenceDepth AskEvidence { get; init; } = AskEvidenceDepth.Thorough;

    /// <summary>The number of windows <see cref="AskEvidence"/> asks for.</summary>
    public int EvidenceWindows => WindowsFor(AskEvidence);

    /// <summary>
    /// The windows each depth asks for. Static so a caller holding the enum alone — the window
    /// model's picker, which never has an <see cref="AppSettings"/> in hand — can ask without
    /// building one.
    /// </summary>
    public static int WindowsFor(AskEvidenceDepth depth) => depth switch
    {
        AskEvidenceDepth.Fast => 4,
        AskEvidenceDepth.Balanced => 6,
        _ => AskEvidenceSelector.DefaultWindowCount,
    };

    /// <summary>
    /// The file name — not the path — of the .gguf the Ask panel should serve, or null to take
    /// the catalogue's answering default when it is installed and the largest file present when
    /// it is not. Null is the shipped default and stays meaningful: it means "nobody has chosen",
    /// so a folder whose contents change later still resolves to something.
    /// </summary>
    /// <remarks>
    /// A name rather than a path because the folder is the application's own and may move
    /// between installs, and because a stored path to a file someone has since deleted is a
    /// setting that fails silently. A name that no longer matches anything falls back the same
    /// way, exactly as if nothing had been chosen — the models on that disk are not this
    /// application's to keep track of between runs.
    /// </remarks>
    public string? AskModelFileName { get; init; }

    /// <summary>
    /// The catalogue id of the model that labels speakers, or null when nobody has chosen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Null keeps meaning "nobody has said", and it has to.</b> A stored id whose entry is not
    /// installed — removed from the Models tab, or carried over from another machine — resolves as
    /// if nothing had been chosen rather than turning speaker labelling off, because a setting that
    /// silently disables a feature is worse than one that is ignored. The same reasoning as
    /// <see cref="AskModelFileName"/>, and for the same reason: the id is stable where a path
    /// is not.
    /// </para>
    /// </remarks>
    public string? DiarisationModelId { get; init; }

    /// <summary>
    /// A Hugging Face access token, for the one catalogue entry whose repository is gated, or null
    /// when the user has not supplied one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every other entry downloads anonymously, and this exists for exactly one that cannot.</b>
    /// `pyannote/speaker-diarization-community-1` requires an accepted user agreement; an
    /// unauthenticated fetch returns 401 rather than the file. There is no token this product could
    /// ship on the user's behalf — the agreement is between them and the model's authors — so the
    /// entry is uninstallable until they paste one in.
    /// </para>
    /// <para>
    /// <b>It is stored in the settings file as written, which is worth knowing rather than
    /// discovering.</b> Uindosill does not encrypt it: the file already sits under the user's
    /// profile with their own ACL, and a key derived from something on the same machine would look
    /// like protection while adding none. A token pasted here should be a read-only one scoped to
    /// the model repositories, which is what Hugging Face's own guidance recommends and what its
    /// token page offers by default. <see cref="ModelInstaller"/> sends it to
    /// <c>huggingface.co</c> and to nowhere else.
    /// </para>
    /// <para>
    /// <b>The environment wins where it is set.</b> <c>HF_TOKEN</c> is the name Hugging Face's own
    /// tooling reads, so a machine that already exports one should not need it pasted a second
    /// time — and a token that only ever lives in the environment never reaches a file this product
    /// writes. See <c>HuggingFaceToken.Resolve</c>.
    /// </para>
    /// </remarks>
    public string? HuggingFaceToken { get; init; }

    /// <summary>
    /// Which execution provider labels speakers, or null for <c>auto</c> — a shortlist the sidecar
    /// tries best-first rather than a single name.
    /// </summary>
    /// <remarks>
    /// Pyannote selects a provider independently of <see cref="Backend"/>. An absent provider uses
    /// the automatic shortlist. A named provider fails if unavailable without trying another.
    /// </remarks>
    public string? DiarisationProvider { get; init; }

    /// <summary>The Nemotron backend. Null lets the native labeller choose.</summary>
    public ComputeBackend? NemotronBackend { get; init; }

    /// <summary>
    /// Windows of audio the diariser batches together, or null for the checkpoint's own value.
    /// (The retired ONNX diariser, whose batching was its exported graph's geometry, ignored
    /// this; it is in <c>attic/sortformer/</c> and every shipping labeller reports a number.)
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A memory setting, and it must not be presented as anything else.</b> Peak working set on
    /// a ten-minute recording was roughly 3.9, 6.8 and 11.7 GB at batch 8, 16 and 32, and the labels
    /// were identical at all three — 225 turns, 5 speakers. A speed difference was published
    /// alongside those and withdrawn on 2026-08-27: the sweep ran the three sizes once each, in one
    /// process, ascending, on a machine that cannot hold the largest resident, so batch size and
    /// paging were the same condition.
    /// </para>
    /// <para>
    /// <b>Null is the shipped value and is not a number.</b> It means the checkpoint's own 32, which
    /// is what makes running the published artefact's configuration the thing a person gets by not
    /// touching this. A default here would be this project choosing for every machine again.
    /// </para>
    /// </remarks>
    public int? DiarisationBatchSize { get; init; }

    /// <summary>
    /// Where a mixture-of-experts ask model's experts run.
    /// <see cref="MoeExpertPlacement.Automatic"/> as shipped — the Vulkan loader is asked, and a
    /// card holds its own experts where the processor's graphics cannot.
    /// </summary>
    /// <remarks>
    /// A setting rather than a detected constant because only one end of it has been measured:
    /// on the second machine, in system memory is the difference between a 26B-class mixture
    /// running and not loading at all, and no machine here has a discrete card on the Vulkan ask
    /// path to measure the other end on. Somebody whose card the automatic rule reads wrongly —
    /// or whose driver the loader cannot answer for — needs a way to say so that does not
    /// involve rebuilding.
    /// </remarks>
    public MoeExpertPlacement AskExpertPlacement { get; init; } = MoeExpertPlacement.Automatic;

    /// <summary>
    /// Whether the user has stopped the CUDA pack install that a launch of the win-cuda flavour
    /// starts by itself — a refusal every later launch honours.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Set by one gesture only: the Stop button on a running pack install.</b> The win-cuda
    /// channel cannot carry the pack inside its installer — its Setup.exe was measured at
    /// 1,998,899,901 bytes against GitHub's 2,147,483,648-byte asset limit, with the pack 1.8 GB
    /// compressed on its own — so a launch of that flavour starts the download itself where the
    /// machine could use it. Somebody who stops it has answered that offer, and a launch that
    /// started it again anyway would be the same 1.8 GB nagging on every start. Closing the
    /// window mid-download is not a stop and records nothing: the next launch resumes it, which
    /// is what lets the set-up finish across sessions without anybody minding it.
    /// </para>
    /// <para>
    /// <b>The Settings row never reads this.</b> It keeps offering the pack and resumes from
    /// whatever was kept — a refusal of the self-start is not a refusal of the feature. Nothing
    /// in the product sets this back to false; installing the pack makes it moot.
    /// </para>
    /// </remarks>
    public bool CudaPackAutoInstallDeclined { get; init; }

    /// <summary>
    /// The output folder the user last chose, or null when they never have — blank in the box,
    /// files beside each input.
    /// </summary>
    /// <remarks>
    /// Restored at launch only when the directory still exists, and cleared from the file when it
    /// does not: the folder a user picks is often a removable drive, and a stored path with no
    /// drive behind it would point every export at a location that cannot take one. Missing means
    /// choose again, not fail later.
    /// </remarks>
    public string? OutputDirectory { get; init; }

    public static AppSettings Default { get; } = new();
}

/// <summary>
/// Reads and writes <see cref="AppSettings"/> as JSON beside the model weights.
/// </summary>
/// <remarks>
/// <para>
/// Beside the weights, not in the install directory: a settings file under the install root is
/// destroyed by every update, so the update check a user switched off would switch itself back on
/// at the first update — which is the setting mattering least exactly when it matters most.
/// <see cref="UserDataPaths.RootDirectory"/> is the one copy of that path.
/// </para>
/// <para>
/// Unreadable settings fall back to defaults for startup. A partial update requires a successful
/// read or a missing file, so a read failure cannot overwrite existing settings with defaults.
/// </para>
/// </remarks>
public sealed class AppSettingsStore
{
    /// <summary>Overrides the file's location, for portable installs and tests.</summary>
    public const string PathEnvironmentVariable = "UINDOSILL_SETTINGS_PATH";

    public AppSettingsStore(string? path = null) =>
        Path = path
            ?? Environment.GetEnvironmentVariable(PathEnvironmentVariable)
            ?? DefaultPath();

    public string Path { get; }

    /// <summary><c>%LOCALAPPDATA%\Uindosill\settings.json</c> on Windows.</summary>
    public static string DefaultPath() =>
        System.IO.Path.Combine(UserDataPaths.RootDirectory(), "settings.json");

    public AppSettings Load() => TryLoad(out var settings, out _) ? settings : AppSettings.Default;

    private bool TryLoad(out AppSettings settings, out bool existing)
    {
        settings = AppSettings.Default;
        existing = false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            settings = new AppSettings
            {
                CheckForUpdatesOnLaunch = ReadBool(root, "checkForUpdatesOnLaunch", AppSettings.Default.CheckForUpdatesOnLaunch),
                AskThinking = ReadBool(root, "askThinking", AppSettings.Default.AskThinking),
                AskMode = ReadAskMode(root),
                AskEvidence = ReadAskEvidence(root),
                AskModelFileName = ReadString(root, "askModelFileName"),
                HuggingFaceToken = ReadString(root, "huggingFaceToken"),
                DiarisationModelId = ReadString(root, "diarisationModelId"),
                DiarisationProvider = ReadDiarisationProvider(root),
                NemotronBackend = ReadBackend(root, "nemotronBackend", allowCuda: false),
                DiarisationBatchSize = ReadDiarisationBatchSize(root),
                AskExpertPlacement = ReadExpertPlacement(root),
                Backend = ReadBackend(root),
                CudaPackAutoInstallDeclined = ReadBool(root, "cudaPackAutoInstallDeclined", AppSettings.Default.CudaPackAutoInstallDeclined),
                OutputDirectory = ReadString(root, "outputDirectory"),
            };
            existing = true;
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
#pragma warning disable CA1031 // Load falls back for an unreadable file, but Update must stop.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the file, applies <paramref name="change"/> to it, and writes it back.
    /// </summary>
    /// <remarks>
    /// The only way callers should write a single setting, and the reason is a bug this file
    /// invited the moment it held more than one: <c>Save(new AppSettings { OneField = value })</c>
    /// compiles, reads correctly, and silently resets every other field to its default. Both
    /// call sites did exactly that when there was only one setting and it was harmless. Take the
    /// current settings and modify them, and it cannot happen.
    /// </remarks>
    public bool Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return TryLoad(out var settings, out var existing) && Save(change(settings), overwrite: existing);
    }

    /// <summary>Returns false when the file could not be written; the caller carries on regardless.</summary>
    public bool Save(AppSettings settings) => Save(settings, overwrite: true);

    private bool Save(AppSettings settings, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Persist stable enum names and omit absent options. A CUDA launch opt-out is written only when set.
            var values = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["checkForUpdatesOnLaunch"] = settings.CheckForUpdatesOnLaunch,
                ["askThinking"] = settings.AskThinking,

                ["askMode"] = settings.AskMode.ToString().ToLowerInvariant(),
                ["askEvidence"] = settings.AskEvidence.ToString().ToLowerInvariant(),

                ["askExpertPlacement"] = settings.AskExpertPlacement.ToString().ToLowerInvariant(),
            };

            if (settings.Backend is { } backend)
            {
                values["backend"] = backend.ToString().ToLowerInvariant();
            }

            if (settings.CudaPackAutoInstallDeclined)
            {
                values["cudaPackAutoInstallDeclined"] = true;
            }

            AddString("outputDirectory", settings.OutputDirectory);

            AddString("askModelFileName", settings.AskModelFileName);

            // Absent means "not supplied", which is what `HuggingFaceToken.Resolve` treats as no
            // token at all rather than as an empty bearer credential. Written only when there is
            // something to write, like every other optional key here — so clearing the box removes
            // the key rather than leaving `""` behind for the next reader to puzzle over.
            AddString("huggingFaceToken", settings.HuggingFaceToken);

            // Same shape again: absent means nobody has chosen a diariser, which is not the
            // same as choosing none. EngineProvider reads it that way.
            AddString("diarisationModelId", settings.DiarisationModelId);

            // Absent means auto, and auto is a real choice rather than a missing one — so writing
            // "auto" here would be a second spelling of the same state for Load to reconcile.
            AddString("diarisationProvider", settings.DiarisationProvider);

            if (settings.NemotronBackend is (ComputeBackend.Cpu or ComputeBackend.Vulkan) and { } nemotronBackend)
            {
                values["nemotronBackend"] = nemotronBackend.ToString().ToLowerInvariant();
            }

            // Absent means the checkpoint's own batch, which is the shipped behaviour and not a
            // number — so there is nothing to write when nobody has chosen.
            if (settings.DiarisationBatchSize is { } diarisationBatch)
            {
                values["diarisationBatchSize"] = diarisationBatch;
            }

            var json = JsonSerializer.Serialize(values);

            void AddString(string name, string? value)
            {
                if (value is { Length: > 0 })
                {
                    values[name] = value;
                }
            }

            // Written beside the target and moved into place, rather than over it.
            // File.WriteAllText truncates first, so a process that dies between the truncate and the
            // flush leaves an empty file — and Load turns an unreadable file into the shipped
            // defaults, which would silently switch the update check back on. This application has a
            // documented way of dying abruptly (gotcha 19), so that is not a hypothetical.
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, Path, overwrite);
            return true;
        }
#pragma warning disable CA1031 // A read-only profile must not stop the application working.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// The stored backend name, or null for absent, unreadable or unrecognised.
    /// </summary>
    /// <remarks>
    /// An unknown name — a future backend read by an older build, or a hand-edited file — becomes
    /// null and therefore "pick the best one present", rather than throwing or defaulting to CPU.
    /// Same rule as the rest of this file: an unreadable setting degrades to as-shipped.
    /// </remarks>
    private static ComputeBackend? ReadBackend(JsonElement root, string property = "backend", bool allowCuda = true)
    {
        return ReadString(root, property)?.Trim().ToLowerInvariant() switch
        {
            "cpu" => ComputeBackend.Cpu,
            "vulkan" => ComputeBackend.Vulkan,
            "cuda" when allowCuda => ComputeBackend.Cuda,
            _ => null,
        };
    }

    /// <summary>
    /// The diariser provider names this window offers, lowercase, <c>auto</c> first.
    /// </summary>
    /// <remarks>
    /// The UI offers a subset of sidecar providers. WebGPU needs the derived ONNX graphs;
    /// Settings offers one-time preparation when they are missing.
    /// </remarks>
    public static IReadOnlyList<string> DiarisationProviders { get; } = ["auto", "cpu", "cuda", "webgpu"];

    /// <summary>
    /// The batch sizes this window offers for the diariser. Empty entry is the model's own.
    /// </summary>
    /// <remarks>
    /// The three the sweep of 2026-08-26 covered, and the reason not to offer arbitrary numbers:
    /// these are the only sizes at which anything has been observed at all. The sweep was
    /// DiariZen's — on the pyannote pipeline nothing has been observed at any of them, which the
    /// picker's own explanation says.
    /// </remarks>
    public static IReadOnlyList<int> DiarisationBatchSizes { get; } = [8, 16, 32];

    /// <summary>The stored diariser provider, or null for absent, unreadable or unrecognised.</summary>
    /// <remarks>
    /// <c>auto</c> in the file reads back as null, because absent and "automatic" are the same
    /// state and this file keeps one shape per state — the rule <see cref="Save"/> follows when it
    /// omits the key rather than writing the word.
    /// </remarks>
    private static string? ReadDiarisationProvider(JsonElement root)
    {
        var name = ReadString(root, "diarisationProvider")?.Trim().ToLowerInvariant();
        return name is not null && name is not "auto" && DiarisationProviders.Contains(name)
            ? name
            : null;
    }

    /// <summary>The stored diariser batch size, or null for absent, unreadable or out of range.</summary>
    /// <remarks>
    /// Checked against the offered sizes rather than merely against "is a positive number": a
    /// hand-edited 512 would be accepted by the sidecar and would ask a 16 GB machine for a working
    /// set it cannot produce, which fails somewhere far less legible than here.
    /// </remarks>
    private static int? ReadDiarisationBatchSize(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("diarisationBatchSize", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var size))
        {
            return null;
        }

        return DiarisationBatchSizes.Contains(size) ? size : null;
    }

    /// <summary>
    /// The evidence depth, or the shipped default when the file says nothing this build knows.
    /// An unreadable value becomes <see cref="AskEvidenceDepth.Thorough"/> rather than a faster
    /// one: the settings whose recall is unmeasured are chosen deliberately or not at all.
    /// </summary>
    private static AskEvidenceDepth ReadAskEvidence(JsonElement root)
    {
        return ReadString(root, "askEvidence")?.ToLowerInvariant() switch
        {
            "thorough" => AskEvidenceDepth.Thorough,
            "balanced" => AskEvidenceDepth.Balanced,
            "fast" => AskEvidenceDepth.Fast,
            _ => AppSettings.Default.AskEvidence,
        };
    }

    // Legacy askWholeTranscript=true selects WholeTranscript. False or absent selects Automatic.
    private static AskModePreference ReadAskMode(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("askMode", out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "automatic" => AskModePreference.Automatic,
                "retrieval" => AskModePreference.Retrieval,
                "wholetranscript" => AskModePreference.WholeTranscript,
                _ => AppSettings.Default.AskMode,
            };
        }

        return ReadBool(root, "askWholeTranscript", false)
            ? AskModePreference.WholeTranscript
            : AppSettings.Default.AskMode;
    }

    /// <summary>
    /// The stored expert placement. Absent, unreadable or a name this build does not know all
    /// degrade to as-shipped, exactly as the backend and the ask mode do — a future name read by
    /// an older build must not pin anyone to a placement they never chose.
    /// </summary>
    private static MoeExpertPlacement ReadExpertPlacement(JsonElement root)
    {
        return ReadString(root, "askExpertPlacement")?.Trim().ToLowerInvariant() switch
        {
            "automatic" => MoeExpertPlacement.Automatic,
            "device" => MoeExpertPlacement.Device,
            "systemmemory" => MoeExpertPlacement.SystemMemory,
            _ => AppSettings.Default.AskExpertPlacement,
        };
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } read
            ? read
            : null;

    private static bool ReadBool(JsonElement root, string name, bool fallback) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;
}
