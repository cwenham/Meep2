using System.Globalization;
using System.Text;
using System.Text.Json;
using Meep2.Daemon;
using Meep2.Plugins;

namespace Meep2.Cli;

/// <summary>
/// <c>meep raft</c>: the daemon's Raft group (raft.md, "The command line and the daemon"). Each asks the daemon, which
/// needs <c>meep.daemon.observe</c> to show the group and <c>meep.daemon.control</c> to change it.
/// </summary>
internal static class RaftCommands
{
    public const string Usage = """
        Usage:
          meep raft init [--address <meep://host:port>] [--heartbeat <200ms>] [--election <2s>]
                                                Make a Raft group of one: this daemon. Other daemons reach it at
                                                its listen address unless --address says.
          meep raft add <host> [--witness]      Add the daemon on <host> as a learner, then make it a voter, or a
                                                witness, once it has caught up. Trust each other first with
                                                meep peer add.
          meep raft remove <member>             Take a member out of the group, by its ID or the start of it
          meep raft lead <member>               Hand leadership to a voter, as before taking the leader's machine
                                                down. Run it on the daemon that leads.
          meep raft status [--json]             Show the group: its term and leader, how far the log has come,
                                                and each member's role, clock offset and round trip
          meep raft members                     List the members, a line each
          meep raft note <text>                 Write a note to the group's log
          meep raft notes [--json]              Show the last notes, as of what the leader has committed
          meep raft leave [--force]             Leave the group. --force forgets it without asking the group,
                                                as for a damaged log.
        """;

    /// <summary>Runs <c>meep raft</c> with what followed it.</summary>
    public static async Task<int> RunAsync(string[] args, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var json = args.Contains("--json");
        var witness = args.Contains("--witness");
        var force = args.Contains("--force");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--address" or "--heartbeat" or "--election" && i + 1 < args.Length)
                options[args[i]] = args[++i];
            else if (args[i] is not ("--json" or "--witness" or "--force"))
                words.Add(args[i]);
        }
        try
        {
            using var client = new DaemonClient(DaemonConnection.FromEnvironment(plugins.Home));
            switch (words)
            {
                case ["init"] when !witness && !force && !json:
                    var init = new RaftInitRequest(options.GetValueOrDefault("--address"), Milliseconds(options.GetValueOrDefault("--heartbeat")), Milliseconds(options.GetValueOrDefault("--election")));
                    var made = await client.RaftInitAsync(init, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"Made group {made.Group}, with this daemon as its only voter.").ConfigureAwait(false);
                    await output.WriteLineAsync(Describe(made)).ConfigureAwait(false);
                    return 0;
                case ["add", var host] when options.Count == 0 && !force && !json:
                    await output.WriteLineAsync($"Adding {host} as a {(witness ? "witness" : "voter")}; a large log can take a while to send.").ConfigureAwait(false);
                    var added = await client.RaftAddAsync(new RaftAddRequest(host, witness), cancellationToken).ConfigureAwait(false);
                    foreach (var step in added.Steps)
                        await output.WriteLineAsync(step).ConfigureAwait(false);
                    return 0;
                case ["remove", var member] when options.Count == 0 && !witness && !force && !json:
                    var removed = await client.RaftRemoveAsync(member, cancellationToken).ConfigureAwait(false);
                    foreach (var step in removed.Steps)
                        await output.WriteLineAsync(step).ConfigureAwait(false);
                    return 0;
                case ["lead", var member] when options.Count == 0 && !witness && !force && !json:
                    var led = await client.RaftLeadAsync(member, cancellationToken).ConfigureAwait(false);
                    foreach (var step in led.Steps)
                        await output.WriteLineAsync(step).ConfigureAwait(false);
                    return 0;
                case ["status"] when options.Count == 0 && !witness && !force:
                    var status = await client.RaftStatusAsync(cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync(json ? JsonSerializer.Serialize(status, DaemonJson.Default.RaftStatus) : Describe(status)).ConfigureAwait(false);
                    return 0;
                case ["members"] when options.Count == 0 && !witness && !force && !json:
                    var group = await client.RaftStatusAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var m in group.Members)
                        await output.WriteLineAsync($"{m.Id}  {m.Role}  {m.Address}{(m.Leader ? "  leader" : "")}{(m.Self ? "  (this daemon)" : "")}").ConfigureAwait(false);
                    return group.InGroup ? 0 : 1;
                case ["note", .. var text] when text.Count > 0 && options.Count == 0 && !witness && !force && !json:
                    var note = await client.RaftNoteAsync(string.Join(' ', text), cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"Written as entry {note.Index}.").ConfigureAwait(false);
                    return 0;
                case ["notes"] when options.Count == 0 && !witness && !force:
                    var notes = await client.RaftNotesAsync(cancellationToken).ConfigureAwait(false);
                    if (json)
                    {
                        await output.WriteLineAsync(JsonSerializer.Serialize(notes, DaemonJson.Default.RaftNotes)).ConfigureAwait(false);
                        return 0;
                    }
                    foreach (var n in notes.Notes)
                        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{n.Index,6}  {n.At:yyyy-MM-dd HH:mm:ss}Z  {n.From}  {n.Text}")).ConfigureAwait(false);
                    if (notes.Notes.Count == 0)
                        await output.WriteLineAsync("The group's log holds no notes.").ConfigureAwait(false);
                    return 0;
                case ["leave"] when options.Count == 0 && !witness && !json:
                    var left = await client.RaftLeaveAsync(force, cancellationToken).ConfigureAwait(false);
                    foreach (var step in left.Steps)
                        await output.WriteLineAsync(step).ConfigureAwait(false);
                    return 0;
                default:
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        catch (FormatException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        catch (DaemonException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            foreach (var detail in exception.Details)
                await error.WriteLineAsync($"  {detail}").ConfigureAwait(false);
            return 1;
        }
    }

    // A duration as --heartbeat and --election take it: 200ms, 2s, or a number of milliseconds.
    private static int? Milliseconds(string? text)
    {
        if (text is null)
            return null;
        var (number, scale) = text.EndsWith("ms", StringComparison.Ordinal) ? (text[..^2], 1.0)
            : text.EndsWith('s') ? (text[..^1], 1000.0)
            : (text, 1.0);
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0 || value * scale > int.MaxValue)
            throw new FormatException($"{text} isn't a duration: give one as 200ms or 2s.");
        return (int)Math.Round(value * scale);
    }

    /// <summary>A standby pipeline, as <c>meep raft status</c> lists it: where it runs, and how far behind its followers are.</summary>
    internal static string DescribeStandby(StandbyStatus standby)
    {
        var at = standby.Sequence is { } sequence ? string.Create(CultureInfo.InvariantCulture, $" at frame {sequence:N0} of term {standby.Epoch}") : "";
        if (standby.State != "active")
            return $"  {standby.Pipeline}: {standby.Note ?? standby.State}";
        var line = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"  {standby.Pipeline}: runs here{(standby.Term is { } term ? $" in term {term}" : "")}{at}"));
        if (standby.Followers.Count == 0)
            line.Append(", with no followers connected");
        foreach (var follower in standby.Followers)
            line.Append(CultureInfo.InvariantCulture, $"\n    {follower.Name}: {(follower.Behind is { } behind ? behind == 0 ? "up to date" : behind == 1 ? "1 frame behind" : $"{behind:N0} frames behind" : $"at frame {follower.Sequence:N0} of term {follower.Epoch}")}, acknowledged {follower.AckedMsAgo / 1000.0:0.#} s ago");
        return line.ToString();
    }

    /// <summary>A merged pipeline, as <c>meep raft status</c> lists it: the members it merges with, and when each was last heard from (Q601).</summary>
    internal static string DescribeMerging(MergeStatus merging)
    {
        var line = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"  {merging.Pipeline}: {(merging.Peers.Count == 0 ? merging.Note ?? "merging with nothing" : $"merged, {merging.Serving} {(merging.Serving == 1 ? "member pulls" : "members pull")} from here")}"));
        foreach (var peer in merging.Peers)
        {
            line.Append(CultureInfo.InvariantCulture, $"\n    {peer.Name}{(peer.Owner ? "" : " (witness, owns no keys)")}: ");
            line.Append(peer.Connected
                ? string.Create(CultureInfo.InvariantCulture, $"merging, heard {(peer.HeardMsAgo ?? 0) / 1000.0:0.#} s ago, {peer.Merged:N0} {(peer.Merged == 1 ? "entry" : "entries")} merged")
                : $"not merging{(peer.Problem is { } why ? $": {why}" : "")}");
        }
        return line.ToString();
    }

    /// <summary>The group, as <c>meep raft status</c> shows it.</summary>
    internal static string Describe(RaftStatus status)
    {
        var text = new StringBuilder();
        if (!status.InGroup)
        {
            text.Append(CultureInfo.InvariantCulture, $"This daemon ({status.Daemon}) isn't in a Raft group.");
            if (status.Problem is { } problem)
                text.Append(CultureInfo.InvariantCulture, $" {problem}");
            else
                text.Append(" Start one with: meep raft init");
            return text.ToString();
        }
        text.AppendLine(CultureInfo.InvariantCulture, $"Group {status.Group}: term {status.Term}, {(status.Leader is { } leader ? $"led by {leader}" : "no leader")}. This daemon is a {status.State}.");
        text.AppendLine(CultureInfo.InvariantCulture, $"Log: committed {status.Commit}, applied {status.Applied}, last {status.LastIndex}, snapshot {status.SnapshotIndex}. Heartbeat {status.HeartbeatMs} ms, election after {status.ElectionMs} ms.");
        if (status.SaveMs is { } save)
            text.AppendLine(CultureInfo.InvariantCulture, $"Saves: {status.Syncs:N0}, {save:0.###} ms each with the sync.");
        if (status.MovesAsked + status.MovesForOthers > 0)
            text.AppendLine(CultureInfo.InvariantCulture, $"State machines: asked the leader to make {status.MovesAsked:N0} moves, made {status.MovesForOthers:N0} for other members.");
        if (status.Problem is { } trouble)
            text.AppendLine(trouble);
        var rows = status.Members.Select(m => new[]
        {
            m.Id + (m.Self ? " (this)" : ""),
            m.Role + (m.Leader ? ", leader" : ""),
            m.Match?.ToString(CultureInfo.InvariantCulture) ?? "",
            m.OffsetMs is { } offset ? string.Create(CultureInfo.InvariantCulture, $"{offset:+0;-0;0} ms") : "",
            m.RoundTripMs is { } trip ? string.Create(CultureInfo.InvariantCulture, $"{trip:0.#} ms") : "",
            m.Address,
            m.Suspect ? "suspect" : m.Connected is false ? $"not connected{(m.Problem is { } why ? $": {why}" : "")}" : "",
        }).ToList();
        string[] head = ["Member", "Role", "Match", "Clock", "Trip", "Address", ""];
        var widths = Enumerable.Range(0, head.Length - 1).Select(i => rows.Select(r => r[i].Length).Append(head[i].Length).Max()).ToArray();
        void Row(string[] cells)
        {
            text.AppendLine(string.Join("  ", cells.Select((c, i) => i < widths.Length ? c.PadRight(widths[i]) : c)).TrimEnd());
        }
        text.AppendLine();
        Row(head);
        foreach (var row in rows)
            Row(row);
        if (status.Standby.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Standby pipelines:");
            foreach (var standby in status.Standby)
                text.AppendLine(DescribeStandby(standby));
        }
        if (status.Merging.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Merged pipelines:");
            foreach (var merging in status.Merging)
                text.AppendLine(DescribeMerging(merging));
        }
        return text.ToString().TrimEnd();
    }
}
