using Meep2.SDK.Modules;
using Meep2.Meeplang;
using Meep2.Meeplang.Syntax;

namespace Meep2.Daemon;

/// <summary>
/// Reads the daemon's settings file (<see cref="DaemonConfig.Load"/>), collecting every mistake with where it is, so
/// one error lists them all.
/// </summary>
/// <param name="file">The settings file, in full.</param>
/// <param name="folder">Its folder, which relative paths are from.</param>
internal sealed class DaemonConfigReader(string file, string folder)
{
    private readonly List<string> _problems = [];

    /// <summary>The settings under <c>defaults</c>.</summary>
    public DaemonConfig Defaults(IReadOnlyDictionary<string, SettingValue> defaults)
    {
        var config = new DaemonConfig();
        foreach (var (name, setting) in defaults)
            config = With(config, name, setting);
        return config;
    }

    /// <summary>Checks that settings that go together do, such as <c>listen</c> and <c>certificate</c>.</summary>
    public void CheckTogether(DaemonConfig config, SourceSpan span)
    {
        if (config.Listen is not null && config.Certificate is null)
            Problem(span, "listen needs certificate, the daemon's TLS certificate, as in certificate = \"server.pem\".");
        if (config.Listen is null && (config.Certificate ?? config.Key) is not null)
            Problem(span, "certificate and key are for listen, which isn't set.");
        if (config.Listen is null && config.ClientCertificate != Meep2.Modules.ClientCertificates.None)
            Problem(span, "client-certificate is for listen, which isn't set.");
        if (config.Certificate is { } certificate && !File.Exists(certificate))
            Problem(span, $"There's no certificate file {certificate}.");
        if (config.Key is { } key && !File.Exists(key))
            Problem(span, $"There's no key file {key}.");
    }

    /// <summary>The pipeline files its <c>Start</c> lines name, with full paths.</summary>
    public List<DaemonStart> Starts(IReadOnlyList<SettingsLine> lines)
    {
        var start = new List<DaemonStart>();
        foreach (var line in lines)
        {
            if (StartOf(line) is { } one)
                start.Add(one);
        }
        return start;
    }

    /// <summary>Throws if anything was wrong, with a line for each mistake.</summary>
    /// <exception cref="FormatException">The file has mistakes.</exception>
    public void ThrowIfProblems()
    {
        if (_problems.Count > 0)
            throw new FormatException(string.Join(Environment.NewLine, _problems));
    }

    private void Problem(SourceSpan span, string message) => _problems.Add($"{file}({span.Line},{span.Column}): error: {message}");

    private DaemonConfig With(DaemonConfig config, string name, SettingValue setting)
    {
        switch (name)
        {
            case "otlp" when setting.Value is string otlp && Uri.TryCreate(otlp, UriKind.Absolute, out _):
                return config with { Otlp = otlp };
            case "otlp":
                Problem(setting.Span, "otlp is a collector's address, such as \"http://localhost:4318\".");
                return config;
            case "sample" when DaemonConfig.Share(setting.Value) is { } share:
                return config with { Sample = share };
            case "sample":
                Problem(setting.Span, "sample is the share of traces to record, more than 0 and at most 1, such as 0.1.");
                return config;
            case "meep-hosts" when setting.Value is string list
                && list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } hosts
                && hosts.All(h => Meep2.Modules.MeepHosts.Named(h) is not null):
                return config with { MeepHosts = hosts };
            case "meep-hosts":
                Problem(setting.Span, "meep-hosts is hosts known to be Meep, separated by commas, each a host or a host and port, as in \"studio.local, 10.0.0.5:8080\".");
                return config;
            case "meep-host-public" when setting.Value is bool open:
                return config with { MeepHostPublic = open };
            case "meep-host-public":
                Problem(setting.Span, "meep-host-public is true or false: whether Listens tell clients anywhere this daemon's ID, not only those on private addresses.");
                return config;
            case "meep-names" when setting.Value is string list
                && list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } names
                && names.All(n => Meep2.Modules.MeepHosts.Named(n) is not null):
                return config with { MeepNames = names };
            case "meep-names":
                Problem(setting.Span, "meep-names is the names this host answers to besides its own, separated by commas, each a host or a host and port, as in \"meep.example.com, proxy.example.com:443\".");
                return config;
            case "listen" when setting.Value is string listen && Uri.TryCreate(listen, UriKind.Absolute, out var at) && at.Scheme == Uri.UriSchemeHttps:
                return config with { Listen = listen };
            case "listen":
                Problem(setting.Span, "listen is an https:// address for the daemon's API to take clients from other machines, as in \"https://0.0.0.0:7380\". Only https:// is taken, since clients sign their requests and need TLS to keep them private.");
                return config;
            case "certificate" when setting.Value is string certificate:
                return config with { Certificate = DaemonConfig.Resolve(certificate, folder) };
            case "key" when setting.Value is string key:
                return config with { Key = DaemonConfig.Resolve(key, folder) };
            case "certificate" or "key":
                Problem(setting.Span, $"{name} is a file, as in \"server.pem\": the certificate, and its key if it's in a file of its own, for listen.");
                return config;
            case "client-certificate" when setting.Value is string mode && Enum.TryParse<Meep2.Modules.ClientCertificates>(mode, ignoreCase: true, out var clients):
                return config with { ClientCertificate = clients };
            case "socket-group" when setting.Value is string group && group.Length > 0 && !group.Any(char.IsWhiteSpace):
                return config with { SocketGroup = group };
            case "library-idle" when setting.Value is TimeSpan idle && idle > TimeSpan.Zero:
                return config with { LibraryIdle = idle };
            case "library-idle":
                Problem(setting.Span, "library-idle is how long the library keeps what it has decompressed from a book after it was last used, as in 2m (library-expansion.md, Q730).");
                return config;
            case "library-memory" when setting.Value is decimal bytes && bytes == decimal.Truncate(bytes) && bytes > 0 && bytes <= long.MaxValue:
                return config with { LibraryMemory = (long)bytes };
            case "library-memory":
                Problem(setting.Span, "library-memory is about how much the library keeps of what it has decompressed from books, as in 16MB (library-expansion.md, Q730).");
                return config;
            case "raft-join" when setting.Value is "accept" or "refuse":
                return config with { RaftJoin = (string)setting.Value == "accept" };
            case "raft-join":
                Problem(setting.Span, "raft-join is accept or refuse: whether this daemon takes another's invitation to join its Raft group (meep raft add).");
                return config;
            case "socket-group":
                Problem(setting.Span, "socket-group is a group on this machine, as in \"meep\", whose members may connect to the daemon's socket with credentials.");
                return config;
            case "client-certificate":
                Problem(setting.Span, "client-certificate is none, optional or required: whether clients connecting to listen must show a certificate from a root in the trust store (mutual TLS).");
                return config;
            case "script-timeout-limit" when setting.Value is TimeSpan timeout && timeout > TimeSpan.Zero:
                return config with { ScriptCeiling = config.ScriptCeiling with { Timeout = timeout } };
            case "script-timeout-limit":
                Problem(setting.Span, "script-timeout-limit is the longest any pipeline's script may run for each message, a duration, as in 10s.");
                return config;
            case "script-memory-limit" when setting.Value is decimal bytes && bytes == decimal.Truncate(bytes) && bytes >= ScriptLimits.LeastMemory && bytes <= long.MaxValue:
                return config with { ScriptCeiling = config.ScriptCeiling with { Memory = (long)bytes } };
            case "script-memory-limit":
                Problem(setting.Span, $"script-memory-limit is the most memory any pipeline's script may use, in bytes, at least {ScriptLimits.LeastMemory:N0}, as in 256 * 1024 * 1024.");
                return config;
            default:
                Problem(setting.Span, $"The daemon has no setting called {name}. Its settings are otlp, sample, meep-hosts, meep-host-public, meep-names, listen, certificate, key, client-certificate, socket-group, raft-join, script-timeout-limit and script-memory-limit.");
                return config;
        }
    }

    // A Start line: the pipeline file it names, and whether to load unsigned plugins for it and watch its file. Null,
    // with what's wrong, if it isn't one.
    private DaemonStart? StartOf(SettingsLine line)
    {
        if (line.Word != "Start")
        {
            Problem(line.Span, $"The daemon's settings have Start lines, not {line.Word}, as in Start \"ticker.meep\".");
            return null;
        }
        if (line.Value?.Value is not string path)
        {
            Problem(line.Span, "Start needs a pipeline file, as in Start \"ticker.meep\".");
            return null;
        }
        foreach (var (name, value) in line.Named)
        {
            if (name is not ("watch" or "dev"))
                Problem(value.Span, $"Start takes watch and dev, not {name}.");
        }
        return new DaemonStart(DaemonConfig.Resolve(path, folder), Flag(line, "dev"), Flag(line, "watch"));
    }

    private bool Flag(SettingsLine line, string name)
    {
        if (!line.Named.TryGetValue(name, out var value))
            return false;
        if (value.Value is bool flag)
            return flag;
        Problem(value.Span, $"{name} is true or false.");
        return false;
    }
}
