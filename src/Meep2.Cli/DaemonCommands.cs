using Meep2.SDK.Modules;
using System.Globalization;
using System.Text.Json;
using Meep2.Daemon;
using Meep2.Secrets;
using Meep2.Plugins;
using Meep2.Runtime;

namespace Meep2.Cli;

/// <summary>
/// meep daemon, and the commands that talk to it: start, list, stop, stats, tap and inject (goal 8, Q63, Q64, Q72).
/// A client reaches the daemon as <see cref="DaemonConnection.FromEnvironment"/> says: its local socket unless
/// <c>MEEP_DAEMON</c> names an https:// address, presenting the credential in <c>MEEP_CREDENTIAL</c>, signed with the key
/// in <c>MEEP_IDENTITY</c>, if they're set.
/// </summary>
internal static class DaemonCommands
{
    // meep daemon: runs in the foreground until Ctrl+C or meep daemon stop, starting the pipelines its command line
    // and settings file name.
    public static async Task<int> RunAsync(HostSettings settings, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        // Its log, each line with its time, unless the journal adds them (Q784); why it stops is said there too (Q785).
        error = TimestampedWriter.ForDaemon(error);
        using var logged = StopSignal.LoggedElsewhere();
        UnhandledExceptionEventHandler crashing = (_, e) => error.WriteLine(
            $"meep daemon is stopping, because of an error it didn't expect: {(e.ExceptionObject as Exception)?.GetType().Name ?? "an error"}: {(e.ExceptionObject as Exception)?.Message}");
        AppDomain.CurrentDomain.UnhandledException += crashing;
        try
        {
            return await RunLoggedAsync(settings, plugins, output, error, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= crashing;
            await error.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunLoggedAsync(HostSettings settings, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        DaemonConfig config;
        try
        {
            if (settings.Config is { } named && !File.Exists(named))
                throw new FormatException($"There's no settings file {Path.GetFullPath(named)}.");
            config = DaemonConfig.Load(settings.Config ?? DaemonConfig.DefaultPath(plugins.Home));
        }
        catch (FormatException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        using var telemetry = Telemetry.Start(settings.Otlp ?? config.Otlp, settings.Sample ?? config.Sample, HostIdentity.IdOf(plugins.Home));
        if (config.LibraryIdle is { } idle)
            Meep2.Modules.Books.LibraryPool.Shared.IdleTime = idle;
        if (config.LibraryMemory is { } memory)
            Meep2.Modules.Books.LibraryPool.Shared.MaxBytes = memory;
        await using var daemon = new MeepDaemon(new DaemonOptions
        {
            Plugins = plugins,
            Output = output,
            Log = error,
            Start = [.. config.Start, .. settings.Files.Select(file => new DaemonStart(Path.GetFullPath(file), Watch: settings.Watch))],
            MeepHosts = [.. settings.MeepHosts, .. config.MeepHosts],
            MeepHostPublic = config.MeepHostPublic || settings.MeepHostPublic,
            MeepNames = config.MeepNames,
            RaftJoin = config.RaftJoin,
            ScriptCeiling = config.ScriptCeiling,
            SocketGroup = settings.SocketGroup ?? config.SocketGroup,
            Remote = config.Remote,
        });
        try
        {
            await daemon.RunAsync(cancellationToken, () => StopSignal.Reason).ConfigureAwait(false);
            return 0;
        }
        catch (DaemonException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 1;
        }
    }

    // The daemon's vault passphrase, sealed with systemd-creds into its Meep folder for the service to load, if its vault
    // needs one (Q677): from where VaultPassphrase looks, or asked for, and checked against the vault first so a typo
    // isn't sealed away. Null if the vault needs none, or it couldn't be done, which is said with the manual way.
    private static async Task<string?> VaultCredentialAsync(string home, bool user, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var options = new SecretStoreOptions { Home = home };
        var manual = $"The daemon can still open it if you give the passphrase as {VaultPassphrase.Places}.";
        try
        {
            if (!await SecretStore.NeedsPassphraseAsync(options, cancellationToken).ConfigureAwait(false))
                return null;
            var passphrase = VaultPassphrase.FromEnvironment()
                ?? (Console.IsInputRedirected ? null : SecretsCommands.AskHidden("The daemon's vault needs its passphrase when it starts. Vault passphrase: ", SecretsCommands.PassphraseInstead));
            if (passphrase is null)
            {
                await error.WriteLineAsync($"The daemon's vault, {options.File}, needs a passphrase, and there's no terminal to ask for it on. {manual}").ConfigureAwait(false);
                return null;
            }
            await using (await SecretStore.OpenAsync(options with { Passphrase = _ => ValueTask.FromResult(passphrase) }, cancellationToken).ConfigureAwait(false))
            {
            }
            var file = Path.Combine(Meep2.Shared.PrivateFolders.Create(Path.Combine(home, "daemon")), "vault-passphrase.cred");
            await SystemdCredentials.EncryptAsync(VaultPassphrase.CredentialName, passphrase, file, user, cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync($"Sealed the vault's passphrase with systemd-creds in {file}; only {(user ? "you, on this machine," : "systemd")} can open it, for the daemon as it starts.").ConfigureAwait(false);
            return file;
        }
        catch (Exception exception) when (exception is SecretStoreException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"Couldn't set up the daemon's vault passphrase: {exception.Message} {manual}").ConfigureAwait(false);
            return null;
        }
    }

    // meep daemon install: the daemon as a service that starts when you log in, or with --system --user <name>, one
    // that starts with the machine and runs as that user, keeping its Meep folder in their home.
    public static async Task<int> InstallAsync(ServiceTarget target, HostSettings settings, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!DaemonService.Supported)
        {
            await error.WriteLineAsync("meep daemon install knows launchd, on macOS, and systemd, on Linux. On Windows, run meep daemon in a terminal of its own for now.").ConfigureAwait(false);
            return 2;
        }
        SystemUser? runAs = null;
        if (target.System)
        {
            if (!SystemAccounts.IsRoot)
            {
                await error.WriteLineAsync($"A system service is installed by root: sudo meep daemon install --system --user {target.User} ….").ConfigureAwait(false);
                return 1;
            }
            runAs = SystemAccounts.User(target.User!);
            if (runAs is null)
            {
                await error.WriteLineAsync($"There's no user called {target.User} on this machine.").ConfigureAwait(false);
                return 1;
            }
            if (runAs.Id == 0)
            {
                await error.WriteLineAsync("The daemon doesn't run as root. Make a user of its own for it, such as meep.").ConfigureAwait(false);
                return 1;
            }
            // Its own Meep folder, in its home, unless MEEP_HOME was given to sudo.
            if (System.Environment.GetEnvironmentVariable("MEEP_HOME") is not { Length: > 0 })
                plugins = plugins with { Home = runAs.MeepHome };
        }
        var missing = settings.Files.FirstOrDefault(file => !File.Exists(file));
        if (missing is not null)
        {
            await error.WriteLineAsync($"There's no file {Path.GetFullPath(missing)}.").ConfigureAwait(false);
            return 1;
        }
        var command = MeepExecutable.Command().Concat(["daemon", .. settings.Options(), .. settings.Files.Select(Path.GetFullPath)]).ToList();
        var environment = MeepExecutable.Environment(plugins.Home);
        // On a machine with little memory, settings that save some at costs a larger one needn't pay (SmallMachine).
        var small = SmallMachine.Variables();
        foreach (var (name, value) in small)
            environment.TryAdd(name, value);
        if (runAs is not null)
        {
            environment["MEEP_HOME"] = plugins.Home;
            environment["HOME"] = runAs.Home;
            if (MeepExecutable.FolderOthersCannotReach(command[0]) is { } closed)
                await error.WriteLineAsync($"Warning: {closed} isn't open to other users, so {runAs.Name} may not be able to run {command[0]}. Install meep somewhere every user can reach, such as /usr/local/lib/meep.").ConfigureAwait(false);
        }
        // On Linux, a passphrase vault's passphrase is sealed with systemd-creds (Q677). A system service loads it with
        // LoadCredentialEncrypted=; a user's service manager can't, so a user service names the sealed file and the
        // daemon decrypts it with systemd-creds --user (VaultPassphrase).
        var credential = OperatingSystem.IsLinux()
            ? await VaultCredentialAsync(plugins.Home, user: runAs is null, output, error, cancellationToken).ConfigureAwait(false)
            : null;
        Dictionary<string, string>? credentials = null;
        if (credential is not null && runAs is null)
            environment[VaultPassphrase.CredentialVariable] = credential;
        else if (credential is not null)
            credentials = new Dictionary<string, string> { [VaultPassphrase.CredentialName] = credential };
        var plan = DaemonService.Plan(command, plugins.Home, environment, runAs?.Name, credentials);
        await SayItStopsAsync(plan, output).ConfigureAwait(false);
        try
        {
            await DaemonService.InstallAsync(plan, plugins.Home, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            await error.WriteLineAsync($"Wrote {plan.File}, but couldn't start it: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
        await output.WriteLineAsync(runAs is null
            ? $"""
                Installed the daemon as a {plan.System} service, in {plan.File}
                It's starting now, and will start whenever you log in. It's restarted if it fails.
                Its log: {plan.Logs}
                Remove it with: meep daemon uninstall
                """
            : $"""
                Installed the daemon as a {plan.System} system service, in {plan.File}
                It's starting now as {runAs.Name}, and will start whenever this machine starts. It's restarted if it fails.
                Its Meep folder: {plugins.Home}
                Its socket: {Meep2.Daemon.DaemonOptions.DefaultSocket(plugins.Home)}
                Its log: {plan.Logs}
                {(settings.SocketGroup is { } group
                    ? $"Members of {group} may connect, with a credential: MEEP_DAEMON={Meep2.Daemon.DaemonOptions.DefaultSocket(plugins.Home)}, and MEEP_CREDENTIAL and MEEP_IDENTITY from sudo -u {runAs.Name} -H meep daemon client <name> --permission …"
                    : $"Only {runAs.Name} can reach its socket. To let others connect with credentials, add --socket-group <group>, or listen in its settings file.")}
                Remove it with: sudo meep daemon uninstall --system
                """).ConfigureAwait(false);
        if (small.Count > 0)
            await output.WriteLineAsync($"This machine has {SmallMachine.Memory / (1 << 20):N0} MB of memory, so the service starts with {string.Join(" and ", small.Select(v => $"{v.Key}={v.Value}"))}, which save memory (see Memory in docs/troubleshooting.md).").ConfigureAwait(false);
        return 0;
    }

    // Installing again and uninstalling wait for the daemon that's running, so whoever waits is told why.
    private static async Task SayItStopsAsync(ServicePlan plan, TextWriter output)
    {
        if (File.Exists(plan.File))
            await output.WriteLineAsync($"Stopping the daemon that's installed now. Its pipelines have time to finish what's in them, so it can take up to {DaemonService.StopTimeout.TotalSeconds:0} seconds.").ConfigureAwait(false);
    }

    // meep daemon uninstall [--system]: stops the service and removes it.
    public static async Task<int> UninstallAsync(bool system, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!DaemonService.Supported)
        {
            await error.WriteLineAsync("meep daemon install and uninstall know launchd, on macOS, and systemd, on Linux.").ConfigureAwait(false);
            return 2;
        }
        if (system && !SystemAccounts.IsRoot)
        {
            await error.WriteLineAsync("A system service is removed by root: sudo meep daemon uninstall --system").ConfigureAwait(false);
            return 1;
        }
        // Which user a system service runs as doesn't change how it's removed.
        var plan = DaemonService.Plan(MeepExecutable.Command(), plugins.Home, new Dictionary<string, string>(), system ? "root" : null);
        await SayItStopsAsync(plan, output).ConfigureAwait(false);
        try
        {
            var removed = await DaemonService.UninstallAsync(plan, cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync(removed ? $"Stopped the daemon's service and removed {plan.File}." : "The daemon isn't installed as a service.").ConfigureAwait(false);
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 1;
        }
    }

    // meep daemon client <name> --permission … [--folder <folder>] [--valid <time>]: a key pair and a credential for a
    // client of the daemon, issued by this machine's authority, in one step, as a token was (Q322).
    public static async Task<int> ClientCredentialAsync(string name, string[] words, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        const string Usage = "meep daemon client <name> --permission meep.daemon.observe [--permission meep.daemon.inject] [--permission meep.daemon.control] [--folder <folder>] [--valid <time>]";
        string? folder = null, valid = null;
        var permissions = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            string? Next() => i + 1 < words.Length ? words[++i] : null;
            switch (words[i])
            {
                case "--permission" when Next() is { } permission: permissions.Add(permission); break;
                case "--folder" when Next() is { } named: folder = named; break;
                case "--valid" when Next() is { } time: valid = time; break;
                default:
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        if (name.StartsWith("--", StringComparison.Ordinal) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            await error.WriteLineAsync($"A client's name is letters, digits, '-', '_' and '.', as in dashboard, not {name}.").ConfigureAwait(false);
            return 2;
        }
        if (permissions.Count == 0)
        {
            await error.WriteLineAsync($"Say what the client may do, with --permission meep.daemon.observe, meep.daemon.inject or meep.daemon.control, each as often as you like. {Usage}").ConfigureAwait(false);
            return 2;
        }
        var place = Path.GetFullPath(Meep2.Shared.HomeFolder.Expand(folder ?? Path.Combine(plugins.Home, "clients", name)));
        var key = Path.Combine(place, name);
        var credential = key + "-cert.pub";
        if (File.Exists(key) || File.Exists(credential))
        {
            await error.WriteLineAsync($"There's a key for {name} in {place} already. Remove it first, or name another --folder.").ConfigureAwait(false);
            return 1;
        }
        Meep2.Shared.PrivateFolders.Create(place);
        Meep2.Shared.ProgramResult made;
        try
        {
            made = await TrustCommands.SshKeygenAsync(["-q", "-t", "ed25519", "-N", "", "-C", name, "-f", key], cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            await error.WriteLineAsync("meep daemon client uses ssh-keygen, which comes with OpenSSH. Install it, or put it on your PATH.").ConfigureAwait(false);
            return 1;
        }
        if (!made.Succeeded)
        {
            await error.WriteLineAsync($"ssh-keygen couldn't make a key: {made.Said}").ConfigureAwait(false);
            return 1;
        }
        string[] issue = ["--id", name, "--principals", name, "--out", credential, .. valid is null ? [] : new[] { "--valid", valid }, .. permissions.SelectMany(p => new[] { "--permission", p })];
        var issued = await TrustCommands.IssueAsync([key + ".pub", .. issue], plugins, output, error, cancellationToken).ConfigureAwait(false);
        if (issued != 0)
        {
            File.Delete(key);
            File.Delete(key + ".pub");
            return issued;
        }
        await output.WriteLineAsync($"""

            A client uses it by setting:
              MEEP_CREDENTIAL={credential}
              MEEP_IDENTITY={key}
            and, to reach this daemon from another machine, MEEP_DAEMON with its listen address. Revoke it with:
              meep trust revoke {credential}
            """).ConfigureAwait(false);
        return 0;
    }

    // meep daemon socket: where the daemon's control socket is, in full, then its ID, a line each, so that
    // ssh host meep daemon socket can come before forwarding it with ssh -L (Q209). The ID is the running daemon's,
    // or the one it will take when it starts; whether it's running goes to standard error.
    public static async Task<int> SocketAsync(PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        // MEEP_DAEMON's daemon if it names one, such as a system service's socket in another user's home; else this
        // user's own, whose ID is known before it starts.
        using var connection = DaemonConnection.FromEnvironment(plugins.Home);
        var own = DaemonOptions.DefaultSocket(plugins.Home);
        var address = connection.IsRemote ? connection.Address : Path.GetFullPath(Meep2.Shared.HomeFolder.Expand(connection.Address));
        var isOwn = !connection.IsRemote && address == Path.GetFullPath(own);
        string id;
        string? note = null;
        using (var client = new DaemonClient(new DaemonConnection
        {
            Address = address,
            Credential = connection.Credential,
            Identity = connection.Identity,
            ClientCertificate = connection.ClientCertificate,
            ClientKey = connection.ClientKey,
            ServerAuthority = connection.ServerAuthority,
        }))
        {
            try
            {
                var info = await client.InfoAsync(cancellationToken).ConfigureAwait(false);
                id = info.Id ?? HostIdentity.IdOf(plugins.Home);
            }
            catch (DaemonException exception) when (isOwn)
            {
                id = HostIdentity.IdOf(plugins.Home);
                note = exception.Status == 0
                    ? "No daemon is running there now; the ID is the one it will take when it starts."
                    : $"The daemon is running, but wouldn't say who it is: {exception.Message}";
            }
            catch (DaemonException exception)
            {
                await output.WriteLineAsync(address).ConfigureAwait(false);
                await error.WriteLineAsync(exception.Status == 0
                    ? $"MEEP_DAEMON names {address}, but no daemon answered there, so its ID isn't known: {exception.Message}"
                    : $"The daemon at {address} (MEEP_DAEMON) wouldn't say who it is: {exception.Message}").ConfigureAwait(false);
                return 1;
            }
        }
        await output.WriteLineAsync(address).ConfigureAwait(false);
        await output.WriteLineAsync(id).ConfigureAwait(false);
        if (note is not null)
            await error.WriteLineAsync(note).ConfigureAwait(false);
        return 0;
    }

    // The commands that ask the daemon to do something: they connect, ask, and report.
    public static async Task<int> ClientAsync(string[] args, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        DaemonClient client;
        try
        {
            client = new DaemonClient(DaemonConnection.FromEnvironment(plugins.Home));
        }
        catch (Exception exception) when (exception is DaemonException or IOException or System.Security.Cryptography.CryptographicException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        using var owned = client;
        var cli = new CliContext(client, output, error, cancellationToken);
        try
        {
            return await RouteAsync(cli, args).ConfigureAwait(false);
        }
        catch (DaemonException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            foreach (var detail in exception.Details)
                await error.WriteLineAsync(detail).ConfigureAwait(false);
            if (exception.Status == 0 && args is ["start", .. var start] && start.FirstOrDefault(word => !word.StartsWith("--", StringComparison.Ordinal)) is { } file)
                await error.WriteLineAsync($"Or run it here, without a daemon:         meep run {file}   (add --detach to run it in the background)").ConfigureAwait(false);
            return 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0; // Ctrl+C while watching or tapping
        }
    }

    // Each command the daemon answers, and what asks it. -1 for one that isn't understood.
    private static async Task<int> RouteAsync(CliContext cli, string[] args) => args switch
    {
        ["daemon", "stop"] => await StopDaemonAsync(cli).ConfigureAwait(false),
        ["start", .. var rest] when Named(rest, out var named) is { } start && StartFile(start) is { } file =>
            await StartAsync(cli, file, named, start.Contains("--dev"), start.Contains("--watch")).ConfigureAwait(false),
        ["reload", .. var words] when words.Where(w => w != "--force").ToList() is [var name] && words.All(w => w == "--force" || !w.StartsWith("--", StringComparison.Ordinal)) =>
            await ReloadAsync(cli, name, words.Contains("--force")).ConfigureAwait(false),
        ["source", var name] => await SourceAsync(cli, name).ConfigureAwait(false),
        ["edit", var name, var module, .. var rest] => await EditCommand.RunAsync(cli, name, module, rest).ConfigureAwait(false),
        ["list"] => await ListAsync(cli).ConfigureAwait(false),
        ["stop", var name] => await StopAsync(cli, name).ConfigureAwait(false),
        ["stats", var name] => await StatsAsync(cli, name).ConfigureAwait(false),
        ["stats", var name, "--watch"] => await WatchAsync(cli, name).ConfigureAwait(false),
        ["stats", "--watch", var name] => await WatchAsync(cli, name).ConfigureAwait(false),
        ["tap", var pipeline, var module, .. var rest] => await TapAsync(cli, pipeline, module, rest).ConfigureAwait(false),
        ["inject", var pipeline, var module, var content] => await InjectAsync(cli, pipeline, module, content, json: false).ConfigureAwait(false),
        ["inject", var pipeline, var module, var content, "--json"] => await InjectAsync(cli, pipeline, module, content, json: true).ConfigureAwait(false),
        ["inject", "--json", var pipeline, var module, var content] => await InjectAsync(cli, pipeline, module, content, json: true).ConfigureAwait(false),
        _ => -1,
    };

    private static async Task<int> StopDaemonAsync(CliContext cli)
    {
        await cli.Client.StopDaemonAsync(cli.Cancellation).ConfigureAwait(false);
        await cli.Output.WriteLineAsync("Asked the daemon to stop. It lets its pipelines' messages finish first.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ReloadAsync(CliContext cli, string name, bool force)
    {
        await WriteChangeAsync($"Reloaded {name}", await cli.Client.ReloadAsync(name, force, cli.Cancellation).ConfigureAwait(false), cli.Output).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> SourceAsync(CliContext cli, string name)
    {
        await cli.Output.WriteAsync((await cli.Client.SourceAsync(name, cli.Cancellation).ConfigureAwait(false)).Text).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> StatsAsync(CliContext cli, string name)
    {
        WriteStats(await cli.Client.GetAsync(name, cli.Cancellation).ConfigureAwait(false), cli.Output);
        return 0;
    }

    // meep start's file, among --dev and --watch; null if there's anything else.
    // --name <name>, taken out of the words.
    private static string[]? Named(string[] words, out string? name)
    {
        name = null;
        var at = Array.IndexOf(words, "--name");
        if (at < 0)
            return words;
        if (at + 1 >= words.Length)
            return null;
        name = words[at + 1];
        return [.. words[..at], .. words[(at + 2)..]];
    }

    private static string? StartFile(string[] words)
    {
        var files = words.Where(word => !word.StartsWith("--", StringComparison.Ordinal)).ToList();
        return files.Count == 1 && words.All(word => !word.StartsWith("--", StringComparison.Ordinal) || word is "--dev" or "--watch") ? files[0] : null;
    }

    private static async Task<int> StartAsync(CliContext cli, string file, string? name, bool developerMode, bool watch)
    {
        // Standard input is sent as text, since the daemon can't read this terminal (goal 7). Other addresses go as
        // they are, and the daemon reads them itself.
        var started = file == "-"
            ? await cli.Client.StartTextAsync(name ?? "stdin", await Console.In.ReadToEndAsync(cli.Cancellation).ConfigureAwait(false), developerMode, cli.Cancellation).ConfigureAwait(false)
            : await cli.Client.StartAsync(file, developerMode, watch, cli.Cancellation).ConfigureAwait(false);
        await cli.Output.WriteLineAsync($"Started {started.Name}, from {started.Path}.{(watch ? " It reloads whenever the file changes." : "")}").ConfigureAwait(false);
        foreach (var warning in started.Warnings)
            await cli.Output.WriteLineAsync(warning).ConfigureAwait(false);
        return 0;
    }

    // What a reload or an edit did, a line for each kind of change.
    internal static async Task WriteChangeAsync(string what, ChangeResult result, TextWriter output)
    {
        var lines = new List<string>();
        void Line(string label, IReadOnlyList<string> modules)
        {
            if (modules.Count > 0)
                lines.Add($"  {label}: {string.Join(", ", modules)}");
        }
        Line("added", result.Added);
        Line("removed", result.Removed);
        Line("took new parameters", result.Reconfigured);
        Line("made again", result.Replaced);
        if (result.SettingsChanged)
            lines.Add("  its defaults changed");
        await output.WriteLineAsync(lines.Count == 0 ? $"{what}: nothing changed." : $"{what}:").ConfigureAwait(false);
        foreach (var line in lines)
            await output.WriteLineAsync(line).ConfigureAwait(false);
        foreach (var warning in result.Diagnostics)
            await output.WriteLineAsync(warning).ConfigureAwait(false);
    }

    private static async Task<int> ListAsync(CliContext cli)
    {
        var pipelines = await cli.Client.ListAsync(cli.Cancellation).ConfigureAwait(false);
        if (pipelines.Count == 0)
        {
            await cli.Output.WriteLineAsync("Nothing is running.").ConfigureAwait(false);
            return 0;
        }
        var width = Math.Max(4, pipelines.Max(p => p.Name.Length));
        await cli.Output.WriteLineAsync($"{"NAME".PadRight(width)}  STATE       SINCE     FILE").ConfigureAwait(false);
        foreach (var pipeline in pipelines)
        {
            var since = Time(pipeline.Ended ?? pipeline.Started);
            await cli.Output.WriteLineAsync($"{pipeline.Name.PadRight(width)}  {pipeline.State,-10}  {since,-8}  {pipeline.Path}").ConfigureAwait(false);
            if (Why(pipeline.State, pipeline.Reason, pipeline.Restarts) is { } why)
                await cli.Output.WriteLineAsync($"{"".PadRight(width)}  {why}").ConfigureAwait(false);
        }
        return 0;
    }

    // Why a pipeline has ended or is restarting, as a sentence; nothing for one that's running as it should.
    private static string? Why(string state, string? reason, int restarts)
    {
        var restarted = restarts switch { 0 => "", 1 => " It has been restarted once.", _ => $" It has been restarted {restarts} times." };
        return state switch
        {
            PipelineStates.Restarting or PipelineStates.Failed or PipelineStates.Finished when reason is not null =>
                $"{char.ToUpperInvariant(reason[0])}{reason[1..]}.{restarted}",
            PipelineStates.Running when restarts > 0 => restarted.Trim(),
            PipelineStates.Standby when reason is not null => $"Standing by: {reason}.",
            _ => null,
        };
    }

    private static string Time(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);

    private static async Task<int> StopAsync(CliContext cli, string name)
    {
        var before = await cli.Client.GetAsync(name, cli.Cancellation).ConfigureAwait(false);
        await cli.Client.StopAsync(name, cli.Cancellation).ConfigureAwait(false);
        await cli.Output.WriteLineAsync(before.Ended is null ? $"Stopped {name}." : $"Took {name} off the list. It had {before.State} at {Time(before.Ended.Value)}.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> WatchAsync(CliContext cli, string name)
    {
        await foreach (var detail in cli.Client.WatchAsync(name, TimeSpan.FromSeconds(1), cli.Cancellation).ConfigureAwait(false))
        {
            await cli.Output.WriteLineAsync(DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture)).ConfigureAwait(false);
            WriteStats(detail, cli.Output);
            await cli.Output.WriteLineAsync().ConfigureAwait(false);
        }
        return 0;
    }

    // A table of a pipeline's modules and their counts, after why it ended, if it has.
    private static void WriteStats(PipelineDetail detail, TextWriter output)
    {
        if (detail.Ended is { } ended)
            output.WriteLine($"{detail.Name} {detail.State} at {Time(ended)}. These are its final counts.");
        if (Why(detail.State, detail.Reason, detail.Restarts) is { } why)
            output.WriteLine(why);
        var width = Math.Max(6, detail.Modules.Count == 0 ? 0 : detail.Modules.Max(m => m.Module.Length));
        // Refusals at gates get a column only when there are some, so pipelines without gates read as before.
        var denied = detail.Modules.Any(m => m.Counts.Denied > 0);
        output.WriteLine($"{"MODULE".PadRight(width)}  {"RECEIVED",9}  {"HANDLED",9}  {"EMITTED",9}  {"PASSED",9}  {"QUEUED",7}  {"DROPPED",8}  {"EXPIRED",8}  {"FAILED",7}{(denied ? $"  {"DENIED",7}" : "")}");
        foreach (var module in detail.Modules)
        {
            var c = module.Counts;
            output.WriteLine($"{module.Module.PadRight(width)}  {c.Received,9}  {c.Handled,9}  {c.Emitted,9}  {c.Passed,9}  {c.Queued,7}  {c.Dropped,8}  {c.Expired,8}  {c.Failed,7}{(denied ? $"  {c.Denied,7}" : "")}");
        }
    }

    private static async Task<int> TapAsync(CliContext cli, string pipeline, string module, string[] options)
    {
        var words = options.ToList();
        if (RevealOption.Take(words, cli.Error) is not { } reveal)
            return 2;
        var request = new TapRequest { Reveal = reveal };
        for (var i = 0; i < words.Count; i++)
        {
            switch (words[i])
            {
                case "--where" when i + 1 < words.Count:
                    request = request with { Where = words[++i] };
                    break;
                case "--sample" when i + 1 < words.Count && double.TryParse(words[i + 1], CultureInfo.InvariantCulture, out var sample) && sample is > 0 and <= 1:
                    request = request with { Sample = sample };
                    i++;
                    break;
                default:
                    await cli.Error.WriteLineAsync("meep tap takes --where <condition>, --sample <share of messages, such as 0.1> and --reveal=<level, such as compromising>.").ConfigureAwait(false);
                    return 2;
            }
        }

        // What isn't a message goes beside the messages, which something else may be reading.
        long dropped = 0;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var tapped in cli.Client.TapAsync(pipeline, module, request, cli.Cancellation).ConfigureAwait(false))
        {
            if (tapped is TapNotice notice)
                await cli.Error.WriteLineAsync($"({notice.Text})").ConfigureAwait(false);
            if (tapped is not TappedMessage message)
                continue;
            if (message.Dropped > dropped)
            {
                await cli.Error.WriteLineAsync($"(dropped {message.Dropped - dropped} messages while catching up)").ConfigureAwait(false);
                dropped = message.Dropped;
            }
            if (message.IsHidden && hidden.Add(message.Sensitivity))
                await cli.Error.WriteLineAsync($"({RevealOption.Hint(message.Sensitivity)})").ConfigureAwait(false);
            await cli.Output.WriteLineAsync(JsonSerializer.Serialize(message.Message, TapJson.Default.JsonElement)).ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> InjectAsync(CliContext cli, string pipeline, string module, string content, bool json)
    {
        var injected = await cli.Client.InjectAsync(pipeline, module, content, json, cli.Cancellation).ConfigureAwait(false);
        await cli.Output.WriteLineAsync($"Sent {injected.Type} {injected.Id} into {injected.Module}.").ConfigureAwait(false);
        return 0;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal sealed partial class TapJson : System.Text.Json.Serialization.JsonSerializerContext;
