using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Daemon;

/// <summary>
/// Who may do what through the daemon's API (phase 7). A client presents a credential with each request
/// (<c>Meep-Credential</c>) and signs the request with its key; the daemon verifies both as <c>Verify</c> would, and the
/// credential's <c>meep.daemon.observe</c>, <c>.inject</c> and <c>.control</c> permissions, as gates find them, say what
/// it may do. Without a credential, over the local socket only, the daemon's own user may do everything, and nobody else
/// anything.
/// </summary>
/// <remarks>
/// What a client opened ends when its credential stops counting: when the trust store changes (a revocation, a grant
/// taken away, a definition narrowed), the daemon checks every open stream and socket again, and ends those whose
/// credential no longer holds what it was given; and each ends when its credential expires.
/// </remarks>
internal sealed class DaemonAccess : IDisposable
{
    private readonly ClientGate _gate;
    private readonly Lock _watching = new();
    private readonly Dictionary<AccessGrant, CancellationTokenSource> _open = new(ReferenceEqualityComparer.Instance);
    private readonly Action<string> _log;

    /// <summary>Watches <paramref name="gate"/>'s trust store, to end what clients opened when their credentials stop counting.</summary>
    public DaemonAccess(ClientGate gate, Action<string> log)
    {
        _gate = gate;
        _log = log;
        gate.Trust.Changed += CheckAgainHandler;
    }

    /// <summary>The gate clients' credentials are checked at.</summary>
    public ClientGate Gate => _gate;

    /// <summary>
    /// What a client may do: by the credential its request presents and signs, or for a request over the local
    /// socket without one, by the user the system says <paramref name="peer"/> is. Dispose the grant when the request
    /// ends.
    /// </summary>
    /// <param name="request">The request, as the daemon read it, for its headers, method, address and body.</param>
    /// <param name="local">Whether it came over the local socket, where the system says who the client is.</param>
    /// <param name="peer">The user the system says is on the other end of the local socket, if it said.</param>
    /// <exception cref="DaemonException">The credential didn't verify, or there's none and the client isn't the daemon's user.</exception>
    public AccessGrant GrantOf(IHttpRequest request, bool local, uint? peer)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers.Keys.Any(k => string.Equals(k, "Meep-Credential", StringComparison.OrdinalIgnoreCase)))
            return Verified(request);
        return Unproven(local, peer);
    }

    /// <summary>
    /// Refuses a request before its body is read (Q329): one with a credential that wouldn't verify whatever the
    /// request proves, one from another machine without a credential, and one without a credential over the local
    /// socket from anyone but the daemon's own user. What's left is checked in full, body and all, by <see cref="GrantOf"/>.
    /// </summary>
    /// <returns>
    /// Whether the client's credential says it may start a pipeline (<c>meep.daemon.control</c>), or it's the daemon's
    /// own user. The body limit before the request's signature is checked uses it, so a client that may not start one
    /// can't make the daemon read a larger body than any other request may have.
    /// </returns>
    /// <exception cref="DaemonException">It's refused, saying why.</exception>
    public bool Admit(IReadOnlyDictionary<string, string> headers, bool local, uint? peer)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (headers.FirstOrDefault(h => string.Equals(h.Key, "Meep-Credential", StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } credential)
        {
            if (_gate.WhyNotAdmitted(credential) is { } why)
                throw new DaemonException(401, "The request's credential didn't verify.", why);
            try
            {
                // The credential says what it may do; whether the request proves it holds the key is checked with the
                // body, by GrantOf. That's enough to choose a body limit.
                return SecurityText.Read<Credential>(credential).Permissions
                    .Any(permission => string.Equals(permission.Name, MeepPermissions.DaemonControl, StringComparison.Ordinal));
            }
            catch (FormatException)
            {
                return false; // WhyNotAdmitted would have refused it; don't raise the limit on its word.
            }
        }
        return Unproven(local, peer).Capabilities.HasFlag(Capabilities.Control);
    }

    /// <summary>Whether a client without a credential is the daemon's own user, over the local socket.</summary>
    public static bool IsOwner(bool local, uint? peer) =>
        local && (PeerCredentials.CurrentUser is not { } owner || peer == owner);

    /// <summary>
    /// What a client may do that answered a WebSocket's challenge (Q326): what its credential's <c>meep.daemon.*</c>
    /// permissions allow, watched for revocation as a signed request's are. Dispose it when the socket ends.
    /// </summary>
    /// <exception cref="DaemonException">The answer didn't verify.</exception>
    public AccessGrant GrantOfAnswer(string nonce, string answer, string? binding) => Granted(_gate.VerifyAnswer(nonce, answer, binding));

    // A request without a credential: the daemon's own user, over the local socket, or refused.
    private static AccessGrant Unproven(bool local, uint? peer)
    {
        if (!local)
            throw new DaemonException(401, "A request from another machine needs a credential (Meep-Credential) and a signature with its key (Signature-Input and Signature).");
        var owner = PeerCredentials.CurrentUser;
        if (owner is null || peer == owner)
            return AccessGrant.Owner;
        throw new DaemonException(403, $"Only the user running the daemon may use it without a credential, and you're user {peer?.ToString() ?? "unknown"}. Present a credential that holds meep.daemon.observe, .inject or .control, and sign the request.");
    }

    /// <summary>Throws unless <paramref name="have"/> includes <paramref name="need"/>.</summary>
    /// <exception cref="DaemonException">It doesn't, saying which permission is needed.</exception>
    public static void Require(Capabilities have, Capabilities need)
    {
        if (need != Capabilities.None && !have.HasFlag(need))
            throw new DaemonException(403, $"That needs {CapabilityNames.PermissionOf(need)}, and your credential holds {(have == Capabilities.None ? "none of meep.daemon.*" : string.Join(", ", CapabilityNames.Of(have)))}.");
    }

    /// <summary>
    /// Lets a client see messages as sensitive as <paramref name="level"/>, for as long as its credential allows it: the
    /// daemon's own user may, and anyone else needs <c>meep.sensitivity.reveal</c> for the level (sensitivity.md, Q847).
    /// </summary>
    /// <exception cref="DaemonException">Its credential doesn't hold that.</exception>
    public void Reveal(AccessGrant grant, Sensitivity level)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.Client is not { } client || level <= Sensitivity.Unmarked)
            return;
        // Asked again once it's noted, in case the trust store changed in between, which only looks at what's noted.
        var why = WhyNotReveal(client, level);
        if (why is null)
        {
            grant.Reveals(level);
            why = WhyNotReveal(client, level);
        }
        if (why is not null)
            throw new DaemonException(403, $"Seeing what's in {SensitivityLevels.NameOf(level)} messages needs {MeepPermissions.SensitivityReveal}:{SensitivityLevels.NameOf(level)}. {why}");
    }

    private string? WhyNotReveal(VerifiedMessage client, Sensitivity level) =>
        level <= Sensitivity.Unmarked ? null : _gate.WhyNot(client, $"{MeepPermissions.SensitivityReveal}:{SensitivityLevels.NameOf(level)}");

    // Whether a client's credential still holds all it was given.
    private bool StillHolds(AccessGrant grant) =>
        grant.Client is not { } client
        || ((CapabilitiesOf(client) & grant.Capabilities) == grant.Capabilities && WhyNotReveal(client, grant.Revealed) is null);

    // A client with a credential: verified, and given what its meep.daemon.* permissions allow.
    private AccessGrant Verified(IHttpRequest request) => Granted(_gate.Verify(request));

    // A client whose credential was verified, by its request's signature or its answer to a challenge.
    private AccessGrant Granted(VerifiedMessage client)
    {
        if (!client.Success)
            throw new DaemonException(401, "The request's credential didn't verify.", [.. client.Failures.Select(f => $"{f.Code}: {f.Reason}")]);
        var capabilities = CapabilitiesOf(client);
        var ending = new CancellationTokenSource();
        if (client.Subject is Credential { ValidBefore: { } until })
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                ending.Cancel();
            else if (left < TimeSpan.FromDays(24))
                ending.CancelAfter(left);
        }
        var grant = AccessGrant.Of(capabilities, client, ending.Token, Forget);
        lock (_watching)
            _open[grant] = ending;
        return grant;
    }

    // What a client's meep.daemon.* permissions allow, as gates find them.
    private Capabilities CapabilitiesOf(VerifiedMessage client)
    {
        var capabilities = Capabilities.None;
        foreach (var (capability, permission) in CapabilityNames.All)
        {
            if (_gate.WhyNot(client, permission) is null)
                capabilities |= capability;
        }
        return capabilities;
    }

    private void Forget(AccessGrant grant)
    {
        CancellationTokenSource? ending;
        lock (_watching)
            _open.Remove(grant, out ending);
        ending?.Dispose();
    }

    /// <summary>
    /// Checks every open stream's and socket's credential again, as after the trust store changed, ending those that
    /// no longer hold all they were given. Returns who they were.
    /// </summary>
    public IReadOnlyList<string> CheckAgain()
    {
        List<(AccessGrant Grant, CancellationTokenSource Ending)> open;
        lock (_watching)
            open = [.. _open.Select(o => (o.Key, o.Value))];
        var ended = new List<string>();
        foreach (var (grant, ending) in open)
        {
            if (StillHolds(grant))
                continue;
            try
            {
                ending.Cancel();
                ended.Add(grant.Who);
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }
        foreach (var who in ended.Distinct())
            _log($"what {who} had open was closed, as its credential no longer holds what it was given");
        return ended;
    }

    /// <inheritdoc/>
    public void Dispose() => _gate.Trust.Changed -= CheckAgainHandler;

    private void CheckAgainHandler() => _ = CheckAgain();
}
