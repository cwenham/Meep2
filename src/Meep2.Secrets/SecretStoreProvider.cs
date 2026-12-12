using System.Collections.Concurrent;
using Meep2.SDK.Secrets;

namespace Meep2.Secrets;

/// <summary>
/// The host's vault, opened once and shared by every pipeline it runs. Each pipeline and plugin gets a
/// <see cref="PipelineSecretStore"/> bound to it; disposing the provider locks the vault.
/// </summary>
public sealed class SecretStoreProvider(SecretStoreOptions options) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, PipelineSecretStore> _stores = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _opening = new(1, 1);
    private SecretStore? _store;
    private bool _disposed;

    /// <summary>The store bound to <paramref name="pipeline"/>, with no plugin.</summary>
    public ISecretStore For(string pipeline) => For(pipeline, plugin: null);

    /// <summary>
    /// The store bound to <paramref name="pipeline"/> and <paramref name="plugin"/>, made on first use and shared
    /// after. A secret's allow-list may name either.
    /// </summary>
    public ISecretStore For(string pipeline, string? plugin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeline);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = pipeline + "\u0000" + (plugin ?? "");
        return _stores.GetOrAdd(key, _ => new PipelineSecretStore(OpenAsync, new SecretUse(pipeline, plugin)));
    }

    /// <summary>Zeroes the master key if the vault was opened.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_store is not null)
            await _store.DisposeAsync().ConfigureAwait(false);
        _opening.Dispose();
        _stores.Clear();
    }

    private async ValueTask<SecretStore> OpenAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_store is not null)
            return _store;
        await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_store is null)
                _store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
            return _store;
        }
        finally
        {
            _opening.Release();
        }
    }
}
