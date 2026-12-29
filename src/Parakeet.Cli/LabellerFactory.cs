using Parakeet.Core.Diarisation;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Engine.Cohere;
using Parakeet.Engine.Python;

namespace Parakeet.Cli;

internal sealed record LabellerRequest
{
    /// <summary>Use the canned labeller: real reading, canned speakers, no model.</summary>
    public bool Fake { get; init; }

    /// <summary>Catalogue id of a diarisation entry, or null for the only one installed.</summary>
    public string? ModelId { get; init; }

    /// <summary>A model directory or Nemotron GGUF to load directly instead of a catalogue entry.</summary>
    public string? ModelPath { get; init; }

    /// <summary>Inference threads, or 0 for the diariser's own default.</summary>
    public int Threads { get; init; }
    public string? NativeDirectory { get; init; }
    public ComputeBackend? RegistrationBackend { get; init; }
    public bool DisableVulkanBFloat16 { get; init; } = true;

    /// <summary>Backend or provider for the selected diariser, with null selecting it automatically.</summary>
    public string? Backend { get; init; }

    /// <summary>
    /// The flag the calling command spells the backend with — <c>transcribe</c> has
    /// <c>--speaker-backend</c> and <c>diarise</c> has <c>--backend</c>.
    /// </summary>
    /// <remarks>
    /// Carried rather than hardcoded for the same reason <c>ParseThreads</c> takes one: a shared
    /// message that names one command's flag tells half its readers to fix a flag their command
    /// does not have.
    /// </remarks>
    public string BackendOption { get; init; } = "--speaker-backend";
    public string ModelOption { get; init; } = "--speaker-model";
}

/// <summary>
/// Resolves the speaker labeller, for the two commands that need one.
/// </summary>
/// <remarks>
/// Shared rather than duplicated because the resolution has three ways to fail — no diarisation
/// entry in the catalogue, an entry that is not installed, a path that is neither a file nor a
/// directory — and each wants a message that says which one happened and what to do about it. Two
/// copies of that would become two different messages.
/// </remarks>
internal static class LabellerFactory
{
    /// <summary>
    /// Builds the labeller and loads it, so that its capabilities are real before anything is said
    /// about them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Loading here rather than lazily is what lets the two warnings below fire before a byte of
    /// audio is read, which is the whole point of them — "seven speakers was never reachable" is
    /// worth saying up front and worthless after a three-hour decode. It is the same reason this
    /// class resolves the model before the ASR engine is built.
    /// </para>
    /// <para>
    /// It also means the device is known rather than assumed. With the engine out of process it is
    /// resolved inside the sidecar, so the answer has to come back before it can be reported. That
    /// mattered more when the diariser negotiated an ONNX Runtime provider and a provider could move
    /// the labels; it is reported now because it belongs in the transcript's provenance, and because
    /// whether it moves the labels here is exactly the sort of thing nobody has measured.
    /// </para>
    /// </remarks>
    public static async Task<ISpeakerLabeller> CreateAsync(
        CliContext context,
        LabellerRequest request,
        SpeakerLabellingOptions options,
        CancellationToken ct = default,
        FakeSpeakerLabellerOptions? fakeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        ISpeakerLabeller labeller;
        if (request.Fake)
        {
            context.WriteError(
                "Using the canned speaker labeller: the second pass over the audio is real, the speakers are not.");
            labeller = new FakeSpeakerLabeller(fakeOptions);
        }
        else
        {
            var (path, descriptor) = ResolveModel(context, request);
            labeller = UsesNemotron(path, descriptor)
                ? new NemotronSpeakerLabeller(new NemotronDiarisationOptions
                {
                    ModelPath = path,
                    ModelId = descriptor?.Id,
                    Threads = request.Threads,
                    Backend = ResolveNemotronBackend(request),
                    RegistrationBackend = request.RegistrationBackend,
                    NativeDirectory = request.NativeDirectory,
                    DisableVulkanBFloat16 = request.DisableVulkanBFloat16,
                })
                : CreateSidecar(path, descriptor, request);
        }

        // Disposed on a failed load rather than leaked: the sidecar is a process, and a batch that
        // fails to load its model once per file would otherwise leave one running each time.
        try
        {
            await labeller.LoadAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await labeller.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (labeller is NemotronSpeakerLabeller native)
        {
            var loaded = native.Capabilities;
            var actual = loaded.Backend.ToString().ToLowerInvariant();
            var device = native.DeviceDescription is { Length: > 0 } name ? $" ({name})" : "";
            var asked = string.IsNullOrWhiteSpace(request.Backend) ? "auto" : request.Backend.Trim().ToLowerInvariant();
            context.WriteError($"Diarisation: {loaded.ModelId} on {actual}{device} (requested {asked}).");
        }

        // Report automatic provider fallback. Accuracy measurements are tracked in docs/UNPROVEN.md.
        if (labeller is SidecarSpeakerLabeller { FellBackFrom.Count: > 0 } sidecarLabeller)
        {
            context.WriteError(DescribeProviderFallback(
                request.BackendOption, sidecarLabeller.FellBackFrom, sidecarLabeller.Capabilities));
        }

        // The seam's capabilities are the caller's to honour, and there are two separate things a
        // caller can be owed here. Both are said, because they are different facts and only one of
        // them was being said.
        if (options.SpeakerCount is { } count && !labeller.Capabilities.SupportsFixedSpeakerCount)
        {
            context.WriteError(
                $"--speaker-count {count}: this labeller estimates the count itself and cannot be told one, so its " +
                $"labels are folded down to {count} afterwards, merging the pair that talk over each other least. " +
                "If it finds that many or fewer, nothing is merged.");
        }

        // A model's speaker cap can make the requested count impossible even with folding.
        if (SpeakerLabelling.DescribeUnreachableCount(labeller.Capabilities, options.SpeakerCount) is { } unreachable)
        {
            context.WriteError($"WARNING: {unreachable}");
        }

        return labeller;
    }

    internal static string DescribeProviderFallback(
        string backendOption, IReadOnlyList<string> rejected, SpeakerLabellerCapabilities loaded)
    {
        var stages = $"segmentation uses {loaded.Backend.ToString().ToLowerInvariant()}";
        if (loaded.EmbeddingBackend is { Length: > 0 } embedding)
        {
            stages += $", speaker embedding uses {embedding}";
        }

        return $"{backendOption} auto passed over {string.Join("; ", rejected)}: {stages}.";
    }

    /// <summary>Normalize the torch device and ONNX embedding provider names.</summary>
    private static string ResolveBackend(LabellerRequest request)
    {
        if (request.Backend is not { Length: > 0 } asked)
        {
            return "auto";
        }

        var backend = asked.Trim().ToLowerInvariant();
        return backend switch
        {
            "auto" or "cpu" or "cuda" => backend,

            // Recognize these names so the model-specific missing-graph error can explain the remedy.
            "webgpu" => "webgpu",
            "dml" or "directml" => "dml",

            _ => throw new CliUsageException(
                $"Unknown diariser backend '{asked}' for {request.BackendOption}. Choose cpu or cuda for the torch " +
                "pipeline, or webgpu or dml for speaker embedding where the exported graphs are installed, " +
                "or leave it unset for automatic device selection."),
        };
    }

    private static ISpeakerLabeller CreateSidecar(string path, ModelDescriptor? descriptor, LabellerRequest request)
    {
        var provider = ResolveBackend(request);

        // WebGPU and DirectML need the ONNX export for speaker embedding.
        // Checked here rather than only in the sidecar — which must check too, since nothing
        // stops another host asking — because this costs no subprocess and produces a usage
        // error with a usage exit code, which is what an unbuilt route deserves.
        if (provider is "webgpu" or "dml")
        {
            var graphs = DiariserGraphs.DirectoryFor(path);
            var missing = DiariserGraphs.FileNames
                .Where(name => !File.Exists(Path.Combine(graphs, name)))
                .ToArray();
            if (missing.Length > 0)
            {
                throw new CliUsageException(
                    $"{request.BackendOption} {provider} uses ONNX Runtime for speaker embedding and requires " +
                    $"the exported graphs. {graphs} is missing {string.Join(", ", missing)}. Export them with " +
                    "scripts/export-diariser-onnx.py against this model directory, or choose cpu.");
            }
        }

        return new SidecarSpeakerLabeller(new SidecarLabellerOptions
        {
            ModelPath = path,
            ModelId = descriptor?.Id ?? Path.GetFileNameWithoutExtension(path),
            IntraOpThreads = request.Threads,
            Provider = provider,
        });
    }

    internal static bool UsesNemotron(string path, ModelDescriptor? descriptor) =>
        descriptor is null
            ? File.Exists(path) && Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase)
            : string.Equals(descriptor.Engine, NemotronSpeakerLabeller.EngineId, StringComparison.Ordinal);

    internal static ComputeBackend? ResolveNemotronBackend(LabellerRequest request) =>
        request.Backend?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => null,
            "cpu" => ComputeBackend.Cpu,
            "vulkan" => ComputeBackend.Vulkan,
            _ => throw new CliUsageException(
                $"Unknown Nemotron diariser backend '{request.Backend}' for {request.BackendOption}. Choose auto, cpu or vulkan."),
        };

    public static (string Path, ModelDescriptor? Descriptor) ResolveModel(CliContext context, LabellerRequest request)
    {
        if (request.ModelPath is { Length: > 0 } explicitPath)
        {
            if (!Exists(explicitPath))
            {
                throw new CliUsageException($"Diarisation model path not found: {explicitPath}");
            }

            return (explicitPath, null);
        }

        ModelDescriptor descriptor;
        if (request.ModelId is { Length: > 0 } id)
        {
            if (!context.Catalog.TryGet(id, out var found))
            {
                throw new CliUsageException(
                    $"Unknown model '{id}'. Run 'uindosill models list' to see the catalogue.");
            }

            if (found.Task != ModelTask.Diarisation)
            {
                throw new CliUsageException(
                    $"'{found.Id}' is a {found.Task.ToString().ToLowerInvariant()} model, not a diarisation model; " +
                    "it cannot label speakers. Run 'uindosill models list' to see which entries do.");
            }

            descriptor = found;
        }
        else
        {
            // Only installations count when deciding whether the user must pick a model.
            var installed = context.Catalog.DiarisationModels
                .Where(m => Exists(context.Store.PathFor(m)))
                .ToList();

            descriptor = installed.Count switch
            {
                1 => installed[0],
                > 1 => throw new CliUsageException(
                    $"More than one diarisation model is installed; name one with {request.ModelOption}. Installed: " +
                    string.Join(", ", installed.Select(m => m.Id))),
                _ when context.Catalog.DiarisationModels.Count == 0 =>
                    throw new CliUsageException("The model catalogue has no diarisation model."),
                _ => throw new CliUsageException(
                    "No diarisation model is installed. Run 'uindosill models download <id>' first. Candidates: " +
                    string.Join(", ", context.Catalog.DiarisationModels.Select(m => m.Id))),
            };
        }

        var path = context.Store.PathFor(descriptor);
        if (!Exists(path))
        {
            throw new CliUsageException(
                $"The diarisation model '{descriptor.Id}' is not installed. Run " +
                $"'uindosill models download {descriptor.Id}' first (it would be at {path}).");
        }

        return (path, descriptor);
    }

    /// <summary>
    /// Whether a resolved model path is there — as a file or as a directory.
    /// </summary>
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
