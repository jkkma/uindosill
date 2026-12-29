using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Parakeet.Engine.Python;

/// <summary>
/// The child interpreter and the line protocol over its stdin and stdout.
/// </summary>
/// <remarks>
/// <para>
/// Starts one reusable process lazily when a model is needed, then stops it on disposal.
/// </para>
/// <para>
/// <b>stdout is the protocol and stderr is everything else.</b> The Python side redirects its own
/// file descriptor 1 at start-up (see <c>protocol.claim_stdout</c>), so a <c>print</c>, an
/// <c>os.write</c>, a C extension's <c>printf</c> and a child process it spawns all land on
/// stderr; this side keeps the tail of stderr so that when the child dies there is something to
/// report other than "it died", and treats whatever still reaches stdout without being a protocol
/// message as one more line of that tail rather than as a reason to stop reading. A traceback that
/// nobody kept is the difference between a bug report and a shrug.
/// </para>
/// <para>
/// Requests are correlated by id rather than by order, because progress messages interleave with
/// results and a second request may be sent before the first has finished. Nothing here assumes a
/// reply arrives before the next message does.
/// </para>
/// </remarks>
public sealed class PythonSidecar : IAsyncDisposable
{
    /// <summary>The protocol number this host speaks. Must match the sidecar's.</summary>
    /// <remarks>
    /// The host rejects a different version at hello. ProtocolVersionTests checks this value
    /// against PROTOCOL_VERSION in the Python source.
    /// </remarks>
    public const int ProtocolVersion = 6;

    private const int StandardErrorLinesKept = 200;

    private static readonly string Bootstrap = ReadBootstrap();

    private static string ReadBootstrap()
    {
        using var stream = typeof(PythonSidecar).Assembly.GetManifestResourceStream(
            "Parakeet.Engine.Python.sidecar_bootstrap.py")
            ?? throw new InvalidOperationException("The Python launch bootstrap is missing from the assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private readonly Func<CancellationToken, Task<PythonRuntime.Resolution>> _resolveRuntime;
    private readonly ConcurrentDictionary<int, Pending> _pending = new();
    private readonly Queue<string> _standardError = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _errorGate = new();

    private Process? _process;
    private Task? _reader;
    private Task? _errorReader;
    private PythonSidecarException? _fault;
    private int _nextId;
    private volatile bool _disposed;

    /// <summary>
    /// True only once the handshake has passed — the fast path's key, and deliberately not
    /// <c>_process</c>: a process exists for the whole stretch of the handshake, and a caller
    /// released on its existence would send requests onto a pipe whose protocol nobody had
    /// checked yet.
    /// </summary>
    private volatile bool _started;

    /// <summary>Prepares the bundled interpreter asynchronously when the child is first started.</summary>
    public PythonSidecar()
        : this(static ct => PythonBundleInstaller.EnsureUnpackedAsync(ct: ct))
    {
    }

    public PythonSidecar(PythonRuntime.Resolution runtime)
        : this(_ => Task.FromResult(runtime))
    {
        ArgumentNullException.ThrowIfNull(runtime);
    }

    internal PythonSidecar(Func<CancellationToken, Task<PythonRuntime.Resolution>> resolveRuntime) =>
        _resolveRuntime = resolveRuntime;

    /// <summary>How long a death may wait for the child's stderr to end before it is reported.</summary>
    internal TimeSpan LastWordsLimit { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>What the sidecar said about itself at the handshake.</summary>
    public JsonElement? Hello { get; private set; }

    /// <summary>
    /// True once the child is known to be gone, or to have failed its handshake, or to have broken
    /// the protocol — after which every request is refused at once rather than written to a pipe
    /// nothing is reading.
    /// </summary>
    /// <remarks>
    /// Before this existed a dead child was discovered by the next write, and only by it: the
    /// diariser decodes and stages a whole file before it sends anything, so in a batch every file
    /// after the one the child died on paid its own decode and then failed the same way. The first
    /// failure is the one that is kept, because it carries the reason — the traceback tail, the
    /// protocol number — and everything after it is a consequence.
    /// </remarks>
    public bool IsFaulted => _fault is not null;

    /// <summary>Throws the recorded failure, if there is one.</summary>
    /// <remarks>
    /// For a caller with work to do before its request, so that the sidecar's death is found out
    /// before that work rather than by the write after it. A fresh exception each time, with the
    /// recorded one as its inner, so every caller gets its own stack and the first one's message.
    /// </remarks>
    public void ThrowIfFaulted()
    {
        if (_fault is { } fault)
        {
            throw new PythonSidecarException(fault.Message, fault);
        }
    }

    /// <summary>
    /// Records <paramref name="fresh"/> as the sidecar's failure unless one is already recorded,
    /// and returns the one that stands — <paramref name="fresh"/> itself when it was first, or a
    /// new exception carrying the earlier one's message when it was not.
    /// </summary>
    private PythonSidecarException Faulted(PythonSidecarException fresh)
    {
        var standing = Interlocked.CompareExchange(ref _fault, fresh, null);
        return standing is null ? fresh : new PythonSidecarException(standing.Message, standing);
    }

    private sealed class Pending
    {
        public required TaskCompletionSource<JsonElement> Completion { get; init; }

        public IProgress<(int Completed, int Total)>? Progress { get; init; }

        /// <summary>
        /// Cancelled by its caller after it reached the child, and not yet answered: the child is
        /// working on something nobody wants.
        /// </summary>
        public volatile bool Abandoned;
    }

    /// <summary>
    /// True when the child was put in a job the operating system kills when this process ends,
    /// however it ends. False off Windows, or when the job could not be created or joined.
    /// </summary>
    public bool InKillOnCloseJob { get; private set; }

    /// <summary>Starts the interpreter and completes the handshake. Idempotent.</summary>
    /// <remarks>
    /// Startup completes at hello. A failed handshake is recorded and refused on later starts.
    /// </remarks>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFaulted();

        if (_started)
        {
            return;
        }

        // Serialize starts through the handshake; the second check sees success or the recorded fault.
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfFaulted();

            if (_started)
            {
                return;
            }

            await StartLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _startGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposal won the race against a start still in flight; the gate went with it.
            }
        }
    }

    private async Task StartLockedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var runtime = await _resolveRuntime(ct).ConfigureAwait(false);
        // Preparation can outlive a cancellation or a close. Neither may start a new child.
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var start = new ProcessStartInfo
        {
            FileName = runtime.Interpreter,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),

            // All three. A redirected stdin with no encoding named takes the console's input code
            // page, and on a CP850 console that hands the child "Jos\x82" for "José". Nothing
            // depended on it, because the writer below escapes non-ASCII — which is the kind of
            // coincidence that holds until the day it does not.
            StandardInputEncoding = new UTF8Encoding(false),
        };

        // Embedded CPython's ._pth ignores PYTHONPATH. The bootstrap installs only the roots
        // resolved by the host, with the CUDA overlay before the bundle's CPU packages. Paths
        // travel as separate arguments, never as interpolated Python code.
        start.ArgumentList.Add("-I");   // ignore inherited Python paths, user site and the working directory
        start.ArgumentList.Add("-X");
        start.ArgumentList.Add("utf8"); // -I also ignores PYTHONIOENCODING; the protocol is always UTF-8
        start.ArgumentList.Add("-u");   // unbuffered: a buffered reply is a deadlock that looks like a slow model
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(Bootstrap);
        if (runtime.CudaPackRoot is { Length: > 0 } pack)
        {
            start.ArgumentList.Add(pack);
        }

        start.ArgumentList.Add(runtime.PackageRoot);
        start.Environment.Remove("PYTHONPATH");

        try
        {
            _process = Process.Start(start)
                ?? throw new PythonSidecarException($"Could not start {runtime.Interpreter}.");
        }
        catch (Exception exc) when (exc is not PythonSidecarException)
        {
            throw new PythonSidecarException($"Could not start {runtime.Interpreter}: {exc.Message}", exc);
        }

        // In the operating system's hands as well as this class's: a host that dies without
        // reaching DisposeAsync — killed from Task Manager, crashed, stopped in a debugger — takes
        // the child with it instead of leaving a gigabyte of weights resident behind a closed pipe.
        InKillOnCloseJob = Core.Hosting.KillOnCloseJob.TryAssign(_process);

        // stderr first: the stdout reader waits on it when the child dies, which can be at once.
        _errorReader = Task.Run(ReadErrorLoopAsync, CancellationToken.None);
        _reader = Task.Run(ReadLoopAsync, CancellationToken.None);

        try
        {
            var hello = await SendAsync("hello", _ => { }, null, ct).ConfigureAwait(false);
            Hello = hello;

            var protocol = Int32Field(hello, "protocol") ?? -1;
            if (protocol != ProtocolVersion)
            {
                throw new PythonSidecarException(
                    $"The Python engines speak protocol {protocol} and this build speaks {ProtocolVersion}. " +
                    "The bundled Python and the application are out of step, reinstall rather than mixing them.");
            }

            _started = true;
        }
        catch (Exception exc)
        {
            // Recorded before the kill, so that this reason stands over the "exited unexpectedly"
            // the reader will report once the child is gone — unless the child went first, in which
            // case its own death, with the stderr tail attached, is the better reason and is kept.
            Faulted(exc as PythonSidecarException
                ?? new PythonSidecarException($"The Python engines failed their handshake: {exc.Message}", exc));
            TryKill();
            throw;
        }
    }

    private void TryKill()
    {
        try
        {
            if (_process is { HasExited: false } process)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already gone.
        }
    }

    /// <summary>Sends one request and waits for its result.</summary>
    /// <remarks>
    /// <paramref name="write"/> fills in the request's own fields; the id and op are this method's.
    /// An error message from the sidecar becomes a <see cref="PythonEngineException"/> carrying the
    /// kind, which is what lets a caller tell "this file could not be read" from "the model is not
    /// there" without matching on message text.
    /// </remarks>
    public async Task<JsonElement> SendAsync(
        string op,
        Action<Utf8JsonWriter> write,
        IProgress<(int Completed, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFaulted();

        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending
        {
            Completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously),
            Progress = progress,
        };

        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("op", op);
            write(writer);
            writer.WriteEndObject();
        }

        // The newline travels with the line, in one write. Written separately, a cancellation
        // landing between the two left a request on the pipe with no terminator, and the next
        // request's line glued onto it as one line neither side could read.
        var line = Encoding.UTF8.GetString(buffer.ToArray()) + "\n";

        _pending[id] = pending;

        // Again, now that the entry is visible. A fault recorded since the check above has already
        // failed everything that was waiting, and nothing would come back for this one.
        if (IsFaulted)
        {
            _pending.TryRemove(id, out _);
            ThrowIfFaulted();
        }

        using var registration = ct.Register(() => pending.Completion.TrySetCanceled(ct));

        try
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Cancelled at the gate: nothing reached the child under this id, so nothing is left
            // waiting for a reply to it.
            _pending.TryRemove(id, out _);
            throw;
        }

        // Taking the gate commits one whole line. The caller may cancel its wait, but the writer
        // retains the gate until the full line has crossed the pipe so later writes cannot interleave.
        async Task<PythonSidecarException?> WriteWholeLineAsync()
        {
            try
            {
                var input = _process?.StandardInput
                    ?? throw new PythonSidecarException("The Python engines are not running.");
                await input.WriteAsync(line.AsMemory()).ConfigureAwait(false);
                await input.FlushAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception exc)
            {
                // A write that fails is a child that is gone, and the tail of what it said before
                // it went belongs on this message as much as on the reader's — this is the one a
                // batch sees when the child died between two files, with nothing pending to carry
                // the other. Returned rather than thrown, because a caller that already stopped
                // waiting would leave a thrown one unobserved.
                await LastWordsAsync().ConfigureAwait(false);
                return Faulted(new PythonSidecarException(
                    $"The Python engines stopped accepting input: {exc.Message}" + DescribeStandardError(), exc));
            }
            finally
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposal won the race against a write its caller had abandoned; the gate it
                    // would have released is gone with everything else.
                }
            }
        }

        var wrote = WriteWholeLineAsync();
        try
        {
            if (await wrote.WaitAsync(ct).ConfigureAwait(false) is { } failure)
            {
                // The write failed, so nothing reached a child anyone will hear from again and
                // nothing is left waiting for a reply to it.
                _pending.TryRemove(id, out _);
                throw failure;
            }

            return await pending.Completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Once committed, a line finishes writing independently of the caller. Keep the
            // entry for its late reply and mark it so disposal can kill abandoned work.
            pending.Abandoned = true;

            throw;
        }
    }

    private async Task ReadLoopAsync()
    {
        var output = _process!.StandardOutput;
        try
        {
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                Dispatch(line);
            }
        }
        catch (Exception exc)
        {
            // The stream, not a message: Dispatch records what it cannot read rather than throwing,
            // so what arrives here is the pipe itself failing under the reader.
            await LastWordsAsync().ConfigureAwait(false);
            FailAll(Faulted(new PythonSidecarException(
                $"The Python engines' output ended: {exc.Message}" + DescribeStandardError(), exc)));
            return;
        }

        // stdout closed: the child is gone, so nothing still waiting will ever be answered — and
        // nothing sent later will be either, which is what recording the fault is for.
        await LastWordsAsync().ConfigureAwait(false);
        FailAll(Faulted(new PythonSidecarException(
            "The Python engines exited unexpectedly." + DescribeStandardError())));
    }

    /// <summary>Routes one line of the child's stdout to the request it answers, or records it as noise.</summary>
    /// <remarks>
    /// Only JSON objects with integer IDs are protocol envelopes. Malformed stdout and invalid
    /// progress counts go to diagnostics, while optional error fields retain their defaults.
    /// </remarks>
    private void Dispatch(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            // Not protocol. The Python side sends everything else to stderr, so this means a
            // library wrote to a handle it should not have; record it and carry on rather than
            // tearing down a run over one stray line.
            RecordStandardError("non-protocol line on stdout: " + Truncate(line));
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                // JSON, but not a message. A bare number, string or array is the same stray line
                // as one that does not parse; it parsed by coincidence.
                RecordStandardError("non-protocol line on stdout: " + Truncate(line));
                return;
            }

            if (Int32Field(root, "id") is not { } id)
            {
                RecordStandardError("protocol message with no id: " + Truncate(line));
                return;
            }

            var type = StringField(root, "type");

            if (type == "progress")
            {
                if (Int32Field(root, "completed") is not { } completed || Int32Field(root, "total") is not { } total)
                {
                    RecordStandardError("progress message with a count that is not an integer: " + Truncate(line));
                    return;
                }

                if (_pending.TryGetValue(id, out var running) && running.Progress is { } report)
                {
                    report.Report((completed, total));
                }

                return;
            }

            if (type is not ("result" or "error"))
            {
                RecordStandardError("protocol message with unknown type: " + Truncate(line));
                return;
            }

            if (!_pending.TryRemove(id, out var pending))
            {
                return;
            }

            if (type == "error")
            {
                var kind = StringField(root, "kind") ?? "internal";
                var message = StringField(root, "message") ?? "";
                var trace = StringField(root, "traceback");
                pending.Completion.TrySetException(new PythonEngineException(kind, message, trace));
                return;
            }

            // The document owns the memory the element points at, so it is cloned rather than
            // disposed out from under the awaiting caller.
            pending.Completion.TrySetResult(root.Clone());
        }
    }

    /// <summary>The field as a string, or null when it is missing or is not one.</summary>
    private static string? StringField(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// The field as an integer, or null when it is missing, is not a number, or is a number an
    /// <see cref="int"/> does not hold — <c>1.0</c> and <c>99999999999</c> both read as null
    /// rather than throwing, which is the whole difference between this and <c>GetInt32</c>.
    /// </summary>
    private static int? Int32Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private async Task ReadErrorLoopAsync()
    {
        var error = _process!.StandardError;
        try
        {
            while (await error.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                RecordStandardError(line);
            }
        }
        catch
        {
            // The child is going away; its stderr going with it is not itself an error.
        }
    }

    /// <summary>Waits for the child's stderr to end, so that the fault about to be recorded carries the reason.</summary>
    /// <remarks>
    /// stdout and stderr end together but are read by two tasks, and the fault keeps its first
    /// message for good. Bounded, because a process the child started inherits its stderr and can
    /// hold it open long after the child has gone.
    /// </remarks>
    private Task LastWordsAsync() =>
        IsFaulted || _errorReader is not { } errorReader
            ? Task.CompletedTask
            : Task.WhenAny(errorReader, Task.Delay(LastWordsLimit));

    private void RecordStandardError(string line)
    {
        lock (_errorGate)
        {
            _standardError.Enqueue(line);
            while (_standardError.Count > StandardErrorLinesKept)
            {
                _standardError.Dequeue();
            }
        }
    }

    /// <summary>The tail of the child's stderr, for a message about why it died.</summary>
    public string DescribeStandardError()
    {
        string[] lines;
        lock (_errorGate)
        {
            lines = [.. _standardError];
        }

        return lines.Length == 0
            ? string.Empty
            : Environment.NewLine + "Last output from the Python engines:" + Environment.NewLine +
              string.Join(Environment.NewLine, lines.TakeLast(20));
    }

    private void FailAll(Exception exception)
    {
        foreach (var id in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.Completion.TrySetException(exception);
            }
        }
    }

    private static string Truncate(string value) => value.Length <= 200 ? value : value[..200] + "…";

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var process = _process;
        if (process is null)
        {
            return;
        }

        // Ask for graceful shutdown unless abandoned work would keep the child busy. In that case
        // kill at once; a graceful shutdown also falls back to termination if it takes too long.
        if (_pending.Values.Any(p => p.Abandoned))
        {
            TryKill();
        }
        else
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SendShutdownAsync(timeout.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                TryKill();
            }
        }

        FailAll(new PythonSidecarException("The Python engines were shut down."));

        try
        {
            // One limit for the two, because the first may itself be waiting for the second.
            await Task.WhenAll(_reader ?? Task.CompletedTask, _errorReader ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // The readers end when the pipes close; a slow one is not worth blocking a shutdown.
        }

        process.Dispose();
        _writeGate.Dispose();
        _startGate.Dispose();
        _process = null;
    }

    private async Task SendShutdownAsync(CancellationToken ct)
    {
        // Not through SendAsync: that refuses once disposed, and this runs during disposal.
        var id = Interlocked.Increment(ref _nextId);
        var input = _process?.StandardInput;
        if (input is null)
        {
            return;
        }

        await input.WriteAsync($"{{\"id\":{id},\"op\":\"shutdown\"}}\n".AsMemory(), ct).ConfigureAwait(false);
        await input.FlushAsync(ct).ConfigureAwait(false);
        input.Close();
    }
}

/// <summary>
/// A failure the sidecar reported, as opposed to a failure of the sidecar.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> is the closed vocabulary the protocol defines — <c>request</c>, <c>model</c>,
/// <c>audio</c>, <c>internal</c> — so a caller can decide whether to abandon a batch or skip a file
/// without matching on message text, which is how a reworded message silently changes behaviour.
/// </remarks>
public sealed class PythonEngineException : Exception
{
    public PythonEngineException(string kind, string message, string? pythonTraceback = null)
        : base(message)
    {
        Kind = kind;
        PythonTraceback = pythonTraceback;
    }

    public string Kind { get; }

    /// <summary>The child's traceback, when it sent one. Diagnostics, never shown to a user as-is.</summary>
    public string? PythonTraceback { get; }
}
