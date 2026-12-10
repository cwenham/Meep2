# Pipeline state: one store, saved and shared

Written 4 December 2026, on the branch `pipeline-state` from `main` at b65c57b. Questions are numbered from Q409. Nothing is built yet: this is the research and a plan to answer. Please answer inline. Revised on 5 December 2026 with a new order of work, and notes on Raft and on `Change` and `Check`. Revised on 9 December 2026 with substates and entry and exit actions for `Change` and `Check`, and questions Q534–Q546.

## The problem

Modules that remember things keep them in private fields, and nothing is saved. A restart forgets them (Q387 for Expect), and there's no way to keep two daemons running the same pipeline in step. The aim: one place where every module's state lives, which can be saved, sent to another Meep whole or as small deltas, and applied there, under the trust store's rules.

### What's held today

| Module | What it remembers | Holds messages? | Merges between two writers? |
|---|---|---|---|
| `Interval` | Nothing yet: its count is a local in `RunAsync`. Needs the count and the time of the last tick. | No | No: two copies would both tick. |
| `Enumerate` | `_next`, its place in the book. | No | No |
| `Batch` | The messages gathered so far, in flight with their leases open. | Yes, with leases | No |
| `Zip` | Messages waiting for a partner, by key and side, in flight with their leases, plus when each gives up. | Yes, with leases | No |
| `Expect` | For each key: the last message (not in flight), when it was seen, how many `Missing` have gone, when the next is due. Up to `key-limit` keys. | Yes, without leases | Partly: "last seen" is last-writer-wins, but only one copy should report `Missing`. |
| `Learn` / `Classify` | Bayes trees, already saved in `~/.meep/trees` and shared by file across pipelines (`TreeStore`). | No | Yes: the counts add up. |
| `Distribute` | Nothing, but each copy of its branch has its own state. | n/a | n/a |
| Lua scripts | Nothing, by Q344 (A). | | |
| Ideas to come | `Changed by=`, `Throttle`, `Debounce`, `Race`, `Ask` (its open questions), the fridge (idea 4). | Some | Some |

Three things stand out:

1. **Leases don't travel.** A message in a batch may be an HTTP request waiting for its reply, or a queue message waiting to be acknowledged. Those live on this machine and die with it.
2. **Messages can't be written down.** `MessageJson` is for display only, and Q38 left sending messages between processes to the pipeline's author. Expect's state is mostly messages and their families, which carry what was verified before them.
3. **Times are local.** `DueQueue` holds timestamps of `ModuleContext.Time`, which count from an arbitrary point in this process. They mean nothing after a restart or on another machine.

## What "in sync" could mean

- **Standby (active–passive).** One daemon runs the pipeline. Others receive its state as it changes, with their sources stopped, and one takes over when the first stops. There's a single writer, so deltas are just "what changed, in order".
- **Partitioned.** Every daemon runs the pipeline, and each key belongs to one of them, as `Distribute` does across copies, but across machines. State for a key moves when its owner changes. This is close to idea 9 (`meep://` between daemons).
- **Active–active.** Every daemon handles any message and their states merge. That works only for state that merges by itself (counters, sets, last-writer-wins values): the conflict-free replicated data types (CRDTs). It can't work for `Batch`, `Zip` or `Interval`, whose state means "this one copy is doing this".

The store should be built for the first, with entries shaped so the second and third can come later for the modules where they make sense (Q409).

## Prior art worth borrowing from

- **Kafka Streams.** State stores are backed by a changelog: every change to a store is written to a log, and *standby replicas* read that log to stay warm, so failover doesn't have to restore from scratch. This is the closest match to what's asked. Borrow: one change format for the local log and for replicas.
- **Redis replication.** A replica gets a snapshot, then the stream of commands from an offset. If it falls too far behind, it gets a new snapshot. Borrow: snapshot plus "deltas from sequence N", and a snapshot whenever there's a gap.
- **Flink.** Keyed state and checkpoints, with barriers flowing through the dataflow so a checkpoint is consistent across operators, and incremental checkpoints. Borrow later, if a consistent cut across modules is needed (Q411).
- **Akka.** Persistence is event sourcing with snapshots. Distributed Data is delta-CRDTs: send only the change to a CRDT, not the whole thing. Borrow for active–active Bayes trees.
- **Orleans.** Each grain's state is stored by its identity, and only one activation runs at a time. A reminder that the identity of state matters more than its format (Q418).

## Options, layer by layer

### How a module holds its state

- **Save and restore hooks.** A module implements `Write(StateWriter)` and `Read(StateReader)` and keeps its fields as now. Easy to add, but it only gives whole snapshots: a delta needs the module to track its own changes.
- **Containers the store owns.** A module asks its context for `StateMap<TKey, TValue>`, `StateValue<T>` or `StateCounter`, which record what changed. Deltas come for free. Indexes that can be worked out again, such as `DueQueue` or Zip's arrival order, stay as ordinary fields and are rebuilt on restore.
- **Both.** Containers for what's replicated, hooks for anything else.

The hot path cost is an extra set insert per change ("this key is dirty"). Serialising happens off the hot path, on the module's own turn when the store asks for a flush, the way `FlushAsync` works now, so it doesn't race the module (Q410).

### What a delta is

- **An operation log.** Every change is an operation ("key K seen at T"). Simple to replay, but a busy Expect key seen a thousand times a second makes a thousand operations.
- **Changed entries.** The store keeps which entries changed since the last flush and sends each one's latest value, or a deletion. A key seen a thousand times between flushes costs one entry. Each flush is a frame: `(pipeline, epoch, sequence, entries…)`.

Changed entries fit far better: smaller, and the same frames serve as the local log on disk and as the stream to a standby (Q411). Each entry carries a hybrid logical clock stamp (wall time plus a counter, and the writer's daemon ID), which costs about 10 bytes, so last-writer-wins merges work later without changing the format.

### Encoding

| | Dependency | Size | Speed | Safe with data from peers | Old/new versions | Notes |
|---|---|---|---|---|---|---|
| **CBOR** (`System.Formats.Cbor`) | In the box, already used by subscriptions | Small | Good, not the fastest | Yes, it's self-describing and has no type names | Unknown keys skipped | Deterministic encoding (RFC 8949 §4.2) gives stable hashes for signing and comparing. A dump tool can read any frame without the types. |
| **MessagePack** (MessagePack-CSharp) | New package | Smallest of the general ones | Fast, source-generated | Only with its untrusted-data settings | Good with integer keys | Polymorphism through `Union` attributes, which plugins would have to register. |
| **MemoryPack** | New package | Small | Fastest | No: its own docs say it's for trusted channels only | Limited | Out for anything from a peer. |
| **Protocol Buffers** | New package and `.proto` files or attributes | Small | Fast | Yes | Best | Not self-describing; schemas to keep. |
| **Our own binary** | None | Smallest | Fastest | Only as safe as each hand-written reader | Whatever we build | Every reader is attack surface. |

I'd use CBOR, with modules writing through a `StateWriter`/`StateReader` of ours, so the encoding can be swapped if benchmarks say so (Q412).

### Compression

.NET 11 has Zstandard built in (`System.IO.Compression.ZstandardStream`, and `ZstandardDictionary` with `Train`). Brotli is also in the box but slow to compress; LZ4 isn't.

- **On a connection,** one Zstandard stream for its whole life, flushed after each frame. The compressor's window remembers earlier frames, so a key that changes again compresses to a few bytes. This is what `permessage-deflate` does for WebSockets, and it needs no trained dictionary.
- **On disk,** each log segment and snapshot is its own Zstandard frame.
- **Trained dictionaries** help small, separate payloads (exported deltas, or the first frames on a connection). They aren't stored in the output, so they need an ID and a way to be fetched. Worth measuring later, not building first.
- **Limits:** a frame below about 128 bytes goes uncompressed, and the reader caps the decompressed size of each frame, against decompression bombs.

(Q413)

### Storage at rest

- **Files:** `~/.meep/state/<pipeline>/` (made with `PrivateFolders`), holding a snapshot and an append-only log of frames, each with a checksum so a torn write at the end is noticed and dropped. Compaction writes a new snapshot when the log grows past the snapshot's size. About the same code as the wire format.
- **SQLite:** transactions and queries for free, a new dependency, and a second format beside the wire's.
- **An embedded key-value store** (LMDB, RocksDB, FASTER): fast, but a native dependency for each platform, and far more than this needs.

Files, since the log *is* the replication stream (Q421). How often to write and `fsync` is Q422; SD cards on the Pis wear with frequent writes.

### Messages inside state

Expect's last message per key, and anything that later holds messages without leases, needs messages written down with their families. That's the same groundwork as idea 6 (`Record` and `Replay`) and idea 9 (`meep://` carrying families between daemons), so it should be built once, as its own phase.

- **A message** is written as its type's identity (type name, and the plugin and version it comes from), its ID, `Created`, emitter, expiry as a UTC time, and its public content. Streamed bodies aren't kept.
- **Ancestors** are written once per snapshot or connection, by ID, and referred to by ID after that. A family shared by 10,000 keys costs its size once.
- **A stub** is an ancestor kept without its content: its ID, type, emitter, `Created`, and what was verified or narrowed there. A gate can still walk it; `fam.X.field` on it finds nothing. This is the "lineage without its content" from the to-do list.
- **The loader knows which ancestors a pipeline reads.** Expressions are compiled at load, so the names used in `fam.X` downstream of a module are known. Those ancestors could keep their content, and the rest be stubs (Q415).

Verifications are the tricky part: a `VerifiedMessage` that comes from another machine says "that machine checked this". Q416.

### Identity: which state is whose

`ModuleInfo.Number` is a position, which changes with edits. Live changes already match modules by name, then structure, then position (`ModuleMatcher`, step 8). The same matching can map state from one version of a pipeline to another, if a snapshot carries the text of the pipeline it came from (Q418).

### Time

State keeps times as UTC (Unix milliseconds), converted to and from `ModuleContext.Time` timestamps on save and restore: "due in 4 minutes" survives a restart; a timestamp doesn't. This depends on the clock being right. **The Pi 4 and Pi Zero have no real-time clock** (the Pi 5 has one, kept running while it's off by a battery): until NTP has synchronised, they start with the time they last saved (`fake-hwclock`), which may be hours behind. Restoring Expect's due times then would report every key missing at once, or none for hours (Q419).

### Security

Everything above travels over what's already there:

- **Permissions.** `meep.state.read` to take a pipeline's snapshot and follow its deltas, and `meep.state.write` to replace a pipeline's state, both scoped by pipeline name (Q260's scopes). Checked as `meep.daemon.*` are, on the daemon's API (Q417).
- **Transport.** A standby connects to the primary's `/ws`, answers the challenge with its own credential (as `DaemonClient` already does), and subscribes, as Synesthesia does for counts. TLS, the binding to the daemon's certificate and revocation all come with it. The standby pulls, so the primary needs no permission on the standby.
- **Files that travel.** `meep state export` writes a snapshot signed with the daemon's key (an SSH signature, namespace `meep-state`, as for pipelines and commits) naming the pipeline and epoch. `meep state import` checks it against an authority trusted here.
- **Reading data from a peer safely.** No type names from the wire pick what's built: a frame's entries are read by the module the store maps them to, with the module's own state version. The reader caps nesting, sizes and counts, and a module's reader that throws drops that module's state with a notice, not the pipeline.
- **Plugins.** Readers for a plugin's state types are held weakly, as `MessageJson`'s property cache is, so a plugin can still unload (goal 5).

## A sketch of the shape

```csharp
// In a module, at start:
_keys = context.State.Map<string, Watch>("keys");      // a StateMap; Watch implements IStateEntry<Watch>
_count = context.State.Value<long>("count");

// On a change:
_keys[key] = watch;                                    // marks "keys"/key dirty
_count.Value++;

// IStateEntry<T>: static abstract T Read(ref StateReader reader); void Write(ref StateWriter writer);
// StateWriter has WriteInt64, WriteString, WriteUtc(DateTime), WriteMessage(Message), WriteStub(Message), …
```

The store flushes each module on its own turn every so often (Q422), turning dirty entries into a frame: `{pipeline, epoch, sequence, hlc, modules: {statePath: {map: {key: value | deleted}}}, ancestors: […]}`. Frames go to the log and to any followers. A follower that sees a gap in sequence numbers asks for a snapshot.

## Order of work

Revised on 5 December 2026. You chose to get there through new verbs, each of which leaves machinery behind for the next:

1. **`Record` and `Replay`** (idea 6), designed in [record-replay.md](record-replay.md) from Q426. They need messages written down and read back with their families: this plan's old first phase, with the codec settled by Q412, Q413, Q415 and Q416 here.
2. **`Send "meep://…"` and `Listen "meep://…"`** (idea 9). The same codec over a connection between daemons, with the challenge, TLS and trust that `/ws` already has. This gives daemons a way to talk to each other that Raft and state can both use. Designed in [meep-transport.md](meep-transport.md) from Q449.
3. **The store, locally** (the old phases 2 and 3). `context.State`, snapshots, the log of changed entries, `meep state show` and `clear`, times as UTC with the clock check. I've put it before Raft because Raft needs the same things for itself, a log on disk with snapshots and compaction, and because `Change` should keep its machines in the store from the start (Q426 in record-replay.md). Designed in [state-store.md](state-store.md) from Q498.
4. **Raft, written ourselves.** Leader election and a replicated log (below). Designed in [raft.md](raft.md) from Q512.
5. **`Change` and `Check`.** State machines whose transitions go through Raft's log (below).
6. **Standby, built on Raft.** The old phases 4 and 5: Raft elects the active daemon; the others follow its state frames and take over when it's gone. The term is the frames' epoch. Designed and built in [standby.md](standby.md) from Q566.
7. **Merging.** As before: CRDT entries for Bayes trees and `Expect`, and keys owned per daemon. A key's owner can be chosen by rendezvous hashing over `StableHash.OfKey` and each daemon's id, so a daemon that leaves moves only its own keys (stable-hash.md, Q488).

## Raft, written ourselves

Raft is two things: an election, so every daemon agrees which one leads, and a log, so every daemon applies the same entries in the same order. Notes for when it gets its own design:

- **What it's for here.** Choosing the active daemon (standby and failover), and the log for anything every daemon must agree on: `Change`'s transitions, who's in the group, and later, which daemon owns which keys.
- **What it isn't for.** Every entry costs a round trip to a majority and an `fsync` on each of them, so busy module state (an `Expect` seeing thousands of messages a second) shouldn't go through the log. That goes from the leader to the others as state frames, stamped with the leader's term. A frame from an older term is refused, which fences off a leader that doesn't yet know it's been replaced.
- **It needs three.** A majority of two is two, so a pair of daemons can't elect a new leader once one fails. The Mac, strawberry and cranberry make three. A daemon could also join as a *witness* that votes and keeps the log but runs no pipelines, a good job for the Pi Zero.
- **The paper's core is short; these are where implementations go wrong,** so each needs a test of its own:
  - saving the term, the vote and new entries to disk *before* replying;
  - PreVote and CheckQuorum, so a daemon on flaky Wi-Fi can't keep forcing elections;
  - snapshots and `InstallSnapshot`, so the log doesn't grow forever;
  - adding and removing members one at a time, with the fix found after the thesis (a new leader commits an entry of its own term before any membership change);
  - clients that retry, given an ID and a serial number so a retried command isn't applied twice;
  - reads that must see the latest state (ReadIndex, or the leader's lease).
- **Built as a pure state machine,** as etcd's Raft is: no threads, sockets, disk or clock of its own. It takes messages and ticks in, and gives out messages to send, entries to save and entries now committed. Then a deterministic simulation can run thousands of seeded scenarios a second (dropped, delayed and reordered messages, partitions, crashes, restarts, disks that lose the last write) and check the safety rules after every step. That's how FoundationDB and TigerBeetle test theirs, and it suits Meep's pipeline clock.
- **Carried over `meep://`,** so a Raft message is a Meep message, signed and verified like any other.
- **Clocks** (your question, 5 December: should Raft's messages synchronise clocks?). Raft doesn't need clocks that agree: each daemon times its elections and heartbeats on its own steady clock. Only the leader's lease for fast reads assumes clocks *run* at about the same rate, which they do. Setting the computer's clock from Meep would be wrong: it needs root, fights `systemd-timesyncd` or `chrony`, and moves every other program's time too. NTP is also better at finding the *right* time, from several servers with years of filtering behind it, where a Raft leader is one clock that may be wrong itself. But heartbeats can *measure* each daemon's offset almost for free: the leader stamps its time, the follower answers with when it received and replied, and those four times give the offset to within half the round trip, a few milliseconds on a home network. That measurement is worth having:
  - a notice when a daemon's clock is more than a second from the others';
  - state frames sent live carry times as durations ("due in 4 minutes"), so a follower never depends on clocks agreeing;
  - a daemon whose clock isn't synchronised (a Pi just booted, or a network with no way to reach an NTP server) runs its *pipelines'* clock (`PipelineOptions.Time`, a `TimeProvider` of Meep's own) on the median of the other daemons' time until NTP takes over, leaving the computer's clock alone. The median, not the leader's, so one wrong clock can't move the others.

  So: measure through Raft, and correct only Meep's own clock, only while the computer's isn't synchronised. Reliable, because it never fights NTP; better than waiting only where NTP can't be reached.

## Change and Check

Built on 9 December 2026 to the answers below: see [change-check.md](change-check.md), which has the questions that came up while building it, from Q547.

From your notes:

- Scriptable finite state machines.
- Two required arguments for each message, the machine's name and its model, either of which can come from the message.
- Only the script side of what `Run` supports.
- The states, which states each can move to and from, and the scripts that read a message to pick the next state are defined above or below the pipeline, or included. Typically in templates, but can be inline.
- Emits the new state, or an error for a transition that isn't allowed.
- Models compiled ahead for fast evaluation.

And from your answer on 5 December: `Check` (and its first inflection) queries the current state of a machine that `Change` defines or refers to. A microwave's state is updated by messages reaching `Change`, and another branch or pipeline asks for it with `Check`, getting a `State` message with a value such as "Door open", "Door closed" or "Cooking". The machine's rules make `Change` emit an `InvalidTransition` error for a message that would take it from "Door open" to "Cooking" without going through "Door closed".

What I take from it, to check when it gets its own design: the *model* is the definition (`Microwave`, with its states and the moves allowed between them), and the *name* is one machine of that model (the kitchen's microwave, or an order's ID), so a pipeline can track thousands of machines of one model. Each machine's current state is an entry in the store (a `StateMap` from name to state, for each model). A `Check` in *another pipeline* means machines are shared beyond the pipeline that changes them, so they belong to a scope wider than one module's state, as the Bayes trees do (Q425); Raft would make that scope span daemons too.

With Raft, every daemon agrees on every machine's state. The *result* goes in the log ("order 1234: Paid → Shipped"), not the message, so followers apply it without running the script. Scripts then don't have to give the same answer twice: Lua's clock and random numbers are fine. Which daemon runs the script changed with substates and actions: see Q539.

### Substates, entry and exit

From your notes of 9 December 2026:

- A state can hold states of its own: substates.
- `Change` emits a `State` message, or an error for a transition that isn't allowed. A substate's value is the chain of state names from the root, joined by colons. A radio and CD player says `radio:station2` or `cd:track2` after a "next" message.
- A state can have any number of `entry` and `exit` actions. Each is a message, emitted apart from the `State` message, which is always emitted. For example, the message that tells the tuner to change station, or the CD player to go to the next track. Authors would usually handle them with `Tap`.
- `Check` takes the model and the name, and emits the same type of message as `Change`, with the same value for the current state.

A sketch, only to have something to point at. The syntax isn't settled, and a script could pick the next state where this uses `on`:

```
Machine RadioCD
    start radio
    radio
        start station1
        remember                          // coming back to radio returns to the last station (Q534)
        on "mode" -> cd                   // from radio or any station in it (Q535)
        station1
            entry Tune frequency=88.1     // an Action message, emitted on entering (Q546)
            on "next" -> station2
        station2
            entry Tune frequency=94.3
            on "next" -> station1
    cd
        start track1
        on "mode" -> radio
        track1
            entry Skip track=1
            on "next" -> track2
        track2
            entry Skip track=2
            on "next" -> track1

Listen "meep:///Buttons"
    Change "RadioCD" name=msg.Device as Radio
        Where msg is State
            WriteLine "{msg.Name} is now {msg.Value}"

Tap Radio
    Where msg is Action and msg.Name == "Tune"
        Send "serial:///dev/ttyUSB0" text="tune {msg.frequency}"
```

"next" in `radio:station2` emits an `Action` named `Tune` and then `State` `radio:station1`. "mode" from there exits `station1` and `radio`, enters `cd` and `track1`, emits `Skip`, then `State` `cd:track1`. "mode" again returns to `radio:station1`, because `radio` remembers.

### What substates and actions bring with them

They're well-trodden: they're Harel's statecharts, as in UML and W3C's SCXML. Those settle most of the questions below, and I've followed them where they fit. What changes for Meep:

- **A machine holds more than one name.** With `remember`, a machine keeps the last substate of each state that remembers, as well as where it is. That's a small map in the store's entry, and in the log entry for each transition.
- **Entering a state that has substates** needs a rule for which one (Q534).
- **A message can be handled at more than one level.** "mode" belongs to `radio`, "next" to each station. The innermost state that handles it wins (Q535). Its scripts run in turn, so a deep machine runs more script for a message than a flat one.
- **A message nothing handles** isn't an invalid transition: `State` comes out unchanged (Q536). An invalid transition is a script picking a state the model doesn't allow.
- **One transition can exit and enter several states,** each with its actions, in an order the author can rely on (Q537, Q538).
- **`Change` now emits several messages for one,** and they have to come out together or not at all. If an action can't be made, nothing is emitted and the state doesn't move (Q538).
- **Actions are side effects, and Raft repeats things.** Followers apply transitions without emitting anything, or the tuner would be told once per daemon. Which daemon emits, and what happens when it dies between saving a transition and emitting its actions, is Q539. This is the biggest change from the 5 December note: the daemon that got the message, not the leader, should run the script.
- **Editing the model** can leave a machine in a state that no longer exists (Q540). Daemons in a Raft group must agree on which model they run.
- **`Check` emits `State` and never actions,** so a `Tap` under `Check` sees no tuning. A machine no message has reached yet needs an answer (Q541). `Check` reads the daemon's own copy, which can lag the leader by a commit; a `consistency=leader` option can come with ReadIndex, which Raft has now.
- **Matching a state by its prefix** needs a helper: `radio` should match `radio:station2` but not `radiohead` (Q542).
- **Left out:** parallel regions, where a statechart is in two states at once (Q543); states named by data, such as 100 presets (Q544); and actions that feed back into the machine (Q545).

### Questions on substates and actions

Numbered from Q534. Please answer inline.

**Q534.** Entering a state that has substates: which substate?

- **Its `start` substate, always.** Simple, but switching back to the radio forgets the station.
- **Its `start` substate, unless the state says `remember`,** in which case the one it was last in (shallow history). One level only: `remember` on each state that wants it.
- **Remember all the way down** (deep history) as well, with `remember=all`.

The second. The radio example wants it, and it's one name per state that remembers. Deep history can come when a model wants it. A move can always name a substate outright (`-> radio:station2`).

**Answer:** Second option.

**Q535.** A message that more than one level could handle: which one does?

- **The innermost first.** The current leaf's script or moves are tried; if they pick nothing, its parent's are, and so on to the root.
- **The leaf only.** Every station would have to repeat "mode".
- **The outermost first,** so a parent can override its children.

The first, as in UML and SCXML. Parents hold what's common, like "mode" and "power", and a substate can still handle a message differently from its parent.

**Answer:** The first.

**Q536.** A message that no state picks a move for?

- **`State` comes out unchanged,** with `Changed` false, and no actions.
- **An `InvalidTransition` error.**
- **Nothing comes out.**

The first. You said `State` is always emitted, and a button pressed at a moment it means nothing ("next" while off) isn't a fault. `InvalidTransition` is kept for a script that picks a state the model doesn't allow, or one that doesn't exist. A model that wants an error for an unhandled message can say so on its root.

**Answer:** The first.

**Q537.** Which states a move exits and enters, and what a move to itself does.

- **Exit up to the nearest state the two have in common, then enter down to the target,** without exiting or entering that common state. `radio:station1` → `radio:station2` exits and enters only the stations; → `cd:track1` exits `station1` and `radio`, then enters `cd` and `track1`. A move from a state to itself exits and enters it, so its actions run again.
- **The same, but a move to itself does nothing.**
- **Always exit and enter from the root.** Simple, but every move retunes everything.

The first, as UML's local transitions do. A move to itself running its actions is how "play this track again" works; a script that wants nothing to happen picks no move.

**Answer:** The first.

**Q538.** The order of what comes out, and when.

- **Exits innermost first, then entries outermost first, then `State` last, all after the transition is saved.** If any action can't be made, nothing comes out, the state doesn't move, and an error says why.
- **`State` first, then the actions.**
- **Each message as soon as it's made.**

The first. `State` last means "it's done": whatever acts on the actions has had them first. Saving first means no one acts on a transition that's lost in a crash.

**Answer:** The first.

**Q539.** With Raft, which daemon runs the script, which emits, and what if it dies between the two?

- **The daemon that got the message.** It runs the script against its copy of the machine and asks the leader to commit "from `radio:station2` to `radio:station1`, under this model". The leader commits it only if the machine is still in `radio:station2`; otherwise the daemon runs the script again on the new state. Once committed, that daemon emits the actions and `State`. Others apply the move and emit nothing. If it dies after the commit and before emitting, the actions are lost: at most once.
- **The same, but at least once:** a new leader emits actions whose daemon didn't confirm them. The tuner may be told twice.
- **The leader runs the script,** as the 5 December note said, and sends the results back to the daemon that asked.

The first. The script runs where the message is, the leader needs no Lua and no model, and Raft's log stays small, as Kafka's KRaft keeps its own. Every action carries the transition's ID, so an outlet that must not repeat can drop a second copy if at-least-once is added later. Many messages for one machine at once can make a daemon try again; that's fine for buttons and orders, and a hot machine is better kept on one daemon.

**Answer:** The first.

**Q540.** The model is edited while a machine is in a state the new model doesn't have.

- **Move it to the nearest state that still exists, entering its `start` substate, and say so** with a `ModelChanged` notice and a `State`. No exit actions run, since the old states are gone.
- **Refuse to load the new model** while any machine is in a removed state.
- **Leave it there** until a message moves it.

The first. It keeps a live edit live, and the notice says which machines moved. Remembered substates that no longer exist are forgotten. Daemons in a Raft group check that they run the same model, by its hash, and a commit under another model is refused.

**Answer:** The first.

**Q541.** `Check` on a machine no message has reached.

- **The `start` state, with `Changed` never set.** It's where the machine would be.
- **An `UnknownMachine` error.**
- **Nothing.**

The first. Machines of a model exist from the moment they're named, as rows of a table do with a default. A pipeline that needs to know can test whether `Changed` is set.

**Answer:** The first.

**Q542.** Reading a state's value.

- **`msg.Value` is the whole chain, `msg.Path` its names as a list, and `msg.In("radio")` tests by whole names,** so it's true for `radio:station2` and false for `radiohead`. State names can't contain colons.
- **The string alone.**

The first. A string compared by prefix would be wrong in the way that's hardest to notice.

**Answer:** The first.

**Q543.** Parallel regions, where a statechart is in two states at once (playing the radio while an alarm is set)?

- **Not now.** Two machines with the same name and different models do the same job, and each keeps a single chain.
- **Now.** `State` would carry several chains.

Not now. One chain per machine is what your colon form needs.

**Answer:** Not now and probably not ever. Those scenarios would be handled by separate machines.

**Q544.** States named by data, such as 100 radio presets?

- **Not now: every state is declared.** A parent's script can still pick `station{n}`, as long as `station{n}` is declared.
- **A declared pattern of substates,** such as `station{1..100}`, sharing one set of actions that read the number.
- **Extended state:** values kept with the machine (a station number, a volume), as UML allows.

Not now. The second is the likely next step, and needs only a rule for naming. Extended state would bring back what Q424 took out, a script keeping state of its own.

**Answer:** Not now.

**Q545.** Can an action move the machine again, as a statechart's completion transitions do?

- **No. Actions only go out.** A pipeline that wants to feed one back writes that into the Meeplang, where it can be seen.
- **Yes,** with a limit on how many moves one message can make.

No. One message, at most one move, which keeps each commit simple and a loop impossible.

**Answer:** No.

**Q546.** What an action is.

- **An `Action` message,** with its `Name`, the state it came from, whether it was entry or exit, the transition's ID, and fields written as a module's parameters are (`entry Tune frequency=94.3`), with holes for the message (`{msg.Station}`). Its parent is the message that caused the move.
- **Any message type the model names,** made as `Render` or a script would make it.

The first. One type that `Where` and `Tap` can sort by name, which a model can write without code. A script can still make a richer message from it below the `Tap`.

**Answer:** The first, the rest of the pipeline would change the type.

## Questions

**Q409.** Which kind of "in sync" first?

- **Standby (active–passive):** one writer; others follow and take over.
- **Partitioned:** keys owned by daemons, state moving with ownership.
- **Active–active:** every daemon writes, and states merge.

I'd build standby first, with entries carrying clock stamps so merging can come later for the modules where it makes sense. It's also what a restart needs, so the local half pays off at once.

**Answer:** Standby first.

**Q410.** How should a module hold its state?

- **Save and restore hooks:** fields as now, snapshots only.
- **Containers from the store** (`StateMap`, `StateValue`, `StateCounter`) that track changes, with indexes rebuilt on restore.
- **Both.**

I'd give the containers, so deltas need nothing from each module, and keep hooks out until a module needs one. Plugins get the same containers through the SDK.

**Answer:** Containers.

**Q411.** What's in a delta?

- **Every operation,** in order.
- **The latest value of each entry that changed** since the last flush, or its deletion, in a numbered frame.

Changed entries: a busy key costs one entry per flush, and one format serves the disk and the wire. Each module's frame is consistent in itself, but not with the modules around it: a message between two modules at the time of a snapshot belongs to neither. A cut consistent across modules (Flink's barriers) can come later if a pipeline needs it.

**Answer:** Changed entries.

**Q412.** Which encoding?

- **CBOR** through `System.Formats.Cbor`: in the box, already in use, deterministic, safe and readable without types.
- **MessagePack:** faster and a little smaller; a new dependency with careful settings for untrusted data.
- **Protocol Buffers** or **our own binary.**

CBOR, behind our own `StateWriter`/`StateReader`, and benchmarked in phase 1 against MessagePack so we know what it costs.

**Answer:** CBOR.

**Q413.** Compression?

- **Zstandard** (in .NET 11): one stream for a connection's life, flushed per frame; a frame per segment on disk; nothing below 128 bytes.
- **The same, plus trained dictionaries** from the start.
- **Brotli,** or **none**.

Zstandard without dictionaries first; try dictionaries for exports once there are real frames to train on.

**Answer:** Zstandard without dictionaries. Try trained dictionaries later (add to `ToDo.md`).

**Q414.** What happens to messages a module holds *with leases*: a part-filled `Batch`, or a `Zip` waiting for a partner?

- **They aren't state.** They live and die with their leases. A queue redelivers what wasn't acknowledged; an HTTP caller whose daemon died sees the connection drop. A standby starts with an empty batch.
- **They're saved as stubs without leases,** and the standby emits them when it takes over. A queue would then deliver some twice: once redelivered, once from state.
- **A choice per module.**

I'd leave them out. A lease is a promise to someone outside, and only the process that made it can keep it. Batch and Zip keep only what isn't in flight (none, today).

**Answer:** Leave them out.

**Note, from Q505 in state-store.md (8 Dec 2026):** this still holds for messages *with* leases, but not every message has one. A message from an `Interval`, a `Watch` or a `Fetch` carries no lease, so nothing outside would send it again, and a crash lost it for good. So Batch and Zip now save the messages they hold that carry no lease, and after a restart a batch starts with them and Zip waits again with them, its `within` counted from the restart. Messages with a lease are still left out. It's at least once: a crash after a batch or pair goes out and before the next flush sends its saved messages again.

**Q415.** How much of a held message's family is kept (Expect's last message per key)?

- **All of it.** Simple, and what's in memory today, but a large HTTP request and everything before it, 10,000 times.
- **The message's own content, and stubs for its ancestors** (ID, type, emitter, time, what was verified or narrowed).
- **The second, plus content for any ancestor the pipeline names in a `fam.X` below the module,** which the loader can work out.

I'd take the third. It keeps what a pipeline can actually read and nothing else, and the same rule would cut Expect's memory now, before anything is saved (the to-do item from Q379).

**Answer:** Third option.

**Q416.** A verification that comes in another daemon's state ("that daemon checked this credential"): what does it count for here?

- **Checked again here, where it can be.** Credentials, grants and certificates carry their own signatures, so this daemon checks them against its own trust store, revocations included. A connection proof answered a challenge only the other daemon issued, so it counts only if the sending daemon's credential holds a new `meep.state.vouch`. Otherwise it's narrowed to nothing, like untrusted input.
- **Taken on the sender's word,** since the sender passed `meep.state.read` checks to get here. Simpler, but one daemon's trust store then stands in for another's.
- **Always narrowed to nothing.** Safe, but a `Missing` restored from state could never pass a gate.

I'd take the first. It's where Q276 and Q324 lead.

**Answer:** First option, check the credentials again.

**Q417.** Permissions and direction?

- **`meep.state.read` and `meep.state.write`, scoped by pipeline;** a standby pulls from the primary with `read`; `write` only for `import` and for a daemon pushing to another.
- **One permission,** `meep.state`.
- **No new permission:** `meep.daemon.observe` to read, `meep.daemon.control` to write.

The first. State holds message content, which `observe` doesn't otherwise give a whole copy of.

**Answer:** First option, new `meep.state.read` and `meep.state.write` permissions.

*Note, 10 December 2026 (standby.md, Q579):* a standby follower doesn't need `meep.state.read`. Membership of the Raft group is what lets a daemon follow, checked by the key it proves itself with: a member already sees every machine's state through the log, and someone with control of the group made it a member. `meep.state.read` and `.write` still guard `meep state show` and `clear` through the daemon's API.

**Q418.** How is a module's state matched to the module, across edits and between daemons?

- **By `ModuleMatcher`:** a snapshot carries the text of the pipeline it came from, and the receiver matches modules as a live change does, then keeps the state only where the verb and the parameters that shape the state (`by=`, the number of `Distribute` copies) are unchanged. A module named `as X` always matches.
- **Only when the texts are identical** (by hash), otherwise nothing.
- **An explicit `@state=key` modifier** on each module.

The first: it's already how live edits keep state, and it reports what it dropped.

**Answer:** First option.

**Q419.** Restoring times when the clock may be wrong.

- **Hold restored timers until the clock is synchronised** (on Linux, the kernel's `adjtimex` reports it; macOS is always assumed synchronised), or for up to 2 minutes, then go ahead with a notice.
- **Trust the clock.**
- **Restore times relative to the restart,** ignoring the time the daemon was down. Safe, but a key that went quiet while the daemon was down would only be missed late.
- **The first, and once Raft is there, take the time from the other daemons** while this one's clock isn't synchronised: see "Clocks" under Raft.

The first now, and the last when Raft comes. It's for all the Pis: the Pi 5 has a real-time clock, but it keeps time while unplugged only with its battery fitted, and blackberry's started at 1970 after being unplugged on 5 December.

**Answer:** First option for now. Revisit after Raft is done.

**Q420.** What does `Interval` do after a gap (a restart, or a standby taking over)?

- **`missed=one`** (the default): one tick at once for whatever was missed, then on schedule, like `anacron`.
- **`missed=skip`:** carry on at the next tick due.
- **`missed=all`:** every missed tick, at once.

And its numbers: a tick's number counts periods since it started, so a gap shows as a jump. I'd take `one` as the default, with the others available, as a daily `Interval` that missed 06:30 should still run once. `Interval` also starts keeping the time of its last tick, as asked.

**Answer:** `one` as the default, and make the others available to choose.

**Q421.** Storage at rest?

- **Snapshot and log files** in `~/.meep/state/<pipeline>/`.
- **SQLite.**
- **An embedded key-value store.**

Files: the log is the replication stream, so there's one format to get right.

**Answer:** Files.

**Q422.** How often is state written locally?

- **At each flush, every second by default,** `fsync`ed, set per pipeline (`#state flush=5s`), so a crash loses at most that.
- **On every change.** Far too slow, and wears SD cards.
- **Only on a clean stop.**

The first. A standby follows at the same rate, or a little faster if asked (`flush=100ms`).

**Answer:** First option, with modifiable default.

**Q423.** Which pipelines save state, and can a module opt out?

- **Daemon-run pipelines save by default; `meep run` doesn't unless given `--state`;** a module can say `@state=none` (forget on restart, as now) or `@state=local` (saved, not sent to others).
- **Everything saves by default.** A `meep run` of an `Interval` would then carry on its count from last time, which would surprise.
- **Nothing saves unless asked.**

The first. It changes Q387's answer for daemon pipelines, which seems to be the point.

**Answer:** First option.

**Q424.** Lua scripts: Q344 chose a fresh environment for each run, so scripts can run side by side. With a store, should they get a `state` table after all?

- **Yes, as a `StateMap`** that a script reads and writes by key (`state.get`, `state.set`), safe across the parallel runs because the store takes the writes, last one wins.
- **No,** scripts stay stateless; a pipeline uses a module for state.

I'd say yes, but later, after phase 3: it's the most flexible state there is, and the riskiest to read from a peer.

**Answer:** No, I think scripts should remain stateless, the state should come from the message.

**Q425.** Bayes trees: they're already saved, by file, and shared across pipelines.

- **Leave them as files now,** and in phase 6 make their counts per-daemon counters, so several daemons can learn and merge.
- **Move them into the store** now, as state belonging to whichever pipeline saves them.

Leave them. They're shared between pipelines, so they're a resource more than one module's state, and they're the one thing that merges well, which is phase 6.

**Answer:** Okay, leave them as files for now.

## After your answers

Answered 5 December 2026. You took my recommendation on every question but Q424, where scripts stay stateless; Q413 and Q419 came with things to do later. Nothing is built yet, since `Record` and `Replay` come first. What the answers changed:

- **Q413.** Trained dictionaries are in `ToDo.md` (Pipeline state), to try later.
- **Q415.** [record-replay.md](record-replay.md)'s Q428 now uses the same rule for recordings: stubs, with content for the ancestors the pipeline names in `fam`.
- **Q416.** record-replay.md's Q436 now says how it applies to recordings: credentials and grants are checked again here, and a recording's signature vouches only for what can't be.
- **Q418.** record-replay.md's Q435 follows it: `ModuleMatcher` stands `Replay` in for recorded modules.
- **Q419.** Waiting for a synchronised clock for now; taking time from other daemons is in `ToDo.md`, to revisit after Raft.
- **Q420.** `missed=one` by default, with `skip` and `all` to choose.
- **Q422.** A flush every second by default, set per pipeline.
- **Q424.** Scripts stay stateless; their state comes from the message. For `Change`, that means its script is given the machine's current state with the message, and returns the next state, rather than keeping anything itself.

## Found along the way

- **`Distribute` picked lanes with `StringComparer.Ordinal.GetHashCode`, which .NET randomises in each process.** The same key went to a different lane after a restart, or on another daemon. Fixed on 8 December 2026: `StableHash` in the SDK hashes keys with XXH3 over their text in UTF-8, and ids over their bytes, and picks a lane by jump consistent hashing. The state store and Raft can use it too. See stable-hash.md (Q486–Q489).
- **`DueQueue` and Expect's `SeenAt` and `Since` are process-local timestamps;** Expect already keeps `SeenUtc` beside one of them, which shows the way.
- **`Interval`'s count is a local variable,** so even a live change keeps it only because the loop keeps running (Q121). It moves into the store.
- **`Message.Created` reads `DateTime.UtcNow`,** so ordering by it across daemons is only as good as their clocks. The clock stamps in Q411 order state changes; nothing should order messages from two daemons by `Created` alone.
- **Expect's memory isn't counted.** The store can count the bytes each module holds as it writes them, which answers the other half of the to-do item.

## Ideas while planning

- **Moving a running pipeline:** `meep move Orders to strawberry` sends a snapshot, follows with deltas until caught up, stops the sources here and starts them there. It falls out of phases 4 and 5.
- **Meep watching Meep:** a standby could decide to take over with an `Expect` on the primary's heartbeat. Failover written in Meeplang.
- **State as a timeline:** the log is a recording of every module's state, so with idea 6's `Record`, a pipeline could be wound back to 14:02 and replayed against the `pending` branch.
- **Synesthesia** could show a module's state (Expect's keys, and when each is next due) in its inspector, from a `state` subscription.
- **Learn everywhere, classify anywhere:** Bayes counts from both Pis and the Mac merged as counters (phase 6).

## Sources

- [What's new in .NET 11 libraries](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-11/libraries), [`ZstandardStream`](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.zstandardstream) and [`ZstandardDictionary`](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.zstandarddictionary). The API is marked preview.
- [MemoryPack](https://www.Github.com/Cysharp/MemoryPack): trusted data only, by its own account.
- [MessagePack-CSharp](https://github.com/MessagePack-CSharp/MessagePack-CSharp).
- .NET CRDT libraries, for phase 6: [YDotNet](https://feed.nuget.org/packages/YDotNet) (Yrs), [LoroCs](https://www.nuget.org/packages/lorocs) (bare bindings so far), [Crdt](https://www.nuget.org/packages/Crdt) (pure C#). For counters and last-writer-wins maps, our own few hundred lines would do.
