# Standby, built on Raft

Written 10 December 2026, on the branch `claude/standby-0444ea` from `main` at d8471f5. Step 6 of the order of work in [state.md](state.md). Questions are numbered from Q566. As for steps 4 and 5, I've built to my recommendation on each question, and I'll change it to your answer. Please answer inline.

**Built and tested on the Pis** (10 December): see "What was built", below the design. Every recommendation is as built. A pipeline's state survived `kill -9` of the daemon running it, and a Pi Zero 2 W took over 3.2 seconds after its leader froze.

## What's settled

- **state.md, "Standby (active–passive)" and Q409.** One daemon runs a pipeline. The others receive its state as it changes, with their sources stopped, and one takes over when the first stops.
- **state.md, "Raft, written ourselves".** Raft's leader is the active daemon. Busy module state doesn't go through Raft's log: it goes from the leader to the others as state frames, stamped with the leader's term, and a frame from an older term is refused. That fences off a leader that doesn't know it's been replaced.
- **state.md, "Clocks".** Frames sent live mustn't depend on clocks agreeing. Raft measures each member's clock offset through its heartbeats, and says so when one is more than a second off (raft.md, Q525).
- **state-store.md, "Room for what's next".** A follower applies frames with the same code that reads the log on opening. The epoch becomes Raft's term, and each container's version is a second fence.
- **raft.md, Q527.** The Raft host says who leads, in which term, and raises an event when that changes.
- **Q414, with Q505's note.** Messages held *with* leases aren't state, and die with the daemon holding them. Batch and Zip save those *without* leases, so a follower has them as of the last frame it got.
- **Q417.** `meep.state.read` to follow a pipeline's state. Q579 asks whether that should still be so for members of a group.
- **Q418.** Saved state is matched to modules by `ModuleMatcher`, across edits and between daemons.
- **Q419, Q420.** Restored timers wait for a synchronised clock. `Interval` takes `missed=one` by default.

## The shape

```
leader (active)                                        follower (standing by)
  pipeline running                                       pipeline loaded, modules not made, sources not started
  PipelineStore ── each flush ──► StateFeed ── @standby ──► StandbyFollower ──► its own state folder
                   (frame, on disk)                         (refuses older terms)    (StateFolder.Follow)
                                                                               │
                                              Raft: this daemon leads now ─────┘
                                              close the folder; start the pipeline,
                                              which opens it as after a restart
```

- **A pipeline opts in** with `standby = on` under `defaults` (Q566). Every member that loads it does the same, and only the group's leader runs it (Q567).
- **A follower** builds the pipeline but neither makes its modules nor starts its sources. It keeps the pipeline's state folder up to date with the leader's frames, as if the leader's log were being written here. `meep list` shows it as `standby`, following the leader (Q568).
- **Taking over** is a restart from that folder. Everything a restart does already holds: `ModuleMatcher` maps the state to the modules, restored timers wait for the clock, `Interval` catches up by its `missed=`, and `Expect` works out its due times again (Q576).
- **The fence.** Each frame on the wire carries the term it was sent in. A follower refuses one from a term older than the newest it knows of, from Raft or from frames, and tells the sender. A leader that's told so stops its standby pipelines at once (Q570). On disk, the leader's term is the frames' epoch, and each container's version must follow the one before.
- **Catching up.** A follower that connects says where it's up to: the term and sequence number of its last frame. If that's in the leader's current log, it gets the frames after it. Otherwise it gets the leader's newest snapshot and the log after it, read from the leader's own files (Q571).
- **The connection** is a new inbox, `@standby`, that the follower connects to, one connection for each pipeline. It's apart from `@raft` so a snapshot never holds up a heartbeat (Q572).

### What a frame is on the wire

A new kind of meep:// frame, `Standby` (kind 8): the group, the pipeline, the sender's term, a kind of its own and a body in CBOR.

| Kind | From | Body |
|---|---|---|
| `follow` | follower | where it's up to: `[epoch, sequence]` |
| `snapshot` | leader | the snapshot's header, then its containers, in parts of up to 1 MB |
| `frame` | leader | the leader's clock as it sent it, and the frame as the leader's log holds it |
| `ack` | follower | the last frame it has applied, every second or every 64 frames |
| `fenced` | follower | why it refused the leader's frames: a newer term |
| `not-active` | leader | why it can't be followed: it doesn't lead, or doesn't run the pipeline yet |

A frame keeps the layout the store's log gives it, `[epoch, sequence, time, changes…]`, so the follower writes the same bytes the leader did. The only change on the way is to times (Q574) and to modules that say `@state=local`, whose changes are left out (Q580).

### Who is active

The Raft host now says, on every change: the group, the leader, the term, whether this daemon leads *and* has committed an entry of its term, and its own role. A standby pipeline is active here when:

- this daemon is in no group (Q578), or
- it leads, has committed its no-op, isn't a witness (Q577), and isn't handing leadership on (Q581).

Committing the no-op means a majority has taken the new term, so the old leader can't commit anything more, and the followers will refuse its frames as soon as they hear of the term. It's not a lease: the old leader may still run its pipeline until its CheckQuorum makes it step down, an election timeout after it last heard from a majority (Q569). When a daemon stops being active, its standby pipelines stop at once, then stand by again, following the new leader.

## What was built

### The files

- **`Meep2.Codec/State/StateFrames.cs`** (new): a frame's layout, `[epoch, sequence, time, changes…]`, read and written in one place for the store's log and the wire; `Keeping`, which leaves out `@state=local` containers; and `ShiftTimes`, which moves every CBOR value tagged as a time, and none inside a held message (Q574).
- **`StateFolder`**: a follower's options (`Follower`, so reopening keeps the last frame's epoch rather than adding one; a fixed `Epoch`, the leader's term), `Install` for a leader's snapshot, `Follow` for a frame, `ReadNewest` for catching a follower up, and `Compact`. Two pure rules the simulation shares: `Place` (where a frame falls: stale, had, the next, or a gap) and `StateGeneration.CatchUpFrom` (whether a follower's position is the snapshot or a frame after it). `Append` returns the frames it wrote, for the feed.
- **`Meep2.Runtime/State/Standby.cs`** (new): `IStandbyGroup`, which says when a standby pipeline may run here; `StandbyLease`, which it runs under; and `StateFeed`, which hands each frame the store writes to the followers being served, cutting off one more than 4,096 frames or 64 MB behind (Q572).
- **`PipelineStore`**: opens with the lease's term as its epoch, publishes what each flush writes to the feed, and joins a follower under the store's own lock, so nothing is written while the files are read. A snapshot first writes its changes as a frame when the feed has followers, or they'd never see them.
- **`Pipeline` and `Host`**: a pipeline with `standby = on` (Q566) and a group waits for its lease before making modules, and applies live changes to its nodes meanwhile. A lost lease stops it with a reason, and `Host` builds it again to stand by, without counting it against the restart policy.
- **`Meep2.Daemon/Standby/`** (new): `StandbyHost` decides who runs what from the Raft host's leadership (Q567, Q569, Q577, Q578), serves `@standby`, takes the fence's word (Q570), and hands over (Q581). `StandbyFollower` keeps one pipeline's folder in step with the leader's. `StandbyFence` is the fence, shared with the simulation. `StandbyWire` is the bodies of `Standby` frames (kind 8 in `PeerWire`).
- **`RaftHost`**: `Leadership` and `LeadershipChanged` (group, leader, term, whether this daemon leads with its no-op committed, its role), each member's measured clock offset, and hooks around `meep raft lead`.
- **The daemon**: `meep list` shows `standby` with whom it follows (Q582); `GET /raft` and `GET /pipelines/{name}/state` have a `standby` field; `meep raft status` and `meep state show` print it.

### How it differs from the design

- **The fence also reads Raft's term at each frame,** not only when the follower connects, and starts from the folder's epoch. So a follower whose Raft has heard of a new term refuses the old leader's next frame, even before its connection notices that leadership moved.
- **A failover doesn't always mean a snapshot.** The new leader's folder holds the frames it followed, verbatim, so a follower at one of them catches up from the log. Only one with a frame the new leader never got needs the snapshot.
- **`meep stop` on the leader** (Q583) closes the feed: followers hear "ticker stopped here" and wait, as recommended.

### Tests

- **`StandbyStateTests`** (12): a follower folder takes a leader's snapshot and frames, keeps them over a reopen, and refuses repeats, gaps, a container whose version doesn't follow on, and an older epoch; `Place` and `CatchUpFrom` case by case; times moved and held messages untouched; `@state=local` left out.
- **`StandbySimulationTests`**: a standby layer over the Raft simulation (`SimStandby`). The member that leads with its no-op committed writes frames; the other voters follow over ordered links that break when the network loses a message, through crashes, partitions, membership changes and transfers. After every step it checks that no two members run the pipeline in one term, that none starts from a folder newer than its term, that a follower applies only frames that follow on from the state it has (so a position names one state), and that none applies a frame from a term older than its Raft's. Once the trouble is over, every voter whose Raft has heard from the leader must follow the one running it. 150 seeds by default, with 3 or 5 members, some with a witness: about 660 terms run in, 2,200 snapshots, 86 frames fenced off and 44 leaders stopped by the fence. 1,000 seeds (`RAFT_SEEDS=1000`) pass too: 4,496 terms, 15,412 snapshots, 509 frames fenced off, 237 leaders stopped by the fence. It catches a follower with no fence (seed 4) and a leader that catches followers up by sequence number alone (seed 1).
- **`StandbyDaemonTests`**: three daemons in this process (two voters and a witness). The pipeline runs on the leader, the other voter follows (`meep list`, `meep raft status`, `meep state show`), and when the leader's daemon stops, the follower carries on from the very next item. `meep raft lead` back and forth moves it twice with every item once, in order.

### On the Pis

10 December, test daemons on port 7390 in `~/meep-bench/standby`, apart from the installed ones: strawberry (Pi 4, Ethernet) leading, huckleberry (Pi 4, Wi-Fi) and cloudberry (Pi Zero 2 W) voters, lingonberry (Pi Zero 2 W) a witness. Each loaded the same pipeline, an `Interval 100ms` stepping `Enumerate "Countries"`, with `state-flush = 200ms`. No errors in any daemon's log. Everything was removed afterwards.

| What | Result |
|---|---|
| Steady | strawberry ran it; huckleberry and cloudberry followed 1–4 frames behind, acknowledging within a second; lingonberry said it's a witness and never ran it. |
| `kill -9` of strawberry's daemon | huckleberry led in term 2 and started from `tick 76`, the last item strawberry emitted: one item twice, inside the 200 ms flush. cloudberry followed huckleberry. |
| strawberry started again | it followed huckleberry from a snapshot, 0.3 s after loading the pipeline. |
| `meep raft lead` to strawberry | the pipeline stopped on huckleberry, strawberry had its last frames after 65 ms and led after 41 ms more. huckleberry's last item was `tick 49`, strawberry's first `tick 50`, 360 ms later. |
| strawberry frozen (`SIGSTOP`) for 8 s | cloudberry, a Pi Zero, was elected 2.9 s after the freeze and emitted its first item 3.2 s after, `tick 169`, again one item twice. On `SIGCONT`, strawberry emitted the 2 items that fell due while it was frozen, then heard of term 4 and stopped 19 ms after waking. It followed cloudberry from a snapshot. |
| Memory | 145 MB (strawberry), 148 MB (cloudberry, while running it), 131 MB (lingonberry): as Raft's test daemons did there on 8 December. |

The clocks agreed to within 25 ms, so times weren't moved; `StandbyStateTests` covers that.

### Found along the way

- **A deposed leader can emit until it hears of the new term.** On the Pis that was 2 items, both queued while it was frozen, and it stopped 19 ms after waking, as Raft told it. A leader cut off but running would go on until CheckQuorum steps it down, an election timeout (2 s) after it last heard from a majority, and only its own outlets would see what it did: the followers would refuse its frames. A lease from the witnesses' votes would close that window; it's the same question as Q584's, of how much a failover may cost.
- **A Raft bug: a member can be left ignoring its leader for good.** `RaftNode.Step` drops messages from daemons that aren't in the member's configuration, unless the sender is the leader it knows. A member that was away while another joined, and that comes back after the newcomer has been elected, knows of no leader, so it drops the new leader's appends, and never learns the configuration that would let it hear them. It stays a pre-candidate, out of the group, and the group carries on without it, since a majority still commits, which is all Raft's liveness check asks. With standby on, seeds 286 and 368 (of 1,000) end that way, three voters in all, and so can't follow. The standby check leaves such members out, and counts them. A fix: let appends, heartbeats and snapshots through from any sender of a term at least the member's own, and drop only election messages from strangers. It belongs to raft.md (step 4), so I didn't make it here. Fixed since, as raft.md's "A member left out for good" says (Q586): the standby check now counts on every voter following, and finds none stuck.
- **`Interval`'s `missed=one`** gives one tick at once after a takeover (`tick 50` and `tick 51` 27 ms apart on strawberry), as Q420 decided.
- **Answers (10 December).** All as recommended, except Q576, which takes the third option: `standby-grace` under `defaults` (none unless set) holds `Expect`'s `Missing` reports for that long after a standby pipeline starts on a member of a group. A due report waits for the end of the grace, and a key seen meanwhile isn't reported. It's carried by `ModuleState.QuietUntil`, so another verb that reports what didn't come can use it too. Q573's second option, syncing less often than frames are sent, is in ToDo.md; the advice meanwhile is SSDs for standby. Q579's change to Q417 is noted beside it in state.md.
- **Each `meep list` line names the leader by its host,** from the address it has in the group. Members that share a host (the in-process tests) all show as `127.0.0.1`.

## Questions

**Q566.** Which pipelines run as standby, and how they say so.

- **A pipeline opts in with `standby = on` under `defaults`.** Every member of the group that loads it stands by with it; one that doesn't load it isn't involved.
- **Every pipeline a daemon in a group runs.**
- **The group's configuration lists them,** through Raft's log (`meep raft standby Orders`).

The first. It's where a pipeline's other settings already go (Q509), a pipeline that should run on every daemon (a local file watcher, a metrics exporter) stays as it is, and the text says what it does. `standby = on` in `meep run`, or a daemon in no group, runs the pipeline as usual (Q578).

**Answer:** The first.

**Q567.** Which daemon runs a standby pipeline.

- **The group's leader runs every standby pipeline it loads.** A member that loads one the leader doesn't stands by with a notice that the leader doesn't run it, so it runs nowhere. Load standby pipelines on every voter.
- **Each pipeline has its own active daemon,** chosen through Raft's log: the leader if it loads it, otherwise another member that does.

The first, as state.md planned. The second is how pipelines could be spread over a group later, with step 7's owners, but it's a lease per pipeline to keep and fence. The notice makes the first's trap visible.

**Answer:** The first.

**Q568.** What a follower does while it follows.

- **Builds the pipeline but doesn't make its modules or start its sources.** Frames go to its own state folder, written as the leader's log is. Taking over is a restart from that folder.
- **Makes its modules and applies frames to their containers as they come,** with only the sources held back. Taking over is quicker, by the time a restart takes to read the folder (1.4 s for 100,000 of Expect's keys on a Pi 4), but every verb would have to cope with its state changing under it while it isn't running, and rebuild its indexes (Expect's due queue) at each frame.

The first. A restart is already tested for every verb that keeps state, and this makes failover one. It also costs a follower no more memory than the state itself, which on a Pi Zero matters more than a second at failover.

**Answer:** The first.

**Q569.** When a new leader starts its standby pipelines.

- **As soon as it has committed an entry of its own term** (its no-op).
- **An election timeout later,** to give the old leader time to notice it's been replaced and stop.
- **When it's elected,** before the no-op.

The first. Before the no-op, a leader doesn't know what's committed and could be deposed at once; after it, a majority has the new term. Waiting longer only stretches failover: the old leader, if it's still running, is fenced by the followers either way, and stops when it's told (Q570) or when CheckQuorum makes it step down. For pipelines whose sources must never run twice at once (an `Interval` that sends invoices), the second could come later as `standby-wait`.

**Answer:** The first.

**Q570.** The fence.

- **A frame carries its term. A follower refuses one older than the newest term it knows of, from Raft or from frames, answers `fenced`, and closes. A leader told it's fenced stops its standby pipelines at once,** and runs them again only in a newer term. On disk, the term is the frames' epoch, and each container's version must follow on.
- **The same, without telling the leader.** It finds out when CheckQuorum makes it step down.

The first. Telling it costs one frame, and stops a deposed leader's sources seconds sooner than CheckQuorum would.

**Answer:** The first.

**Q571.** Catching a follower up, and gaps.

- **On every connection, the follower says where it's up to.** If that's a frame of the leader's current term in its current log, the frames after it come from the leader's log file. Otherwise the follower gets the leader's newest snapshot and log, read from the leader's files while its flush is held, so nothing is written meanwhile. A gap (a frame that doesn't follow) closes the connection, and the next one catches up the same way.
- **The leader keeps a backlog of frames in memory,** as Redis does, and snapshots only past it.
- **The leader's modules write a fresh snapshot** for each follower that needs one.

The first. The files are already there and already the leader's whole state; reading them takes no module's turn and no memory beyond the moment. Every failover sends each follower a snapshot, since the new leader's frames are of a new term; that's a few MB at most for the state I've measured, and it's simple to be sure of.

**Answer:** The first.

**Q572.** The connection.

- **A new inbox, `@standby`, which the follower connects to, one connection for each pipeline it follows.** The leader queues frames for each follower, and cuts off one that falls more than 64 MB or 4,096 frames behind; it catches up again as Q571 says.
- **On the `@raft` connections Raft already has,** as `Change` asks the leader there (Q558).
- **The leader connects to each follower.**

The first. A snapshot of a few MB on Wi-Fi would hold up Raft's heartbeats behind it on a shared connection, and that's what starts elections. The follower pulls, as state.md's "Security" said, so the leader needs no permission on the follower.

**Answer:** The first.

**Q573.** How often frames go to followers.

- **At each flush of the leader's store, as each frame is written:** `state-flush`, every second, or every 5 seconds on an SD card. A failover loses at most what changed since the last flush that reached the follower.
- **Every second for standby pipelines, even on an SD card,** with the disk synced only every 5 seconds, since the followers hold a copy meanwhile.
- **A setting of its own,** `standby-flush`.

The first, for now: `state-flush = 1s` (or `100ms`) in a standby pipeline's `defaults` says it plainly, and docs/verbs.md suggests it. The second is the better default once the store can sync less often than it writes; it's a small change to `StateLog`, which I'd make if you'd like it.

**Answer:** Okay, the first for now and the second later. Pis running on SD cards makes up a large part of our test environment, but the recommendation for standby would be machines with an SSD.

**Q574.** Times in frames, and clocks that disagree.

- **On arrival, the follower moves every time in the frame's entries by the leader's clock offset, as Raft measured it, when that's 50 ms or more.** Within 50 ms the clocks are taken as agreeing. With no measurement yet, the offset is how far the frame's `sent` is from when it arrived. Times inside saved messages (when a message was made, and so when it expires) aren't moved.
- **Each time travels as a duration** from the frame's `sent`, as state.md's "Clocks" first put it. The same as the first with the offset worked out from one frame, so it carries that frame's delay in the network too: a follower catching up through a backlog would get every due time late by the backlog.
- **Times stay as the leader wrote them,** trusting NTP, with Raft's notice when a clock is a second off.

The first. It honours "a follower never depends on clocks agreeing", with the better of the two measurements, and leaves a frame untouched in the usual case of clocks within a few milliseconds. Times are found by their CBOR tag, so it works for every verb without the verb knowing. A message's own times are left alone: they're what the message says, not when something is due.

**Answer:** The first.

**Q575.** Messages in flight and held messages at failover.

- **As Q414 and Q505 say for a restart:** a message holding a lease dies with the leader, and its source sends it again (a queue redelivers; an HTTP caller sees its connection drop). Batch and Zip's messages without leases are in the frames, so the new leader has them as of the last frame it got, and sends them: at least once.
- **Send them only once, by having the new leader ask the old one's followers what went out.**

The first. It's what a restart already does, and a failover is a restart elsewhere.

**Answer:** The first.

**Q576.** `Interval` and `Expect` after a takeover.

- **As after a restart.** `Interval` ticks once at once for what it missed (`missed=one`), numbered as if none were missed. `Expect` reports at once whatever fell due while no daemon was active: nothing was seen then, which is true.
- **`Expect`'s clock stops while no daemon is active:** every due time moves on by the gap, so a key gets its full `every=` from the takeover.
- **A setting,** `standby-grace = 5s`, holding `Missing` for that long after a takeover.

The first. A failover takes 2 to 4 seconds, and an `Expect every=1s` would report each key it watches as missing once. That's what happened, and the second would hide a real outage that began during the failover. If it's noise in practice, the third is a few lines.

**Answer:** The third option: a setting.

**Q577.** Witnesses.

- **A witness never runs a standby pipeline and doesn't follow its state.** A standby pipeline loaded on one says so.
- **A witness follows the state too,** in case it has to hand over (raft.md, Q519).

The first. A witness leads only to hand leadership to a voter, and that voter has the state. Following would cost a Pi Zero the memory and the SD card's wear for nothing.

**Answer:** The first.

**Q578.** A standby pipeline on a daemon in no group.

- **It runs, as the only member would,** with a notice that nothing stands by for it. If the daemon joins a group later and doesn't lead it, the pipeline stops and follows the leader.
- **It doesn't run** until the daemon is in a group.

The first: a pipeline that's moved to a single machine, or a test with `meep run`, still runs.

**Answer:** The first.

**Q579.** Permissions.

- **Membership of the group is the gate,** as for Raft (Q516): a follower connects to `@standby` with its peer identity, which needs `meep.peer.send` there, as for `@raft`, and the leader serves only a member, known by the key it proved, that isn't a witness. Making a daemon a member already takes `meep.daemon.control`. `meep.state.read` stays what it is for `meep state show`.
- **The follower's peer identity also needs `meep.state.read` for the pipeline,** as Q417 planned. `meep trust peer` would give it with `--standby`.

The first. It changes what Q417 planned for standby, so I'm asking. A member already sees every machine's state through the log, and has been made a member by someone with control of the group; a second grant on every Pi's peer identity would be a step that's easy to forget and adds nothing a stranger could get past.

**Answer:** Okay, the first. Please add a note on Q417 about the change.

**Q580.** Modules that say `@state=local`.

- **Their changes are never sent.** After a failover, such a module starts with nothing, as it would on a fresh daemon.
- **They're sent anyway,** since a standby is the same pipeline.

The first. That's what `@state=local` was given for (Q423): saved here, never sent to another daemon.

**Answer:** The first.

**Q581.** Planned handover: `meep raft lead` and stopping the leader's daemon.

- **The leader stops its standby pipelines, waits up to 5 seconds for the member taking over to acknowledge the last frame, then hands leadership on.** Stopping the leader's daemon does the same, handing leadership to the voter furthest along. Nothing is lost, and the sources stop before the new leader's start.
- **Hand leadership on at once,** as now, and lose what changed since the last frame.

The first. A handover is what `meep raft lead` is for (raft.md: before taking a machine down), and it should cost nothing. 5 seconds covers a slow Pi Zero on Wi-Fi; past that it hands over anyway, with a notice.

**Answer:** The first.

**Q582.** What the status commands say.

- **`meep raft status`** lists the standby pipelines: on the leader, each with its followers, how many frames each is behind and when it last acknowledged; on a follower, which it follows and where it's up to. **`meep state show <pipeline>`** says the same for the one pipeline, beside its containers. **`meep list`** shows `standby` as a pipeline's state, and its reason says whom it follows.
- **A command of its own,** `meep standby`.

The first: it's where someone looking for it would look.

**Answer:** The first.

**Q583.** `meep stop` on a standby pipeline.

- **On the leader, it stops the pipeline for the group:** the followers keep their state and wait, and nothing runs it until it's started again on the leader. On a follower, it stops following.
- **On the leader, it hands the pipeline to a follower.**

The first. Stop means stop; moving it is `meep raft lead`.

**Answer:** The first.

**Q584.** A new leader that has less of the state than another follower.

- **Not now.** Frames go to every follower at once, so they're rarely apart by more than a frame, and Raft elects by its log, not by state. A failover may lose up to a flush's worth.
- **The new leader first asks the others where they're up to, and catches up from the one furthest along,** before it starts.

Not now. It's the next step if a pipeline needs it, and the wire has room for it (`follow` works both ways).

**Answer:** Not now.

**Q585.** Members that load different texts of a pipeline.

- **As after an edit (Q418):** a follower's snapshots carry the leader's text, so when it takes over, `ModuleMatcher` maps that state to its own text, keeping it where the modules match and dropping it, with a notice, where they don't.
- **Refuse to follow** unless the texts are the same, by hash.

The first. It makes a rolling upgrade work: edit the pipeline on each member in turn.

**Answer:** The first.

The next new question is Q586.
