using Meep2.SDK.Modules;
using Meep2.Plugins;

namespace Meep2.Daemon;

/// <summary>How a <see cref="MeepDaemon"/> runs.</summary>
public sealed record DaemonOptions
{
    /// <summary>Where plugins come from, and Meep's own folder, <c>~/.meep</c> or <c>MEEP_HOME</c>, which holds the daemon's socket and trust store.</summary>
    public required PluginOptions Plugins { get; init; }

    /// <summary>
    /// Loads the plugins of the pipelines the daemon starts, and shares them between pipelines: the process's own
    /// unless set. Tests set one of their own, to see what's loaded.
    /// </summary>
    internal Meep2.Plugins.PluginCatalog? Catalog { get; init; }

    /// <summary>How often pipelines that have ended are taken off the list once they've stayed as long as their files ask (M1).</summary>
    internal TimeSpan PruneEvery { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The control socket's path, unless it's the usual <see cref="DefaultSocket"/>.</summary>
    public string? SocketPath { get; init; }

    /// <summary>
    /// A group to share the control socket with, from <c>--socket-group</c> or the settings file's <c>socket-group</c>, so
    /// its members can connect, with credentials, as the daemon's own user can without. Null keeps it to that user.
    /// </summary>
    public string? SocketGroup { get; init; }

    /// <summary>Where the pipelines' WriteLine output goes.</summary>
    public TextWriter Output { get; init; } = Console.Out;

    /// <summary>Where the daemon logs what happens: pipelines starting and finishing, their warnings and the errors they leave unhandled.</summary>
    public TextWriter Log { get; init; } = Console.Error;

    /// <summary>
    /// Pipeline files to start once the daemon is listening, from its command line and its settings file (Q112). The
    /// daemon doesn't remember what it ran before, so these are the only ones it starts by itself.
    /// </summary>
    public IReadOnlyList<DaemonStart> Start { get; init; } = [];

    /// <summary>
    /// Hosts known to be Meep, from the settings file's <c>meep-hosts</c> (Q213): each a host, for any port on it, or a
    /// host and port. Fetch and Send give them origins from the first request.
    /// </summary>
    public IReadOnlyList<string> MeepHosts { get; init; } = [];

    /// <summary>
    /// Whether Listens answer <c>Meep-Host</c> with the daemon's ID to clients anywhere, from the settings file's
    /// <c>meep-host-public</c> (Q224), rather than only to clients on this machine and private addresses.
    /// </summary>
    public bool MeepHostPublic { get; init; }

    /// <summary>Whether the daemon takes invitations to join a Raft group, from <c>raft-join</c> (Q517).</summary>
    public bool RaftJoin { get; init; } = true;

    /// <summary>Raft's folder (Q529): <c>raft</c> in Meep's folder.</summary>
    public string RaftFolder => Path.Combine(Plugins.Home, "raft");

    /// <summary>
    /// The file in which the Meep hosts Fetch and Send learn are remembered across restarts (Q213):
    /// <c>daemon/meep-hosts</c> in Meep's folder.
    /// </summary>
    public string MeepHostsFile => Path.Combine(Plugins.Home, "daemon", "meep-hosts");

    /// <summary>The control socket.</summary>
    public string Socket => SocketPath ?? DefaultSocket(Plugins.Home);

    /// <summary>
    /// The names this host answers to besides its own, from the settings file's <c>meep-names</c> (Q282): each a host,
    /// or a host and port. A request signed for one of them, to the daemon or to a pipeline's <c>Verify</c>, is to this host.
    /// </summary>
    public IReadOnlyList<string> MeepNames { get; init; } = [];

    /// <summary>
    /// The most the scripts in the daemon's pipelines may ask for, from the settings file's <c>script-timeout-limit</c>
    /// and <c>script-memory-limit</c> (Q342): 10 s and 256 MB unless they say.
    /// </summary>
    public ScriptLimits ScriptCeiling { get; init; } = ScriptLimits.Ceiling;

    /// <summary>
    /// Where the daemon's API also takes clients from other machines, over TLS, with credentials: from the settings file's
    /// <c>listen</c>, <c>certificate</c>, <c>key</c> and <c>client-certificate</c>. Null for the local socket alone.
    /// </summary>
    public RemoteAccess? Remote { get; init; }

    /// <summary>The usual control socket for a Meep folder: <c>daemon/meep.sock</c> inside it.</summary>
    public static string DefaultSocket(string home) => Path.Combine(home, "daemon", "meep.sock");
}

/// <summary>Where and how the daemon's API takes clients from other machines.</summary>
/// <param name="Url">An https:// address to listen at, such as <c>https://0.0.0.0:7380</c>.</param>
/// <param name="Certificate">The TLS certificate: a PEM file, or a PKCS#12 file without a password.</param>
/// <param name="Key">The certificate's key, when it's in a PEM file of its own.</param>
/// <param name="ClientCertificate">
/// Whether clients must also show a certificate (mutual TLS), which must verify against a root in the trust store.
/// </param>
public sealed record RemoteAccess(string Url, string Certificate, string? Key = null, Meep2.Modules.ClientCertificates ClientCertificate = Meep2.Modules.ClientCertificates.None);
