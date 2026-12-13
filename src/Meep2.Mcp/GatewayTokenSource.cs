using Meep2.SDK.Secrets;
using Meep2.Secrets;

namespace Meep2.Mcp;

/// <summary>Reads the gateway's bearer tokens from the vault by name; a token value never comes from the config.</summary>
/// <remarks>
/// The lease is disposed as soon as the text is read, but <see cref="SecretLease.Text"/> is a string and can't be
/// zeroed. The header dictionary holds it while the MCP client lives; that is the same exposure any HTTP client has.
/// The vault's allow-list should name <c>plugin:meep-mcp</c>, not <c>*</c>.
/// </remarks>
public sealed class GatewayTokenSource : IAsyncDisposable
{
    private readonly SecretStoreOptions _options;
    private SecretStore? _store;

    /// <summary>Opens the vault in Meep's folder, with a daemon's passphrase rules.</summary>
    public GatewayTokenSource(string home) : this(SecretStoreOptions.ForDaemon(home))
    {
    }

    /// <summary>Opens the vault with explicit options, for a host or test that supplies the passphrase.</summary>
    public GatewayTokenSource(SecretStoreOptions options) => _options = options;

    /// <summary>Reads a token from the vault, opening it on first use.</summary>
    public async ValueTask<string> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_store is null)
            _store = await SecretStore.OpenAsync(_options, cancellationToken).ConfigureAwait(false);
        using var lease = await _store.GetAsync(
            new SecretName(name),
            new SecretUse(Plugin: "meep-mcp"),
            cancellationToken).ConfigureAwait(false);
        return lease.Text;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
            await _store.DisposeAsync().ConfigureAwait(false);
    }
}
