using System.Globalization;
using System.Text.Json;
using Meep2.Codec.State;
using Meep2.Daemon;
using Meep2.Plugins;
using Meep2.Runtime.Machines;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;

namespace Meep2.Cli;

/// <summary>
/// <c>meep machines</c>: where a daemon's state machines are, and forgetting them (change-check.md, Q561). It asks the
/// daemon, which keeps them in its Raft group's log while it's in one, and may need <c>meep.state.read:machines</c> or
/// <c>meep.state.write:machines</c>; with no daemon running here and no <c>MEEP_DAEMON</c>, it opens
/// <c>~/.meep/machines</c> itself, as <c>meep run --state</c> keeps them.
/// </summary>
internal static class MachinesCommands
{
    public const string Usage = """
        Usage:
          meep machines [--model <name>] [--json] [--reveal=<level>]
                                                List the daemon's state machines, and where each is: in its Raft
                                                group's log while it's in one, otherwise its own. --reveal names
                                                those that messages marked up to that level have moved
          meep machines forget <model> [<name>] Forget one machine, or every machine of a model, so its next
                                                Change starts it from its model's start
        """;

    /// <summary>Runs <c>meep machines</c> with what followed it.</summary>
    public static async Task<int> RunAsync(string[] args, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var given = args.ToList();
        var asked = given.Exists(word => word.StartsWith("--reveal", StringComparison.Ordinal));
        if (RevealOption.Take(given, error) is not { } reveal)
            return 2;
        args = [.. given];
        var json = args.Contains("--json");
        var at = Array.IndexOf(args, "--model");
        var model = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        var words = args.Where((word, i) => word != "--json" && (at < 0 || (i != at && i != at + 1))).ToArray();
        switch (words)
        {
            case [] when at < 0 || model is not null:
                return await ListAsync(model, json, reveal, plugins, output, error, cancellationToken).ConfigureAwait(false);
            case ["forget", var forget] when at < 0 && !json && !asked:
                return await ForgetAsync(forget, null, plugins, output, error, cancellationToken).ConfigureAwait(false);
            case ["forget", var forget, var name] when at < 0 && !json && !asked:
                return await ForgetAsync(forget, name, plugins, output, error, cancellationToken).ConfigureAwait(false);
            default:
                await error.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    private static async Task<int> ListAsync(string? model, bool json, Sensitivity reveal, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var list = await AskAsync(plugins, client => client.MachinesAsync(model, reveal, cancellationToken), local => List(local, model, reveal), error).ConfigureAwait(false);
        if (list is null)
            return 1;
        await output.WriteLineAsync(json ? JsonSerializer.Serialize(list, DaemonJson.Default.MachineList) : Describe(list)).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ForgetAsync(string model, string? name, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var forgotten = await AskAsync(
            plugins,
            client => client.ForgetMachinesAsync(model, name, cancellationToken),
            local => new MachinesForgotten(local.Describe, model, name, local.Forget(model, name)),
            error).ConfigureAwait(false);
        if (forgotten is null)
            return 1;
        var what = name is null ? $"{forgotten.Forgotten} {(forgotten.Forgotten == 1 ? "machine" : "machines")} of {model}" : forgotten.Forgotten == 0 ? $"nothing: {model} {name} hadn't moved" : $"{model} {name}";
        await output.WriteLineAsync($"Forgot {what}, in {forgotten.Store}.").ConfigureAwait(false);
        return 0;
    }

    // Asks the daemon; if none is running here and MEEP_DAEMON doesn't name one, opens this Meep folder's machines.
    // Null, having said why, if it failed.
    private static async Task<T?> AskAsync<T>(PluginOptions plugins, Func<DaemonClient, Task<T>> ask, Func<LocalMachines, T> here, TextWriter error)
        where T : class
    {
        try
        {
            try
            {
                using var client = new DaemonClient(DaemonConnection.FromEnvironment(plugins.Home));
                return await ask(client).ConfigureAwait(false);
            }
            catch (DaemonException exception) when (exception.Status == 0 && Environment.GetEnvironmentVariable("MEEP_DAEMON") is null)
            {
                using var local = LocalMachines.Open(LocalMachines.For(plugins.Home));
                return here(local);
            }
        }
        catch (DaemonException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            foreach (var detail in exception.Details)
                await error.WriteLineAsync(detail).ConfigureAwait(false);
            return null;
        }
        catch (StateFolderLockedException)
        {
            await error.WriteLineAsync($"The machines in {LocalMachines.For(plugins.Home)} are open in another process, such as meep run --state. Stop that first.").ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or MachineStoreException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return null;
        }
    }

    private static MachineList List(LocalMachines local, string? model, Sensitivity reveal) => new(
        local.Describe,
        [.. local.Models().Where(m => model is null || m.Key == model).Select(m => new MachineModelDetail(m.Key, m.Value.Hash, m.Value.By))],
        MachineReports.Of(local.All(), model, reveal));

    // A line for where they're kept, then a line for each machine, under its model.
    internal static string Describe(MachineList list)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Machines in {list.Store}: {list.Machines.Count:N0}");
        var models = list.Models.Select(m => m.Name).Union(list.Machines.Select(m => m.Model)).Order(StringComparer.Ordinal);
        foreach (var name in models)
        {
            var declared = list.Models.FirstOrDefault(m => m.Name == name);
            var machines = list.Machines.Where(m => m.Model == name).ToList();
            text.AppendLine(CultureInfo.InvariantCulture, $"  {name}: {machines.Count:N0} {(machines.Count == 1 ? "machine" : "machines")}{(declared is null ? "" : $", loaded by {declared.By}")}");
            var width = machines.Count == 0 ? 0 : Math.Min(32, machines.Max(m => NameOf(m).Length));
            foreach (var m in machines)
                text.AppendLine(CultureInfo.InvariantCulture, $"    {NameOf(m).PadRight(width)}  {m.Value,-24} {m.Moves,8:N0} {(m.Moves == 1 ? "move " : "moves")}  since {m.Since:yyyy-MM-dd HH:mm:ss}Z");
        }
        foreach (var level in list.Machines.Where(m => m.Hidden == true).Select(m => m.Sensitivity).OfType<string>().Distinct())
            text.AppendLine(CultureInfo.InvariantCulture, $"The names of machines that {level} messages moved are hidden. To see them, add --reveal={level}.");
        return text.ToString().TrimEnd();
    }

    private static string NameOf(MachineDetail machine) => machine.Hidden == true ? $"({machine.Sensitivity}, hidden)" : machine.Name;
}
