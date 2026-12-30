using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep2.Secrets;

/// <summary>
/// The vault as one module sees it: the host's open vault, with every read checked against the secret's allow-list for
/// who is asking. The runtime gives each module one of these, which <c>context.ReadSecretAsync</c> reads through.
/// </summary>
/// <remarks>
/// <para>
/// The provider owns the open vault and its lifetime. Opening is lazy, so a pipeline that never reads a secret never
/// asks for a passphrase or touches the Keychain.
/// </para>
/// <para>
/// The vault's own exceptions are Meep's, which a plugin can't see, so they're given to modules as the SDK's: an
/// allow-list that doesn't name the asker as <see cref="PermissionDeniedException"/>, a refusal like any other, and
/// anything else as <see cref="SecretUnavailableException"/>.
/// </para>
/// </remarks>
public sealed class PipelineSecretStore : ISecretStore
{
    private readonly SecretStoreProvider _provider;

    internal PipelineSecretStore(SecretStoreProvider provider, SecretAsker asker)
    {
        _provider = provider;
        Asker = asker;
    }

    /// <summary>Who the store reads for: the module, its pipeline and who vouches for it, and its plugin.</summary>
    public SecretAsker Asker { get; }

    /// <summary>Reads a secret, opening the vault first if it isn't open yet.</summary>
    public async ValueTask<SecretLease> GetAsync(SecretName name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        try
        {
            return await _provider.GetAsync(name, Asker, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretAccessDeniedException denied)
        {
            throw new PermissionDeniedException(new PermissionName(MeepPermissions.SecretsRead), denied.Message);
        }
        catch (SecretStoreException exception)
        {
            throw new SecretUnavailableException(name.Value, exception.Message, exception);
        }
    }

    /// <summary>Lists what the vault holds, without values.</summary>
    public async ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken)
    {
        try
        {
            var store = await _provider.StoreAsync(cancellationToken).ConfigureAwait(false);
            return await store.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreException exception)
        {
            throw new SecretUnavailableException(null, exception.Message, exception);
        }
    }

    /// <summary>The asking plugin's own key for a purpose, made and kept in the vault the first time (sensitivity.md, Q935).</summary>
    public async ValueTask<OwnKey> OwnKeyAsync(string purpose, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        try
        {
            return await _provider.OwnKeyAsync(purpose, Asker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SecretStoreException or IOException or UnauthorizedAccessException)
        {
            throw new SecretUnavailableException(null, exception.Message, exception);
        }
    }
}
