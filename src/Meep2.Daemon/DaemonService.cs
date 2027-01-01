using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using Meep2.Daemon.Standby;
using Meep2.Runtime;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// Sets the daemon up as a service that's restarted if it fails (Q116), with <c>meep daemon install</c> and
/// <c>meep daemon uninstall</c>: for you, starting when you log in, as a launchd agent on macOS or a systemd user service
/// on Linux; or, with <c>--system --user</c>, for a user of its own, starting when the machine starts, as a launchd
/// daemon or a systemd system service, which root installs.
/// </summary>
public static class DaemonService
{
    /// <summary>The launchd agent's label.</summary>
    public const string Label = "io.github.cwenham.meep";

    /// <summary>The systemd user service's name.</summary>
    public const string Unit = "meep.service";

    private static readonly TimeSpan s_askAgain = TimeSpan.FromMilliseconds(250);

    // For what the daemon does once its pipelines have finished: mostly saving their state.
    private static readonly TimeSpan s_saving = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the service manager gives the daemon to stop before it kills it: long enough to hand its standby
    /// pipelines to another member of its group, for every pipeline to finish the messages in it, which it does at the
    /// same time as the others (<see cref="PipelineOptions.DrainTimeout"/>), and to save their state. Left to itself,
    /// launchd gives 5 seconds, and systemd what the machine's <c>DefaultTimeoutStopSec</c> says.
    /// </summary>
    public static TimeSpan StopTimeout { get; } =
        StandbyHostOptions.DefaultHandOverWithin + StandbyHostOptions.ElectWithin + PipelineOptions.Default.DrainTimeout + s_saving;

    /// <summary>Whether this system has a service manager Meep knows.</summary>
    public static bool Supported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    /// <summary>Plans the service for this system.</summary>
    /// <param name="command">The command that runs the daemon: meep's path, then <c>daemon</c> and its options.</param>
    /// <param name="home">Meep's folder, where the daemon keeps its socket and, under launchd, its logs.</param>
    /// <param name="environment">Variables the daemon needs, such as <c>DOTNET_ROOT</c> and <c>MEEP_HOME</c>.</param>
    /// <param name="runAs">
    /// For a system service, which starts with the machine, the user it runs as; null for a service of your own, which
    /// starts when you log in.
    /// </param>
    /// <exception cref="PlatformNotSupportedException">This isn't macOS or Linux.</exception>
    /// <param name="credentials">
    /// For systemd, credentials sealed with <c>systemd-creds</c> that the service loads, by name, with the file each is
    /// in (<see cref="SystemdCredentials"/>). launchd has no such thing, and ignores them.
    /// </param>
    public static ServicePlan Plan(IReadOnlyList<string> command, string home, IReadOnlyDictionary<string, string> environment, string? runAs = null, IReadOnlyDictionary<string, string>? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(environment);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return runAs is null
                ? Launchd(command, home, environment, Path.Combine(user, "Library", "LaunchAgents", Label + ".plist"), $"gui/{PeerCredentials.CurrentUser ?? 0}")
                : Launchd(command, home, environment, Path.Combine("/Library", "LaunchDaemons", Label + ".plist"), "system", runAs);
        if (OperatingSystem.IsLinux())
            return runAs is null
                ? Systemd(command, environment, Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config : Path.Combine(user, ".config"), "systemd", "user", Unit), credentials: credentials)
                : Systemd(command, environment, Path.Combine("/etc", "systemd", "system", Unit), runAs, credentials);
        throw new PlatformNotSupportedException("meep daemon install knows launchd, on macOS, and systemd, on Linux. On Windows, run meep daemon in a terminal of its own for now.");
    }

    /// <summary>A launchd job, for macOS: an agent in your session, or a daemon of the system's that runs as <paramref name="runAs"/>.</summary>
    /// <param name="domain">launchd's domain: <c>gui/</c> and your user ID for an agent, <c>system</c> for a daemon.</param>
    /// <param name="runAs">The user a daemon runs as, or null for an agent, which runs as you.</param>
    public static ServicePlan Launchd(IReadOnlyList<string> command, string home, IReadOnlyDictionary<string, string> environment, string file, string domain, string? runAs = null)
    {
        var logs = Path.Combine(home, "daemon");
        var plist = new StringBuilder("""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>

            """);
        plist.Append($"    <key>Label</key>\n    <string>{Label}</string>\n");
        plist.Append("    <key>ProgramArguments</key>\n    <array>\n");
        foreach (var word in command)
            plist.Append($"        <string>{SecurityElement.Escape(word)}</string>\n");
        plist.Append("    </array>\n");
        if (runAs is not null)
            plist.Append($"    <key>UserName</key>\n    <string>{SecurityElement.Escape(runAs)}</string>\n");
        if (environment.Count > 0)
        {
            plist.Append("    <key>EnvironmentVariables</key>\n    <dict>\n");
            foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.Ordinal))
                plist.Append($"        <key>{SecurityElement.Escape(name)}</key>\n        <string>{SecurityElement.Escape(value)}</string>\n");
            plist.Append("    </dict>\n");
        }
        plist.Append("""
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <dict>
                    <key>SuccessfulExit</key>
                    <false/>
                </dict>
                <key>ProcessType</key>
                <string>Background</string>

            """);
        plist.Append($"    <key>ExitTimeOut</key>\n    <integer>{StopSeconds}</integer>\n");
        plist.Append($"    <key>StandardOutPath</key>\n    <string>{SecurityElement.Escape(Path.Combine(logs, "output.log"))}</string>\n");
        plist.Append($"    <key>StandardErrorPath</key>\n    <string>{SecurityElement.Escape(Path.Combine(logs, "daemon.log"))}</string>\n");
        plist.Append("</dict>\n</plist>\n");

        // bootout only asks the daemon to stop. Until it has, launchd keeps the job and refuses to load another of its name.
        ServiceCommand[] stop =
        [
            new(["launchctl", "bootout", $"{domain}/{Label}"], MayFail: true),
            new(["launchctl", "print", $"{domain}/{Label}"]) { UntilItFails = StopTimeout + TimeSpan.FromSeconds(10) },
        ];
        return new ServicePlan(
            "launchd",
            file,
            plist.ToString(),
            [.. stop, new(["launchctl", "bootstrap", domain, file])],
            stop,
            $"{Path.Combine(logs, "daemon.log")}, and its pipelines' output in {Path.Combine(logs, "output.log")}")
        {
            RunAs = runAs,
            LogFiles = [Path.Combine(logs, "output.log"), Path.Combine(logs, "daemon.log")],
        };
    }

    /// <summary>A systemd service, for Linux: a user service of yours, or a system service that runs as <paramref name="runAs"/>.</summary>
    /// <param name="runAs">The user a system service runs as, or null for a user service, which runs as you.</param>
    /// <param name="credentials">Credentials sealed with <c>systemd-creds</c>, by name, with the file each is in.</param>
    public static ServicePlan Systemd(IReadOnlyList<string> command, IReadOnlyDictionary<string, string> environment, string file, string? runAs = null, IReadOnlyDictionary<string, string>? credentials = null)
    {
        var unit = new StringBuilder("""
            [Unit]
            Description=Meep daemon, which hosts Meeplang pipelines

            """);
        if (runAs is not null)
            unit.Append("Wants=network-online.target\nAfter=network-online.target\n");
        unit.Append("\n[Service]\n");
        if (runAs is not null)
            unit.Append("User=").Append(Quote(runAs)).Append('\n');
        unit.Append("ExecStart=").AppendJoin(' ', command.Select(Quote)).Append('\n');
        foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.Ordinal))
            unit.Append("Environment=").Append(Quote($"{name}={value}")).Append('\n');
        foreach (var (name, path) in (credentials ?? new Dictionary<string, string>()).OrderBy(c => c.Key, StringComparer.Ordinal))
            unit.Append(SystemdCredentials.UnitLine(name, path)).Append('\n');
        unit.Append($"""
            Restart=on-failure
            RestartSec=5
            TimeoutStopSec={StopSeconds}

            [Install]
            WantedBy={(runAs is null ? "default.target" : "multi-user.target")}

            """);
        string[] systemctl = runAs is null ? ["systemctl", "--user"] : ["systemctl"];
        return new ServicePlan(
            "systemd",
            file,
            unit.ToString(),
            [new([.. systemctl, "daemon-reload"]), new([.. systemctl, "enable", Unit]), new([.. systemctl, "restart", Unit])],
            [new([.. systemctl, "disable", "--now", Unit], MayFail: true)],
            runAs is null ? $"journalctl --user -u {Unit}" : $"journalctl -u {Unit}")
        {
            RunAs = runAs,
            AfterRemoval = [new([.. systemctl, "daemon-reload"], MayFail: true)],
        };

        // systemd's own quoting: double quotes, with backslashes and quotes escaped, and % doubled.
        static string Quote(string word) =>
            "\"" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";
    }

    /// <summary>Writes the service's file and runs the commands that start it.</summary>
    /// <param name="plan">The plan.</param>
    /// <param name="home">
    /// Meep's folder, made first so the service's logs have somewhere to go. For a system service, it and its logs are
    /// given to the user the service runs as.
    /// </param>
    /// <exception cref="InvalidOperationException">A command failed. The message has what it said.</exception>
    public static async Task InstallAsync(ServicePlan plan, string home, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var daemon = Meep2.Shared.PrivateFolders.Create(Path.Combine(home, "daemon"));
        foreach (var log in plan.LogFiles.Where(log => !File.Exists(log)))
            File.Create(log, 0, FileOptions.None).Dispose();
        if (!OperatingSystem.IsWindows())
        {
            foreach (var log in plan.LogFiles)
                File.SetUnixFileMode(log, Meep2.Shared.PrivateFolders.File);
        }
        if (plan.RunAs is { } name)
        {
            var user = SystemAccounts.User(name) ?? throw new InvalidOperationException($"There's no user called {name} on this machine.");
            foreach (var path in new[] { Path.GetFullPath(home), daemon }.Concat(plan.LogFiles))
                SystemAccounts.ChangeOwner(path, user.Id, user.Group);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(plan.File)!);
        await File.WriteAllTextAsync(plan.File, plan.Content, cancellationToken).ConfigureAwait(false);
        foreach (var command in plan.Install)
            await RunAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the service and deletes its file. Returns false if it wasn't installed.</summary>
    public static async Task<bool> UninstallAsync(ServicePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!File.Exists(plan.File))
            return false;
        foreach (var command in plan.Uninstall)
            await RunAsync(command, cancellationToken).ConfigureAwait(false);
        File.Delete(plan.File);
        foreach (var command in plan.AfterRemoval)
            await RunAsync(command, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // StopTimeout as both service managers' files take it.
    private static string StopSeconds => Math.Ceiling(StopTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    internal static async Task RunAsync(ServiceCommand command, CancellationToken cancellationToken)
    {
        if (command.UntilItFails is { } within)
        {
            await WaitUntilItFailsAsync(command, within, cancellationToken).ConfigureAwait(false);
            return;
        }
        var result = await ProgramRunner.RunAsync(command.Words[0], command.Words.Skip(1), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded && !command.MayFail)
            throw new InvalidOperationException($"{command} failed with {result.ExitCode}: {result.Said}");
    }

    private static async Task WaitUntilItFailsAsync(ServiceCommand command, TimeSpan within, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while ((await ProgramRunner.RunAsync(command.Words[0], command.Words.Skip(1), cancellationToken: cancellationToken).ConfigureAwait(false)).Succeeded)
        {
            if (Stopwatch.GetElapsedTime(started) >= within)
                throw new InvalidOperationException($"The daemon that was running hadn't stopped after {within.TotalSeconds:0} seconds.");
            await Task.Delay(s_askAgain, cancellationToken).ConfigureAwait(false);
        }
    }
}
