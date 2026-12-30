using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Daemon;

/// <summary>
/// Who a client is and what it may do: the daemon's own user, over its local socket, everything; a client with a
/// credential, what its <c>meep.daemon.*</c> permissions allow. Disposing it stops the daemon watching it for revocation.
/// </summary>
internal sealed class AccessGrant : IDisposable
{
    private readonly Action<AccessGrant>? _forget;
    private readonly Lock _lock = new();

    private AccessGrant(Capabilities capabilities, VerifiedMessage? client, string who, CancellationToken revoked, Action<AccessGrant>? forget)
    {
        Capabilities = capabilities;
        Client = client;
        Who = who;
        Revoked = revoked;
        _forget = forget;
    }

    /// <summary>The daemon's own user: everything, never revoked.</summary>
    public static AccessGrant Owner { get; } = new(Capabilities.All, null, $"{Environment.UserName}, the daemon's own user", CancellationToken.None, null);

    /// <summary>A client with a verified credential.</summary>
    public static AccessGrant Of(Capabilities capabilities, VerifiedMessage client, CancellationToken revoked, Action<AccessGrant> forget) =>
        new(capabilities, client, client.Subject is Credential credential ? credential.KeyId : "a client", revoked, forget);

    /// <summary>What it may do.</summary>
    public Capabilities Capabilities { get; }

    /// <summary>
    /// The most sensitive messages it has been let see (sensitivity.md, Q847), or unmarked if it hasn't asked to. What it
    /// has open ends once its credential no longer allows that.
    /// </summary>
    public Sensitivity Revealed { get; private set; }

    /// <summary>Notes that it's let see messages as sensitive as <paramref name="level"/>.</summary>
    public void Reveals(Sensitivity level)
    {
        lock (_lock)
            Revealed = SensitivityLevels.Highest(Revealed, level);
    }

    /// <summary>
    /// The verification of its credential, which a message it injects descends from, or null for the daemon's own user,
    /// whose messages descend from the pipeline's own credential.
    /// </summary>
    public VerifiedMessage? Client { get; }

    /// <summary>Who it is, for the log and for <c>GET /</c>: the credential's key ID, or the daemon's user.</summary>
    public string Who { get; }

    /// <summary>
    /// Cancelled when its credential is revoked, expires, or no longer holds what it was granted, so a stream or socket
    /// it opened ends then (Q250); never cancelled for the daemon's own user.
    /// </summary>
    public CancellationToken Revoked { get; }

    /// <inheritdoc/>
    public void Dispose() => _forget?.Invoke(this);
}
