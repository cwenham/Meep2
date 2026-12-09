# Change and Check: state machines, built

Written 9 December 2026, on the branch `claude/change-check-build` from `main` at f6afff1. Step 5 of the order of work in [state.md](state.md), built to your answers to Q534–Q546 there. Questions are numbered from Q547. This time it's built: each question says what I did, and I'll change it to your answer. Please answer inline.

## What it does

A pipeline defines machines in `machine` blocks, beside its modules, or in a file it includes. `Change` moves a machine by a message; `Check` says where one is.

```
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

Listen "http://0.0.0.0:8080/remote/"
    Change RadioCD name=msg.Query['device']
        Where msg is Action
            Send "http://tuner.local/{msg.Name}"
```

A "next" in `radio:station1` emits the entry action `Tune frequency=94.3`, then `State` with the value `radio:station2`. A "mode" from there emits `exit Mute`, `entry Spin`, `entry Skip track=1` and `State cd:track1`; another "mode" goes back to `radio:station2`, since `radio` remembers. That's every answer from Q534 to Q546, as you gave them:

- **Q534.** A state with substates is entered at its `start` (the first listed, without one), unless it says `remember`, when it's the one it was last in, one level down. A move can name a substate outright, as `-> radio:station2`.
- **Q535.** The innermost state that picks a move for a message wins; one that picks none passes it to its parent.
- **Q536.** A message no state picks a move for gives `State` unchanged, with `Changed` false, and no actions. `InvalidTransition` is only for a script that picks a state it may not move to, or one the machine doesn't have.
- **Q537, Q538.** A move exits up to the nearest state the two share, and enters down from there; a move to itself exits and enters it again. Exits come innermost first, entries outermost first, and `State` last, all after the move is saved, and all or none: an action whose fields can't be worked out is an error, and the machine doesn't move.
- **Q539.** With Raft, the daemon that got the message runs the script, and proposes the result as a compare-and-set: the move takes only if the machine is still where it was worked out from. Only that daemon emits, once it's committed; the others apply it silently. Actions carry the move's `Transition` ID, for anything downstream that must not do one twice.
- **Q540.** A machine in a state its model no longer has moves, at its next `Change`, to the start of the nearest state that's still there, with a `ModelChanged` message, the entry actions of what it enters below that, and `State`. No exit actions: the states it left aren't there to say what they'd do.
- **Q541.** `Check` on a machine no message has reached gives its start state, with `Changed` unset.
- **Q542.** `State.Value` is the chain of names, `State.Path` the list, and `msg.In("radio")` is true in `radio` and anything under it, but not in `radiohead`. A state's name can't hold a colon.
- **Q543–Q545.** Left out: no parallel regions, no states named by data, and actions don't move the machine.
- **Q546.** An `Action` carries its name, the model, the machine's name, the state it's entering or leaving, whether it's entry or exit, the transition's ID, and its fields, which are written as a module's parameters are, holes and expressions included, and read as `msg.frequency`. Its parent is the message that caused the move.

A state's script picks a move in Lua, given the message and the machine's place:

```
machine Order
    unhandled error
    placed
        on msg.Body.Event == "paid" -> paid
    paid
        to shipped, refunded
        script = lua:
            if msg.Body.Event == "shipped" then return "shipped" end
            if msg.Body.Event == "refund" and state.Value == "paid" then return "refunded" end
    shipped
    refunded
```

`state` holds the model's name, the machine's name, its `Value`, its `Path` and the state whose script is running (`Level`). The script returns a state's name, or nothing to pass the message up.

## How it's built

- **The model** (`MachineModel`, in the SDK) is the machine block made into states with their moves, scripts, actions and `start`, checked as the pipeline loads: a move to a state that isn't there is an error at its target, as is a `start` that names nothing under it. `MachineEngine` decides a move (innermost first, bubbling up), works out what it exits and enters, and moves a machine whose state was taken out of its model. It's pure, and the same for every store.
- **Where machines are kept** (`IMachineStore`): `MemoryMachines`, one for the whole process; `LocalMachines`, on disk in `~/.meep/machines`, a snapshot and a log of moves as the state store keeps them, with a lock, CRCs, compaction and damage kept aside; and through a Raft group's log. Each machine's record holds its state, what each `remember` state remembers, the model's hash, a version (its count of moves), when it last moved and the last move's ID.
- **A move is a compare-and-set** (`MachineMove`) everywhere, not only in Raft: it names the version it was worked out from, and `MachineTable.Apply` commits it only if the machine is still at that version and the model's hash is the one in use. Otherwise it's `Moved`, and `Change` works the message out again, up to 10 times, waiting a little longer each time (Q558).
- **The daemon** keeps its machines in its group's log while it's in a group (`change` topic, `RaftMachinesTopic`), and on its own disk otherwise (`DaemonMachines`). Every pipeline on a daemon shares them. `meep run` keeps them in memory, or with `--state` where the daemon keeps its own (Q557).
- **The machine block** is parsed by `MachineParser`, from lines kept raw as a script's are, so it has its own small grammar (Q547). Conditions on `on` lines are expressions, compiled once; a quoted string alone is matched against the message's text.
- **Change and Check** are in `src/Meep2.Modules/Machines`, with the messages they emit: `State`, `Action`, `InvalidTransition` (an error) and `ModelChanged`.

## How it's tested

- **Change in a pipeline** (`ChangeTests`): a move within a state, the order of exits and entries, `remember`, bubbling and a message nothing handles, a move to itself, action fields and their parent, a machine for each name, a script given `state`, an invalid transition, an action that fails (nothing comes out and the machine stays), `unhandled error`, `Check`, `State.In` and `Path`, and the model chosen by the message.
- **The stores** (`MachineStoreTests`): the compare-and-set and the model's hash, the codec, a store on disk reopened and compacted after 30,000 moves, its lock, a damaged log, a model edited under a machine (Q540), and the last pipeline to load a model winning.
- **The machine block** (`MachineSyntaxTests`): each mistake and what it says.
- **The simulation** (`RaftSimulationTests`): four movers move two machines through every kind of trouble the simulation makes, crashes, partitions, lost and repeated messages and members changing included, each reading a machine where some member has it, perhaps behind. Every member must give each move the same result, no two moves may be committed from one version, and a move found stale must really be. 60 seeds: about 11,000 moves committed, and 6,000 found stale and worked out again.
- **Two daemons** (`RaftDaemonTests`): in a group over meep://, each runs a pipeline that flips one machine 20 times at once, and a `Check` on each then says it's back where it started, after 40 moves. This found Q558.

## Questions

**Q547.** How a machine is written.

- **As built:** a `machine Name` block, in lower case like `defaults`, at the top level or in an included file, with a state on each line of its own and what belongs to it indented under it: `start`, `remember`, `on condition -> state`, `entry` and `exit` actions, `to` (Q555), `script =` and, on the machine itself, `unhandled` (Q551).
- **`Machine` in capitals,** like a verb, though it isn't one.
- **In a file of its own,** `.machine`, included by name.

The first. It reads like the sketch, keeps machines beside the pipeline as you asked, and a block can be included from a template file now.

**Answer:** As built.

**Q548.** How a move names the state it goes to.

- **As built:** the chain from the machine's top, as `radio:station2`, or a name alone when only one state in the machine has it. A name two states share is an error that lists both chains.
- **Nearest first:** a name alone means the sibling, then the parent's sibling, and so on, so `station2` under `radio` means `radio:station2` even if `cd` has one too.
- **The chain only.**

The first. It never guesses, and short names work for most machines. The second is how some statechart tools do it, but a move that silently means something else after a state is added elsewhere is worse than an error.

**Answer:** The first.

**Q549.** A state with substates and no `start`.

- **As built:** its first substate.
- **An error:** every such state must say `start`.

The first: it's what you'd write anyway nearly every time.

**Answer:** As built.

**Q550.** Which model a name means, when pipelines or daemons load different ones.

Each model has a hash of its text (comments and blank lines left out). The first `Change` of a model in a pipeline tells the store that pipeline's hash is the one in use, and names the pipeline and daemon. A `Change` whose model has another hash is refused with an error that names who changed it: "RadioCD was changed by kitchen on strawberry, so this one's model isn't the one in use; load the pipeline again with the same RadioCD". `Check` doesn't care.

- **As built:** the last to load wins, and the others' moves are errors until they're reloaded with the same model.
- **The first to load wins,** and a pipeline with a different model won't load.
- **Each pipeline keeps its own machines,** so models never meet.

The first. A model is edited by reloading the pipeline that defines it, and that should take effect; a stale pipeline elsewhere then says why it can't move rather than moving machines by rules no one wants any more. The second makes editing a model a matter of stopping everything else first.

**Answer:** The first.

**Q551.** What `unhandled error` is for.

- **As built:** a machine that says `unhandled error` makes a message no state picks a move for an `InvalidTransition`, rather than `State` unchanged. `unhandled ignore` is the default (Q536).
- **Leave it out:** write a catch-all `on` line instead.

The first. An order that gets "shipped" while it's still "placed" is a mistake worth an error, and a catch-all at the top can't say which state it was in without a script.

**Answer:** The first.

**Q552.** When a machine left in a removed state moves (Q540).

- **As built:** at its next `Change`, as part of handling that message, with `ModelChanged`, entry actions and `State` coming out before whatever the message does. `Check` reports the state it's in, removed or not, since it never writes.
- **All at once,** when the pipeline with the new model loads: every machine moved then, with no message to be the parent of its actions.

The first. Thousands of machines can be moved lazily at no cost, the actions have a message to descend from, and nothing happens to a machine no one touches.

**Answer:** The first.

**Q553.** Words that mean something in a machine block, used as states' names.

- **As built:** a line of one word is a state, whatever the word, except `remember`, which always means remember. So a light can have states called `on` and `off`.
- **Keywords are reserved:** `on`, `start`, `entry`, `exit`, `to`, `script` and `unhandled` can't be states' names.

The first. `on` and `off` are the commonest states there are.

**Answer:** The first.

**Q554.** A state with both `on` lines and a script: which is asked first?

- **As built:** its `on` lines, in order, then its script; the first to pick a move wins. A script that returns nothing passes the message to the parent.
- **The script first.**

The first: the simple cases are written as `on` lines, and the script handles the rest.

**Answer:** The first.

**Q555.** Which states a script may pick.

- **As built:** those the state's own `on` lines move to, and those its `to` line lists, or any with `to *`. Anything else is `InvalidTransition`, which is how a microwave refuses "Cooking" from "Door open".
- **Any state,** unless the state lists some with `to`.

The first. The model says what's allowed, so a script can't move a machine anywhere the author didn't write down.

**Answer:** As built.

**Q556.** A daemon's own machines and its group's.

- **As built:** apart. A daemon in no group keeps its machines in `~/.meep/machines`; in a group, it uses the group's. Joining a group doesn't carry its own machines in, and leaving doesn't take the group's out; its own are there again when it leaves.
- **Carried in on joining,** as moves proposed to the group, the group's winning where both have a machine.

The first. Carrying them in means merging two histories of one machine, and the group's is the one everyone else has been acting on.

**Answer:** As built.

**Q557.** `meep run --state` while a daemon on the same Meep folder has its machines open.

- **As built:** `meep run --state` keeps machines in `~/.meep/machines`, as the daemon does, so a pipeline can move between them. The folder is locked by whichever opened it first, which happens at the first `Change` or `Check`, so the other's `Change` is an error that says so.
- **Through the daemon:** `meep run --state` asks a running daemon to move its machines.
- **A folder of its own** for `meep run`.

The first for now, and the second later, with the rest of `meep run` reaching a daemon's state. Without `--state`, `meep run` keeps machines in memory, shared by every pipeline in the process.

**Answer:**  As built.

**Q558.** Two daemons that keep moving one machine at once.

The two-daemon test found it: the leader flipped a machine every 5 ms while a follower tried to, and the follower's move was found stale 10 times in a row, since the leader's next move was always committed before the follower's came back. It's the price of a compare-and-set that each daemon works out for itself.

- **As built:** `Change` waits a little before each new try, doubling from 2 ms to at most half a second, each a random time up to that, and gives up with an error after 10 tries.
- **Ask the leader** after a few stale tries: the leader runs the script, as the 5 December note had it, which can't lose, at the cost of a script running on another daemon than the one that got the message.
- **Lease the machine** to the daemon moving it, for a moment.

The first for now: a machine moved by people or devices rarely sees two moves within milliseconds, and the error says what happened. The second is the fix if it's seen in use.

**Answer:** Let's do the second: Ask the leader.

**Q559.** How often a daemon's own machines are written to disk.

- **As built:** each move is synced before `Change` emits, since actions must not go out for a move a power cut would lose (Q538).
- **A few milliseconds at a time:** moves that come close together share one sync (group commit), so a burst costs one write.
- **Every second,** as state is: faster, but a power cut can lose a move whose actions went out.

The first now, the second when it's needed. Moves come from people and devices, not floods, and a Raspberry Pi's card wears with each sync: 1,000 moves a day is 1,000 small writes. The second keeps the guarantee and saves the card.

**Answer:** The first: as built.

**Q560.** `Check` on a follower.

- **As built:** `Check` reads the daemon's own copy, which can be one commit behind the leader.
- **`consistency=leader`** as well, asking the leader where the machine is (Raft's ReadIndex), at the cost of a round trip.

The first now, with the second as an option when it's asked for: most `Check`s are a dashboard or a branch that only needs to be nearly right.

**Answer:** Provide `consistency=leader` as an option now.

**Q561.** Seeing and clearing machines from the command line.

- **`meep machines`** lists a daemon's machines (`--model`), and `meep machines forget RadioCD [name]` forgets them, needing `meep.state.read` and `meep.state.write`.
- **Later.**

The first, next. The store can already forget (the `Forget` command is in the log's format), so it's the command line and the daemon's API that are left. Not built yet.

**Answer:** The first.

## Found along the way

- **A follower's moves can lose every race to the leader's** under steady contention (Q558).
- **`Meep2.Modules` has a `MeepSend` that uses `System.Action`,** so the `Action` message is in `Meep2.Modules.Machines`, and code that uses both writes `using Action = Meep2.Modules.Machines.Action;`.

## Not done

- `meep machines` (Q561).
- Batching syncs (Q559) and `consistency=leader` (Q560).
- A test on the Pis: the two-daemon test runs over meep:// in one process, and the simulation covers trouble a real network can't be made to show on demand.
