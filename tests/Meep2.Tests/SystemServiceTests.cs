using System.Diagnostics;
using System.Net.Sockets;
using Meep2.Cli;
using Meep2.Daemon;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The daemon as a system service that runs as a user of its own (meep daemon install --system --user), and sharing its
/// socket with a group (socket-group), so other users can connect with credentials.
/// </summary>
public class SystemServiceTests
{
    [Test]
    public async Task A_system_service_on_macos_is_a_launchd_daemon_that_runs_as_its_user()
    {
        using var folder = new TemporaryFolder();
        var plan = DaemonService.Launchd(
            ["/usr/local/lib/meep/meep", "daemon", "--socket-group", "meep"],
            "/Users/meep/.meep",
            new Dictionary<string, string> { ["MEEP_HOME"] = "/Users/meep/.meep", ["HOME"] = "/Users/meep" },
            Path.Combine(folder.Path, DaemonService.Label + ".plist"),
            "system",
            "meep");

        await Assert.That(plan.IsSystem).IsTrue();
        await Assert.That(plan.Content).Contains("<key>UserName</key>\n    <string>meep</string>");
        await Assert.That(plan.Content).Contains("<key>MEEP_HOME</key>\n        <string>/Users/meep/.meep</string>");
        await Assert.That(plan.Install.Select(c => c.ToString())).IsEquivalentTo([
            "launchctl bootout system/io.github.cwenham.meep",
            "launchctl print system/io.github.cwenham.meep",
            $"launchctl bootstrap system {plan.File}"]);
        await Assert.That(plan.LogFiles).IsEquivalentTo(["/Users/meep/.meep/daemon/output.log", "/Users/meep/.meep/daemon/daemon.log"]);

        if (OperatingSystem.IsMacOS())
        {
            await File.WriteAllTextAsync(plan.File, plan.Content);
            var lint = Process.Start(new ProcessStartInfo("plutil", ["-lint", plan.File]) { RedirectStandardOutput = true })!;
            await lint.WaitForExitAsync();
            await Assert.That(lint.ExitCode).IsEqualTo(0);
        }
    }

    [Test]
    public async Task A_system_service_on_linux_is_a_systemd_system_service_that_runs_as_its_user()
    {
        var plan = DaemonService.Systemd(
            ["/usr/local/lib/meep/meep", "daemon"],
            new Dictionary<string, string> { ["MEEP_HOME"] = "/home/meep/.meep" },
            "/etc/systemd/system/meep.service",
            "meep");

        await Assert.That(plan.Content).Contains("User=\"meep\"\nExecStart=");
        await Assert.That(plan.Content).Contains("After=network-online.target");
        await Assert.That(plan.Content).Contains("WantedBy=multi-user.target");
        await Assert.That(plan.Logs).IsEqualTo("journalctl -u meep.service");
        await Assert.That(plan.Install.Select(c => c.ToString())).IsEquivalentTo([
            "systemctl daemon-reload",
            "systemctl enable meep.service",
            "systemctl restart meep.service"]);
        await Assert.That(plan.Uninstall.Select(c => c.ToString())).IsEquivalentTo(["systemctl disable --now meep.service"]);
        await Assert.That(plan.AfterRemoval.Select(c => c.ToString())).IsEquivalentTo(["systemctl daemon-reload"]);

        // A user service is as before: --user, and no User=.
        var mine = DaemonService.Systemd(["/usr/local/bin/meep", "daemon"], new Dictionary<string, string>(), "/home/me/.config/systemd/user/meep.service");
        await Assert.That(mine.IsSystem).IsFalse();
        await Assert.That(mine.Content).DoesNotContain("User=");
        await Assert.That(mine.AfterRemoval.Select(c => c.ToString())).IsEquivalentTo(["systemctl --user daemon-reload"]);
    }

    [Test]
    public async Task A_service_loads_the_vault_passphrase_as_an_encrypted_credential()
    {
        // Q677: a system service's is sealed with systemd-creds, not in the unit's environment, where systemctl show and
        // /proc can see it. (A user service names its sealed file instead, as its manager can't load one.)
        var plan = DaemonService.Systemd(
            ["/usr/local/bin/meep", "daemon"],
            new Dictionary<string, string>(),
            "/etc/systemd/system/meep.service",
            runAs: "meep",
            credentials: new Dictionary<string, string> { ["meep-vault-passphrase"] = "/home/meep/.meep/daemon/vault-passphrase.cred" });

        await Assert.That(plan.Content).Contains("LoadCredentialEncrypted=meep-vault-passphrase:/home/meep/.meep/daemon/vault-passphrase.cred\n");
        await Assert.That(plan.Content).DoesNotContain("MEEP_VAULT_PASSPHRASE");
    }

    [Test]
    public async Task A_service_on_a_small_machine_starts_with_settings_that_save_memory()
    {
        static string? none(string name) => null;
        const long zero = 415L << 20; // a Pi Zero 2 W
        const long pi4 = 8L << 30;

        await Assert.That(SmallMachine.Variables(zero, linux: true, none)).IsEquivalentTo(new Dictionary<string, string>
        {
            ["DOTNET_TieredPGO"] = "0",
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1",
            ["MALLOC_ARENA_MAX"] = "2",
        });
        // glibc's variable only where glibc reads it.
        await Assert.That(SmallMachine.Variables(zero, linux: false, none).Keys).IsEquivalentTo(["DOTNET_TieredPGO", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"]);
        // A larger machine keeps its speed.
        await Assert.That(SmallMachine.Variables(pi4, linux: true, none)).IsEmpty();
        // One set already, perhaps to 1, stands.
        await Assert.That(SmallMachine.Variables(zero, linux: true, name => name == "DOTNET_TieredPGO" ? "1" : null).Keys).IsEquivalentTo(["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "MALLOC_ARENA_MAX"]);
        // Memory .NET couldn't read isn't taken for small.
        await Assert.That(SmallMachine.Is(0)).IsFalse();
    }

    [Test]
    public async Task System_and_user_go_together()
    {
        var error = new StringWriter();

        var both = ServiceTarget.Parse(["--system", "--otlp", "http://localhost:4318", "--user", "meep", "ticker.meep"], error);
        var neither = ServiceTarget.Parse(["ticker.meep"], error);
        var alone = ServiceTarget.Parse(["--system", "ticker.meep"], new StringWriter());
        var nameless = ServiceTarget.Parse(["--system", "--user"], new StringWriter());

        await Assert.That(both!.System).IsTrue();
        await Assert.That(both.User).IsEqualTo("meep");
        await Assert.That(both.Rest).IsEquivalentTo(["--otlp", "http://localhost:4318", "ticker.meep"]);
        await Assert.That(neither!.System).IsFalse();
        await Assert.That(alone).IsNull();
        await Assert.That(nameless).IsNull();
        await Assert.That(error.ToString()).IsEmpty();
    }

    [Test]
    public async Task Accounts_are_read_from_the_system()
    {
        Skip.When(OperatingSystem.IsWindows(), "Windows has no passwd or group databases.");
        var name = (await RunAsync("id", "-un")).Trim();
        var me = SystemAccounts.User(name);

        await Assert.That(me).IsNotNull();
        await Assert.That(me!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo((await RunAsync("id", "-u")).Trim());
        await Assert.That(me.Group.ToString(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo((await RunAsync("id", "-g")).Trim());
        await Assert.That(me.MeepHome).IsEqualTo(Path.Combine(me.Home, ".meep"));
        await Assert.That(SystemAccounts.Group((await RunAsync("id", "-gn")).Trim())).IsEqualTo(me.Group);
        await Assert.That(SystemAccounts.User("no-such-user-for-meep")).IsNull();
        await Assert.That(SystemAccounts.Group("no-such-group-for-meep")).IsNull();
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task A_shared_socket_is_open_to_its_group_and_its_folder_only_passable()
    {
        Skip.When(OperatingSystem.IsWindows(), "Sockets are shared by group on macOS and Linux.");
        var group = (await RunAsync("id", "-gn")).Trim();
        var groupId = SystemAccounts.Group(group);
        await using var lab = await DaemonLab.StartAsync(options => options with { SocketGroup = group });

        await Assert.That(File.GetUnixFileMode(lab.Options.Socket)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        await Assert.That(File.GetUnixFileMode(lab.SocketFolder)).IsEqualTo(PrivateFolders.Passable);
        await Assert.That((await RunAsync("stat", OperatingSystem.IsMacOS() ? "-f%g" : "-c%g", lab.Options.Socket)).Trim())
            .IsEqualTo(groupId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await Assert.That(lab.Log.ToString()).Contains($", shared with the group {group}");

        // Its own user still connects as before.
        var info = await lab.Client.InfoAsync();
        await Assert.That(info.Client).Contains("the daemon's own user");

        // Starting again leaves the folder passable: a folder of Meep's may let its group through, but no more.
        await Assert.That(PrivateFolders.Narrow(lab.SocketFolder)).IsFalse();
    }

    [Test]
    public async Task A_socket_group_that_isnt_there_stops_the_daemon_starting()
    {
        Skip.When(OperatingSystem.IsWindows(), "Sockets are shared by group on macOS and Linux.");
        await using var lab = DaemonLab.Create(options => options with { SocketGroup = "no-such-group-for-meep" });

        await Assert.That(() => lab.Daemon.StartAsync()).Throws<DaemonException>()
            .WithMessageContaining("there's no group called no-such-group-for-meep");
        await Assert.That(File.Exists(lab.Options.Socket)).IsFalse();
    }

    [Test]
    public async Task The_settings_file_and_command_line_name_a_socket_group()
    {
        using var folder = new TemporaryFolder();
        var good = folder.Write("good.meep", "defaults\n    socket-group = \"meep\"\n");
        var bad = folder.Write("bad.meep", "defaults\n    socket-group = 3\n");

        await Assert.That(DaemonConfig.Load(good).SocketGroup).IsEqualTo("meep");
        await Assert.That(() => DaemonConfig.Load(bad)).Throws<FormatException>().WithMessageContaining("socket-group is a group on this machine");

        var settings = HostSettings.Parse(["--socket-group", "meep", "ticker.meep"], new StringWriter());
        await Assert.That(settings!.SocketGroup).IsEqualTo("meep");
        await Assert.That(settings.Options()).IsEquivalentTo(["--socket-group", "meep"]);
        await Assert.That(HostSettings.Parse(["--socket-group"], new StringWriter())).IsNull();
    }

    private static async Task<string> RunAsync(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
