namespace Meep2.SDK.Secrets;

/// <summary>
/// A secret couldn't be read for a reason that isn't the module's fault and isn't a refusal: there's no vault, no such
/// secret, the vault is locked, or it's damaged. The message says what to run to put it right.
/// </summary>
/// <remarks>
/// <see cref="Modules.ModuleContext.ReadSecretAsync"/> throws it. The runtime emits an error in place of the message
/// and goes on, without restarting the module or counting it towards stopping its branch, since restarting doesn't
/// bring a secret back. A secret's allow-list refusing the pipeline or plugin is a
/// <see cref="Security.PermissionDeniedException"/> instead, as any other refusal is.
/// </remarks>
public sealed class SecretUnavailableException : Exception
{
    /// <summary>Makes the exception.</summary>
    /// <param name="secret">The secret's name, or null if no one secret was asked for.</param>
    /// <param name="message">What went wrong, and what to run to put it right.</param>
    /// <param name="innerException">The exception behind it, or null.</param>
    public SecretUnavailableException(string? secret, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Secret = secret;
    }

    /// <summary>The secret's name, or null if no one secret was asked for.</summary>
    public string? Secret { get; }
}
