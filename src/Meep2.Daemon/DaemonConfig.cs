using Meep2.SDK.Modules;
using System.Globalization;
using Meep2.Meeplang;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>A pipeline file the daemon starts by itself, and how.</summary>
/// <param name="Path">The file.</param>
/// <param name="DeveloperMode">Loads unsigned plugins from this machine for it.</param>
/// <param name="Watch">Reloads it whenever the file changes.</param>
public sealed record DaemonStart(string Path, bool DeveloperMode = false, bool Watch = false);

/// <summary>
/// The daemon's settings file, written in Meeplang (Q119): <c>~/.meep/daemon/daemon.meep</c> unless
/// <c>meep daemon --config</c> names another.
/// <code>
/// // What the daemon starts, and where it reports.
/// defaults
///     otlp = "http://localhost:4318"     // where to send spans and metrics
///     sample = 0.25                      // the share of traces to record
///     meep-hosts = "studio.local, 10.0.0.5:8080"   // hosts known to be Meep, given origins from the first request
///     meep-host-public = true            // Listens tell clients anywhere this daemon's ID, not only private ones
///     meep-names = "meep.example.com"    // names this host answers to besides its own, for signed requests
///     listen = "https://0.0.0.0:7380"    // the API for clients on other machines, with credentials
///     certificate = "server.pem"         // listen's TLS certificate, and key = "server.key" if its key is apart
///     client-certificate = "required"    // clients must also show a certificate from a root in the trust store
///     socket-group = "meep"              // members of this group may connect to the socket, with credentials
///     raft-join = "refuse"               // don't take invitations to join a Raft group (raft.md, Q517)
///     library-idle = 2m                  // how long books' decompressed blocks are kept after their last use
///     library-memory = 16MB              // and about how much of them is kept
/// const Pipelines = "~/pipelines"
/// Start "{Pipelines}/ticker.meep" watch=true
/// Start "feed.meep" dev=true
/// </code>
/// Relative paths are from the file's folder. Settings on the command line come first.
/// </summary>
public sealed record DaemonConfig
{
    /// <summary>Pipeline files to start, with full paths.</summary>
    public IReadOnlyList<DaemonStart> Start { get; init; } = [];

    /// <summary>An OpenTelemetry collector's OTLP/HTTP address.</summary>
    public string? Otlp { get; init; }

    /// <summary>The share of traces to record, more than 0 and at most 1.</summary>
    public double? Sample { get; init; }

    /// <summary>Hosts known to be Meep, each a host, or a host and port (Q213).</summary>
    public IReadOnlyList<string> MeepHosts { get; init; } = [];

    /// <summary>Whether Listens answer <c>Meep-Host</c> to clients anywhere, not only on private addresses (Q224).</summary>
    public bool MeepHostPublic { get; init; }

    /// <summary>The names this host answers to besides its own, each a host or <c>host:port</c> (Q282).</summary>
    public IReadOnlyList<string> MeepNames { get; init; } = [];

    /// <summary>How long the library keeps a book's decompressed blocks after they were last used: <c>library-idle = 2m</c> (Q730).</summary>
    public TimeSpan? LibraryIdle { get; init; }

    /// <summary>About how many bytes of decompressed books the library keeps: <c>library-memory = 16MB</c> (Q730).</summary>
    public long? LibraryMemory { get; init; }

    /// <summary>Whether the daemon takes invitations to join a Raft group: <c>raft-join = "accept"</c> or <c>"refuse"</c> (Q517).</summary>
    public bool RaftJoin { get; init; } = true;

    /// <summary>The most a pipeline's scripts may ask for: <c>script-timeout-limit</c> and <c>script-memory-limit</c> (Q342).</summary>
    public ScriptLimits ScriptCeiling { get; init; } = ScriptLimits.Ceiling;

    /// <summary>An https:// address for the API to take clients from other machines, or null for the local socket alone.</summary>
    public string? Listen { get; init; }

    /// <summary>The TLS certificate for <see cref="Listen"/>: a PEM or PKCS#12 file, with its full path.</summary>
    public string? Certificate { get; init; }

    /// <summary>The certificate's key, when it's in a PEM file of its own, with its full path.</summary>
    public string? Key { get; init; }

    /// <summary>Whether clients of <see cref="Listen"/> must show a certificate from a root in the trust store (mutual TLS).</summary>
    public Meep2.Modules.ClientCertificates ClientCertificate { get; init; }

    /// <summary><see cref="Listen"/> with its certificate, as a daemon takes them, or null for the local socket alone.</summary>
    public RemoteAccess? Remote => Listen is { } listen ? new RemoteAccess(listen, Certificate!, Key, ClientCertificate) : null;

    /// <summary>A group whose members may connect to the control socket, with credentials, or null for the daemon's user alone.</summary>
    public string? SocketGroup { get; init; }

    /// <summary>The usual settings file for a Meep folder.</summary>
    public static string DefaultPath(string home) => System.IO.Path.Combine(home, "daemon", "daemon.meep");

    /// <summary>Reads a settings file. A missing file is empty settings.</summary>
    /// <exception cref="FormatException">The file has mistakes. The message says what and where.</exception>
    public static DaemonConfig Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
            return new DaemonConfig();
        var full = System.IO.Path.GetFullPath(path);
        var folder = System.IO.Path.GetDirectoryName(full)!;
        var settings = MeeplangSettings.Read(MeeplangParser.Parse(new SourceFile(full, File.ReadAllText(full))));
        var reader = new DaemonConfigReader(full, folder);
        var config = reader.Defaults(settings.Defaults);
        reader.CheckTogether(config, settings.Defaults.Values.FirstOrDefault()?.Span ?? default);
        var start = reader.Starts(settings.Lines);
        reader.ThrowIfProblems();
        return config with { Start = start };
    }

    internal static double? Share(object? value) =>
        value is not null && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var share) && share is > 0 and <= 1
            ? share
            : null;

    // ~ is the home folder, and a relative path is from the settings file's folder.
    internal static string Resolve(string file, string folder)
    {
        return System.IO.Path.GetFullPath(HomeFolder.Expand(file), folder);
    }
}
