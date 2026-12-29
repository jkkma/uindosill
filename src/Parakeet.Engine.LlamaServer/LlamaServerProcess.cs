using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Parakeet.Core.Hosting;
using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>
/// Owns a loopback llama-server child, authenticated and health-checked at startup. Disposal
/// kills the child; a Windows kill-on-close job can also guard host failure if assignment succeeds.
/// </summary>
internal sealed class LlamaServerProcess : IAsyncDisposable
{
    private const int OutputTailLines = 120;

    private readonly Process _process;
    private readonly Queue<string> _tail = new();
    private readonly Lock _tailGate = new();

    private LlamaServerProcess(Process process, HttpClient client)
    {
        _process = process;
        Client = client;
    }

    /// <summary>Authenticated, loopback, no timeout of its own — streams outlive any fixed one.</summary>
    public HttpClient Client { get; }

    public bool HasExited => _process.HasExited;

    public int? AvailableContextTokens { get; private set; }

    /// <summary>
    /// The last lines the child wrote, for the crash notice. ggml logs its model, KV and compute
    /// buffer sizes here too, which is the allocation half of every VRAM question.
    /// </summary>
    public string OutputTail
    {
        get
        {
            lock (_tailGate)
            {
                return string.Join('\n', _tail);
            }
        }
    }

    /// <summary>
    /// The output tail once the exited child's redirected streams have drained.
    /// <see cref="HasExited"/> turns true before the last DataReceived callbacks have run, and
    /// the line most worth quoting — the bind failure, the "error loading model" — is exactly
    /// the one still sitting in the pipe at that moment (found 2026-08-30). Bounded: after two
    /// seconds the tail as it stands beats no notice at all.
    /// </summary>
    public async Task<string> DrainedOutputTailAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
            // No process is associated any more; the tail is all there will ever be.
        }

        return OutputTail;
    }

    public static async Task<LlamaServerProcess> StartAsync(
        LlamaServerInstall install, LlamaServerOptions options, CancellationToken ct = default,
        bool readContextSize = false, bool embeddings = false)
    {
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(options);

        if (!File.Exists(options.ModelPath))
        {
            throw new FileNotFoundException(
                $"The model to serve is not there: {options.ModelPath}", options.ModelPath);
        }

        var port = TakeFreePort();
        var apiKey = Guid.NewGuid().ToString("N");

        // The key travels in a file, not on the command line: a command line is readable by any
        // same-user process for the child's whole life, while the file is gone the moment the
        // child has read it. --api-key-file is in the vendored b10603 build's own --help
        // (read on 2026-08-24); the temp directory is already per-user on Windows.
        var apiKeyFile = Path.Combine(Path.GetTempPath(), $"uindosill-llm-{Guid.NewGuid():N}.key");
        var start = new ProcessStartInfo
        {
            FileName = install.ExecutablePath,
            WorkingDirectory = install.Directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in BuildArguments(options, port, apiKeyFile, embeddings))
        {
            start.ArgumentList.Add(argument);
        }

        if (embeddings)
        {
            // A user's separate llama.cpp configuration may select a remote model or RPC
            // backend. The embedding experiment always uses the specified local file.
            foreach (var variable in start.Environment.Keys.Where(key =>
                         key.StartsWith("LLAMA_ARG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                start.Environment.Remove(variable);
            }
        }

        // Automatic Vulkan placement alone needs the probe, which loads installed drivers.
        var automatic = install.Backend == ComputeBackend.Vulkan
            && options.ExpertPlacement == MoeExpertPlacement.Automatic;
        var graphics = automatic ? VulkanDeviceProbe.Describe() : null;

        // The file on disk rather than anything the catalogue says about it: the models folder is
        // not this application's alone to write, and a size read from the file is a size that is
        // really there. Zero on a read that fails, which the rule treats as "does not fit".
        var modelBytes = automatic ? SizeOrZero(options.ModelPath) : 0;

        ApplyEnvironment(start.Environment, install.Backend, options, graphics, modelBytes);

        try
        {
            var keyOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                keyOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            await using (var keyStream = new FileStream(apiKeyFile, keyOptions))
            {
                await keyStream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(apiKey), ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            var process = Process.Start(start)
                ?? throw new InvalidOperationException($"Could not start {install.ExecutablePath}.");

            KillOnCloseJob.TryAssign(process);

            // No proxy, explicitly: environment proxies apply to 127.0.0.1 too — .NET gives
            // loopback no exemption of its own, and the WinInet "<local>" bypass matches only
            // dot-less hostnames — so on a machine behind HTTP_PROXY every /health probe and
            // every ask was routed at a proxy that has no route back (found 2026-08-30).
            var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = !embeddings })
            {
                BaseAddress = new Uri(FormattableString.Invariant($"http://127.0.0.1:{port}/")),
                // Streams run as long as an answer takes; per-request cancellation is the timeout.
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var server = new LlamaServerProcess(process, client);
            try
            {
                process.OutputDataReceived += (_, e) => server.Append(e.Data);
                process.ErrorDataReceived += (_, e) => server.Append(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                server.AvailableContextTokens = await CheckStartupAsync(
                    client, server.WaitHealthyAsync, readContextSize, options.LoadTimeout, () => server.OutputTail, ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return server;
        }
        finally
        {
            // A healthy child has read the key; a failed one is dead. Either way the file has
            // done its job, and a leftover key on disk is the thing this arrangement exists to
            // avoid outliving.
            try
            {
                File.Delete(apiKeyFile);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The child's command line, one argument per element. Internal and pure so the suite can
    /// hold it without a process: these flags are decisions with records behind them, and a
    /// refactor that dropped one would otherwise only be found by running a model.
    /// </summary>
    internal static IReadOnlyList<string> BuildArguments(
        LlamaServerOptions options, int port, string apiKeyFile, bool embeddings = false)
    {
        var arguments = new List<string>
        {
            "-m", options.ModelPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),

            "--api-key-file", apiKeyFile,
            "-c", options.ContextSize.ToString(CultureInfo.InvariantCulture),
            "-ngl", options.GpuLayers.ToString(CultureInfo.InvariantCulture),

            "-b", options.BatchSize.ToString(CultureInfo.InvariantCulture),
            "-ub", options.PhysicalBatchSize.ToString(CultureInfo.InvariantCulture),

            // The register's decision 1 names --fit on as a way to be fooled: it trims layers
            // and context to what fits, so a model that does not fit still runs, silently
            // degraded. Off, and a failure is a failure someone can read.
            "--fit", "off",

            // No browser UI on a loopback port nobody is meant to find.
            "--no-webui",
            "--no-context-shift",
        };

        if (embeddings)
        {
            // Qwen3-Embedding uses last-token pooling and an instruction on the query only.
            // No chat template, speculative decoding, reasoning, or model auto-download.
            arguments.AddRange(["--offline", "--embedding", "--pooling", "last", "-np", "1"]);
            return arguments;
        }

        // Use the model's chat template for its trained end-of-turn structure.
        arguments.Add("--jinja");

        // Set reasoning explicitly so the model template cannot spend the answer budget thinking.
        arguments.Add("--reasoning");
        arguments.Add(options.ThinkBeforeAnswer ? "on" : "off");

        if (options.ThinkBeforeAnswer)
        {
            // The request's total generation cap includes both thinking and answer tokens.
            // Bound reasoning itself so it cannot spend the answer's reserved budget.
            arguments.Add("--reasoning-budget");
            arguments.Add(options.ThinkingBudgetTokens.ToString(CultureInfo.InvariantCulture));
        }

        if (!options.ThinkBeforeAnswer && options.UseGrammar)
        {
            // On the constrained path every generated token must reach content for the grammar.
            arguments.Add("--reasoning-format");
            arguments.Add("none");
        }

        if (options.FlashAttention is { } flashAttention)
        {
            arguments.Add("-fa");
            arguments.Add(flashAttention);
        }

        if (options.ParallelSlots is { } slots)
        {
            arguments.Add("-np");
            arguments.Add(slots.ToString(CultureInfo.InvariantCulture));
        }

        if (options.DraftModelPath is { Length: > 0 } draft)
        {
            // Speculative decoding against the model's own multi-token-prediction head. The type
            // is named rather than left to the server: `--spec-type` defaults to `none`, so
            // handing over a draft model without it drafts nothing at all.
            arguments.Add("--spec-type");
            arguments.Add("draft-mtp");
            arguments.Add("-md");
            arguments.Add(draft);

            // The head follows the model onto whatever the model is on. A draft left on the CPU
            // while the target decodes on the device pays a transfer per drafted token, which is
            // the cost speculative decoding exists to avoid.
            arguments.Add("-ngld");
            arguments.Add(options.GpuLayers.ToString(CultureInfo.InvariantCulture));
        }

        return arguments;
    }

    /// <summary>
    /// The child's environment. On Vulkan, <c>GGML_VK_DISABLE_BFLOAT16=1</c> unless the caller
    /// says otherwise: the laptop's driver hangs at model load without it (measured 2026-08-16,
    /// docs/UNPROVEN.md), and a hang on load is strictly worse than bf16 being unavailable.
    /// Stage 0.1 — a driver update and a re-run — is what retires this default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The expert-offload pair is the conditional one. It was unconditional on Vulkan until
    /// 2026-08-25, which was the second machine's answer applied to every machine: on that
    /// laptop's UMA split a 26B-class mixture cannot load at all without it, and on a card with
    /// memory of its own it parks in system RAM weights that would have fitted in VRAM. Those
    /// are not the same cost — one is a model that does not run, the other is a model that runs
    /// slowly — which is why <see cref="GpuClass.Unknown"/> resolves to system memory: the
    /// unanswered question takes the failure that still starts.
    /// </para>
    /// <para>
    /// Neither branch of the automatic rule has been measured against the other on one machine.
    /// The card side has never been measured at all — no discrete-GPU Vulkan ask run exists —
    /// and docs/UNPROVEN.md carries that as its own entry.
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<string, string> BuildEnvironment(
        ComputeBackend backend,
        IReadOnlyDictionary<string, string> overrides,
        MoeExpertPlacement placement = MoeExpertPlacement.Automatic,
        VulkanGraphics? graphics = null,
        long modelBytes = 0)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);

        // Work around ggml-vulkan's bfloat16 path.
        if (backend == ComputeBackend.Vulkan)
        {
            environment["GGML_VK_DISABLE_BFLOAT16"] = "1";
        }

        // Explicit placement applies on CUDA too. Automatic CUDA keeps the measured device
        // path; the Vulkan memory-fit estimate would offload models that fit on CUDA.
        var offloadExperts = backend switch
        {
            ComputeBackend.Cpu => false,
            ComputeBackend.Vulkan => ExpertsGoToSystemMemory(placement, graphics, modelBytes),
            _ => placement == MoeExpertPlacement.SystemMemory,
        };

        if (offloadExperts)
        {
            // The measured UMA configuration needed these expert weights in system memory.
            environment["LLAMA_ARG_CPU_MOE"] = "1";

            // Disable host fallback on Vulkan to stay within the split UMA pinned heap.
            if (backend == ComputeBackend.Vulkan)
            {
                environment["LLAMA_ARG_NO_HOST"] = "1";
            }
        }

        foreach (var (name, value) in overrides)
        {
            environment[name] = value;
        }

        return environment;
    }

    internal static void ApplyEnvironment(IDictionary<string, string?> environment, ComputeBackend backend,
        LlamaServerOptions options, VulkanGraphics? graphics, long modelBytes)
    {
        if (backend != ComputeBackend.Cpu && options.ExpertPlacement != MoeExpertPlacement.Automatic)
        {
            // A host shell's offload settings must not override an explicit choice in the app.
            environment.Remove("LLAMA_ARG_CPU_MOE");
            environment.Remove("LLAMA_ARG_N_CPU_MOE");
            environment.Remove("LLAMA_ARG_NO_HOST");
        }

        foreach (var (name, value) in BuildEnvironment(
            backend, options.Environment, options.ExpertPlacement, graphics, modelBytes))
        {
            environment[name] = value;
        }
    }

    /// <summary>
    /// The automatic rule, and the two ways to overrule it. Pure and internal so the suite holds
    /// it without a Vulkan loader: the probe answers <see cref="VulkanGraphics"/>, and everything
    /// that turns on the answer is here.
    /// </summary>
    internal static bool ExpertsGoToSystemMemory(
        MoeExpertPlacement placement, VulkanGraphics? graphics, long modelBytes) =>
        placement switch
        {
            MoeExpertPlacement.Device => false,
            MoeExpertPlacement.SystemMemory => true,

            // Automatic: a card holds its own experts when they fit on it. Everything else — the
            // processor's graphics, a machine that could not be asked, and a card too small for
            // the model in front of it — does not.
            _ => graphics is not { Class: GpuClass.Discrete } card
                 || !FitsOnDevice(modelBytes, card.DeviceLocalBytes),
        };

    /// <summary>
    /// The model file's size, or zero when it cannot be read. Never throws: a placement decision
    /// must not be the thing that stops a load, and zero is the answer that keeps the experts
    /// where they are known to work.
    /// </summary>
    private static long SizeOrZero(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Estimates fit as model bytes plus 25% and 1 GiB. Unknown sizes do not fit.</summary>
    /// <remarks>
    /// The measured 8.87 GiB file used 11.7 GiB at 53,248 tokens, including 1.63 GiB of KV.
    /// Context-specific KV growth is outside this estimate. The allowance is conservative because
    /// the server runs with <c>--fit off</c> (docs/UNPROVEN.md).
    /// </remarks>
    internal static bool FitsOnDevice(long modelBytes, long deviceLocalBytes) =>
        modelBytes > 0
        && deviceLocalBytes > 0
        && modelBytes + (modelBytes / 4) + GibiByte <= deviceLocalBytes;

    private const long GibiByte = 1L << 30;

    internal static Task<int?> CheckStartupAsync(
        HttpClient client, Func<CancellationToken, Task> waitHealthy, bool readContextSize,
        TimeSpan timeout, Func<string> outputTail, CancellationToken ct)
    {
        // One startup deadline covers the health polling and the context handshake, including
        // a reply that stalls after the child accepted the connection.
        var healthy = false;
        return RunWithDeadlineAsync<int?>(async deadline =>
        {
            await waitHealthy(deadline).ConfigureAwait(false);
            healthy = true;
            return readContextSize
                ? await LlamaServerPromptBudget.ReadContextSizeAsync(client, deadline).ConfigureAwait(false)
                : null;
        }, timeout, () =>
        {
            var state = healthy ? "report its available context at /props" : "become healthy";
            return $"llama-server did not {state} within {timeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)} s. "
                + $"Its last lines:\n{outputTail()}";
        }, ct);
    }

    internal static async Task<T> RunWithDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation, TimeSpan timeout, Func<string> timeoutMessage, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            var result = await operation(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage(), exception);
        }
    }

    private async Task WaitHealthyAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"llama-server exited with code {_process.ExitCode} before it became healthy. "
                    + $"Its last lines:\n{await DrainedOutputTailAsync().ConfigureAwait(false)}");
            }

            try
            {
                using var response = await Client.GetAsync("health", ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet; a 9 GB model is tens of seconds from a cold disk.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_tailGate)
        {
            _tail.Enqueue(line);
            while (_tail.Count > OutputTailLines)
            {
                _tail.Dequeue();
            }
        }
    }

    /// <summary>
    /// Binds port 0 to learn a free port, then releases it for the child. The port can be taken
    /// in the gap; the cost of that race is a failed start with the child's own message, not a
    /// silent misbind, and the child binds loopback only either way.
    /// </summary>
    private static int TakeFreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        try
        {
            if (!_process.HasExited)
            {
                // The kill is the unload — decided, not expedient: a process exit is the one
                // unload that cannot leak VRAM, and the adapter returning to idle after it is
                // measured (docs/UNPROVEN.md).
                _process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone between the check and the kill.
        }
        catch (OperationCanceledException)
        {
            // Disposal already requested termination; the Windows job can help if assigned.
        }
        finally
        {
            _process.Dispose();
        }
    }
}
