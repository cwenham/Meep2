using Meep2.Codec;
using Meep2.Codec.Machines;
using Meep2.Codec.State;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.Modules.Machines;
using Meep2.Runtime;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.State;
using Meep2.Tests.Support;
using static Meep2.SDK.Messages.Sensitivity;

namespace Meep2.Tests;

/// <summary>
/// How sensitive what modules remember is, kept with their state through restarts (sensitivity.md, Q951), and what of it,
/// and of state machines, may go to a group's other daemons (Q854).
/// </summary>
public sealed class CopiedStateTests : IDisposable
{
    private readonly TemporaryFolder _temp = new();
    private readonly FakeTime _time = new();

    private string Folder => Path.Combine(_temp.Path, "p");

    private StateSettings Settings => new() { Folder = Folder, Sync = false, Flush = TimeSpan.FromDays(1), ClockSynchronised = () => true };

    public void Dispose() => _temp.Dispose();

    // ---- As a pipeline loads ----

    [Test]
    [Arguments("standby", "compromising", "Batch 2", "write @clear=compromising on its line. If not, write @state=local")]
    [Arguments("merge", "classified", "Expect by msg.Text every=1h", "Expect's state can't be copied to the group's other daemons, as merge = on would, since what reaches it is classified, from Prose on line 3.")]
    [Arguments("standby", "compromising", "Batch 2 @clear=delicate", "can't be copied")]
    public async Task State_a_line_doesnt_clear_for_the_other_daemons_is_an_error(string setting, string level, string line, string expected)
    {
        var run = await Load($"defaults\n    {setting} = on\nProse \"x\" @sensitivity={level}\n    {line}\n        Sink");

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(run.Diagnostics).Contains(expected);
        await Assert.That(run.Result.Diagnostics.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("standby = on", "compromising", "Batch 2 @clear=compromising")]
    [Arguments("merge = on", "classified", "Expect by msg.Text every=1h @clear=classified")]
    [Arguments("standby = on", "compromising", "Batch 2 @state=local")]
    [Arguments("standby = on", "compromising", "Batch 2 @state=none")]
    [Arguments("standby = on", "delicate", "Batch 2")]
    [Arguments("standby = on", "compromising", "Where true")] // which remembers nothing
    [Arguments("standby = off", "compromising", "Batch 2")]
    public async Task State_that_may_go_to_the_other_daemons_or_stays_here_loads(string setting, string level, string line)
    {
        var run = await Load($"defaults\n    {setting}\nProse \"x\" @sensitivity={level}\n    {line}\n        Sink");

        await Assert.That(run.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task State_that_only_might_be_sensitive_is_a_warning_and_clear_says_nothing_where_nothing_is_copied()
    {
        var might = await Load("defaults\n    standby = on\nProse \"x\"\n    Mark compromising where msg.Text == \"y\"\n        Batch 2\n            Sink");
        await Assert.That(might.Result.Pipeline).IsNotNull();
        await Assert.That(might.Diagnostics).Contains("since what reaches it can be compromising, from Mark on line 4. If they may have it, write @clear=compromising on its line.");
        await Assert.That(might.Diagnostics).Contains("copying stops once one comes");

        var alone = await Load("Prose \"x\" @sensitivity=compromising\n    Batch 2 @clear=compromising\n        Sink");
        await Assert.That(alone.Diagnostics).Contains("nothing of one leaves by this Batch");
    }

    private Task<TestRun> Load(string text) => TestRun.Start(text, run: false, state: Settings);

    // ---- Saved with it ----

    private sealed class Saved(TimeProvider time) : ModuleState(time)
    {
        public override bool IsSaved => true;
    }

    [Test]
    public async Task A_containers_level_is_written_with_it_and_kept_however_its_moved()
    {
        var id = new ContainerId(3, "Batch", null, "held");
        var map = new Saved(_time).Map<string, long>("held");
        map["a"] = 1;
        var plain = StateChunks.Write(id, map, all: true, _time.GetUtcNow().UtcDateTime, new WriteOptions())!;
        map.Holds(Compromising);
        map.Holds(Delicate); // which takes nothing away
        var marked = StateChunks.Write(id, map, all: true, _time.GetUtcNow().UtcDateTime, new WriteOptions())!;

        await Assert.That(StateFrames.InfoOf(plain)).IsEqualTo(new StateChunkInfo(id, Unmarked, false, false));
        await Assert.That(StateFrames.InfoOf(marked)).IsEqualTo(new StateChunkInfo(id, Compromising, false, false));
        await Assert.That(StateFrames.InfoOf(StateFrames.ShiftTimes(marked, 5)).Sensitivity).IsEqualTo(Compromising);

        var saved = SavedContainer.Read(marked, BuildOptions.Default);
        var moved = StateChunks.Rewrite(id with { Number = 7 }, saved);
        await Assert.That(StateFrames.InfoOf(moved)).IsEqualTo(new StateChunkInfo(id with { Number = 7 }, Compromising, false, false));

        saved.Local = true;
        var aside = StateChunks.Rewrite(id, saved, aside: 0);
        await Assert.That(StateFrames.InfoOf(aside)).IsEqualTo(new StateChunkInfo(id, Compromising, true, true));

        var back = new Saved(_time).Map<string, long>("held");
        saved.RestoreInto(back);
        await Assert.That(back.Sensitivity).IsEqualTo(Compromising);
        await Assert.That(back["a"]).IsEqualTo(1);
    }

    [Test]
    public async Task What_a_module_remembers_is_as_sensitive_after_a_restart()
    {
        async Task<Word> LastWordAsync(params Message[] messages)
        {
            var heard = new Collect<Word>();
            var builder = new PipelineBuilder("p", new PipelineOptions { State = Settings, Time = _time });
            builder.Chain(builder.AddSource(() => new Messages(messages)), builder.Add(() => new Remembers()), builder.Add(() => heard));
            await using (var pipeline = builder.Build())
                await Wait.For(pipeline.RunAsync());
            return heard.Received.Single();
        }

        await Assert.That((await LastWordAsync(new Number(1))).Sensitivity).IsEqualTo(Unmarked);
        await Assert.That((await LastWordAsync(new Number(2) { Sensitivity = Classified })).Sensitivity).IsEqualTo(Classified);
        // This time nothing marked comes, but what it says of 2 comes from its state.
        var after = await LastWordAsync(new Number(3));
        await Assert.That(after.Value).IsEqualTo("1, 2, 3");
        await Assert.That(after.Sensitivity).IsEqualTo(Classified);
        await Assert.That(StateReports.Read(Folder, "p", running: false, entries: false).Containers.Single().Sensitivity).IsEqualTo("classified");
    }

    /// <summary>Remembers every number it's had, and says them all at the end, of no message in particular.</summary>
    private sealed class Remembers : AInflection<Number>
    {
        protected override ValueTask HandleAsync(Number message, ModuleContext context, CancellationToken cancellationToken)
        {
            context.State.Map<long, bool>("numbers")[message.Value] = true;
            context.Keep(message); // so it's flushed at the end
            return ValueTask.CompletedTask;
        }

        protected internal override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            if (context.Finishing)
                context.Emit(new Word(string.Join(", ", context.State.Map<long, bool>("numbers").Keys.Order())));
            return ValueTask.CompletedTask;
        }
    }

    // ---- Copied to the group ----

    private const string Copied = "defaults\n    standby = on\nInterval 1d\n    Where false\n        Enumerate \"Countries\" as Mine\n            Sink\n        Enumerate \"US States\" @clear=compromising as Shared\n            Sink";

    [Test]
    public async Task Followers_start_again_without_a_modules_state_once_its_too_sensitive_for_its_line()
    {
        await using var live = TestRun.BeginLive(Copied, _time, state: Settings);
        var pipeline = live.Pipeline.Pipeline;
        var feed = pipeline.Store!.Feed;
        async Task Tell(string module, Sensitivity level)
        {
            var had = live.Run.At("Sink").Count;
            pipeline.Inject(pipeline.Modules.Single(m => m.Name == module), new Tick(1) { Sensitivity = level });
            await Wait.Until(() => live.Run.At("Sink").Count > had);
            await pipeline.FlushStateAsync();
        }
        static List<int> Modules(IEnumerable<ReadOnlyMemory<byte>> chunks) =>
            [.. chunks.Select(c => StateFrames.IdOf(c)).Where(id => id.Verb == "Enumerate").Select(id => id.Number).Distinct().Order()];

        await Tell("Mine", Delicate);
        await Tell("Shared", Unmarked);
        using var following = await feed.JoinAsync(-1, -1, CancellationToken.None);
        await Assert.That(Modules(following.Snapshot!.Containers.Select(c => (ReadOnlyMemory<byte>)c).Concat(following.Snapshot.Frames.SelectMany(f => StateFrames.Decode(f).Changes))))
            .IsEquivalentTo([3, 5]);
        var (epoch, sequence) = (feed.Epoch, feed.Sequence);

        // One it's cleared for goes on to them; one it isn't has them start again without that module's.
        await Tell("Shared", Compromising);
        await Assert.That(following.EndedBecause).IsNull();
        await Tell("Mine", Compromising);
        while ((await following.ReadAsync(CancellationToken.None)).Read)
        {
        }
        await Assert.That(following.EndedBecause).IsEqualTo("Mine's state is no longer copied");
        await Assert.That(live.Run.Notices.Single(n => n.Contains("no longer copied", StringComparison.Ordinal))).Contains("write @clear=compromising on its line");

        using var again = await feed.JoinAsync(epoch, sequence, CancellationToken.None);
        await Assert.That(Modules(again.Snapshot!.Containers.Select(c => (ReadOnlyMemory<byte>)c))).IsEquivalentTo([5]);
        await Tell("Mine", Unmarked); // still remembered from the one before
        await Tell("Shared", Unmarked);
        var frames = new List<ReadOnlyMemory<byte>>();
        while (Modules(frames.SelectMany(f => StateFrames.Decode(f).Changes)) is not [5])
        {
            var (read, frame) = await again.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Wait.Limit);
            await Assert.That(read).IsTrue();
            frames.Add(frame);
        }
        // This daemon keeps it all.
        await Assert.That(StateFolder.Read(Folder).Containers.Keys.Where(k => k.Verb == "Enumerate").Select(k => k.Number)).IsEquivalentTo([3, 5]);
    }

    // ---- State machines ----

    private static readonly MachineKey Kitchen = new("RadioCD", "kitchen");

    private static MachineMove Move(long from, Sensitivity level) =>
        new(Kitchen, from, "x", "cd:track1", MachineRecord.NoneRemembered, "h1", Guid.NewGuid(), new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc)) { Sensitivity = level };

    [Test]
    public async Task A_machine_is_as_sensitive_as_any_message_that_moved_it_wherever_its_kept()
    {
        var table = new MachineTable();
        MachineCodec.Apply(table, MachineCodec.Move(Move(0, Benign)));
        await Assert.That(table.Read(Kitchen)!.Sensitivity).IsEqualTo(Unmarked);
        MachineCodec.Apply(table, MachineCodec.Move(Move(1, Classified)));
        MachineCodec.Apply(table, MachineCodec.Move(Move(2, Unmarked)));
        await Assert.That(table.Read(Kitchen)!.Sensitivity).IsEqualTo(Classified);

        var copy = new MachineTable();
        MachineCodec.Restore(copy, MachineCodec.Save(table));
        await Assert.That(copy.Read(Kitchen)!.Sensitivity).IsEqualTo(Classified);
        await Assert.That(copy.Read(Kitchen)!.Version).IsEqualTo(3);
    }

    [Test]
    public async Task What_Change_and_Check_say_of_a_machine_is_as_sensitive_as_what_moved_it()
    {
        var machines = new GroupMachines(Exit.State);
        const string line = "\n\nSay \"next\"{0}\n    {1} RadioCD name=msg.Device\n        Sink";
        await TestRun.Start(Machines.ChangeTests.RadioCD + string.Format(null, line, " @sensitivity=classified", "Change"), machines: machines);

        var change = await TestRun.Start(Machines.ChangeTests.RadioCD + string.Format(null, line, "", "Change"), machines: machines);
        var check = await TestRun.Start(Machines.ChangeTests.RadioCD + string.Format(null, line, "", "Check"), machines: machines);

        await Assert.That(change.At("Sink").OfType<State>().Single().Sensitivity).IsEqualTo(Classified);
        await Assert.That(check.At("Sink").OfType<State>().Single().Sensitivity).IsEqualTo(Classified);
    }

    [Test]
    public async Task A_group_keeps_the_machines_only_of_messages_the_line_clears()
    {
        string Pipeline(string marking, string clear) => Machines.ChangeTests.RadioCD + $"""


            Say "next"{marking}
                Change RadioCD name=msg.Device{clear}
                    Sink
            """;
        var group = new GroupMachines(Exit.OtherDaemons);

        var always = await TestRun.Start(Pipeline(" @sensitivity=compromising", ""), run: false, machines: group);
        await Assert.That(always.Result.Pipeline).IsNull();
        await Assert.That(always.Diagnostics).Contains("or write @clear=compromising if the group's other daemons may have them.");

        var cleared = await TestRun.Start(Pipeline(" @sensitivity=compromising", " @clear=compromising"), machines: group);
        await Assert.That(cleared.Diagnostics).IsEmpty();
        await Assert.That(cleared.At("Sink").OfType<State>().Single().Value).IsEqualTo("radio:station2");

        var delicate = await TestRun.Start(Pipeline(" @sensitivity=delicate", ""), machines: group);
        await Assert.That(delicate.Diagnostics).IsEmpty();

        // On this daemon's own disk, it needs no saying.
        var own = await TestRun.Start(Pipeline(" @sensitivity=classified", ""), machines: new GroupMachines(Exit.State));
        await Assert.That(own.Diagnostics).IsEmpty();
        await Assert.That(own.At("Sink").OfType<State>()).IsNotEmpty();

        // What only might be is refused as it comes, and the machine doesn't move.
        var before = group.Read(Kitchen)!.Version;
        var refused = await TestRun.Start(Machines.ChangeTests.RadioCD + """


            Say "next"
                Mark compromising where msg.Text != ""
                    Change RadioCD name=msg.Device
                        Sink
            """, machines: group);
        await Assert.That(refused.Diagnostics).Contains("can be compromising");
        await Assert.That(refused.At("Sink").Single()).IsTypeOf<NotCleared>();
        await Assert.That(group.Read(Kitchen)!.Version).IsEqualTo(before);
    }

    /// <summary>Machines in memory, kept where a test says.</summary>
    private sealed class GroupMachines(Exit keptIn) : IMachineStore
    {
        private readonly MachineTable _table = new();

        public string Describe => "a test";

        public Exit KeptIn => keptIn;

        public MachineRecord? Read(MachineKey key) => _table.Read(key);

        public ModelDeclared? Declared(string model) => _table.Declared(model);

        public ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken) => ValueTask.FromResult(_table.Apply(move));

        public ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken)
        {
            _table.Declare(model, hash, by);
            return ValueTask.CompletedTask;
        }
    }
}
