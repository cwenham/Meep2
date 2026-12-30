using System.Security.Cryptography.X509Certificates;
using Meep2.Daemon;
using Meep2.Daemon.Raft;
using Meep2.Raft;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests.Raft;

/// <summary>
/// Three daemons in this process, each with a listen address and a peer identity, trusting each other's authorities,
/// made into a Raft group over meep://, as on the Pis (raft.md, "How it's tested").
/// </summary>
[NotInParallel(nameof(RaftDaemonTests))]
public sealed class RaftDaemonTests
{
    private static readonly TimeSpan s_within = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Three_daemons_make_a_group_that_carries_on_when_its_leader_stops()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync();
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);

        var made = await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Assert.That(made.InGroup).IsTrue();
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());

        var addB = await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await Assert.That(string.Join("\n", addB.Steps)).Contains("is a voter").Because(group.Logs());
        var addC = await a.Client.RaftAddAsync(new RaftAddRequest($"meep://127.0.0.1:{group.Ports[2]}", Witness: true), group.Token);
        await Assert.That(string.Join("\n", addC.Steps)).Contains("is a witness").Because(group.Logs());

        var first = await b.Client.RaftNoteAsync("written on b, a follower", group.Token);
        var notes = await c.Client.RaftNotesAsync(group.Token);
        await Assert.That(notes.Notes.Select(n => n.Text)).Contains("written on b, a follower");
        await Assert.That(notes.Index).IsGreaterThanOrEqualTo(first.Index);

        // Every member sees the others' clocks once frames have gone both ways.
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Members.Count(m => !m.Self && m.RoundTripMs is not null) == 2, group.Logs);
        var status = await a.Client.RaftStatusAsync(group.Token);
        await Assert.That(status.Members.Select(m => m.Role)).IsEquivalentTo(["voter", "voter", "witness"]);
        await Assert.That(status.Members.Where(m => !m.Self).All(m => Math.Abs(m.OffsetMs!.Value) < 1000)).IsTrue().Because("all three share this machine's clock");

        // The leader stops: b, the only other voter, leads, with the witness's vote; or the witness leads just long
        // enough to hand over.
        await a.Daemon.StopAsync();
        await Until(async () => (await b.Client.RaftStatusAsync(group.Token)).Leader == b.Daemon.Id, group.Logs);
        var second = await c.Client.RaftNoteAsync("written after a stopped", group.Token);
        var after = await b.Client.RaftNotesAsync(group.Token);
        await Assert.That(after.Notes.Select(n => n.Text)).IsEquivalentTo(["written on b, a follower", "written after a stopped"]);
        await Assert.That(second.Index).IsGreaterThan(first.Index);
    }

    [Test]
    public async Task A_daemon_that_refuses_invitations_isnt_added()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2, refuse: 1);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // It waits for b to catch up, which it never does.
        }
        await Until(() => Task.FromResult(b.Log.ToString().Contains("refused an invitation", StringComparison.Ordinal)), group.Logs);
        await Assert.That((await b.Client.RaftStatusAsync(group.Token)).InGroup).IsFalse();
    }

    [Test]
    public async Task A_member_leaves_and_the_group_goes_on_without_it()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await Assert.That(b.Log.ToString()).DoesNotContain("was removed").Because("applying the configurations from before it joined isn't a removal");

        var left = await b.Client.RaftLeaveAsync(force: false, group.Token);
        await Assert.That(string.Join("\n", left.Steps)).Contains("removed this daemon");
        await Assert.That((await b.Client.RaftStatusAsync(group.Token)).InGroup).IsFalse();
        await Assert.That(Directory.Exists(b.Options.RaftFolder)).IsFalse();
        var status = await a.Client.RaftStatusAsync(group.Token);
        await Assert.That(status.Members.Select(m => m.Id)).IsEquivalentTo([a.Daemon.Id]);
        await a.Client.RaftNoteAsync("alone again", group.Token);
    }

    [Test]
    public async Task The_leader_hands_leadership_to_another_voter()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);

        var refused = await Assert.ThrowsAsync<DaemonException>(() => b.Client.RaftLeadAsync(b.Daemon.Id, group.Token));
        await Assert.That(refused!.Message).Contains("Only the leader can hand leadership on");

        var led = await a.Client.RaftLeadAsync(b.Daemon.Id[..8], group.Token);
        await Assert.That(string.Join("\n", led.Steps)).Contains($"{b.Daemon.Id} leads, after").Because(group.Logs());
        await Assert.That((await b.Client.RaftStatusAsync(group.Token)).Leader).IsEqualTo(b.Daemon.Id);
        var already = await b.Client.RaftLeadAsync(b.Daemon.Id, group.Token);
        await Assert.That(string.Join("\n", already.Steps)).Contains("leads already");
        await a.Client.RaftNoteAsync("written under b", group.Token);

        // The new leader takes the old one out, which hears so.
        await b.Client.RaftRemoveAsync(a.Daemon.Id, group.Token);
        await Until(() => Task.FromResult(a.Log.ToString().Contains("this daemon was removed", StringComparison.Ordinal)), group.Logs);
    }

    [Test]
    public async Task A_new_leader_knows_it_leads_before_its_first_entry_is_saved()
    {
        // A slow disk under b: it leads, as its status says, while its first entry as leader is still being saved.
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);

        using var held = new HeldSave(b, ready => ready.Soft is { Role: RaftRole.Leader });
        await a.Client.RaftLeadAsync(b.Daemon.Id, group.Token);
        await Wait.For(held.Reached);
        await Assert.That((await b.Client.RaftStatusAsync(group.Token)).Leader).IsEqualTo(b.Daemon.Id);

        var already = await b.Client.RaftLeadAsync(b.Daemon.Id, group.Token);

        await Assert.That(string.Join("\n", already.Steps)).Contains("leads already");
        await Assert.That(held.IsHeld).IsTrue().Because("the save hadn't finished when it answered");
    }

    [Test]
    public async Task Handing_over_ends_only_once_standby_knows_this_daemon_no_longer_leads()
    {
        // With b's and c's votes, b leads while a is still saving its own. If the handover ended there, standby on a
        // would be let go while it still took a for the leader, and start its pipelines again beside b's.
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync();
        var (a, b, c) = (group.Labs[0], group.Labs[1], group.Labs[2]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 1000), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[2]}", Witness: false), group.Token);
        // b asks c for its vote, so they need to have connected: what's sent before then is dropped.
        await Until(async () => await Connected(b) && await Connected(c), group.Logs);

        RaftLeadership? after = null;
        var letGo = a.Daemon.Raft.AfterHandOver;
        a.Daemon.Raft.AfterHandOver = () =>
        {
            after = a.Daemon.Raft.Leadership;
            letGo?.Invoke();
        };
        using var held = new HeldSave(a, ready => ready.HardState?.Vote == b.Daemon.Id);
        var handing = a.Client.RaftLeadAsync(b.Daemon.Id, group.Token);
        await Wait.For(held.Reached);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == b.Daemon.Id, group.Logs);
        await Assert.That(a.Daemon.Raft.Leadership.Leader).IsEqualTo(a.Daemon.Id).Because("standby hears once it's saved");
        await Task.Delay(100); // several times as long as the handover waits between looks
        held.Dispose();
        var led = await handing;

        await Assert.That(string.Join("\n", led.Steps)).Contains($"{b.Daemon.Id} leads, after").Because(group.Logs());
        await Assert.That(after?.Leader).IsEqualTo(b.Daemon.Id);
        await Assert.That(after!.LeadsHere).IsFalse();
    }

    [Test]
    public async Task A_member_is_added_while_the_leader_is_written_to_without_a_pause()
    {
        // The leader connects to a new member, and says it's one, though there's always another entry to save.
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 1000), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());

        await using var writes = new SteadyWrites(a);
        await Until(() => Task.FromResult(writes.Saves >= 5), () => $"{writes.Saves} saves so far");
        var adding = a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);

        await Until(() => Task.FromResult(a.Daemon.Raft.Leadership.Find(b.Daemon.Id) is { Role: MemberRole.Voter }), () => $"b isn't a voter to a after {writes.Saves} saves\n{group.Logs()}");
        await Assert.That(string.Join("\n", (await adding).Steps)).Contains("is a voter").Because(group.Logs());
    }

    [Test]
    public async Task Leadership_names_a_new_leader_that_is_written_to_without_a_pause()
    {
        // Standby starts its pipelines on the new leader, and stops them on the old one, by Leadership.
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 1000), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await Until(() => Task.FromResult(a.Daemon.Raft.Leadership.LeadsHere), group.Logs);

        await using var before = new SteadyWrites(a);
        await using var writes = new SteadyWrites(b);
        await Until(() => Task.FromResult(before.Saves >= 5), () => $"{before.Saves} saves so far");
        await a.Client.RaftLeadAsync(b.Daemon.Id, group.Token);

        await Assert.That(a.Daemon.Raft.Leadership.LeadsHere).IsFalse();
        await Until(() => Task.FromResult(b.Daemon.Raft.Leadership.LeadsHere), () => $"b doesn't lead by its Leadership after {writes.Saves} saves\n{group.Logs()}");
    }

    [Test]
    public async Task The_log_is_compacted_while_it_is_written_to_without_a_pause_and_keeps_only_what_was_saved()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 1);
        var a = group.Labs[0];
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 1000), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());

        // As a save starts, the folder is what a crash would leave. The entries about to be saved were in the node when
        // the log was compacted, and are left for this save, which has the term they're of.
        using var files = new TemporaryFolder();
        var crashed = new TaskCompletionSource<(long Snapshot, long Last, long Saving)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new SteadyWrites(a, notes: 16, bytes: 4000, beforeSave: ready =>
        {
            if (crashed.Task.IsCompleted || ready.Entries.Count == 0 || !File.Exists(Path.Combine(a.Options.RaftFolder, "00000002.snapshot")))
                return;
            foreach (var file in Directory.EnumerateFiles(a.Options.RaftFolder, "00000002.*"))
                File.Copy(file, Path.Combine(files.Path, Path.GetFileName(file)));
            using var disk = RaftDisk.Open(files.Path, sync: false);
            var snapshot = disk.Start.Snapshot.Meta.Index;
            crashed.TrySetResult((snapshot, disk.Start.Entries is [.., { } last] ? last.Index : snapshot, ready.Entries[0].Index));
        });
        await using (writes)
        {
            await Until(() => Task.FromResult(crashed.Task.IsCompleted), () => $"{writes.Saves} saves\n{group.Logs()}");
        }
        var (compacted, last, saving) = await crashed.Task;
        await Assert.That(compacted).IsGreaterThan(0);
        await Assert.That(last).IsEqualTo(saving - 1).Because("what's saved is all there, and nothing that isn't");

        // Nothing is lost by it: the folder gives back every note the daemon has.
        await a.Client.RaftNoteAsync("the last", group.Token);
        var kept = (await a.Client.RaftNotesAsync(group.Token)).Notes.Select(n => (n.Index, n.Text)).ToList();
        await a.Daemon.StopAsync();
        using var after = RaftDisk.Open(a.Options.RaftFolder, sync: false);
        var notes = new RaftNotesTopic();
        var state = new ReplicatedState([notes]);
        state.Restore(after.Start.Snapshot);
        foreach (var entry in after.Start.Entries)
            state.Apply(entry);
        await Assert.That(notes.Notes.Select(n => (n.Index, n.Text)).SequenceEqual(kept)).IsTrue();
    }

    [Test]
    public async Task Change_on_two_members_moves_one_machine_by_compare_and_set_and_Check_sees_it_on_both()
    {
        // change-check.md, Q539: both daemons flip the same machine at once; every flip must take exactly once, so after
        // 40 from each it has moved 80 times and is back where it started, as each member's Check says. The follower's
        // flips keep losing to the leader's, so it hands them to the leader (Q558).
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);

        const string light = """
            machine Light
                dark
                    on msg.Payload == "flip" -> lit
                lit
                    on msg.Payload == "flip" -> dark

            """;
        foreach (var lab in new[] { a, b })
        {
            await lab.Daemon.StartPipelineAsync(lab.Write("flip.meep", light + """
                Interval 2ms count=40 payload="flip"
                    Change Light name="hall"
                        WriteLine "flipped {msg.Value}"
                """));
        }
        await Until(() => Task.FromResult(Flips(a) + Flips(b) == 80), group.Logs);
        await Assert.That(a.Log.ToString() + b.Log.ToString()).DoesNotContain("error from");

        foreach (var lab in new[] { a, b })
        {
            await lab.Daemon.StartPipelineAsync(lab.Write("check.meep", light + """
                Interval 50ms
                    Check Light name="hall"
                        WriteLine "checked {msg.Value} after {msg.Moves}"
                """));
        }
        await Until(() => Task.FromResult(a.Output.ToString().Contains("checked dark after 80") && b.Output.ToString().Contains("checked dark after 80")),
            () => $"{group.Logs()}\na: {a.Output}\nb: {b.Output}");
        await Assert.That(a.Daemon.Machines.Describe).StartsWith("group ");
    }

    [Test]
    public async Task A_follower_hands_a_move_to_the_leader_and_Check_and_meep_machines_see_it_on_both()
    {
        // Q558: a follower's move is worked out by the leader, which runs the same model; Q560: a Check with
        // consistency=leader on the follower sees it; Q561: meep machines lists and forgets the group's machines.
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var group = await Trio.StartAsync(count: 2);
        var (a, b) = (group.Labs[0], group.Labs[1]);
        await a.Client.RaftInitAsync(new RaftInitRequest($"meep://127.0.0.1:{group.Ports[0]}", 100, 600), group.Token);
        await Until(async () => (await a.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, () => a.Log.ToString());
        await a.Client.RaftAddAsync(new RaftAddRequest($"127.0.0.1:{group.Ports[1]}", Witness: false), group.Token);
        await Until(async () => (await b.Client.RaftStatusAsync(group.Token)).Leader == a.Daemon.Id, group.Logs);

        const string light = """
            machine Light
                dark
                    on msg.Payload == "flip" -> lit
                    exit Off
                lit
                    on msg.Payload == "flip" -> dark
                    entry On level=7

            """;
        foreach (var lab in new[] { a, b })
        {
            await lab.Daemon.StartPipelineAsync(lab.Write("flip.meep", light + """
                Interval 10ms count=1 payload="flip"
                    Change Light name="hall"
                        WriteLine "flipped {msg.Value}"
                """));
        }
        await Until(() => Task.FromResult(Flips(a) + Flips(b) == 2), group.Logs);

        var model = b.Daemon.Machines.Learned("Light")!;
        var key = new Meep2.SDK.Machines.MachineKey("Light", "hall");
        var message = new Meep2.Modules.Tick(3) { Payload = "flip" };
        var outcome = await b.Daemon.Machines.AskLeaderAsync(model, key, message, group.Token);

        await Assert.That(outcome).IsNotNull().Because(group.Logs());
        await Assert.That(outcome!.Kind).IsEqualTo(Meep2.SDK.Machines.MachineOutcomeKind.Moved);
        await Assert.That(outcome.After!.Version).IsEqualTo(3);
        await Assert.That((await a.Client.RaftStatusAsync(group.Token)).MovesForOthers).IsEqualTo(1);
        await Assert.That((await b.Client.RaftStatusAsync(group.Token)).MovesAsked).IsEqualTo(1);
        var emitted = Meep2.Modules.Machines.MachineMover.Messages(model, key, outcome, message);
        await Assert.That(((Meep2.Modules.Machines.State)emitted[^1]).Value).IsEqualTo("lit");
        var on = emitted.OfType<Meep2.Modules.Machines.Action>().ToList();
        await Assert.That(on.Select(x => $"{x.Kind} {x.Name}")).IsEquivalentTo(["exit Off", "entry On"]);
        await Assert.That(Convert.ToString(on[1].Fields["level"], System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo("7");

        // A model the leader doesn't run is left to the follower.
        var other = new Meep2.SDK.Machines.MachineState("Other");
        other.Add(new Meep2.SDK.Machines.MachineState("idle"));
        var unknown = new Meep2.SDK.Machines.MachineModel("Other", "not-run-anywhere", other);
        await Assert.That(await b.Daemon.Machines.AskLeaderAsync(unknown, new("Other", "x"), message, group.Token)).IsNull();

        await b.Daemon.StartPipelineAsync(b.Write("check.meep", light + """
            Interval 50ms count=1
                Check Light name="hall" consistency=leader
                    WriteLine "checked {msg.Value} after {msg.Moves}"
            """));
        await Until(() => Task.FromResult(b.Output.ToString().Contains("checked lit after 3")), () => $"{group.Logs()}\nb: {b.Output}");

        var listed = await b.Client.MachinesAsync(cancellationToken: group.Token);
        await Assert.That(listed.Store).StartsWith("group ");
        await Assert.That(listed.Machines.Single().Value).IsEqualTo("lit");
        await Assert.That(listed.Models.Single().Name).IsEqualTo("Light");
        await Assert.That(listed.Models.Single().By).EndsWith(" on 127.0.0.1");
        var forgotten = await b.Client.ForgetMachinesAsync("Light", "hall", group.Token);
        await Assert.That(forgotten.Forgotten).IsEqualTo(1);
        await Until(async () => (await a.Client.MachinesAsync("Light", cancellationToken: group.Token)).Machines.Count == 0, group.Logs);
    }

    private static async Task<bool> Connected(DaemonLab lab) =>
        (await lab.Client.RaftStatusAsync()).Members is { Count: > 1 } members && members.All(m => m.Self || m.Connected == true);

    private static int Flips(DaemonLab lab) => lab.Output.ToString().Split('\n').Count(line => line.StartsWith("flipped ", StringComparison.Ordinal));

    internal static async Task Until(Func<Task<bool>> condition, Func<string> because)
    {
        var deadline = DateTime.UtcNow + s_within;
        while (true)
        {
            try
            {
                if (await condition())
                    return;
            }
            catch (DaemonException)
            {
                // Not yet.
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The condition never came true.\n{because()}");
            await Task.Delay(50);
        }
    }

    // Holds up the first save of a daemon's Raft that matches, as a slow disk would, until it's disposed.
    private sealed class HeldSave : IDisposable
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taken;

        public HeldSave(DaemonLab lab, Func<Ready, bool> which) => lab.Daemon.Raft.Saving = ready =>
        {
            if (!which(ready) || Interlocked.Exchange(ref _taken, 1) == 1)
                return;
            _reached.TrySetResult();
            _release.Task.Wait();
        };

        /// <summary>Completes when the save is held.</summary>
        public Task Reached => _reached.Task;

        public bool IsHeld => _reached.Task.IsCompleted && !_release.Task.IsCompleted;

        public void Dispose() => _release.TrySetResult();
    }

    // Writes notes to a daemon while it leads, without a pause: each save of its entries ends only once the node has
    // more to save, as with many writers and a slow disk.
    private sealed class SteadyWrites : IAsyncDisposable
    {
        private readonly RaftHost _raft;
        private readonly int _notes;
        private readonly int _bytes;
        private readonly Action<Ready>? _beforeSave;
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Collections.Concurrent.ConcurrentBag<Task> _writing = [];
        private int _saves;

        /// <param name="lab">The daemon.</param>
        /// <param name="notes">How many notes to write during each save.</param>
        /// <param name="bytes">How long each is.</param>
        /// <param name="beforeSave">Run as each save starts, before more is written.</param>
        public SteadyWrites(DaemonLab lab, int notes = 1, int bytes = 10, Action<Ready>? beforeSave = null)
        {
            (_raft, _notes, _bytes, _beforeSave) = (lab.Daemon.Raft, notes, bytes, beforeSave);
            _raft.Saving = Saving;
            // The first note, whose save brings the next. A daemon that doesn't lead yet starts with its no-op.
            if (Status().State == "leader")
                _writing.Add(WriteAsync());
        }

        /// <summary>How many saves have ended with more to save.</summary>
        public int Saves => Volatile.Read(ref _saves);

        private void Saving(Ready ready)
        {
            if (_stop.IsCancellationRequested || ready.Entries is not [.., { } last])
                return;
            _beforeSave?.Invoke(ready);
            try
            {
                if (Status().State != "leader")
                    return;
                for (var i = 0; i < _notes; i++)
                    _writing.Add(WriteAsync());
                // Not for ever: a leader handing over refuses what's written.
                var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(250);
                while (DateTime.UtcNow < until)
                {
                    if (Status().LastIndex > last.Index)
                    {
                        Interlocked.Increment(ref _saves);
                        return;
                    }
                    Thread.Sleep(1);
                }
            }
            catch (OperationCanceledException)
            {
                // The writing is over.
            }
        }

        private RaftStatus Status() => _raft.StatusAsync().WaitAsync(_stop.Token).GetAwaiter().GetResult();

        private async Task WriteAsync()
        {
            // Random, so it isn't compressed to nothing on disk.
            var text = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(_bytes / 2));
            try
            {
                await _raft.NoteAsync(text, CancellationToken.None);
            }
            catch (DaemonException)
            {
                // It lost the lead before the note was applied.
            }
        }

        /// <summary>Stops writing, and waits for what was written to be applied.</summary>
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            // One by one, as a save under way may still add some.
            while (_writing.TryTake(out var note))
                await note;
        }
    }

    // Daemons on ports of their own, each trusting the others' authorities, with peer identities.
    internal sealed class Trio : IAsyncDisposable
    {
        private readonly TestPki _pki = new("CN=Raft daemons");
        private readonly TemporaryFolder _files = new();

        public List<DaemonLab> Labs { get; } = [];

        public List<int> Ports { get; } = [];

        private readonly CancellationTokenSource _within = new(TimeSpan.FromSeconds(90));

        /// <summary>Cancelled after 90 seconds, so a test that hangs ends with the daemons' logs.</summary>
        public CancellationToken Token => _within.Token;

        public static async Task<Trio> StartAsync(int count = 3, int? refuse = null)
        {
            var trio = new Trio();
            for (var i = 0; i < count; i++)
            {
                var port = TestServer.FreePort();
                var pem = trio._pki.IssueToFile(Path.Combine(trio._files.Path, $"server{i}.pem"), "CN=localhost", i + 1, server: true);
                trio.Ports.Add(port);
                trio.Labs.Add(DaemonLab.Create(options => options with { Remote = new RemoteAccess($"https://127.0.0.1:{port}", pem), RaftJoin = refuse != i }));
            }
            foreach (var (lab, i) in trio.Labs.Select((lab, i) => (lab, i)))
            {
                await Cli(lab, "trust", "init", "--name", $"daemon{i}");
                await Cli(lab, "trust", "peer");
            }
            foreach (var (lab, i) in trio.Labs.Select((lab, i) => (lab, i)))
            {
                foreach (var (other, j) in trio.Labs.Select((other, j) => (other, j)))
                {
                    if (i != j)
                        await Cli(lab, "trust", "add-authority", $"daemon{j}", TrustFolder.In(other.Home).AuthorityPublicKey);
                }
            }
            foreach (var lab in trio.Labs)
                await lab.Daemon.StartAsync();
            return trio;
        }

        public string Logs() => string.Join("\n", Labs.Select((lab, i) => $"── daemon{i} ({lab.Daemon.Id}) ──\n{lab.Log}"));

        public async ValueTask DisposeAsync()
        {
            if (Environment.GetEnvironmentVariable("RAFT_LOGS") is { Length: > 0 } logs)
                File.WriteAllText(logs, Logs());
            _within.Dispose();
            foreach (var lab in Labs)
                await lab.DisposeAsync();
            _pki.Dispose();
            _files.Dispose();
        }
    }

    private static async Task Cli(DaemonLab lab, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Meep2.Cli.MeepCommand.RunAsync(args, output, error, lab.Options.Plugins, CancellationToken.None);
        if (code != 0)
            throw new InvalidOperationException($"meep {string.Join(" ", args)} failed ({code}): {error}{output}");
    }
}
