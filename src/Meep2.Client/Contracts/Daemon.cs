namespace Meep2.Client;

/// <summary>What the daemon says about itself, and who the asking client is and what it may do.</summary>
/// <param name="Version">The daemon's version.</param>
/// <param name="ProcessId">Its process.</param>
/// <param name="Socket">Its local socket.</param>
/// <param name="Permissions">The <c>meep.daemon.*</c> permissions the client holds, such as <c>meep.daemon.observe</c>.</param>
/// <param name="Pipelines">The pipelines listed.</param>
public sealed record DaemonInfo(string Version, int ProcessId, string Socket, IReadOnlyList<string> Permissions, IReadOnlyList<string> Pipelines)
{
    /// <summary>Who the client is: its credential's key ID, or the daemon's own user.</summary>
    public string? Client { get; init; }

    /// <summary>
    /// The commit the daemon was built from, in full, or null for a build made without git, or a daemon from before
    /// it said. Two builds from different branches can share a version, but not a commit.
    /// </summary>
    public string? Commit { get; init; }

    /// <summary>
    /// Whether the daemon was built with changes that weren't in <see cref="Commit"/>, so its source there may not be
    /// quite what it runs. Null without a commit.
    /// </summary>
    public bool? Uncommitted { get; init; }

    /// <summary>The daemon's lasting ID, made the first time it ran and kept in <c>daemon/id</c> in Meep's folder.</summary>
    public string? Id { get; init; }

    /// <summary>The machine's names: its own name, its host name, and that name in full as DNS knows it.</summary>
    public IReadOnlyList<string>? Names { get; init; }

    /// <summary>The machine's addresses on the networks it's connected to, without loopback and link-local ones.</summary>
    public IReadOnlyList<string>? Addresses { get; init; }

    /// <summary>Where its pipelines' Listens are bound now.</summary>
    public IReadOnlyList<ListenInfo>? Listening { get; init; }

    /// <summary>Where its pipelines' Fetches and Sends send, as their addresses say, for matching them with Listens before anything runs.</summary>
    public IReadOnlyList<SendInfo>? Sending { get; init; }

    /// <summary>The daemon's clock as it answered, in microseconds since 1970 (UTC), for a client to estimate the offset between its clock and the daemon's.</summary>
    public long Clock { get; init; }
}

/// <summary>Where a Listen is bound.</summary>
/// <param name="Pipeline">Its pipeline.</param>
/// <param name="Module">Its key in the pipeline's graph.</param>
/// <param name="Label">How it's shown: its name, or its verb and number.</param>
/// <param name="Address">Where it's bound, as in <c>http://0.0.0.0:8080/hooks/</c> or <c>tcp://127.0.0.1:9000</c>.</param>
public sealed record ListenInfo(string Pipeline, string Module, string Label, string Address)
{
    /// <summary>
    /// The protocol the module serves at this address, such as <c>mcp</c>, or null for a plain Listen.
    /// </summary>
    public string? Protocol { get; init; }

    /// <summary>
    /// The vault secret a client must present as a bearer token, or null when the address needs none. It's a secret's
    /// name, never its value.
    /// </summary>
    public string? Token { get; init; }
}

/// <summary>Where a Fetch or Send sends, as its address says (prompt 7's declared destinations).</summary>
/// <param name="Pipeline">Its pipeline.</param>
/// <param name="Module">Its key in the pipeline's graph.</param>
/// <param name="Label">How it's shown: its name, or its verb and number.</param>
/// <param name="Address">
/// The address, as in <c>http://studio.local:8080/hooks/</c>; for one worked out for each message, its expression as
/// written, as in <c>"https://api.example.com/stops/{msg.StopId}"</c>.
/// </param>
public sealed record SendInfo(string Pipeline, string Module, string Label, string Address)
{
    /// <summary>Whether the address is worked out for each message.</summary>
    public bool Computed { get; init; }

    /// <summary>
    /// The host and port it reaches, as destinations are counted (<c>api.example.com:443</c>), when the address fixes
    /// them, even if the rest is worked out for each message; null when the host or port is worked out too.
    /// </summary>
    public string? Endpoint { get; init; }
}
