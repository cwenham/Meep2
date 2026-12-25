namespace Meep2.Client;

/// <summary>
/// What a client on another machine needs to reach a daemon over TLS: where, by which names, and the certificate it
/// will be shown, so that a client set up over SSH can check it's the host's own rather than trust the first it meets.
/// </summary>
/// <param name="Id">The daemon's lasting ID.</param>
/// <param name="From">
/// <c>daemon</c> when the running daemon said it, or <c>settings</c> when it's read from the settings file, which a
/// running daemon may have started before.
/// </param>
public sealed record ListenerInfo(string Id, string From)
{
    /// <summary>Where it listens, as its settings' <c>listen</c> has it, or null if it takes clients on its socket alone. The rest is null with it.</summary>
    public string? Listen { get; init; }

    /// <summary>
    /// Addresses a client may reach it by, each an https:// address: its <c>meep-names</c>, and what <c>listen</c> is
    /// bound to; for every network (<c>0.0.0.0</c> or <c>[::]</c>), the machine's names and addresses. Which of them
    /// reach it depends on the client's network.
    /// </summary>
    public IReadOnlyList<string>? Addresses { get; init; }

    /// <summary>The names it answers to besides its machine's own, from its settings' <c>meep-names</c>.</summary>
    public IReadOnlyList<string>? Names { get; init; }

    /// <summary>Whether a client must show a certificate from a root in the trust store too: <c>none</c>, <c>optional</c> or <c>required</c>.</summary>
    public string? ClientCertificate { get; init; }

    /// <summary>The certificate it serves, as PEM. Never its key.</summary>
    public string? Certificate { get; init; }

    /// <summary>The certificates between that one and its root, each as PEM, when its file has them.</summary>
    public IReadOnlyList<string>? Chain { get; init; }

    /// <summary>The certificate's SHA-256, in hexadecimal.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>When the certificate runs out.</summary>
    public DateTimeOffset? Expires { get; init; }
}
