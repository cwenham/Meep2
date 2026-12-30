# Raft, written ourselves

Written 8 December 2026, on the branch `claude/raft-f277ff` from `main` at f581b64. Step 4 of the order of work in [state.md](state.md). Questions are numbered from Q512. I've built to my own recommendation wherever a different answer would be cheap to change later, and said where I stopped at the design. Please answer inline.

## What it's for, and what it isn't

state.md's "Raft, written ourselves" sets the scope:

- **For:** an election, so every daemon in a group agrees which one leads; and a log, so every daemon applies the same entries in the same order. The log carries who's in the group now. Step 5 adds `Change`'s transitions, and later, which daemon owns which keys.
- **Not for:** busy module state. Every entry costs a round trip to a majority and a disk sync on each of them. State frames go from the leader to the others over meep:// channels, stamped with the leader's term (step 6). This is how Kafka's KRaft splits it: Raft keeps the metadata, and the data moves elsewhere.
- **Not doing:** gossip, and split-brain resolvers as Akka has them. Majority rule decides who leads, so a minority side can't act on its own, and there's nothing to resolve.

## The parts

```
Meep2.Raft (no dependencies, no threads, no clock, no disk)
    RaftNode       the state machine: messages and ticks in, a Ready out
    RaftLog        entries since the last snapshot, in memory
    Progress       what the leader knows of each follower
    ReadIndex      reads that must see the latest state
    ClientSessions retries applied once
Meep2.Daemon/Raft
    RaftDisk       term, vote and entries in StateFile blocks, synced before anything is sent
    RaftWire       messages and entries as CBOR
    RaftPeers      one meep:// connection to each member's @raft inbox
    RaftHost       the loop: timers on the steady clock, the Ready handled in order
    RaftClocks     each member's clock offset, and the "suspect" detector
meep raft …        status, members, init, add, remove, note
```

### A pure state machine

As etcd's Raft is. `RaftNode` has three ways in: `Tick()`, `Step(message)`, and the calls a host makes (`Propose`, `ChangeMembers`, `Read`, `TransferTo`, `Compact`). After any of them, `HasReady` says whether there's work, and `TakeReady()` gives it:

| In a `Ready` | The host must |
|---|---|
| `HardState` (term, vote, commit), if it changed | save it; sync if the term or vote changed |
| `Entries` to save, from some index on | save them, replacing any from that index; sync |
| `Snapshot`, if one arrived from the leader | save it, and restore the state machine from it |
| `Messages` | send them, only after the above are on disk |
| `Committed` | apply them, in order |
| `Reads` | answer each once the state machine has applied its index |

Then `Advance(ready)` tells the node it's done. The order matters: a vote or an entry that's acknowledged before it's on disk can be forgotten by a crash, and then two leaders can be elected in one term, or a committed entry lost. The node never counts its own entries towards a majority until the host says they're saved, so a host can't get this wrong for the leader either.

Nothing in it reads a clock, makes a thread or touches a file, so the simulation below can run it thousands of times a second, and the same seed always gives the same run.

### Where implementations go wrong

Each has a test of its own (see "How it's tested"):

- **Saving before replying.** The `Ready` order above. The simulation also has a host that sends before it saves, which must be caught.
- **PreVote.** A daemon whose election timer runs out first asks whether it *would* win, without raising its term. Only if a majority says yes does it start a real election. A Pi Zero that drops off Wi-Fi and comes back can't force an election with a higher term (thesis §9.6).
- **CheckQuorum.** A leader that hasn't heard from a majority within an election timeout steps down. And a follower that has heard from a leader within an election timeout ignores requests for votes, unless the leader itself asked for the election (a transfer). Together, these keep a daemon cut off on one side of a partition from disturbing the rest when it comes back.
- **Snapshots in pieces.** A follower too far behind gets the leader's snapshot in pieces of 256 KB, one at a time, each acknowledged, resumed from the last acknowledged piece after a lost one. A piece for an older snapshot, or out of place, is refused, and the follower says where it's up to.
- **Membership, one daemon at a time** (thesis §4.1), with the fix posted to raft-dev in 2015: a new leader commits an entry of its own term (its no-op) before it may change the membership. Without it, a change from an old term that the new leader doesn't know about can produce two majorities that don't overlap. A configuration takes effect when it's added to a log, not when it's committed, and a log cut back past one goes back to the one before.
- **Retries applied once.** Each proposal carries the proposing daemon's client ID and a serial number. The state machine remembers each client's results, so a proposal sent again after a timeout or a change of leader gets the first result back, and isn't applied twice (thesis §6.3).
- **Reads that see the latest state.** `ReadIndex` (thesis §6.4): the leader notes its commit index, confirms it's still the leader with a round of heartbeats, and the read waits until that index is applied. A new leader serves no reads until its no-op is committed, since until then it doesn't know what's committed. The leader's lease is an option (Q521).

### Roles

| Role | Votes | Keeps the log | Can lead | Runs the group's pipelines (step 6) |
|---|---|---|---|---|
| **Voter** | yes | yes | yes | when it leads |
| **Witness** | yes | yes | only to pass leadership on | never |
| **Learner** | no | yes | no | no |

- **Three voters are needed** to survive one failing (state.md): a majority of two is two. A witness counts as a voter. So the Mac and strawberry as voters, with cranberry as a witness, survive any one of them failing.
- **A witness may have to lead.** If the leader fails after an entry reached only it and the witness, the other voter's log is behind, and the witness won't vote for it. Without leading, the witness would wait for the old leader forever. So a witness starts an election, after a longer timeout than a voter (2 to 3 times as long), and once leader, brings a voter up to date and hands leadership to it (`TimeoutNow`). It never counts as the active daemon (Q519).
- **A new daemon joins as a learner,** and is made a voter or a witness once it has caught up (Q520). Otherwise a new voter with an empty log counts towards the majority from the moment it's added, and a group of three becomes one that needs three of four while the newcomer copies the log.

### Membership

Each configuration lists the members: a daemon's ID (its `daemon/id`), its role, the meep:// address it's reached at, and the key its peer identity proves itself with (Q513). It also holds the group's timings (Q518). Changes go through the log, one daemon at a time:

- **Add:** the leader connects to the new daemon's `@raft`, checks its peer identity, and invites it (Q517). It's added as a learner, sent the log or a snapshot, then made a voter or witness when its log is within an election timeout's worth of the leader's.
- **Remove:** any member, the leader included. A leader removing itself keeps leading until the change is committed, without counting itself, then hands leadership to the voter most up to date.
- **Messages from daemons that aren't members are dropped.** That's what keeps a removed daemon that doesn't know it's been removed from disturbing the group: its requests for votes are never read.
- **One change at a time.** A change is refused while another isn't committed yet, and before the leader's no-op is.

### Timing

The node counts ticks. The host ticks it every 50 ms on the daemon's steady clock (`TimeProvider`'s timestamps), never the wall clock, so a clock set back by NTP changes nothing.

- **Per group:** the heartbeat and the election timeout are in the configuration, so every member agrees on them and they change through the log (Q518). The default is a heartbeat every 200 ms and an election after 2 s of silence, a randomised 2 to 4 s. etcd's defaults (100 ms and 1 s) are for data centres. On Wi-Fi, power saving holds packets for a few hundred milliseconds, and a Pi Zero's garbage collector can pause for as long.
- **Election time** is then about 2 to 4 seconds after a leader fails, plus a round trip.

### Storage

Raft's state lives in `~/.meep/raft/`, made with `PrivateFolders` (Q529). It reuses the state store's files (state-store.md):

```
~/.meep/raft/
    lock                  held while the daemon has it open
    00000003.snapshot     the group, this daemon's ID, the last index and term it covers, its configuration, the state machine
    00000003.log          blocks of entries and of the term and vote, since the snapshot
    00000002.snapshot     the generation before, kept as a fallback
    00000002.log
```

- **The same blocks** as the store (`StateFile`): a kind, a length, a CRC-32 and a payload, compressed above 128 bytes. A log is a `StateLog`, made ahead in 64 KiB of zeros and synced with `fdatasync` on Linux, which on the Pis' SD cards cost 0.7–0.9 ms for a small write (state-store.md, "Wear").
- **Entries replace the tail.** A follower whose log disagrees with the leader's cuts it back. On disk that's an entries block starting at an index the log has already: reading it back cuts there. The file is only ever appended to.
- **Every `Ready` with a new term, vote or entries is synced** before its messages go (Q524). The state store's `state-flush` doesn't apply: Raft can't wait a second, or five on an SD card. A commit index alone isn't synced, since it can be learned again.
- **Compaction is a snapshot,** as in the store: when the log is bigger than the last snapshot and than 1 MB, the state machine writes all of itself, and a new generation starts (Q523).
- **Damage.** A block cut short at the end is a write that didn't finish, and is cut off. A damaged block in the middle stops Raft from starting, whatever `state-damaged` says: a member that carried on with a shorter log could vote for a leader missing entries it had acknowledged. `meep raft leave --force` forgets it, and the group sends it everything again.

### Carried over meep://

Raft's messages go to each daemon's own inbox, `meep://host/@raft` (Q465):

- **The same handshake** as any meep:// connection: each side proves its peer identity against the other's trust store. The sender needs `meep.peer.send` for `@raft`, the receiver `meep.peer.receive` for its name (Q516).
- **Then a frame of a new kind,** `Raft`: the group's ID, the sender's clock, the clock stamps that measure offsets, and a batch of Raft messages as CBOR (Q514). Not pipeline messages: those carry types, families and verifications Raft has no use for, and each costs about 10 µs to write.
- **One connection each way** between each pair (Q515). Each daemon connects to each other member's `@raft`, and sends; it receives on its own. Raft copes with messages lost, sent twice or out of order, so there's no acknowledgement or resending: a message that can't be sent is dropped, and the next heartbeat makes up for it.
- **Who sent it.** Every message names the member it's from. On a connection that proved key K, only messages from the member whose key is K are read (Q513).
- **The group's ID** is in every frame, so a daemon from an old test group can't join a new one by mistake.

### Clocks

As state.md's "Clocks" says, Raft doesn't need clocks that agree. But its frames measure them almost for free (Q525). Each frame carries:

- `sent`: the sender's clock as it wrote the frame;
- `echo`: the `sent` of the last frame it received from the daemon it's writing to, and when that frame arrived.

The daemon that gets the frame back has four times: when it sent, when the other received, when the other replied, and when the reply arrived. Those give the offset to within half the round trip, as NTP does. Each member keeps the sample with the smallest round trip from the last minute, since that's the one least delayed one way and not the other.

- **A notice** when a member's clock is more than a second from this one's, and again when it's back.
- **`meep raft status`** shows each member's offset and round trip.
- **Correcting Meep's own pipeline clock** while the computer's isn't synchronised, by the median of the members' offsets, is left for later. It's in `ToDo.md`. The offsets it would use are measured now.

### A failure detector that only reports

Each daemon keeps the gaps between messages from each member, and works out φ, as Akka's phi-accrual detector does: how unlikely the silence so far is, given the gaps seen. `meep raft status` marks a member "suspect" when φ passes 8. It never starts an election: only the election timeout does that, so a detector that misjudges Wi-Fi can't make things worse (Q526).

## Room for steps 5 and 6

- **`Change` and `Check` (step 5).** An entry has a kind: a no-op, a configuration, a note, or a command. A command carries a topic, as `change`, and its bytes. The host hands committed commands to whoever registered the topic, and each topic's state goes into the snapshot. The note, `meep raft note`, is a command of its own topic, there to test with and to see that the log carries on.
- **Standby (step 6).** The host says which member leads, in which term, and raises an event when that changes. The leader that isn't a witness is the active daemon. A state frame carries the term it was sent in, and a follower refuses one from a term older than its own: the fence state.md describes. Nothing here sends state frames yet.

## The command line and the daemon

```
meep raft init [--address meep://mac.local:7380] [--heartbeat 200ms] [--election 2s]
meep raft add strawberry.local [--witness]
meep raft remove <member>
meep raft lead <member>
meep raft status [--json]
meep raft members
meep raft note "text"
meep raft leave [--force]
```

- **`init`** makes a group of one, this daemon. It needs the daemon's `listen` address, as other daemons reach it there. The address defaults to this machine's name with `.local` and the listen port.
- **`add`** asks the leader to invite the daemon, add it as a learner and make it a voter (or a witness) once it's caught up. It shows each step as it happens.
- **`lead`** hands leadership to a voter, as before taking the leader's machine down. Only the leader can, so it's run there.
- **`status`** shows the group, its term, its leader, the commit and applied indexes, and each member's role, how far its log has come, its clock offset and round trip, and whether it's suspect.
- Against the daemon: `GET /raft` needs `meep.daemon.observe`; `POST /raft/init`, `/raft/members`, `DELETE /raft/members/{id}`, `/raft/leader`, `/raft/notes` and `/raft/leave` need `meep.daemon.control`.

## How it's tested

### The simulation

A seeded, deterministic simulation, as FoundationDB and TigerBeetle test theirs. One `Random` drives everything. The network, the disks and the clocks are the simulation's, so the same seed always gives the same run, and a failure prints the seed that reproduces it.

- **Time** is virtual. Each daemon ticks every 50 ms of it, its clock running up to 1% fast or slow. Events (ticks, messages arriving, disks finishing) are kept in order of time.
- **The network** drops messages (up to 20%), delays them (1 to 200 ms, more at times), sends some twice, and so reorders them. Partitions come and go: one daemon cut off, a majority from a minority, or one-way.
- **Disks** take time to sync. A crash while a write isn't synced loses it, and may leave the last block torn.
- **Daemons** crash and restart, losing everything but what's on their disk.
- **Clients** propose commands with IDs and serials, retry when they don't hear back, and read through `ReadIndex` (and the lease, in some runs).
- **Membership** changes as it runs: daemons added and removed, one at a time.

After every step, it checks:

- **Election safety:** at most one leader in each term.
- **Log matching:** two logs with an entry of the same index and term hold the same entry there, and the same entries before it.
- **Leader completeness:** a leader's log holds every entry committed in an earlier term.
- **State machine safety:** no two daemons apply different entries at the same index, and each applies in order without gaps.
- **Retries:** no client's command is applied twice.
- **Reads:** a read started after a write was acknowledged sees that write.
- **Liveness, at the end:** with the network healed and every daemon running, a leader is elected and a last command commits within a bound.

### A test of its own for each risky part

- A vote or entry sent before it's saved is caught by the safety checks (a host that does so on purpose).
- PreVote: a follower cut off and brought back doesn't raise the group's term or depose its leader. CheckQuorum: a leader cut off from the majority steps down within an election timeout.
- InstallSnapshot: a follower far behind is brought up to date in pieces, with pieces lost, repeated and out of order.
- Membership: the scenario from the 2015 bug report, which breaks without the no-op rule, doesn't break with it.
- Retries: a proposal sent three times, through two leaders, is applied once.
- ReadIndex: a deposed leader that doesn't know it can't serve a read; with the lease, one serves reads only within its lease.
- The witness: a witness with an entry the other voter lacks leads, then hands leadership over.

## What was built

Everything above is built, on branch `claude/raft-f277ff`, as recommended in the questions below. Each is cheap to change once answered.

### Where it is

- `src/Meep2.Raft`: the pure state machine. It has no I/O, no clock and no threads. A host calls `Tick`, `Step` and `Propose`, takes a `Ready`, saves it, sends it, applies it and calls `Advance`, as etcd's does.
- `src/Meep2.Daemon/Raft`: the daemon's host. `RaftDisk` keeps the log and snapshots on the store's blocks. `RaftPeers` keeps one connection to each member. `RaftClock` keeps offsets and φ. `RaftHost` runs it all on one task, ticked every 50 ms by the daemon's clock, but syncs the log off it, and each connection encodes and decodes its own frames ("Sending and saving" below).
- `src/Meep2.Modules/MeepLink.cs`: the meep:// handshake, taken out of Send and Listen so Raft can use it.
- `src/Meep2.Cli/RaftCommands.cs`: `meep raft`.

### Where it differs from the text above

- **A member is known by its daemon's ID and its key's fingerprint** (`SHA256:…`), not the key ID. Two daemons on one machine share a key ID, as `meep trust peer` names the key after the machine.
- **There's no invitation message.** A daemon in no group takes the first append, heartbeat or snapshot sent to it by a leader as the invitation. It's refused when `raft-join = "refuse"`, or when it's the group this daemon has just left.
- **Each frame carries the sender's own `@raft` address,** so a daemon that has just been invited can answer before it has the configuration.
- **A member that's removed hears so.** The leader keeps sending to it for an election timeout after the change commits, and reads its answers, so it learns it was removed. It then says so, and waits for `meep raft leave`.
- **A member carries the role it's to become** while it's a learner, so the leader's host can promote it once it's caught up, even after a change of leader.
- **`MEEP_RAFT_TRACE=1`** in the daemon's environment writes every message sent and received to its log.
- **An I/O error writing the log stops Raft** on that daemon, and the group carries on without it.

### Tests

- The simulation: 60,000 seeds (10,000 for each of six scenarios) passed in Release, in 8½ minutes. The usual run is 1,150 seeds in about 20 seconds; `RAFT_SEEDS` and `RAFT_FIRST_SEED` run more or others.
- A test of its own for each risky part, in `RaftNodeTests` (22 tests), and the storage in `RaftStorageTests` (8).
- `RaftDaemonTests` runs three daemons in one process over real meep:// connections: a group made with `init` and `add`, its leader stopped and a new one elected, invitations refused, a member leaving, and leadership handed on and the old leader removed. It takes about a minute.

### On real machines

A Mac (iMac Pro, APFS), strawberry (Pi 4, SD card) and cranberry (Pi Zero 2 W, SD card, the witness), on the home network, 8 December 2026.

| Measure | Result |
|---|---|
| Adding strawberry, then cranberry | 4.7 s, 7.0 s |
| A save (sync) on the Mac (`F_FULLFSYNC`) | 22.6 ms |
| A save on strawberry, cranberry | 1.7 ms, 2.1 ms |
| A note committed, Mac leading, written on the Mac | median 50 ms (45 to 211) |
| … written on strawberry, cranberry | median 52 ms, 70 ms |
| Election after the Mac leader was killed (`kill -9`) | strawberry led, in term 2, about 2.9 s later |
| A note committed, strawberry leading, written on strawberry | median 8.3 ms |
| … written on cranberry | median 15 ms |
| Memory of the daemon with Raft (RSS) | 142 MB on strawberry, 139 MB on cranberry |
| The Mac's clock, measured through Raft | 3,982 ms behind both Pis; `sntp` says 3,979 ms slow |

- With the Mac leading, its sync was most of a commit's cost. With a Pi leading, a commit took two SD-card syncs and a round trip.
- After the failover the log carried on, and the Mac rejoined as a follower and caught up when it was started again.
- Each member logged a notice that the Mac's clock was 4 seconds off.

### Group sizes

Groups of 1, 3, 5, 7 and 9 members, 8 and 9 December 2026, on six machines:

- strawberry: Pi 4 on Ethernet. It led in every measurement.
- huckleberry: Pi 4 on Wi-Fi, running a second member from size 7.
- cranberry, cloudberry and lingonberry: Pi Zero 2 W on Wi-Fi.
- The Mac, on Wi-Fi, running one member at size 7 and three at size 9.

| Members | 1 | 3 | 5 | 7 | 9 |
|---|---|---|---|---|---|
| Added | | huckleberry, cranberry | cloudberry, lingonberry | Mac, huckleberry's second | two more on the Mac |
| A note written on the leader, median (95th percentile) | 4.1 ms (4.8) | 7.4 ms (9.9) | 11.6 ms (19.7) | 10.0 ms (19.8) | 14.1 ms (23.7) |
| … written on cranberry, a follower, median | | 17 ms | 24 ms | 24 ms | 24 ms |
| Notes a second, 16 writers on the leader | 1,364 | 971 | 581 | 523 | 484 |
| … before batching, below | 444 | 374 | 254 | 261 | 256 |
| … their median wait | 11 ms | 16 ms | 25 ms | 29 ms | 31 ms |
| Election after `kill -9` of the leader, median of 5 (range) | | 2.5 s (2.3–3.6) | 2.7 s (1.9–3.3) | 2.3 s (2.1–2.6) | 2.4 s (2.0–2.7) |
| `meep raft lead` back to strawberry | | 40 ms | 42–84 ms | 42–86 ms | 57–124 ms |
| Leader's CPU, idle (one core is 100%) | 1.6% | 2.4% | 3.5% | 4.2% | 4.4% |
| A Pi Zero follower's CPU, idle | | 2.0% | 1.9% | 2.1% | 2.0% |
| Leader's CPU with 16 writers | 114% | 142% | 125% | 133% | 133% |
| Leader's memory (RSS) | 133 MB | 161 MB | 173 MB | 185 MB | 193 MB |

What it shows:

- **A note waits for the slowest member of the fastest majority,** not for everyone.
  - At 3, the leader and huckleberry are a majority, so a note takes one Pi 4 round trip and two SD-card syncs.
  - At 5, a majority must include a Pi Zero on Wi-Fi, and the median nearly doubles.
  - At 7, huckleberry's second member joins that majority, so it's a little faster than at 5.
  - At 9, the majority needs two of the Zeros and the Mac members (the Mac's sync takes 23 ms).
- **Throughput falls as members are added, but less with each step.** The leader sends every batch to each follower and reads each answer. It ran at about 1.3 cores of the Pi 4's four, whatever the size. Most of its loop's time turned out to be syncs, not sending: see "Sending and saving" below.
- **Elections don't get slower with more members.** They take the election timeout (2 to 4 s, randomised) plus a round of votes. A follower that hears nothing for its timeout starts one, and the first to start usually wins: cranberry, a Pi Zero, won 9 of the 20.
- **Handing leadership on takes about 50 ms,** against 2–3 s for an election after a failure. So `meep raft lead` before taking a leader's machine down costs almost nothing.
- **Idle cost is small:** heartbeats five times a second cost the leader about a third of a percent of a core for each follower.
- **Memory is the cost to watch on a Pi Zero.** A follower took 143–177 MB of its 415 MB.
- **Adding a member took 5.6 to 10 s,** the Pi Zeros taking longest, with 13,000 to 40,000 notes in the log. That includes the new daemon's first TLS connections and the leader's once-a-second check for learners that have caught up. I haven't measured how it divides.
- **Pi Zeros on Wi-Fi sometimes took 300–800 ms** to answer, which shows in the 99th percentile. Wi-Fi power saving was on on every Pi (`iw dev wlan0 get power_save`), the usual cause.

Found and fixed while measuring:

- **Batching.** The host saved and synced after every message and proposal it took. Now it takes everything already waiting, up to 1,024 items, and saves once, as etcd does. That's the "before batching" row above. The group of nine was upgraded to it one member at a time, without stopping, as a test in itself.
- **A false notice.** A daemon that had just joined logged "this daemon was removed from group …" as it applied the configurations from before it was added. It now says so only when this daemon was a member and isn't any more.
- **`meep raft lead <member>`** (`POST /raft/leader`) hands leadership to a voter. The core had it already (§3.10); the benchmark needed it to put the leader back on strawberry after each election test.

Caveats: the notes are about 20 bytes each, and the writers were a Python script on strawberry itself, sharing its CPU. huckleberry's two members share one SD card, and the Mac's three share one disk, so sizes 7 and 9 are kinder than nine separate machines would be.

### Sending and saving

Measured on 9 December 2026, after the group sizes above: five Pis (strawberry leading, on Ethernet; huckleberry; three Pi Zero 2 Ws), each with one member, with 16 writers on strawberry, and timers on the leader's loop that have since been taken out.

Sending was already parallel: each member has its own connection, with its own task and queue. What held the loop up was the disk:

| Leader's loop over 10 s, 16 writers | 3 members | 5 members |
|---|---|---|
| Busy | 9.6 s | 8.6 s |
| … saving and syncing | 6.7 s | 6.1 s |
| … encoding frames and queuing them | 0.6 s | 0.7 s |
| … decoding, stepping and applying | 0.65 s | 0.65 s |
| Syncs | 4,986 | 4,949 |

What changed, in order:

- **A change of commit index alone isn't synced.** The log ignored `Ready.MustSync`, so every commit paid for a second sync, on the leader and on every follower. A member that loses a commit index learns it again from the leader, as in etcd. The leader's syncs fell from 4,949 to 4,040 for 5 members, and throughput rose from 740 to 816 notes/s.
- **The sync is done off the loop.** A Ready that must be synced is saved on another thread, and the loop carries on taking frames and proposals into the node, which go into the next save. The leader sends its appends and heartbeats before saving, in a term already on disk (§10.2.1 of Ongaro's thesis); answers and votes wait for the save. The node counts the leader's own entries towards a commit only once they're saved, so this is safe. The loop went from 67–78% busy to 22–28%.
- **Each connection encodes and decodes its own frames,** so the loop no longer encodes the same entries for each follower in turn.

Restarting strawberry with the sync on the loop and off it, three times each, on the same group: off the loop won every pair, by 724 notes/s against 680 on average, with a lower 95th percentile (33–40 ms against 35–43). With the build as it is now, 3 members took 1,061 and 1,067 notes/s, against 883 before these changes. 64 writers took about 1,000 notes/s with 3 or 5 members, with or without the changes.

What limits it now isn't the loop, which is idle three-quarters of the time, nor the disk, busy less than a third of the time on every member. The daemon used 1.6–2.3 of strawberry's cores, about 2 ms of CPU for each note. It sent about 2.7 frames for each note and took 2 back, each through TLS and a WebSocket, and each note came through the HTTP API, with the Python writers taking most of another core. Fewer, larger frames would help most: a frame that only carries a new commit index could wait for the next append while one is due. Round trips to the Pi Zeros on Wi-Fi took 2–4 ms on average, up to 12 ms, with power saving on.

## Questions

**Q512.** How many groups can a daemon be in?

- **One.** A daemon belongs to at most one group, which every member's daemon runs. The group's ID is in every message, so several groups (one per set of pipelines, as CockroachDB's ranges) can come later.
- **Many from the start,** each with its own folder, log and timers.

One. Three Pis and a Mac are one group, and many would multiply heartbeats on a Pi Zero for nothing yet.

**Answer:** Let's stay at one for now.

**Q513.** How is a member known?

- **By its daemon's ID,** with the fingerprint of its peer identity's key beside it in the configuration. A message is read only from a connection that proved that key.
- **By its key ID alone.** A daemon that makes a new peer identity becomes a new member.
- **By its address.**

The first. The ID lasts through a new key or a new address, and the key is what proves it.

**Answer:** The first.

**Q514.** What does a Raft message look like on meep://?

- **A frame of its own kind,** `Raft`, holding the group ID, clock stamps and the messages as CBOR, on a connection whose two ends have proved who they are.
- **Each one a Meep `Message`,** written by the codec, as a pipeline's are.

The first. The connection's proofs are what make a pipeline's messages trusted too: each message isn't signed on its own. The codec's types, families and verifications would cost time and bytes for nothing Raft reads.

**Answer:** Frame of its own kind.

**Q515.** How many connections, and what delivery?

- **One each way between each pair:** each daemon sends on its own connection to each member's `@raft`, with no acknowledgements or resending.
- **One between each pair,** both ways, which needs a rule for which daemon connects.
- **Send's delivery** (acknowledged and sent again).

The first. Raft already copes with lost, repeated and reordered messages, and resending an old heartbeat helps nobody.

**Answer:** The first.

**Q516.** Which permission lets a daemon talk Raft to another?

- **`meep.peer.send` for `@raft`,** which every peer identity holds now, with membership as the real gate: only members' messages are read, and only `meep.daemon.control` on a member changes who's a member.
- **A new `meep.raft.member`,** which `meep trust peer` doesn't give unless asked.

The first. Being trusted as a peer and being made a member by someone with control is two locks already.

**Answer:** The first.

**Q517.** How does a daemon join?

- **It accepts an invitation** from a trusted peer, if it's in no group. `meep raft add` on any member does it all, as `meep peer add` does (your note on doing the setup for people). A setting, `raft-join = refuse`, turns invitations off.
- **It must be told** with `meep raft join <group>` on its own machine first.

The first, with the setting. The invitation comes over a connection both ends have proved, from a peer this daemon chose to trust.

**Answer:** The first.

**Q518.** The group's timings.

- **A heartbeat every 200 ms and an election after 2–4 s,** kept in the group's configuration, so they're the same on every member and changed through the log.
- **etcd's 100 ms and 1–2 s.**
- **Set in each daemon's own settings.**

The first. Wi-Fi's power saving and a Pi Zero's pauses can each cost a few hundred milliseconds; an election after 1 s would come too often. Members that disagree would break the lease's sums.

**Answer:** The first.

**Q519.** What can a witness do?

- **Vote and keep the log, and lead only to hand leadership to a voter,** never being the active daemon. It waits 2 to 3 times as long as a voter before starting an election.
- **Never lead.** Simpler, but a group can then be stuck until the old leader comes back (see "Roles").
- **Vote only, without the log.** Smaller on disk, but it can't bring anyone up to date, and it needs a different algorithm.

The first.

**Answer:** The first.

**Q520.** How is a new daemon added?

- **As a learner first,** made a voter or witness once its log is within an election timeout's worth of the leader's.
- **Straight to voter.**

The first, as etcd and the thesis advise (§4.2.1). A Pi Zero copying a large snapshot over Wi-Fi could take a while, and the group shouldn't need it meanwhile.

**Answer:** The first.

**Q521.** Reads that must see the latest state.

- **`ReadIndex` always; the leader's lease as a group setting,** off by default.
- **The lease by default.**
- **`ReadIndex` only.**

The first. ReadIndex costs a round of heartbeats per batch of reads, a few milliseconds here, and depends on nothing about clocks. The lease saves that, but is safe only if clocks run at the same rate: a Pi whose clock is slewed fast by NTP after boot runs at up to 0.05% off, which the lease allows for; a paused VM doesn't. A member that restarts refuses votes for an election timeout, so its lost memory of the lease can't help elect a second leader.

**Answer:** The first.

**Q522.** Remembering clients, so retries apply once.

- **Each daemon process is a client** with an ID of its own and serial numbers, and the state machine keeps each client's results until it says it has them, for the 1,000 clients heard from most recently. A client the state machine has forgotten that sends a serial past 1 is told its session expired, rather than having it applied again.
- **No sessions:** every command is written to be safe to apply twice.

The first. `Change`'s transitions aren't safe twice: "Paid → Shipped" applied again would fail as an invalid transition, which is wrong too.

**Answer:** The first.

**Q523.** When to snapshot Raft's log.

- **As the store does:** when the log is bigger than the snapshot and than 1 MB.
- **Every 10,000 entries,** as etcd.

The first, for one rule across the store and Raft.

**Answer:** As the store does.

**Q524.** Syncing Raft's log on an SD card.

- **Every `Ready` with a new term, vote or entries is synced, always,** into room made ahead, as the store's log is.
- **Sync less often on SD cards,** as `state-flush` does.

The first. It isn't really a choice: an entry acknowledged before it's synced can be lost while the leader believes it committed. I list it so it's clear the store's SD-card setting doesn't reach Raft. It costs about 2 ms a save on the Pis' SD cards, and 23 ms on a Mac, whose sync waits for the drive's cache.

**Answer:** The first.

**Q525.** Clock offsets.

- **Measured from Raft's frames,** shown in `meep raft status`, with a notice beyond 1 s. Correcting the pipeline clock comes later.
- **Also correct the pipeline clock now.**

The first. The correction is how Q419 should end, and it deserves its own tests with clocks set wrong on purpose.

**Answer:** The first.

**Q526.** A failure detector.

- **Phi accrual, to report "suspect" only,** never to start an election.
- **None:** the election timeout is enough.

The first. It's a few lines, and "suspect" in the status explains a slow group before anything fails.

**Answer:** The first.

**Q527.** When the leader changes, how do step 6's state frames know?

- **The term is the fence:** the host raises an event with the new leader and term; a state frame carries its term; a follower refuses frames from an older term than it has seen.
- **A lease on being active,** renewed through the log.

The first, as state.md already says. Built only as far as the event.

**Answer:** The first.

**Q528.** What happens to a damaged Raft log?

- **Raft doesn't start on this daemon** until `meep raft leave --force`, whatever `state-damaged` says. The group carries on without it, and sends it everything again when it rejoins.
- **Carry on with what could be read.**

The first. Carrying on is safe for the store, which only this daemon reads. A Raft member that forgets entries it acknowledged can help elect a leader without them.

**Answer:** The first.

**Q529.** Where Raft's files live.

- **`~/.meep/raft/`.**
- **`~/.meep/state/@raft/`**, beside the pipelines'.

The first. It isn't a pipeline's state, and `meep state clear` shouldn't be able to touch it.

**Answer:** The first.

## After your answers

Every answer took the recommendation, as built, so nothing changed for them. The group-size tests that followed are under "Group sizes" above.

## A member left out for good (found in step 6)

Standby's simulation, at 1,000 seeds, found members that never rejoined their group. `RaftNode.Step` dropped every message from a daemon outside the member's own configuration, unless it was the leader the member knew, so that a removed member couldn't disturb the group. But a member that was away while a newcomer joined, and that came back after the newcomer had been elected, knew of no leader, so it dropped the new leader's appends too. It never learned the configuration that named the leader, and stayed a pre-candidate for good, while the leader kept it in probe at match 0. The liveness check didn't notice, since a majority still committed (seeds 286 and 368 with `Standby` on).

- **The fix:** appends, heartbeats and snapshots now get through from any sender whose term is at least the member's own. There's one leader a term, so such a sender speaks for the group, whatever the member's configuration says. Election messages (PreVote and Vote) from strangers are still dropped, which is what the filter is for, and so is everything from a stranger of an older term.
- **The liveness check is stricter:** after healing, once a value commits, every up member of the leader's committed configuration must know the leader, within the same 30 s. Without the fix, it fails on both seeds; with it, it passes at 1,000 seeds. Standby's convergence check no longer leaves such members out, and counts none.

**Q586.** Which messages a member hears from a daemon outside its configuration.

- **A leader's appends, heartbeats and snapshots of its term or later,** and nothing else (election messages, answers, reads) unless it's the leader the member knows or a departing member answering. As built.
- **Everything of its term or later,** as etcd does in effect (it has no such filter; a removed member is kept quiet by PreVote and CheckQuorum alone).
- **Only what came before,** and have a returning member ask a seed for the configuration instead.

The first. It closes the hole without letting a removed member's elections back in, which is what the filter was for. The second leans on PreVote and CheckQuorum being on, which they are by default but needn't be. The third adds a request the protocol doesn't need.

**Answer:** The first, as built.

## Who leads while a save is under way (found by an intermittent test)

Saves are done off the loop, and the host told itself who leads only once the save that came with the news was done. So a daemon just elected led, and `meep raft status` said so, while `meep raft lead` naming it was refused with "Leadership can't be handed to …: it leads already."

- **The fix:** what asks who leads asks the node: `meep raft lead`, the leader its refusal names, and a follower asking the leader to move a machine (Q558), which could ask the old leader or none. The host keeps the leader it last logged only to log each change once.
- **A handover still waits for `Leadership`, not the node.** `meep raft lead` lets standby go when it returns. With three voters the others can elect the new leader while the old one is still saving its vote, so the old one's node knows a save before its `Leadership` does. Returning in between would let standby start its pipelines again on the old leader.
- **Tests:** `RaftHost.Saving` lets a test hold a save up, as a slow disk does. `RaftDaemonTests` holds up the new leader's first save and asks it to lead, and holds up the old leader's vote during a handover; the first failed without the fix, and the second fails if the handover asks the node.

## Steady writes put off the host's other work (found while fixing the test above)

After each `Ready`, the host also connects to new members and lets go of old ones, works out `Leadership`, and compacts the log. It did these only once the node had no more `Ready`s. But while a save is under way the node takes the next entries, so with entries arriving during every save there was always another, and that work never came.

Checked on 30 December 2026, with a test that writes the next note during each save, for 30 seconds:

- **A new member was never connected to,** so it was never added, until the writing stopped.
- **A new leader's `Leadership.LeadsHere` stayed false,** so its standby pipelines wouldn't have started.
- **The log was never compacted,** and only grew.
- **A leader that lost the lead did hear so,** though it had been written to just as steadily. It takes no more notes itself, and a new leader sends each follower one append and waits for the answer before it sends more, so there's a pause.

What changed in `RaftHost`:

- **That work is done before each `Ready` is taken** (`Settle`), not after the last. Nothing is being saved then, so it has the disk to itself. The node may hold entries that aren't saved yet, though, which it never did before.
- **`Leadership` is as of the last `Ready` saved and applied,** not the node's latest (Q999). `LeadsHere` needs an entry of this daemon's own term to be applied here, not only committed. When the host has nothing left to do, both are the same as before.
- **Compaction writes only the entries already saved.** The rest go in the next save, with the term they're of. The simulation found no harm in writing them early, but this way the folder never holds anything that hasn't been through a save.

Notes per second were the same within the noise: 16 writers on the leader of two daemons on one Mac made 179 to 318 with the change and 210 to 355 without, four runs each.

**Tests.** `RaftDaemonTests` has one each for the member, the new leader and compaction, and each fails without the change. The compaction test also opens a copy of the folder as a crash just afterwards would leave it. The simulation has hosts that take input while they save, as `RaftHost` does (`SavesAside`). Until now its hosts kept input waiting. The usual run has 100 seeds of it, and 1,600 passed.

**Q999.** What does `Leadership` say while the node is ahead of what's been saved?

- **What the last `Ready` saved and applied said.** As built. Standby hears of a new leader or term once it's on this daemon's disk, as it always has. A leader that's deposed during a save tells standby at the end of the next one: two saves at most, rather than one.
- **What the node says now, at the end of each save.** A deposed leader's pipelines stop up to one save sooner. But standby could act on a term that a crash then takes back: a follower that has told its leader of a newer term stops the leader's pipelines until there's a new election (Q570).
- **At once when this daemon stops leading, even during a save; otherwise as built.** The soonest stop, which matters if a disk stalls for seconds. But `Leadership` would then say that this daemon is the leader and doesn't lead, until the save is done.

The first. A save takes milliseconds, and followers refuse a deposed leader's frames either way.

**Answer:** The first, as built.

**Q1000.** Compaction still runs on the host's loop, and now it also does so under load. Should it move off, as saves did?

- **Leave it on the loop.** As built. The loop answers nothing while the snapshot is written and synced. With the thousand notes a group keeps at 4 KB each, the longest pause seen on the Mac was a third of a second. The election timeout is 2 seconds unless it's set.
- **Write it off the loop, as a save.** The loop would only make the snapshot's bytes. It's more to get right: a save has to wait for the compaction, and a crash between them has to leave either generation whole.

The first, until a pause is seen to matter. It hasn't been measured on the Pis' SD cards, which is where it might.

**Answer:** The first, as built.
