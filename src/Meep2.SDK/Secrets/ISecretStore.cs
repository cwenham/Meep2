namespace Meep2.SDK.Secrets;

/// <summary>
/// The vault as a host gives it to a pipeline: bound to the pipeline and plugin asking, so the vault's allow-list
/// decides. A module doesn't use this itself; it calls <see cref="Modules.ModuleContext.ReadSecretAsync"/>, which
/// checks <c>meep.secrets.read</c> first.
/// </summary>
/// <remarks>
/// <para>
/// A module names a secret; it never holds a path to the vault or a key that opens it. The host opens the vault once,
/// checks the secret's allow-list against the pipeline and plugin asking, and gives back a
/// <see cref="SecretLease"/> that is disposed when the request is done.
/// </para>
/// <para>
/// A plugin is trusted code, so this is about least privilege and keeping values out of messages, not about stopping
/// a plugin that means harm. Declare <c>[ChecksPermission("meep.secrets.read")]</c> on the verb that reads one, so
/// the verb catalogue says what it touches.
/// </para>
/// </remarks>
public interface ISecretStore
{
    /// <summary>Reads a secret.</summary>
    /// <param name="name">The secret's name, such as <c>deepseek</c>.</param>
    /// <param name="cancellationToken">Cancels waiting for the vault to open.</param>
    /// <exception cref="Security.PermissionDeniedException">The secret's allow-list doesn't name this pipeline or plugin.</exception>
    /// <exception cref="SecretUnavailableException">There's no vault or no such secret, or the vault is locked or damaged.</exception>
    ValueTask<SecretLease> GetAsync(SecretName name, CancellationToken cancellationToken);

    /// <summary>Lists what the vault holds, without values.</summary>
    /// <exception cref="SecretUnavailableException">There's no vault, or it's locked or damaged.</exception>
    ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken);
}
