using Meep2.SDK.Secrets;

namespace Meep2.Secrets;

/// <summary>
/// The vault as one pipeline and plugin see it: the same open vault, with every read checked against their allow-list.
/// The runtime gives each module one of these through <c>context.Secrets</c>.
/// </summary>
/// <remarks>
/// The provider owns the open vault and its lifetime. Opening is lazy, so a pipeline that never reads a secret never
/// asks for a passphrase or touches the Keychain.
/// </remarks>
public sealed class PipelineSecretStore(Func<CancellationToken, ValueTask<SecretStore>> open, SecretUse use) : ISecretStore
{
    /// <summary>The pipeline and plugin the store is bound to, for a message or a log.</summary>
    public SecretUse Use { get; } = use;

    /// <summary>Reads a secret, opening the vault first if it isn't open yet.</summary>
    public async ValueTask<SecretLease> GetAsync(string name, CancellationToken cancellationToken)
    {
        var store = await open(cancellationToken).ConfigureAwait(false);
        return await store.GetAsync(new SecretName(name), Use, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists what the vault holds, without values.</summary>
    public async ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var store = await open(cancellationToken).ConfigureAwait(false);
        return await store.ListAsync(cancellationToken).ConfigureAwait(false);
    }
}
