using Parakeet.Core.Transcription;

namespace Parakeet.Engine.LlamaServer;

/// <summary>Owns one wrapper's child and serializes startup, replacement and disposal.</summary>
internal sealed class LlamaServerChild(LlamaServerOptions options, bool readContextSize) : IAsyncDisposable
{
    private readonly SemaphoreSlim _loading = new(1, 1);
    private LlamaServerInstall? _install;
    private bool _disposed;

    public LlamaServerProcess? Server { get; private set; }
    public int AvailableContextTokens { get; private set; }

    public ComputeBackend Backend => (_install ?? LlamaServerLocator.TryFind(options.Backend, options.ServerRoot))?.Backend
        ?? options.Backend
        ?? ComputeBackend.Cpu;

    public void ThrowIfDisposed(object owner) => ObjectDisposedException.ThrowIf(_disposed, owner);

    public async ValueTask LoadAsync(object owner, CancellationToken ct)
    {
        ThrowIfDisposed(owner);

        // Concurrent loads must reuse the first live child. Check again under the gate in case
        // this load was queued before disposal began.
        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed(owner);
            if (Server is { HasExited: false })
            {
                return;
            }

            await StopAsync().ConfigureAwait(false);
            _install = LlamaServerLocator.TryFind(options.Backend, options.ServerRoot)
                ?? throw new InvalidOperationException(
                    options.Backend is { } wanted
                        ? $"No {LlamaServerLocator.BackendDirectoryName(wanted)} llama-server drop is vendored. Run scripts/vendor-llm-natives.ps1 -Backends {LlamaServerLocator.BackendDirectoryName(wanted)}."
                        : "No llama-server drop is vendored at all. Run scripts/vendor-llm-natives.ps1.");

            var server = await LlamaServerProcess.StartAsync(_install, options, ct, readContextSize)
                .ConfigureAwait(false);
            if (readContextSize)
            {
                AvailableContextTokens = server.AvailableContextTokens!.Value;
            }
            Server = server;
        }
        finally
        {
            _loading.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        // Mark the wrapper closed before waiting. A load already holding the gate must be
        // allowed to hand over its process before disposal can kill it and dispose the semaphore.
        _disposed = true;
        await _loading.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _loading.Release();
            _loading.Dispose();
        }
    }

    private async ValueTask StopAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync().ConfigureAwait(false);
            Server = null;
        }
    }
}
