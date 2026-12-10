# Change and Check: state machines, built

Written 9 December 2026, on the branch `claude/change-check-build` from `main` at f6afff1. Step 5 of the order of work in [state.md](state.md), built to your answers to Q534–Q546 there. Questions are numbered from Q547. This time it's built: each question says what I did, and I'll change it to your answer. Please answer inline.

**Since your answers to Q547–Q561** (later on 9 December): Q558, Q560 and Q561 are built as you answered, and the rest were already as built. Building them raised Q562–Q565, at the end, each built to its recommendation.

**Since your answers to Q562–Q565** (10 December): all four as built, so nothing changed in the code. A leader that doesn't run the model leaves the move to the follower, and won't be sent the model, now or later: a daemon that runs a pipeline the others don't does so on purpose.

**Tested on the Pis** (10 December): see "On the Pis" under "How it's tested". It all held. Two small changes came of it: `meep raft status` now counts the moves a daemon asked the leader to make and made for others, and `meep machines` names the daemon that loaded a model by its host, not its ID.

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
- **A move is a compare-and-set** (`MachineMove`) everywhere, not only in Raft: it names the version it was worked out from, and `MachineTable.Apply` commits it only if the machine is still at that version and the model's hash is the one in use. Otherwise it's `Moved`, and `Change` works the message out again, up to 10 times, waiting a little longer each time. In a Raft group, after two such tries it asks the leader to make the move (Q558, below).
- **The daemon** keeps its machines in its group's log while it's in a group (`change` topic, `RaftMachinesTopic`), and on its own disk otherwise (`DaemonMachines`). Every pipeline on a daemon shares them. `meep run` keeps them in memory, or with `--state` where the daemon keeps its own (Q557).
- **The machine block** is parsed by `MachineParser`, from lines kept raw as a script's are, so it has its own small grammar (Q547). Conditions on `on` lines are expressions, compiled once; a quoted string alone is matched against the message's text.
- **Change and Check** are in `src/Meep2.Modules/Machines`, with the messages they emit: `State`, `Action`, `InvalidTransition` (an error) and `ModelChanged`. What `Change` does for one message is `MachineMover`: `TryAsync` works a move out and commits it, giving a `MachineOutcome` (moved, stayed, invalid, failed or stale, with a move made first for an edited model), and `Messages` makes what's emitted from an outcome, wherever it was worked out.
- **Asking the leader** (Q558): a follower whose move is found stale twice sends the leader a `MachineFrame` (a new meep:// frame, kind 7, on the connections Raft already has) holding the model's name and hash, the machine's name and the message. The leader runs the move with the model and context of its own pipeline that has the same hash, one move of a machine at a time, and answers with the outcome; the follower makes the actions and `State` from it. A leader that runs no such model says so, and the follower carries on itself, as does one that gets no answer in 5 seconds. The leader is never sent the model (Q562): a daemon that runs a pipeline the others don't does so on purpose.
- **`Check consistency=leader`** (Q560) asks the leader for the index a read must wait for (ReadIndex, as `meep raft notes` does), waits until it's applied here, and reads.
- **`meep machines`** (Q561) lists a daemon's machines (`GET /machines`, `--model`, `--json`) and forgets them (`DELETE /machines/{model}[/{name}]`), through the group's log in a group, so every member forgets alike. With no daemon running, it opens `~/.meep/machines` itself.

## How it's tested

- **Change in a pipeline** (`ChangeTests`): a move within a state, the order of exits and entries, `remember`, bubbling and a message nothing handles, a move to itself, action fields and their parent, a machine for each name, a script given `state`, an invalid transition, an action that fails (nothing comes out and the machine stays), `unhandled error`, `Check`, `State.In` and `Path`, and the model chosen by the message.
- **The stores** (`MachineStoreTests`): the compare-and-set and the model's hash, the codec, a store on disk reopened and compacted after 30,000 moves, its lock, a damaged log, a model edited under a machine (Q540), and the last pipeline to load a model winning.
- **The machine block** (`MachineSyntaxTests`): each mistake and what it says.
- **The simulation** (`RaftSimulationTests`): four movers move two machines through every kind of trouble the simulation makes, crashes, partitions, lost and repeated messages and members changing included, each reading a machine where some member has it, perhaps behind. Every member must give each move the same result, no two moves may be committed from one version, and a move found stale must really be. 60 seeds: about 11,000 moves committed, and 6,000 found stale and worked out again.
- **Two daemons** (`RaftDaemonTests`): in a group over meep://, each runs a pipeline that flips one machine 40 times, 2 ms apart, at once, and a `Check` on each then says it's back where it started, after 80 moves. The first version found Q558; now the follower hands a couple of its flips to the leader each run, and none fails. Another test asks the leader directly and checks what it worked out and what the follower makes of it, that a model the leader doesn't run is left to the follower, a `Check consistency=leader` on the follower, and `meep machines` listing and forgetting the group's machine on either member.
- **On the Pis** (10 December): a group of strawberry (Pi 4, on Ethernet, leading), cloudberry (Pi Zero 2 W, a voter) and lingonberry (Pi Zero 2 W, a witness), over Wi-Fi to the Zeros, each running the same pipeline that flips one machine. Four rounds, with no errors in any daemon's log:
  - **All three at once,** 100 flips each, 5 ms apart: the machine moved 300 times, and a `Check consistency=leader` on each member said `dark after 300`. The followers asked the leader 33 times (cloudberry 19, lingonberry 14). A second run of the same round had made all 300 moves within 3 seconds of starting.
  - **Leadership handed to cloudberry, and back to strawberry while moves were coming** (`meep raft lead`, 25–84 ms): 1,200 moves in all, the same on every member. Asks and moves made for others balanced, 134 each, both leaders having made some.
  - **The leader killed (`kill -9`) while cloudberry and lingonberry were flipping:** cloudberry led within a few seconds, and both finished all 300 of their flips with no errors. Both said `dark after 2100`; strawberry, started again, caught up as a follower and said the same.
  - **`meep machines forget` on the witness** forgot the machine on every member.
  - Each test daemon took 128 MB (strawberry) to 143–154 MB (the Zeros), as Raft's did there on 8 December. Everything was removed afterwards, and the installed daemons were left alone.
- **Asking the leader, alone** (`ChangeTests`): a store whose moves are always stale, with a leader that moves at once: `Change` asks after two tries and emits what the leader worked out. And the codec reads back a request and an answer, and `meep machines` lists and forgets with no daemon running.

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

**Built** as you answered: after two stale tries (Q565), the follower asks the leader, which runs the script and commits the move, and the follower emits. See "Asking the leader" above, and Q562–Q564.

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

**Built:** `Check RadioCD name=msg.Device consistency=leader`. With no leader, it's an error after 15 seconds; on a daemon in no group, or in `meep run`, it reads as `local` does.

**Q561.** Seeing and clearing machines from the command line.

- **`meep machines`** lists a daemon's machines (`--model`), and `meep machines forget RadioCD [name]` forgets them, needing `meep.state.read` and `meep.state.write`.
- **Later.**

The first, next. The store can already forget (the `Forget` command is in the log's format), so it's the command line and the daemon's API that are left. Not built yet.

**Answer:** The first.

**Built:** `meep machines [--model <name>] [--json]` and `meep machines forget <model> [<name>]`. For the permissions, see Q564.

**Q562.** A follower asks a leader that doesn't run its model.

The leader needs the model to run its scripts and conditions, and has it only if one of its own pipelines has a machine block that hashes the same. Many groups won't run every pipeline on every member.

- **As built:** the leader says it doesn't run that model, and the follower carries on itself, with the back-off, and the error after 10 tries.
- **Send the machine block's text** with the request, and the leader compiles it, keeping it by hash. Its expressions and scripts can use the pipeline's constants and named scripts, which would have to go with it.
- **Refuse** to load a pipeline with `Change` on a member while the leader doesn't run the same model.

The first for now. The second is the full fix, but compiling another daemon's text on the leader is a bigger step, and a `Change` contended across daemons usually runs the same pipeline on each. Step 6's standby may settle it, if pipelines come to move between members.

**Answer:** As built. While the point of having a Raft cluster is precisely so another daemon can take over when one fails, it is also likely that some will be running a second or third pipeline that is unique, and this is normal. So I don't think the second case should be supported now or in the future. If a daemon isn't running the same pipeline, then it's deliberate.

**Q563.** What a script the leader runs for a follower may do.

- **As built:** it runs in the context of the leader's own pipeline with that model, with the message's permissions, as a script always does. One that reads a file reads the leader's.
- **Compute only:** run it with no context, so it can't reach files or the network.

The first. A model's scripts should only compute, and most will, but one that can't do on the leader what it does on its own daemon would fail in a way that's hard to see. The docs say scripts may run on the leader.

**Answer:** The first.

**Q564.** The permissions for `meep machines`.

- **As built:** `meep.state.read:machines` and `meep.state.write:machines`, since machines belong to no one pipeline. A grant without a scope covers them, as it covers every pipeline's state.
- **Scoped by model,** as `meep.state.read:machine/RadioCD`.
- **`meep.daemon.observe` and `meep.daemon.control`.**

The first. It's one more scope on the permissions you named, and models are few enough per daemon that one scope will do. A pipeline called `machines` would share it, which is the one catch.

**Answer:** The first, as built.

**Q565.** When a follower asks the leader.

- **As built:** after 2 of its own tries are found stale.
- **At once:** a follower always asks the leader, and never moves a machine itself.
- **After 1.**

The first. A follower's own try costs one commit and usually wins when there's no contention; asking costs a round trip to the leader as well, and runs the scripts away from the message. Two stale tries in a row is a fair sign of a race it will keep losing. In the two-daemon test, the follower asked twice in 40 flips.

**Answer:** The first, as built.

## Found along the way

- **A follower's moves can lose every race to the leader's** under steady contention (Q558).
- **`Meep2.Modules` has a `MeepSend` that uses `System.Action`,** so the `Action` message is in `Meep2.Modules.Machines`, and code that uses both writes `using Action = Meep2.Modules.Machines.Action;`.

- **A daemon of an older build closes the `@raft` connection a `MachineFrame` comes on,** as it does any frame kind it doesn't know, and it's opened again at once, losing only frames queued on it. So a group should run one build; until the first release, that's no change.
- **On the Pis, `meep machines` said a model was "loaded by flip1 on 69242ed7-…",** the daemon's ID, where people know daemons by their machines. It now gives the host in that member's Raft address (`flip1 on strawberry.local`), and the ID when the daemon isn't in the group.
- **There was no way to see that asking the leader happened,** short of a test reading the counts. `meep raft status` now says how many moves this daemon asked the leader to make, and made for others, since it started (`MovesAsked` and `MovesForOthers` in `--json`).
- **The leader keeps a small lock for each machine it has moved for others,** for as long as it runs. That's one small object per contended machine, which is fine for devices and orders, but not for millions of machines.

## Not done

- Batching syncs (Q559): as you answered, left until it's needed.
- The simulation doesn't ask the leader: its movers are its own small statechart, not pipelines, so it tests the compare-and-set under trouble, and the daemon tests test asking.
