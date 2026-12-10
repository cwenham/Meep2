using Meep2.Modules.Machines;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;
using Action = Meep2.Modules.Machines.Action;

namespace Meep2.Tests.Machines;

/// <summary>Change and Check in a pipeline: substates, history, bubbling, order of output, errors (change-check.md).</summary>
public class ChangeTests
{
    internal const string RadioCD = """
        machine RadioCD
            start radio
            radio
                start station1
                remember
                on "mode" -> cd
                exit Mute
                station1
                    entry Tune frequency=88.1
                    on "next" -> station2
                station2
                    entry Tune frequency=94.3
                    on "next" -> station1
            cd
                on "mode" -> radio
                entry Spin
                exit Stop
                track1
                    entry Skip track=1
                    on "next" -> track2
                track2
                    entry Skip track=2 by="{msg.Device}"
                    on "next" -> track1
                    on "again" -> track2
        """;

    // What came out of Change, in order, as text: State values, and actions as name:state.
    private static List<string> Out(TestRun run, string module = "Sink") =>
        [.. run.At(module).Select(m => m switch
        {
            State state => $"State {state.Value}{(state.Changed == false ? " (unchanged)" : "")}",
            Action action => $"{action.Kind} {action.Name} {action.State}",
            ModelChanged changed => $"ModelChanged {changed.From} -> {changed.To}",
            InvalidTransition invalid => $"InvalidTransition {invalid.From} -> {invalid.Picked}",
            ErrorMessage error => $"Error {error.Error}",
            _ => m.GetType().Name,
        })];

    [Test]
    public async Task A_move_within_a_state_leaves_and_enters_only_the_substates()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "next"
                Change RadioCD name=msg.Device
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Out(run)).IsEquivalentTo(["entry Tune radio:station2", "State radio:station2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_move_out_of_a_state_exits_innermost_first_then_enters_outermost_first_then_State()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "mode"
                Change RadioCD name=msg.Device
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        // station1 has no exit action; radio's Mute comes first, then cd's Spin, then track1's Skip, then State.
        await Assert.That(Out(run)).IsEquivalentTo(["exit Mute radio", "entry Spin cd", "entry Skip cd:track1", "State cd:track1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_state_that_remembers_returns_to_its_last_substate_and_one_that_doesnt_starts_again()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "next,mode,next,mode,mode"
                Change RadioCD name=msg.Device
                    Where msg is State
                        Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        // radio remembers station2; cd doesn't remember track2, so it starts at track1 again.
        await Assert.That(Out(run)).IsEquivalentTo(["State radio:station2", "State cd:track1", "State cd:track2", "State radio:station2", "State cd:track1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_message_the_substate_doesnt_handle_bubbles_to_its_parent_and_one_nothing_handles_leaves_it_unchanged()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "mode,nonsense"
                Change RadioCD name=msg.Device
                    Where msg is State
                        Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        var states = run.At("Sink").OfType<State>().ToList();
        await Assert.That(states.Select(s => s.Value)).IsEquivalentTo(["cd:track1", "cd:track1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(states[0].Changed == true).IsTrue();
        await Assert.That(states[0].From).IsEqualTo("radio:station1");
        await Assert.That(states[1].Changed == false).IsTrue();
        await Assert.That(run.At("Sink").OfType<Action>()).IsEmpty();
    }

    [Test]
    public async Task A_move_to_itself_leaves_and_enters_again_so_its_actions_run_again()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "mode,next,again"
                Change RadioCD name=msg.Device
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        var last = Out(run).TakeLast(2).ToList();
        await Assert.That(last).IsEquivalentTo(["entry Skip cd:track2", "State cd:track2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var skips = run.At("Sink").OfType<Action>().Where(a => a.Name == "Skip" && a.State == "cd:track2").ToList();
        await Assert.That(skips.Count).IsEqualTo(2);
        await Assert.That(skips[0].Transition).IsNotEqualTo(skips[1].Transition);
    }

    [Test]
    public async Task Actions_carry_their_fields_the_move_and_the_message_as_parent()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "mode,next"
                Change RadioCD name=msg.Device
                    Where msg is Action and msg.Name == "Skip" and msg.track == 2
                        WriteLine "{msg.Machine} skip to {msg.track} by {msg.by}"
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("kitchen skip to 2 by kitchen");
        var skip = run.At("Sink").OfType<Action>().Single(a => a.State == "cd:track2");
        var state = run.At("Sink").OfType<State>().Last();
        await Assert.That(skip.Parent).IsTypeOf<Said>();
        await Assert.That(((Said)skip.Parent!).Text).IsEqualTo("next");
        await Assert.That(skip.Transition).IsEqualTo(state.Transition!.Value);
        await Assert.That(skip.Entry).IsTrue();
    }

    [Test]
    public async Task Each_name_is_a_machine_of_its_own()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "next@kitchen,mode@garage,next@kitchen"
                Change RadioCD name=msg.Device
                    Where msg is State
                        Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        var states = run.At("Sink").OfType<State>().Select(s => $"{s.Name} {s.Value}").ToList();
        await Assert.That(states).IsEquivalentTo(["kitchen radio:station2", "garage cd:track1", "kitchen radio:station1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_script_picks_the_next_state_reading_the_message_and_where_the_machine_is()
    {
        var run = await TestRun.Start("""
            machine Door
                closed
                    script = lua:
                        if msg.Text == "open" then return "open" end
                        if msg.Text == "cook" then return "cooking" end
                    to open, cooking
                open
                    on "close" -> closed
                    script = lua'if msg.Text == "cook" then return "cooking" end'
                    to closed
                cooking
                    script = lua'if msg.Text == "done" then return "closed" end return state.Value == "cooking" and nil'
                    to closed

            Say "cook,done,open,cook"
                Change Door name=msg.Device
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Out(run)).IsEquivalentTo(["State cooking", "State closed", "State open", "InvalidTransition open -> cooking"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var invalid = run.At("Sink").OfType<InvalidTransition>().Single();
        await Assert.That(invalid.Error).Contains("can't move to cooking: it may move to closed");
    }

    [Test]
    public async Task A_script_that_picks_a_state_that_doesnt_exist_is_an_invalid_transition_and_nothing_moves()
    {
        var store = new MemoryMachines();
        var run = await TestRun.Start("""
            machine Lamp
                off
                    script = lua'return "dim"'
                    to *
                on

            Say "press,press"
                Change Lamp name=msg.Device
                    Sink
            """, machines: store);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Out(run)).IsEquivalentTo(["InvalidTransition off -> dim", "InvalidTransition off -> dim"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(store.Read(new MachineKey("Lamp", "kitchen"))).IsNull();
    }

    [Test]
    public async Task An_action_that_cant_be_made_stops_the_move_and_nothing_else_comes_out()
    {
        var store = new MemoryMachines();
        var run = await TestRun.Start("""
            machine Lamp
                off
                    on "press" -> on
                on
                    exit Off
                    entry Light level="{msg.NoSuchMember}"
                    on "press" -> off

            Say "press"
                Change Lamp name=msg.Device
                    Sink
            """, machines: store);

        await Assert.That(run.Diagnostics).IsEmpty();
        var output = Out(run);
        await Assert.That(output.Count).IsEqualTo(1);
        await Assert.That(output[0]).StartsWith("Error Lamp kitchen didn't move from off to on");
        await Assert.That(store.Read(new MachineKey("Lamp", "kitchen"))).IsNull();
    }

    [Test]
    public async Task Unhandled_error_on_the_machine_gives_an_error_for_a_message_nothing_handles()
    {
        var run = await TestRun.Start("""
            machine Lamp
                unhandled error
                off
                    on "press" -> on
                on
                    on "press" -> off

            Say "press,poke"
                Change Lamp name=msg.Device
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        var output = Out(run);
        await Assert.That(output[0]).IsEqualTo("State on");
        await Assert.That(output[1]).IsEqualTo("Error Nothing in Lamp kitchen, in on, handles this message.");
    }

    [Test]
    public async Task Check_gives_the_start_with_Changed_unset_for_a_machine_never_moved_and_where_one_is_otherwise()
    {
        var store = new MemoryMachines();
        var run = await TestRun.Start(RadioCD + """

            Say "mode@kitchen,next@kitchen"
                Change RadioCD name=msg.Device
            Say "x@kitchen,x@garage"
                Check RadioCD name=msg.Device
                    Sink
            """, machines: store);

        await Assert.That(run.Diagnostics).IsEmpty();
        var states = run.At("Sink").OfType<State>().ToList();
        var garage = states.Single(s => s.Name == "garage");
        await Assert.That(garage.Value).IsEqualTo("radio:station1");
        await Assert.That(garage.Changed).IsNull();
        await Assert.That(garage.Moves).IsEqualTo(0);
        await Assert.That(run.At("Sink").OfType<Action>()).IsEmpty();

        // Run again on the same store, once the kitchen's moves are done, to read them.
        var after = await TestRun.Start(RadioCD + """

            Say "x@kitchen"
                Check RadioCD name=msg.Device
                    Sink
            """, machines: store);
        var kitchen = after.At("Sink").OfType<State>().Single();
        await Assert.That(kitchen.Value).IsEqualTo("cd:track2");
        await Assert.That(kitchen.Changed == false).IsTrue();
        await Assert.That(kitchen.Moves).IsEqualTo(2);
    }

    [Test]
    public async Task State_reads_its_value_as_a_chain_a_path_and_whole_names()
    {
        var run = await TestRun.Start(RadioCD + """

            Say "next"
                Change RadioCD name=msg.Device
                    Where msg is State and msg.In("radio") and not msg.In("radi") and msg.In("radio:station2")
                        WriteLine "{msg.Value} {msg.Path[1]}"
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.Output.ToString().Trim()).IsEqualTo("radio:station2 station2");
    }

    [Test]
    public async Task The_model_and_the_name_can_come_from_the_message()
    {
        var run = await TestRun.Start(RadioCD + """

            machine Lamp
                off
                    on "next" -> on
                on

            Say "next@Lamp,next@RadioCD,next@Kettle"
                Change msg.Device name="hall"
                    Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        var output = Out(run);
        await Assert.That(output[0]).IsEqualTo("State on");
        await Assert.That(output[^2]).IsEqualTo("State radio:station2");
        await Assert.That(output[^1]).StartsWith("Error There's no machine called Kettle");
        await Assert.That(run.At("Sink").OfType<State>().First().Model).IsEqualTo("Lamp");
    }

    [Test]
    public async Task Check_with_consistency_leader_reads_a_store_with_one_copy_as_it_is()
    {
        var store = new MemoryMachines();
        var run = await TestRun.Start(RadioCD + """

            Say "mode@kitchen"
                Change RadioCD name=msg.Device
            """, machines: store);
        await Assert.That(run.Diagnostics).IsEmpty();

        var after = await TestRun.Start(RadioCD + """

            Say "x@kitchen"
                Check RadioCD name=msg.Device consistency=leader
                    Sink
            """, machines: store);

        await Assert.That(after.Diagnostics).IsEmpty();
        await Assert.That(Out(after)).IsEquivalentTo(["State cd:track1 (unchanged)"]);
    }

    [Test]
    public async Task A_Change_whose_moves_keep_being_found_stale_hands_the_move_to_the_leader_and_emits_what_it_worked_out()
    {
        // Q558: after AskLeaderAfter stale tries, the leader works the move out; the daemon that got the message makes
        // the actions and the State from its answer.
        var store = new StaleUntilAsked();
        var run = await TestRun.Start(RadioCD + """

            Say "mode@kitchen"
                Change RadioCD name=msg.Device
                    Sink
            """, machines: store);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(store.Asked).IsEqualTo(1);
        await Assert.That(store.Tries).IsEqualTo(Change.AskLeaderAfter);
        await Assert.That(Out(run)).IsEquivalentTo(["exit Mute radio", "entry Spin cd", "entry Skip cd:track1", "State cd:track1"]);
        var actions = run.At("Sink").OfType<Action>().ToList();
        await Assert.That(actions.Select(a => a.Transition).Distinct().Single()).IsEqualTo(store.Read(new MachineKey("RadioCD", "kitchen"))!.Transition);
        await Assert.That(Convert.ToString(actions[2].Fields["track"], System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo("1");
    }

    // A store whose own moves are always found stale, as a follower's are when the leader keeps moving the machine
    // first, and whose leader moves it at once.
    private sealed class StaleUntilAsked : IMachineStore, IMachineLeader
    {
        private readonly MemoryMachines _inner = new();

        public int Tries { get; private set; }

        public int Asked { get; private set; }

        public string Describe => "a follower";

        public MachineRecord? Read(MachineKey key) => _inner.Read(key);

        public ModelDeclared? Declared(string model) => _inner.Declared(model);

        public ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken)
        {
            Tries++;
            return ValueTask.FromResult(new MachineCommit(MoveOutcome.Moved, _inner.Read(move.Key)));
        }

        public ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken) =>
            _inner.DeclareAsync(model, hash, by, cancellationToken);

        public void Learn(MachineModel model, Meep2.SDK.Modules.ModuleContext context)
        {
        }

        public async ValueTask<MachineOutcome?> AskLeaderAsync(MachineModel model, MachineKey key, Message message, CancellationToken cancellationToken)
        {
            Asked++;
            return await MachineMover.TryAsync(_inner, model, key, message, null, DateTime.UtcNow, cancellationToken);
        }
    }
}
