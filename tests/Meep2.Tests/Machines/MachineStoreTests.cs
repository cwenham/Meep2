using Meep2.Codec.Machines;
using Meep2.Codec.State;
using Meep2.Modules.Machines;
using Meep2.Runtime.Machines;
using Meep2.SDK.Machines;
using Meep2.Tests.Support;
using Action = Meep2.Modules.Machines.Action;

namespace Meep2.Tests.Machines;

/// <summary>Where machines are kept: the table's compare-and-set, the codec, the store on disk, and edits to a model.</summary>
public class MachineStoreTests
{
    private static readonly MachineKey Kitchen = new("RadioCD", "kitchen");

    private static MachineMove Move(long from, string to, string hash = "h1", MachineKey? key = null) =>
        new(key ?? Kitchen, from, "x", to, MachineRecord.NoneRemembered, hash, Guid.NewGuid(), new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc));

    [Test]
    public async Task A_move_commits_only_from_the_version_it_was_worked_out_from()
    {
        var table = new MachineTable();

        var first = table.Apply(Move(0, "radio:station2"));
        var stale = table.Apply(Move(0, "cd:track1"));
        var next = table.Apply(Move(1, "cd:track1"));

        await Assert.That(first.Outcome).IsEqualTo(MoveOutcome.Committed);
        await Assert.That(stale.Outcome).IsEqualTo(MoveOutcome.Moved);
        await Assert.That(stale.Now!.Value).IsEqualTo("radio:station2");
        await Assert.That(next.Outcome).IsEqualTo(MoveOutcome.Committed);
        await Assert.That(table.Read(Kitchen)!.Version).IsEqualTo(2);
    }

    [Test]
    public async Task A_move_under_a_model_other_than_the_one_declared_last_is_refused()
    {
        var table = new MachineTable();
        table.Declare("RadioCD", "h1", "a");
        table.Apply(Move(0, "radio:station2"));
        table.Declare("RadioCD", "h2", "b");

        var refused = table.Apply(Move(1, "cd:track1", hash: "h1"));
        var taken = table.Apply(Move(1, "cd:track1", hash: "h2"));

        await Assert.That(refused.Outcome).IsEqualTo(MoveOutcome.Refused);
        await Assert.That(refused.Why).Contains("changed by b");
        await Assert.That(taken.Outcome).IsEqualTo(MoveOutcome.Committed);
    }

    [Test]
    public async Task The_codec_saves_and_restores_a_table_and_applies_commands_alike()
    {
        var table = new MachineTable();
        table.Declare("RadioCD", "h1", "a");
        var remembered = new Dictionary<string, string> { ["radio"] = "station2" };
        MachineCodec.Apply(table, MachineCodec.Move(Move(0, "cd:track1") with { Remembered = remembered, Hash = "h1" }));
        MachineCodec.Apply(table, MachineCodec.Move(Move(0, "radio:station1", key: new MachineKey("RadioCD", "garage"))));
        MachineCodec.Apply(table, MachineCodec.Forget("RadioCD", "garage"));

        var copy = new MachineTable();
        MachineCodec.Restore(copy, MachineCodec.Save(table));

        var kitchen = copy.Read(Kitchen)!;
        await Assert.That(kitchen.Value).IsEqualTo("cd:track1");
        await Assert.That(kitchen.Remembered["radio"]).IsEqualTo("station2");
        await Assert.That(copy.Read(new MachineKey("RadioCD", "garage"))).IsNull();
        await Assert.That(copy.Declared("RadioCD")!.Hash).IsEqualTo("h1");
        await Assert.That(MachineCodec.Save(copy)).IsEquivalentTo(MachineCodec.Save(table), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Machines_on_disk_are_there_after_reopening_and_compaction()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "machines");
        using (var store = LocalMachines.Open(path, sync: false))
        {
            await store.DeclareAsync("RadioCD", "h1", "test", CancellationToken.None);
            for (var i = 0; i < 30_000; i++)
                await Assert.That((await store.MoveAsync(Move(i, i % 2 == 0 ? "cd:track1" : "radio:station1", key: new MachineKey("RadioCD", "kitchen")), CancellationToken.None)).Outcome).IsEqualTo(MoveOutcome.Committed);
            await store.MoveAsync(Move(0, "cd:track2", key: new MachineKey("RadioCD", "garage")), CancellationToken.None);
            await Assert.That(store.Generation).IsGreaterThan(1);
        }

        using var reopened = LocalMachines.Open(path, sync: false);
        await Assert.That(reopened.Read(Kitchen)!.Version).IsEqualTo(30_000);
        await Assert.That(reopened.Read(Kitchen)!.Value).IsEqualTo("radio:station1");
        await Assert.That(reopened.Read(new MachineKey("RadioCD", "garage"))!.Value).IsEqualTo("cd:track2");
        await Assert.That(reopened.Declared("RadioCD")!.Hash).IsEqualTo("h1");
        await Assert.That(Directory.GetFiles(path, "*.snapshot").Length).IsEqualTo(1);
    }

    [Test]
    public async Task A_second_process_cant_open_the_same_machines()
    {
        using var folder = new TemporaryFolder();
        using var store = LocalMachines.Open(folder.Path, sync: false);

        await Assert.That(() => LocalMachines.Open(folder.Path, sync: false)).Throws<StateFolderLockedException>();
    }

    [Test]
    public async Task A_log_damaged_in_the_middle_keeps_what_came_before_and_is_set_aside()
    {
        using var folder = new TemporaryFolder();
        using (var store = LocalMachines.Open(folder.Path, sync: false))
        {
            for (var i = 0; i < 3; i++)
                await store.MoveAsync(Move(i, $"s{i}"), CancellationToken.None);
        }
        var log = Directory.GetFiles(folder.Path, "*.log").Single();
        var bytes = File.ReadAllBytes(log);
        // The magic, then three blocks: spoil the second's payload.
        var blocks = StateFile.Read(log, Meep2.Codec.CodecLimits.Default).Read;
        bytes[(int)blocks[1].Position + 12] ^= 0xFF;
        File.WriteAllBytes(log, bytes);

        using var reopened = LocalMachines.Open(folder.Path, sync: false);
        await Assert.That(reopened.Damage).IsNotNull();
        await Assert.That(reopened.Read(Kitchen)!.Value).IsEqualTo("s0");
        await Assert.That(File.Exists(log + ".damaged")).IsTrue();
        await Assert.That((await reopened.MoveAsync(Move(1, "s1"), CancellationToken.None)).Outcome).IsEqualTo(MoveOutcome.Committed);
    }

    [Test]
    public async Task A_machine_in_a_state_an_edit_removed_moves_to_the_nearest_that_remains_and_says_so()
    {
        var store = new MemoryMachines();
        var before = await TestRun.Start(ChangeTests.RadioCD + """

            Say "next,mode,mode"
                Change RadioCD name=msg.Device
            """, machines: store);
        await Assert.That(before.Diagnostics).IsEmpty();
        await Assert.That(store.Read(Kitchen)!.Value).IsEqualTo("radio:station2");
        await Assert.That(store.Read(Kitchen)!.Remembered["radio"]).IsEqualTo("station2");

        // station2 is gone, and station3 is new.
        var after = await TestRun.Start("""
            machine RadioCD
                start radio
                radio
                    start station1
                    remember
                    on "mode" -> cd
                    station1
                        entry Tune frequency=88.1
                        on "next" -> station3
                    station3
                        entry Tune frequency=101.1
                        on "next" -> station1
                cd
                    on "mode" -> radio

            Say "next"
                Change RadioCD name=msg.Device
                    Sink
            """, machines: store);

        await Assert.That(after.Diagnostics).IsEmpty();
        var output = after.At("Sink").Select(m => m switch
        {
            ModelChanged changed => $"ModelChanged {changed.From} -> {changed.To}",
            Action action => $"{action.Kind} {action.Name} {action.State} {action.Fields["frequency"]}",
            State state => $"State {state.Value}",
            _ => m.GetType().Name,
        }).ToList();
        // No exits: the states it was in are gone. Then "next" from station1 moves on to station3.
        await Assert.That(output).IsEquivalentTo([
            "ModelChanged radio:station2 -> radio:station1",
            "entry Tune radio:station1 88.1",
            "State radio:station1",
            "entry Tune radio:station3 101.1",
            "State radio:station3",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(store.Read(Kitchen)!.Remembered.GetValueOrDefault("radio")).IsNotEqualTo("station2");
    }

    [Test]
    public async Task The_last_pipeline_to_start_with_a_model_decides_which_model_its_name_means()
    {
        var store = new MemoryMachines();
        var first = await TestRun.Start("""
            machine Lamp
                off
                    on "press" -> on
                on
                    on "press" -> off

            Say "press"
                Change Lamp name=msg.Device
            """, machines: store);
        var newer = await TestRun.Start("""
            machine Lamp
                off
                    on "press" -> on
                on
                    on "press" -> off
                    on "dim" -> dim
                dim
                    on "press" -> off

            Say "press"
                Change Lamp name=msg.Device
                    Sink
            """, machines: store);
        await Assert.That(first.Diagnostics).IsEmpty();
        await Assert.That(newer.Diagnostics).IsEmpty();
        await Assert.That(string.Join("; ", newer.At("Sink").Select(m => m.ToText()))).IsEqualTo("off");
        await Assert.That(store.Read(new MachineKey("Lamp", "kitchen"))!.Value).IsEqualTo("off");
        var older = await TestRun.Start("""
            machine Lamp
                off
                    on "press" -> on
                on
                    on "press" -> off

            Say "press"
                Change Lamp name=msg.Device
                    Sink
            """, machines: store);

        // The older pipeline, started afresh, says its model is the one in use again: the last to say wins (Q550).
        await Assert.That(older.At("Sink").OfType<State>().Single().Value).IsEqualTo("on");
        await Assert.That(store.Declared("Lamp")!.By).IsEqualTo("test");
    }

    [Test]
    public async Task A_request_to_the_leader_and_its_answer_read_back_as_written()
    {
        var before = new MachineRecord("radio:station1", new Dictionary<string, string> { ["radio"] = "station2" }, "h1", 4, new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc), Guid.NewGuid());
        var after = before with { Value = "cd:track1", Version = 5, Transition = Guid.NewGuid() };
        var outcome = MachineOutcome.Moved(before, "cd", after) with { Rehomed = MachineOutcome.Moved(null, "radio", before) };

        var ask = (MachineAsk)MachineCodec.ReadAskOrAnswer(MachineCodec.Ask(new MachineAsk(7, "RadioCD", "h1", "kitchen", new byte[] { 1, 2, 3 })));
        var answer = (MachineAnswer)MachineCodec.ReadAskOrAnswer(MachineCodec.Answer(new MachineAnswer(7, MachineAnswerStatus.Done, outcome)));
        var refused = (MachineAnswer)MachineCodec.ReadAskOrAnswer(MachineCodec.Answer(new MachineAnswer(8, MachineAnswerStatus.UnknownModel, null, "no RadioCD here")));

        await Assert.That(ask with { Message = default }).IsEqualTo(new MachineAsk(7, "RadioCD", "h1", "kitchen", default));
        await Assert.That(ask.Message.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(answer.Id).IsEqualTo(7);
        await Assert.That(answer.Outcome!.Kind).IsEqualTo(MachineOutcomeKind.Moved);
        await Assert.That(answer.Outcome.Target).IsEqualTo("cd");
        await Assert.That(answer.Outcome.After!.Value).IsEqualTo("cd:track1");
        await Assert.That(answer.Outcome.After.Transition).IsEqualTo(after.Transition);
        await Assert.That(answer.Outcome.Before!.Remembered["radio"]).IsEqualTo("station2");
        await Assert.That(answer.Outcome.Before.Changed).IsEqualTo(before.Changed);
        await Assert.That(answer.Outcome.Rehomed!.Before).IsNull();
        await Assert.That(answer.Outcome.Rehomed.Target).IsEqualTo("radio");
        await Assert.That(refused.Status).IsEqualTo(MachineAnswerStatus.UnknownModel);
        await Assert.That(refused.Why).IsEqualTo("no RadioCD here");
        await Assert.That(() => MachineCodec.ReadAskOrAnswer(new byte[] { 0x80 })).Throws<FormatException>();
    }

    [Test]
    public async Task Forgetting_through_a_log_says_how_many_it_forgot()
    {
        var table = new MachineTable();
        table.Apply(Move(0, "radio:station2"));
        table.Apply(Move(0, "radio:station2", key: new MachineKey("RadioCD", "garage")));
        table.Apply(Move(0, "on", key: new MachineKey("Lamp", "hall")));

        var one = MachineCodec.ReadForgotten(MachineCodec.Execute(table, MachineCodec.Forget("RadioCD", "kitchen")));
        var rest = MachineCodec.ReadForgotten(MachineCodec.Execute(table, MachineCodec.Forget("RadioCD", null)));
        var moved = MachineCodec.ReadResult(MachineCodec.Execute(table, MachineCodec.Move(Move(1, "off", key: new MachineKey("Lamp", "hall")))));

        await Assert.That(one).IsEqualTo(1);
        await Assert.That(rest).IsEqualTo(1);
        await Assert.That(moved!.Value.Outcome).IsEqualTo(MoveOutcome.Committed);
        await Assert.That(table.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Meep_machines_lists_and_forgets_this_folders_machines_with_no_daemon_running()
    {
        using var home = DaemonLab.ShortFolder();
        using (var machines = LocalMachines.Open(LocalMachines.For(home.Path)))
        {
            await machines.DeclareAsync("RadioCD", "h1", "radio on strawberry", CancellationToken.None);
            await machines.MoveAsync(Move(0, "radio:station2", hash: "h1"), CancellationToken.None);
            await machines.MoveAsync(Move(0, "cd:track1", hash: "h1", key: new MachineKey("RadioCD", "garage")), CancellationToken.None);
        }
        var plugins = new Meep2.Plugins.PluginOptions { Home = home.Path };
        var output = new SharedText();
        var error = new SharedText();

        var listed = await Meep2.Cli.MachinesCommands.RunAsync([], plugins, output, error, CancellationToken.None);
        var forgot = await Meep2.Cli.MachinesCommands.RunAsync(["forget", "RadioCD", "kitchen"], plugins, output, error, CancellationToken.None);
        var json = new SharedText();
        await Meep2.Cli.MachinesCommands.RunAsync(["--json", "--model", "RadioCD"], plugins, json, error, CancellationToken.None);
        var wrong = await Meep2.Cli.MachinesCommands.RunAsync(["forget"], plugins, output, error, CancellationToken.None);

        await Assert.That(listed).IsEqualTo(0).Because(error.ToString());
        await Assert.That(forgot).IsEqualTo(0);
        await Assert.That(wrong).IsEqualTo(2);
        await Assert.That(output.ToString()).Contains("Machines in this daemon: 2");
        await Assert.That(output.ToString()).Contains("RadioCD: 2 machines, loaded by radio on strawberry");
        await Assert.That(output.ToString()).Contains("kitchen  radio:station2");
        await Assert.That(output.ToString()).Contains("Forgot RadioCD kitchen, in this daemon.");
        var list = System.Text.Json.JsonSerializer.Deserialize(json.ToString(), Meep2.Daemon.DaemonJson.Default.MachineList)!;
        await Assert.That(list.Machines.Select(m => m.Name)).IsEquivalentTo(["garage"]);
    }
}
