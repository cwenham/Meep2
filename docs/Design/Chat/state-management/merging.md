# Merging: several daemons writing the same state

Written 10 December 2026, on the branch `claude/merging-18347d` from `main` at 2dc1863. Step 7, the last, of the order of work in [state.md](state.md). Questions are numbered from Q587. As for steps 4 to 6, I've built to my recommendation on each question, and I'll change it to your answer. Please answer inline.

## What's settled

- **state.md, "What in sync could mean".** Standby has one writer. Partitioned gives each key one owner. Active–active lets every daemon write, and works only for state that merges by itself: counters, sets and last-writer-wins values, the conflict-free replicated data types (CRDTs).
- **state.md, "What's held today".** Bayes trees merge: their counts add up. `Expect` merges in part: "last seen" is last-writer-wins, but only one copy should report `Missing`. `Interval`, `Enumerate`, `Batch` and `Zip` don't merge at all.
- **state.md, line 60, and state-store.md, "Room for what's next".** Each entry already carries the time it was written. Step 7 widens that to a hybrid logical clock stamp and the writer's daemon ID, with a kind of entry for counters and for last-writer-wins values.
- **Q425.** Bayes trees stayed in their own files until this step, which makes their counts per-daemon counters.
- **stable-hash.md, Q488.** A key's daemon is chosen by rendezvous hashing over `StableHash.OfKey` and each daemon's ID, so a daemon that leaves moves only its own keys.
- **Prior art.** Akka's Distributed Data: delta-CRDTs, sending only what changed. state.md's sources say that for counters and last-writer-wins maps "our own few hundred lines would do", and they did: about 600 lines in the SDK.
- **standby.md.** A pipeline opts in under `defaults` (Q566); followers pull over an inbox of their own (Q572); membership of the group is the gate (Q579); `@state=local` changes never leave the daemon (Q580); a pipeline in no group runs as usual (Q578).

## The shape

```
daemon A (pipeline running)                          daemon B (the same pipeline running)
  modules write counters and latest values             modules write counters and latest values
  PipelineStore ── each flush ──► StateFeed ── @merge ──► MergePuller ──► merged into B's containers,
                   (frame, on disk)            (B pulls from A,             on each module's turn
                                                and A from B)               (and written to B's own log)
```

- **A pipeline opts in** with `merge = on` under `defaults` (Q587). Every member of the group that loads it runs it: there's no leader for it.
- **Containers that merge.** Two new kinds of container, beside `StateMap` and `StateValue`: `StateCounters<TKey>`, a counter for each key that every daemon adds to, and `StateLatest<TKey, TValue>`, a value for each key where the latest write wins (Q588). Every write is stamped with a hybrid logical clock and the daemon's ID (Q589). Plain maps and values don't merge: they stay on the daemon that wrote them.
- **Merging is pulling.** Each member running the pipeline connects to every other member's new `@merge` inbox (Q590). It gets that member's whole merged state first, from the member's own files, as a standby follower would, and then each frame as it's written. What comes in is merged into the running containers on each module's own turn, and written to the local log like any other change, so it's passed on one hop (Q591).
- **Owners.** A key has one owner among the group's voters, by rendezvous hashing (Q592). An owner that can't be reached is stood in for by the next in line (Q593). Ownership doesn't move any state: every member already has every key's state (Q594). It decides who acts on a key, such as reporting it missing.
- **Expect** keeps its keys as latest values, ranked by when each was last seen or reported missing, and only the key's owner reports `Missing` and `Late` (Q595).
- **Learn and Classify** in a merged pipeline keep their trees as counters in the pipeline's own state, not in files (Q597). Every daemon's counts add up, so `Classify` gives the same answer everywhere once they've merged.
- **Verbs that can't merge** are refused in a merged pipeline unless they say `@state=local` or `@state=none` (Q598).

### Entries on disk and on the wire

A container's chunk is the same as before, `[number, verb, inflection, name, shape, version, entries…]`, and so is each entry, `[key, value, when written]`. Only the value is new:

| Kind | Value |
|---|---|
| Counters | `[[daemon, added, taken away], …]`: one triple for each daemon that has written the key. The total is the sum of every daemon's added less every daemon's taken away. |
| Latest | `[rank, clock ms, clock count, daemon, removed, value]`. A removal is kept as a tombstone, with `removed` true and no value, so it isn't a deletion to the store (Q596). |

Merging takes, for counters, each daemon's larger `added` and larger `taken away`; for latest values, the one with the highest `(rank, clock ms, clock count, daemon)`. Both are joins: the order things arrive in, repeats and gaps healed later make no difference. The local log keeps writing an entry's whole value when it changes, so opening the store, which keeps each key's last entry, still gives the right state.

A frame of the local log is what's sent, as for standby. On the far side, the chunks of plain containers are passed over; only merging containers are merged.

## What was built

### The files

- **`Meep2.SDK/State/HybridClock.cs`** (new): `HybridStamp` (wall-clock milliseconds and a count) and `HybridClock`, which stamps writes and moves on past stamps it sees from other daemons.
- **`Meep2.SDK/State/Crdt.cs`** (new): `PnCounter` and `LatestValue<T>`, the pure merge rules, with no store, which the property tests check.
- **`Meep2.SDK/State/StateCounters.cs`** and **`StateLatest.cs`** (new): the containers. `Merged` tells the module when a key changed by merging. `StateLatest.Rank` orders values before the clock does (Q595).
- **`Meep2.SDK/State/StateOwners.cs`** (new) and `StableHash.Rendezvous`: who owns a key, and who stands in.
- **`ModuleState`**: `Merges`, `Replica`, `Owners`, `Clock`, `Pipeline` (state the pipeline's modules share, for trees), `Counters` and `Latest`.
- **`Meep2.Codec/State/SavedState.cs`**: `SavedContainer.MergeInto`, which merges a peer's chunk into a running container.
- **`Meep2.Runtime/State/Merging.cs`** (new): `IMergeGroup`, which the daemon gives a pipeline that says `merge = on`, and what the pipeline gives it back: its feed, the hash of its text, and a way to merge what comes in.
- **`Pipeline`, `PipelineStore`**: joins the group once its store is open; merges chunks on each module's turn; keeps chunks for containers not opened yet and merges them when they are.
- **`Meep2.Meeplang`**: `merge = on`, refused with `standby = on`; `Batch`, `Zip`, `Interval` and `Enumerate` refused in a merged pipeline unless `@state=local` or `@state=none` (verbs say so with `[StateMerges(false)]`).
- **`Meep2.Modules`**: `Expect` opens `StateLatest` when its pipeline merges, and checks ownership before reporting; `BayesTree` can be backed by counters, and `Trees.Open` gives one backed by the pipeline's state when it merges, taking the file in once if there is one.
- **`Meep2.Daemon/Merge/`** (new): `MergeHost` (the `@merge` inbox, owners from Raft's configuration, status) and `MergePuller` (one member's state, pulled into one pipeline). The bodies are `StandbyFrame`s, with a kind of their own.
- **The daemon and CLI**: `meep raft status` lists merged pipelines and their peers; `meep state show` says which containers merge, and how many keys are owned here; JSON `merging` on `GET /raft`.

### Tests

- **`MergeTests`**: property tests, over thousands of random cases, that merging counters and latest values is commutative, associative and idempotent, both as the pure rules and through the containers' own encoding; tombstones; the clock.
- **`StateOwnersTests`**: a member that leaves moves only its own keys, and one that joins takes keys only for itself; shares are even; stand-ins.
- **`MergeSimulationTests`**: a merging layer (`SimMerge`) over the Raft simulation, with joins, leaves, crashes and partitions. At each change of voters it checks that only the keys of members that left or joined change owner. At the end it checks that every member's counters agree, that each member's part is what it counted, and that each key has one owner. 150 seeds: 113,381 writes, 684,794 deltas merged, 453 configurations committed, 1,125 changes of voters seen by members and 57,256 keys moved in them, all converged, in 9 s.
- **`MergeDaemonTests`**: three voters in this process, whose pipelines start a second apart, as on machines started by hand. Bayes counts learned on each merge, and `Classify` gives the same answer on each. An `Expect` reports each key missing from one daemon only, its owner. When every key then turns up on one daemon, each `Late` comes once, from the daemon that reported it missing. A live change on one member stops it merging with the two on the old text, in both directions; it merges with one that starts with the new text, and with the last once that changes too. 16 runs out of 16 passed after the fixes below.
- The full suite: 1,458 of 1,467 passed. The 9 failures were the known-flaky TLS and `meep://` deadline tests, and `Detach`, all timeouts under load, and the Expect daemon test (fixed since). Each passed on its own.

### On the Pis

10 December 2026. strawberry (Pi 4) led, huckleberry (Pi 4) and cloudberry (Pi Zero 2 W) were voters, and lingonberry (Pi Zero 2 W) a witness. Test daemons ran on port 7390 with their own `MEEP_HOME` in `~/meep-bench/merging`, removed afterwards; the installed daemons weren't touched. Every Pi ran two merged pipelines: `topics` (`Learn` and `Classify`, `min-training=3`) and `heartbeats` (an `Expect` of 12 listed keys, `every=4s`).

| What | Result |
|---|---|
| Each Pi taught a different topic: Science (6), Cooking (6), Sport (6), Science (2) on the witness | the same 29 counters and 4 writers on every Pi; `Classify` gave Science 0.893282515483564 and Cooking 0.8622704313214313 on all four, to the last digit |
| Keys owned | 7, 3 and 2 on the voters, none on the witness |
| Every key seen on one Pi, then missing | each key `Late` once and `Missing` once, from its owner, whichever Pi saw it, the witness included |
| `kill -9` of cloudberry | 7 s later its 2 keys were stood in for (8 and 4); each reported once, by the stand-in |
| cloudberry back | ownership 7, 3, 2 again; merging with it 17 s after its pipelines started (a Pi Zero takes about 13 s to start them) |
| cloudberry missed 7 documents while down | after it came back, all four gave the same new answers (Science 0.890760156472424, Cooking 0.9216362509878183) |
| `meep raft remove` cloudberry, then `meep raft add` | 8 and 4 while it was out, 7, 3, 2 after; each key reported once throughout |
| Errors | none |
| Daemon RSS with both pipelines | 207 MB (strawberry), 198 MB (huckleberry), 174 MB (cloudberry), 199 MB (lingonberry) |

A daemon that starts its pipelines well before the others stands in for every key until they do: strawberry reported all 12 keys missing once when it ran alone for 6 s. That's Q593 at work.

### Found along the way

- **A storm of `Missing`.** The first Pi run reported one key 166 times in a minute. `Expect` ranked a key's record by when it was seen or first expected. A daemon whose pipeline started later expected its listed keys from its own start, so its fresh record outranked the owner's report, which undid it, and the key was reported again, and again. Fixed: a record ranks by when the key was seen or reported missing, so one where nothing has happened yet ranks lowest. The in-process test now starts its pipelines a second apart, which catches it.
- **Every daemon reporting at the start.** A member not heard from yet counted as away at once, so while the links connected, each daemon stood in for every key. Fixed: a member gets `merge-away` from when its link started before it's stood in for.
- **`Late` refused.** A `Late` found while merging another daemon's record was emitted from the merge, on the module's turn but outside `HandleAsync`, which the runtime refuses. Fixed: it's kept and emitted at a flush asked for at once.
- **A link that never answers.** A puller had no limit on connecting or on waiting for frames, so a half-open connection could stall it for good. Fixed: a link that's quiet for `merge-away` is dropped and made again; the member sends something every second.
- **Not found:** twice early on, a daemon test's daemons didn't stop: a pipeline never finished stopping. It didn't come back in about 40 runs since, with and without tracing, and the cause wasn't found. Worth watching.
- **State in the wrong module after a live change** (found and fixed 23 December 2026). The hash of the text (Q599) was worked out once, as the pipeline started, so after a live change a member went on merging with members on the old text. Chunks name modules by number, and the numbers had moved: with an `Expect` added above another, each side's keys went into the other's `Expect`. A member that started with the new text was refused. Now the hash follows the text, and connections end in both directions when it changes. Members reading this daemon's state are cut off once the new text's snapshot is written, as standby's followers are (`StateFeed.Restart`), and the daemon checks the hash again by the text its files are numbered by before it serves them. A link pulling from another member joins again as soon as it sees the change, within a heartbeat (1 s), and nothing is merged during a change, or from a link joined under another text. Chunks held for a container not opened yet are dropped, since the whole state comes again. A member that was refused asks again within 5 s.
- **Included files weren't in the hash** (the same day). An edit to a template in an `#include`d file moves the numbers too, with the pipeline's own text unchanged. The hash now covers included files, in the order they're included, but not their paths, which may differ between machines. Opening saved state had the same gap: after a restart with only an included file changed, state stayed under the old numbers. It's now matched to the new ones, as for any edit.
- **A live change to `merge = on` did nothing, and nothing said so** (24 December 2026). A pipeline joins its group as it starts, and leaves as it stops. Worse, `meep list` went by the text, so it said a pipeline merged once `merge = on` was added, and that it didn't once it was taken out, when neither was so. Now it goes by what the pipeline does, and the change says that it waits for a restart, to whoever made it and in the daemon's log. Joining and leaving live is possible, but every container a module has open would have to change what it keeps for each write, for something done once.

## Questions

**Q587.** How a pipeline says it merges.

- **`merge = on` under `defaults`.** Every member of the group that loads it runs it and merges with the others that do. It can't also say `standby = on`.
- **Per module, with `@state=merge`.**
- **The group's configuration lists merged pipelines.**

The first, as for `standby = on` (Q566): a pipeline either has one writer or many, and the text says which. A module that shouldn't merge still says `@state=local`.

**Answer:** The first.

**Q588.** Which state merges.

- **Only containers made to merge:** `StateCounters` (a counter per key) and `StateLatest` (the latest value per key). `StateMap` and `StateValue` stay on the daemon that wrote them, as `@state=local` would.
- **Every container, last writer wins per entry.** Any verb would merge without a change, but `Enumerate`'s place or a part-filled batch would flip between daemons, which is worse than not merging.
- **A merge function per container,** given by the verb.

The first. A verb's author says what merges by choosing the container, and the two kinds cover what state.md listed. A third (a set that keeps what was added and removed) can come when a verb needs one.

**Answer:** The first.

**Q589.** The clock stamps.

- **A hybrid logical clock** (Kulkarni and others, 2014): the wall clock in milliseconds and a count, moving past any stamp seen from another daemon, so a write always stamps later than anything it could have seen. Ties go to the higher daemon ID.
- **The wall clock alone.** A daemon whose clock is behind loses every write to one ahead, however much later it really wrote.
- **Version vectors.** Exact about what happened before what, but they grow with the members and still need a rule for writes at the same time.

The first. It's what state.md planned on line 60, and Raft's notice already says when a clock is more than a second off (Q525). A stamp more than a day ahead of this daemon's clock is still merged, but doesn't move the clock, with a notice, so one broken clock can't drag the others a day forward.

**Answer:** The first.

**Q590.** Who merges with whom, and how.

- **Every member running the pipeline pulls from every other,** over a new `@merge` inbox: first the other's whole merged state, read from its files with its flush held (as standby's `JoinAsync`), then each frame as it's written, with a heartbeat each second when nothing changes. A member that falls behind is cut off and pulls again, whole.
- **Everything goes through the leader,** which merges and passes it on. One connection each, but every change waits on one daemon.
- **Through Raft's log.** Too slow for busy state, as state.md said.

The first. A group has 3 to 5 members, so a full mesh is at most 20 connections, and nothing waits on any one daemon. Pulling the whole state on each connection is the anti-entropy: a member that was away gets everything it missed, whatever the others GC'd meanwhile (Q596). Frames are deltas: each key changed since the last flush, with its whole value. A key's counter carries every daemon's part, so it's a few dozen bytes more than its own part alone, and it lets a member pass on what it heard from another (Q591).

**Answer:** The first.

**Q591.** What a member does with what it merged in.

- **Writes it to its own log, and so passes it on** to whoever pulls from it. One hop: the next member's merge changes nothing, so it stops there. A member cut off from another, but not from a third, still gets its changes.
- **Keeps it out of what it sends.** Half the traffic, but a partition between two members leaves them apart until it heals.

The first. A key changing once costs each member at most two copies of the change, and Wi-Fi that drops one link between Pis is the common case.

**Answer:** The first.

**Q592.** Owners.

- **Rendezvous hashing over the group's voters:** each voter's score for a key is `StableHash.OfKey(key)` mixed with `StableHash.Of(daemon ID)` through SplitMix64's finaliser, and the highest wins. Witnesses and learners own nothing. The members are the group's configuration as Raft has it, so every member agrees once the change is committed.
- **Jump hashing over the voters in order of ID.** Cheaper, but a voter that leaves from the middle moves keys between others.
- **Owners in the log,** a range of keys per member, moved by commands.

The first, as stable-hash.md planned (Q488). `StateOwnersTests` checks that a member leaving moves only its keys, one joining takes keys only for itself, and that each voter's share of 10,000 keys is within 10% of even.

**Answer:** The first.

**Q593.** An owner that's away.

- **The next in line stands in:** a key is acted on by the highest-scoring voter that this member has heard from in the last 5 seconds (`merge-away`), itself included. While a link is down, both sides may act on the same keys: at least once.
- **Strictly by configuration:** an owner that's down owns its keys until it's removed from the group, and nothing acts on them.
- **The leader decides who's up,** and commits it through the log, so every member agrees.

The first. A Pi that's unplugged shouldn't silence its keys until someone runs `meep raft remove`, and a `Missing` sent twice during a partition is better than none. The third is the next step if twice turns out to be a problem: it's one more kind of entry in the log, and a lease.

**Answer:** The first.

**Q594.** Moving a key's state when its owner changes, and messages in flight.

- **Every member keeps every key's state**, merged, so a new owner has it already, and nothing moves. A message for a key can arrive at any member, which merges it as it would any other; none is ever on its way to the wrong owner.
- **Only the owner keeps a key's state,** and messages are forwarded to it; on a change of owner, the old one sends the key's state to the new and holds its messages until it's acknowledged.

The first, for now. It's what active–active means in state.md, it makes a change of owner instant, and it's what `Expect` needs. It costs every member all the state: 10,000 `Expect` keys took 1.4 MB on a Pi 4 in step 3, so it's fine for the state measured so far. The second is the same thing as `Distribute` across daemons, which would let `Zip` and `Batch` be partitioned too, and needs a forwarding verb (idea 9's `meep://`): I'd do it as its own step.

**Answer:** Okay, do the first for now. Can you add a note to `ToDo.md` about this and `Distribute` across daemons?

**Q595.** `Expect` with several daemons.

- **"Last seen" is a latest value ranked by when the key was last seen or reported missing,** then by the clock, so a later sighting always wins over an older one, wherever it came from, and a report of `Missing` wins over the sighting it was about. A key that's only expected so far, never seen or reported, ranks lowest, so a daemon that starts later doesn't undo a report (see "Found along the way"). Only the key's owner reports `Missing`, and only the owner emits `Late`: when the message comes elsewhere, the owner emits it as the merge arrives. A member that isn't the owner looks again a second later, so it stands in if the owner is away (Q593).
- **Plain latest value by clock.** A `Missing` reported at the same moment as a sighting elsewhere could undo the sighting.
- **Every member reports.** Simple, and each `Missing` comes once per member.

The first. The rank makes the merge of a key's record a maximum over a total order, so it's still a join. `standby-grace` (Q576) applies to merged pipelines too, after a member starts.

**Answer:** The first.

**Q596.** Tombstones.

- **Kept for 7 days (`merge-tombstones`), then dropped.** A member that pulls another's whole state drops its own entries older than that which the other no longer has, and an entry older than that arriving for a key this member doesn't have is ignored, so a member that was away longer can't bring a removed key back.
- **Kept until every member has acknowledged them.** Exact, but a member that's gone for good holds them all forever.
- **Kept for ever.**

The first. `Expect` removes keys when a follow-up comes, `until=` is true or `forget=` passes, so a busy one leaves thousands. Counters have no tombstones: taking away is a part of the counter.

**Answer:** The first.

**Q597.** Bayes trees.

- **In a merged pipeline, a tree is kept in the pipeline's own state, as counters: one per word in each class, and one for each class's documents.** Learn, Classify and Forget in the pipeline share it. The first time the pipeline opens it, a tree file from before is taken in as this daemon's own counts, with a notice, and left where it is. `Forget` takes away what this daemon has seen of the class, so what another daemon learned meanwhile stays. `shared:` and `file=` are refused, since the tree then belongs to the pipeline, not to a file other pipelines read. `save-every` is ignored: the store saves it.
- **Trees stay files, and the daemon merges the files**, each tree a scope of its own over `@merge`. Shared trees keep working, but it's a second way of saving and sending state beside the store.
- **Trees move into the store for every pipeline,** merged or not.

The first. It needs nothing new to save or send: the tree is state like any other. Taking a file in once lets a daemon that learned alone join the others; copying one file to two daemons first would count it twice, which the notice says. The third is a breaking change with nothing to gain for a pipeline on one daemon.

**Answer:** The first.

**Q598.** Verbs whose state can't merge.

- **Refused at load in a merged pipeline, unless they say `@state=local` (each daemon keeps its own) or `@state=none`,** with a message saying which to choose. Verbs say so with `[StateMerges(false)]`: `Batch`, `Zip`, `Interval` and `Enumerate`. A plugin's verb that keeps plain maps is told, once, that they stay on this daemon.
- **Kept on each daemon without asking.** An `Interval` on each of three daemons ticks three times, which is often what's wanted, and as often a surprise.
- **Run on one daemon only,** the leader, as standby does.

The first. `Interval 1m` on each Pi, each learning from its own sensor, is a good pipeline, and `@state=local` makes it say so. The third mixes standby into a merged pipeline, which is better as two pipelines.

**Answer:** The first.

**Q599.** Members that load different texts.

- **They don't merge until the texts match,** by a hash of the text: a member running another text answers `not-active` with why, and both log it once. A rolling upgrade catches up in full when the last member has the new text.
- **Map containers between texts with `ModuleMatcher`,** as standby does (Q585).

"The text" takes in the files it includes, and is the one running now, after any live change (see "Found along the way").

The first, for now. Merging live into another text's modules is a mapping on every frame, both ways, for something that lasts minutes; nothing is lost meanwhile, as the whole state comes on the next connection.

**Answer:** The first.

**Q600.** Permissions.

- **Membership of the group, as for standby (Q579):** a member connects to `@merge` with its peer identity, and is served only if it's a member, known by the key it proved. `meep.state.read` and `.write` still guard `meep state show` and `clear`.
- **`meep.state.read` and `meep.state.write` on each member's peer identity.**

The first, for the reasons Q579 gave. Merging also writes: a member's state can change every other's. That's what being in the group already allows through the log.

**Answer:** The first.

**Q601.** What the status commands say.

- **`meep raft status`** lists merged pipelines, each with its peers: whether connected, when last heard from, how many frames merged, and why not, if not. **`meep state show <pipeline>`** marks each container `counters`, `latest` or `local`, says how many daemons have written to it, how many tombstones it holds, and for a merged pipeline how many keys this daemon owns.
- **A command of its own,** `meep merge status`.

The first, as for standby (Q582).

**Answer:** The first.

**Q602.** Witnesses.

- **A witness runs a merged pipeline if it loads it, and merges, but owns no keys.** A Pi Zero can learn and classify; it never reports `Missing`.
- **A witness never runs merged pipelines,** as for standby (Q577).

The first. Standby's reason, that a witness would only follow state it never uses, doesn't hold here: a witness running a merged pipeline uses it. One that doesn't load it isn't involved.

**Answer:** The first.

**Q603.** A daemon in no group, and `meep run`.

- **The pipeline runs, merging with nothing:** its counters and latest values work as maps do, it owns every key, and it says once that nothing merges with it.
- **It doesn't run.**

The first, as for standby (Q578).

**Answer:** The first.

**Q604.** Clocks and times inside merged values.

- **Times inside values are left as the writer wrote them** (an `Expect` key's last sighting in UTC). Only the clock stamps order writes, and they don't need clocks to agree.
- **Moved by the measured offset, as standby does (Q574).** A frame's times would then differ on each member, and merging the same value twice could give two answers.

The first. Moving times would make merging depend on where a value came from, which breaks idempotence.

**Answer:** The first.

All of Q587–Q604 were answered on 10 December 2026 as recommended, so as built; Q594 added a note to `ToDo.md` on partitioned state and `Distribute` across daemons.

The next new question is Q605.
