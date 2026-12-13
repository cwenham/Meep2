using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep2.Secrets;

/// <summary>
/// The vault as one pipeline and plugin see it: the same open vault, with every read checked against their allow-list.
/// The runtime gives each module one of these, which <c>context.ReadSecretAsync</c> reads through.
/// </summary>
/// <remarks>
/// <para>
/// The provider owns the open vault and its lifetime. Opening is lazy, so a pipeline that never reads a secret never
/// asks for a passphrase or touches the Keychain.
/// </para>
/// <para>
/// The vault's own exceptions are Meep's, which a plugin can't see, so they're given to modules as the SDK's: an
/// allow-list that doesn't name the pipeline or plugin as <see cref="PermissionDeniedException"/>, a refusal like any
/// other, and anything else as <see cref="SecretUnavailableException"/>.
/// </para>
/// </remarks>
public sealed class PipelineSecretStore(Func<CancellationToken, ValueTask<SecretStore>> open, SecretUse use) : ISecretStore
{
    /// <summary>The pipeline and plugin the store is bound to, for a message or a log.</summary>
    public SecretUse Use { get; } = use;

    /// <summary>Reads a secret, opening the vault first if it isn't open yet.</summary>
    public async ValueTask<SecretLease> GetAsync(SecretName name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        try
        {
            var store = await open(cancellationToken).ConfigureAwait(false);
            return await store.GetAsync(name, Use, cancellationToken).ConfigureAwait(false);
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
            var store = await open(cancellationToken).ConfigureAwait(false);
            return await store.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreException exception)
        {
            throw new SecretUnavailableException(null, exception.Message, exception);
        }
    }
}
