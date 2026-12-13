namespace Meep2.SDK.Secrets;

/// <summary>
/// The secrets a module may read, as its host gives them to it.
/// </summary>
/// <remarks>
/// <para>
/// A module names a secret; it never holds a path to the vault or a key that opens it. The host opens the vault once,
/// checks the secret's allow-list against the pipeline and plugin asking, and gives back a
/// <see cref="SecretLease"/> that is disposed when the request is done.
/// </para>
/// <para>
/// A plugin is trusted code, so this interface is about least privilege and keeping values out of messages, not about
/// stopping a plugin that means harm. Declare <c>[RequiresPermission("meep.secrets.read")]</c> and
/// <c>[ChecksPermission]</c> on the verb that reads one, so the pipeline's own permissions and the verb catalogue say
/// what it touches.
/// </para>
/// </remarks>
public interface ISecretStore
{
    /// <summary>
    /// Reads a secret, or throws if there's no such secret, if this pipeline or plugin may not use it, or if the
    /// vault is locked.
    /// </summary>
    /// <param name="name">The secret's name, such as <c>deepseek</c>.</param>
    /// <param name="cancellationToken">Cancels waiting for the vault to open.</param>
    ValueTask<SecretLease> GetAsync(string name, CancellationToken cancellationToken);

    /// <summary>Lists what the vault holds, without values, or throws if the vault is locked.</summary>
    ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken);
}
