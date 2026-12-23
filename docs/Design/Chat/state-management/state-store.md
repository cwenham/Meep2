# The state store, locally

Written 8 December 2026, on the branch `claude/state-store-d7a75e` from `main` at 5313c14. Step 3 of the order of work in [state.md](state.md). Questions are numbered from Q498: the branch `claude/markdown-escaping-6c4c22` already uses Q490–Q497. I've built to my recommendation wherever a different answer would be cheap to change later, and said where I stopped at the design. Please answer inline.

## What's settled

state.md's answers decide most of it:

- **Q410.** Modules hold state in containers the store owns, which track what changed.
- **Q411.** A delta is the latest value of each entry that changed since the last flush, or its deletion, in a numbered frame.
- **Q412, Q413.** CBOR, behind a `StateWriter` and `StateReader` of our own; Zstandard without dictionaries, nothing below 128 bytes compressed.
- **Q414.** Messages held with leases aren't state.
- **Q415, Q416.** A held message keeps its own content, stubs for its ancestors, and content for the ancestors the pipeline reads with `fam`. Credentials are checked again when read.
- **Q417.** `meep.state.read` and `meep.state.write`, scoped by pipeline.
- **Q418.** `ModuleMatcher` maps saved state to modules across edits, keeping it only where the verb and the parameters that shape it are unchanged.
- **Q419.** Times are saved in UTC, and restored timers wait for a synchronised clock, or 2 minutes.
- **Q420.** `Interval` takes `missed=one` by default, or `skip` or `all`.
- **Q421, Q422.** Snapshot and log files in `~/.meep/state/<pipeline>/`, written at each flush, every second by default, with `fsync`.
- **Q423.** Daemon pipelines save; `meep run` saves only with `--state`; `@state=none` and `@state=local` on a module.
- **Q424, Q425.** Scripts stay stateless; Bayes trees stay in their own files.

What's left is how the files are laid out and kept whole, when to compact, how to recover, what a module sees when its saved state doesn't fit, limits, memory, and tests.

## What a module sees

```csharp
// At start, or the first time it needs them:
_keys = context.State.Map<string, Watch>("keys", new StateOptions { Shape = $"by={by} after={after}" });
_mark = context.State.Value<IntervalMark>("tick");

// On a change:
_keys[key] = watch;          // marks "keys"/key changed
watch.Times++;
_keys.Changed(key);          // a value changed in place has to say so
_keys.Remove(key);           // a deletion, written as one

// Watch : IStateEntry<Watch>
public void Write(StateWriter w) { w.WriteMessage(Last); w.WriteUtc(SeenUtc); w.WriteInt32(Times); … }
public static Watch Read(StateReader r) => new(r.ReadMessage(), r.ReadUtc(), r.ReadInt32(), …);
```

- **Containers.** `StateMap<TKey, TValue>` and `StateValue<T>`. A key is text, a whole number or a GUID. A value is one of those, a number, a boolean, a time, a duration, a message, or a type that implements `IStateEntry<T>`.
- **Changes.** Setting or removing a key marks it. A value changed in place needs `Changed(key)`, as a mutable class can't tell the map it changed. That's the one thing a verb's author can forget; the tests for each verb that holds state restart it and compare.
- **Restoring.** A container comes back filled when it's opened, if the store has state for it. `IsRestored` says so. Indexes worked out from the state, such as `Expect`'s queue of what's due, are rebuilt by the module.
- **`StateWriter` and `StateReader`.** An entry writes its fields in order, and reads them back in the same order. A reader past the last field written gets nothing more (`HasMore` is false), so a later version of a verb can add fields at the end and still read old state.
- **The clock.** `context.State.ClockReady` completes once restored times can be believed (Q419). A module that restored timers asks for a flush, and does them then.
- **Memory.** `context.State.Bytes` is what the module's state took to write, as last written, and `context.State.Limit` its cap (Q503).
- **Without a store,** as in `meep run` without `--state`, or under `@state=none`, the same containers work, in memory only.

### Which modules hold what

| Module | Saved | Notes |
|---|---|---|
| `Interval` | Its last tick's number and time (UTC) | `missed=` decides what a gap does (Q420). A finished `count=` stays finished (Q508). |
| `Enumerate` | Its place in the book | |
| `Expect` | Each key: its last message, when it was seen, when its clock started, how many `Missing` have gone and when, whether `keys=` lists it | Due times are worked out again from these. |
| `Batch`, `Zip` | Nothing | Everything they hold is in flight with its leases (Q414). See Q505 for messages that have no lease. |
| `Learn`, `Classify` | Their own files | Q425. |
| `Distribute` | Nothing | Each copy of its branch keeps its own. |
| Listen.Meep's remembered IDs, Send.Meep's queue | Not yet | Later: see "Room for what's next". |

## Which state is whose

Each container is named by its module's number, its inflection and its own name: `3/Expect/keys`. A number lasts only as long as the text, so:

- **A snapshot holds the pipeline's text** and the text of each file it includes. Opening the store, the loader matches the saved text's modules to the running text's with `ModuleMatcher`, as `meep run --replay` does (`StateMatching`, beside `ReplayMatching`), and renumbers the saved state. A module that isn't matched loses its state, with a notice.
- **A live change writes a new snapshot,** so a log never spans two texts. Modules that carry on through a change keep their containers in memory as they are.
- **A module whose instance is replaced** (new parameters it couldn't take) finds the same containers when it opens them, as long as their shape fits.
- **Shape.** A container can say what shapes its state: Expect's `by=` and `after=`, and whether it's `every=` or `within=`. If the saved shape differs from the module's, the state is dropped, with a notice (Q501). Parameters that don't change what the state means, such as `every=`'s length, aren't in the shape, so the state carries on.
- **A module taken out** has its state set aside for `state-keep-removed`, 7 days unless set, and takes it up again if it's put back (Q796 in [changed.md](../changed.md)).
- **Under Distribute,** a change in the number of copies drops the state of every module in its branch, as Q418 said, since keys would be in the wrong copy.

## The files

```
~/.meep/state/Orders/
    lock                  held while a process has the store open
    00000007.snapshot     generation 7: everything, as of when it was written
    00000007.log          frames written since
    00000006.snapshot     the generation before, kept as a fallback
    00000006.log
```

The folder is made with `PrivateFolders`, readable by the owner only. A pipeline's name becomes the folder's name with anything outside letters, digits, `-`, `_` and `.` written as `%XX`, so `orders/eu` is `orders%2Feu`.

Both kinds of file are 8 bytes of magic (`0x89 MEEPSTA`), then blocks: `[kind: 1 byte][length: 4 bytes][CRC-32 of the payload: 4 bytes][payload]`. Recordings use the same head without the CRC, since each of their segments is a Zstandard frame with its own checksum; a state frame below 128 bytes isn't compressed, so it needs one of its own. A payload starts with a byte saying whether it's compressed.

- **A snapshot** is a header block, a block for each container, and an end block. The header holds the format, Meep's version, the pipeline's name and text, the files it includes, the generation, the epoch, and the sequence number of the last frame it holds. The end block counts the containers, so a snapshot without one is incomplete.
- **A log** is a header block (its generation, and the epoch of the process writing it), then a frame block for each flush that changed something.
- **A frame** is `[epoch, sequence, time, changes…]`, each change being a container's identity, its shape, its version after the change, and its entries: `[key, value or nothing for a deletion, time written]`. Messages the entries hold are written once per container per frame, in a codec segment, and referred to by number.
- **A container's version** goes up by one with every frame that changes it, and never goes back, through snapshots and restarts. Applying a change checks that it's one more than the version held: Orleans's ETag. Locally, only a mixed-up folder fails it; step 6 will hang the leader's term on the same check.
- **The epoch** goes up each time the store is opened. A frame from an older epoch than its log's header is refused: a writer that lost the folder and doesn't know it.

## Keeping them whole

Measured today on the Pis' SD cards (ext4, `noatime`), from Python, so with nothing of .NET's in the way:

| | strawberry (Pi 4) | cranberry (Pi Zero 2 W) |
|---|---|---|
| append 300 bytes, `fsync` | 2.5 ms median, 9 ms worst | 3.9 ms median, 17 ms worst |
| write a 20 KB snapshot, `fsync`, rename, `fsync` the folder | 7.1 ms median, 14 ms worst | 14.9 ms median, 28 ms worst |

So a flush a second with `fsync` costs a Pi Zero about 0.4% of a second, on a thread of the store's own. What it costs the card is under "Wear".

- **When.** A frame is written only if something changed, so a quiet pipeline writes nothing. Each frame is synced (Q422): with `fdatasync` on Linux, into room made ahead (see "Wear").
- **Order.** Each flush: every module with changes hands them over on its own turn, between messages; then the store's own thread writes one frame and syncs it. Nothing a module does waits for the disk.
- **A torn write** leaves a block cut short at the end of the log, or followed only by zeros (see "Wear"). Its length or CRC gives it away, and the log is cut back to the last whole block when it's opened.
- **A damaged block in the middle** (a bad SD card) stops the reading there: frames are deltas, so later ones can't be applied over a gap. The rest of the file is kept beside it, as `00000007.log.damaged-20261208T1402`, the pipeline carries on with what was read, and a notice says what was lost (Q500).
- **A snapshot** is written as `00000008.snapshot.tmp`, synced, renamed to `00000008.snapshot`, and the folder synced. Then `00000008.log` starts, and generation 6 is deleted. A crash before the rename leaves a `.tmp`, which opening deletes; generation 7 is whole. A crash after it leaves generation 8 with no log, which is fine.
- **A damaged snapshot** falls back to the generation before, and its log. That loses what changed since, but nothing older.
- **A full disk** fails the write. The frame is kept in memory and tried again at the next flush, with one notice, and the pipeline carries on. Changes pile up in memory, but no more than the state itself holds, since a frame holds each entry's latest value.
- **One writer.** The `lock` file is held with an exclusive lock (`flock` on Linux and macOS) while the store is open. A second process opening the same pipeline's state is refused (Q502).
- **Tampering.** The folder is the user's alone, as the trust store is, and checked the same way when it's opened. Anyone who can write it can write `~/.meep/trust` too, so state is believed as this daemon's own (Q416's checks still run on credentials it holds). State from elsewhere, through `meep state import` later, will be checked as a peer's.
- **Reading** keeps to the codec's limits: nesting, counts, and a 64 MB cap on any one block, against a file made to exhaust memory.

## Wear

An SD card wears with what's written to it, and ext4 writes far more than a frame for each `fsync`. Measured on both Pis with a 58-byte frame:

| | written to the card for each frame, in a burst | at one frame a second, above idle | sync, median |
|---|---|---|---|
| append, `fsync` | 16 KiB | 15 KiB a second | 2.6 ms (Pi 4), 3.9 ms (Pi Zero) |
| append, `fdatasync` | 16 KiB | | 2.7 ms, 4.2 ms |
| write into room made ahead, `fdatasync` | 4 KiB | 5.5 KiB a second | 0.7 ms, 0.9 ms |

An append changes the file's length, so every sync commits ext4's journal as well as the page. A write into room already there, synced with `fdatasync`, writes only the page. The journal then catches up the file's time every few seconds on its own, which is the rest of the 5.5 KiB.

So the log is made ahead in steps of 64 KiB of zeros, real ones, since ext4 marks room made with `fallocate` as unwritten and writing into it changes the metadata again. Frames are written into it, and synced with `fdatasync` on Linux; elsewhere with the system's full sync (`F_FULLFSYNC` on macOS). Reading takes the zeros after the last block as the end. A frame cut short in that room is followed by zeros, so it reads as a write that didn't finish, as one cut short at the end of the file does.

At one frame a second that's about 0.5 GB a day on the card rather than 1.3 GB. A pipeline that changes state less often writes less: a frame is only written when something changed. `state-flush` longer than a second divides it further.

## Compaction and snapshots

A snapshot is the compaction: the log keeps every frame, and a snapshot replaces the lot with one value per key, as Redis rewrites its append-only file.

- **When** (Q499): once the log is bigger than the snapshot and bigger than 1 MB (`state-snapshot = 1MB`), at a clean stop, after a live change, and after opening a store whose log had anything in it. Akka snapshots every N events; the size rule is the same idea measured in what a restore has to read. With an `Interval` ticking every second, frames are about 60 bytes, so a snapshot comes every 5 hours, and a restore reads at most 1 MB of frames.
- **How.** At the next flush, every module with state writes all of it, not only what changed, on its own turn. The store's thread then writes the file. Kafka compacts its log in the background, merging old segments into the latest per key, which reads the files and holds every key in memory to merge them. Here the latest value of every key is already in the modules' memory, so there's nothing to merge; on a Pi Zero, a second copy of every key would be the cost.
- **Cost.** Writing every key of a 10,000-key `Expect` takes a few milliseconds of its turn (see "Measured").

## Opening a store

1. Take the lock. Delete any `.tmp`. A new folder gets an empty first snapshot holding the pipeline's text, so frames written after it can be matched to the next text even if the process is killed before it writes another.
2. Read the newest generation's snapshot. If it's damaged or incomplete, the one before.
3. Read its log, frame by frame, stopping at the first bad block (cutting it off if it's the last).
   With `state-damaged = stop` (Q500), a damaged snapshot or log stops here instead: nothing is set aside, and the pipeline isn't started until `meep state clear` or the setting changes. A write cut short at the end isn't damage, and is cut off either way.
4. Match the saved text to the running text, and renumber.
5. Hold what was read until each module opens its containers, then hand it over and forget it. State nobody has opened yet is carried into each snapshot, since a source may open its own late. At a clean stop, state that a module didn't open, though it opened other state, is dropped, with a notice naming it.
6. If the log had frames, write a snapshot at the first flush.

## Time

- **Saved times are UTC,** as 100-nanosecond ticks since 0001, as the codec writes them. A module converts its timestamps (`ModuleContext.Time`) to UTC when writing, and back when reading.
- **The clock check** (Q419). On Linux, `adjtimex` says whether the kernel's clock is synchronised. On other systems it's taken to be. Until it is, or for 2 minutes, `ClockReady` isn't complete, and modules hold their restored timers; messages are handled as usual meanwhile. After 2 minutes, a notice says the clock wasn't synchronised and the timers go ahead.
- **`Interval`** keeps its last tick's number and time. On restart it works out how many periods passed: with `missed=one`, one tick at once, numbered as if none were missed (a gap shows as a jump); with `skip`, the next on schedule; with `all`, every one missed, at once, up to 1,000 with a notice beyond that. Ticks then keep their old phase: an `Interval 1h` that ticked at 06:30 ticks at 07:30, not an hour after the restart.

## Limits and memory

- **Counting.** Each entry's size is known when it's written. A container keeps the total, and so the module and the pipeline. It's the size written, before compression, which is a fair guide to what the entry holds in memory, and is what state.md's "Found along the way" asked for. It's counted only when state is saved (Q503).
- **Capping.** `state-memory` under `defaults`, 64 MB a module unless set, and `limit-bytes=` on Expect. Past it, Expect watches no new keys, as past `key-limit`, with an error naming the limit. Other verbs decide what their limit means.
- **A time limit on entries.** A map can be given `Ttl`: entries not written for that long are removed at a flush, and the verb told. Expect has `forget=` already, which does this with more care (it waits for any `Missing` due first), so it doesn't use it. It's for verbs to come, such as `Changed by=` and `Throttle`, and for the inbox's remembered IDs. Whether keys should age out by default is Q504.

## Settings

Under `defaults` (Q509):

```
defaults
    state-flush = 1s
    state-snapshot = 1MB
    state-memory = 64MB
    state-damaged = carry-on
```

`state-flush` is 5 seconds when it isn't set and the folder is on an SD card or eMMC: on Linux, a file system on an `mmcblk` device, found through `/proc/self/mountinfo` and `/sys/dev/block` (`StateStorage`). `state-damaged` is `carry-on` or `stop` (Q500).

On a module: `@state=none` (not saved; forgotten on restart, as now) and `@state=local` (saved, never sent to another daemon; the same as saved until step 6). `meep run --state` saves a `meep run` pipeline's state (Q507).

## The command line and the daemon

- `meep state show <pipeline>` lists each module's containers: entries, bytes, version, and when it last changed. `--json` for the whole state as JSON, each entry's value included: times in ISO 8601, durations as Meeplang writes them, bytes in base64, an `IStateEntry`'s fields as a list, and each message made again and written whole, as a tap shows it.
- `meep state clear <pipeline> [--module <name or number>]` forgets a pipeline's state, or one module's. A running pipeline is stopped, cleared and started again (Q506).
- Against a daemon, these are `GET` and `DELETE` on `/pipelines/<name>/state`, needing `meep.state.read:<name>` and `meep.state.write:<name>`. A pipeline the daemon isn't running is read from its files. The daemon's own user, on its own socket, may do both, as for everything else.

## Room for what's next

Built only as far as the format needs:

- **Raft's log and snapshots (step 4).** The block file (`StateFile`: magic, blocks, CRC, truncation, damaged tails, the `.tmp`-and-rename write, the lock) knows nothing about modules. Raft's log will be blocks of `[term, index, entry]` in the same files, and its snapshot the store's snapshot.
- **`Change` and `Check` (step 5).** Each machine's state is an entry in a `StateMap<string, string>` for its model. Since `Check` reads machines from other pipelines, they need a scope wider than one module: a daemon-wide folder, `~/.meep/state/@machines/`, reserved now.
- **Standby followers (step 6).** A follower applies frames with the same code that reads the log on opening. The epoch becomes Raft's term, and the container version the fence against a deposed leader. Frames sent live will carry durations rather than times, as state.md's "Clocks" says.
- **Merging (step 7).** Each entry carries the time it was written now; step 7 widens it to a hybrid logical clock stamp and the writer's daemon ID, with a kind byte for counters and last-writer-wins values. Keys owned per daemon come from `StableHash.OfKey`.
- **meep://.** Listen.Meep's remembered IDs can become a map with a `Ttl`, so a restarted inbox still drops a message sent again. Send.Meep's queue on disk is a different thing, as it holds messages with their leases until the other daemon acknowledges them: it acknowledges upstream once a message is on disk, which needs its own answer (a store-and-forward outbox). Both wait.

## How it's tested

- **Unit tests** for each container, the writer and reader, the block file, and the store: write, close, open, compare.
- **Crash tests:**
  - a log cut at every byte offset of its last frame, and of a snapshot, which must open to the last whole frame or the previous generation;
  - a byte flipped in each block, which must stop there and keep the rest aside;
  - a child process that writes as fast as it can and is killed (`SIGKILL`) at random moments, a hundred times, after which the state must be some prefix of what it wrote, never anything else;
  - the same, killed while writing a snapshot;
  - a full disk, made with a writer that fails.
- **Each verb** restarted: Interval with each `missed=`, Enumerate's place, Expect's keys due while it was down, with a fake clock, and held while the clock isn't synchronised.
- **Benchmarks:** frames written a second, restore time for 10,000 and 100,000 keys, and what saving adds to a pipeline with an `Expect`, against `main` built the same day.

## What was built

Everything above, on the answers to Q498 to Q509.

- **The SDK.** `context.State` gives a module maps (`StateMap`) and values (`StateValue`) that track what changed. `StateOptions` carries a shape and a time limit. `ClockReady`, `Limit` and `Bytes` are there for modules. `Writing` and `Pending` let a module that keeps its own copy, as Expect does, bring its containers up to date once a flush rather than at every message.
- **The files** (Meep2.Codec): blocks with CRCs (`StateFile`), a log made ahead in zeros and synced with `fdatasync` (`StateLog`), and generations of snapshot and log with the lock, the owner file, recovery, and damaged files kept aside (`StateFolder`).
- **The store** (Meep2.Runtime): `PipelineStore` flushes every `state-flush` on a thread of its own, writes snapshots by Q499's rule, carries state nobody has opened yet, and waits for the clock (Q419).
- **The modules.** Interval keeps its count and last tick, with `missed=one|skip|all`. Enumerate keeps its place. Expect keeps its keys, with the last message of each. Batch keeps the messages of a part-filled batch that carry no lease, and Zip those waiting for a partner, with their keys (Q505); after a restart they're kept again, so a pipeline that finishes still sends them, and Batch's `within` and Zip's are counted from the restart. A stop, unlike a finish, keeps them for the restart rather than sending them (Q510).
- **Messages in state, read lazily.** Each message is a codec segment of its own inside its entry, so it can be read alone. `StateMessage` holds one that's made again only when its `Value` is first read, and one never read is written back byte for byte. Expect's last messages are `StateMessage`s. Opening 100,000 keys with messages went from 1.7 s to 0.6 s on the Pi 4, and from 4.5 s to 1.8 s on the Pi Zero. Each saved message carries its own table of types and modules, which a snapshot's compression takes back out; `RecordedType` is worked out once a type rather than once a message, and a writer is reused for each message of a container.
- **`state-damaged`** (Q500), the SD-card `state-flush` (`StateStorage`), and `meep state show --json` with values as JSON.
- **Matching across edits** through ModuleMatcher (`StateMatching`), with the saved text in every snapshot, the empty first one included.
- **The command line and the daemon:** `meep run --state`, `meep state show [--json]` and `meep state clear [--module]`, `GET` and `DELETE` on `/pipelines/<name>/state`, `meep.state.read` and `meep.state.write`, and the LSP's `state` modifier.
- **Tests:** 30 for the store, the restarts of each verb, the crash tests and the daemon, as "How it's tested" says, but for a full disk. The crash test kills `meep run --state` 12 times a run, at random; it has passed 16 runs in a row since the last fix.

Not built:

- **A test of a full disk.** The code keeps a frame that failed and tries it again, but no test makes a write fail.

Found and fixed while measuring:

- **A flush run on a timer's own thread held up every timer on that thread.** On a disk kept busy with syncs, Interval's ticks stopped for seconds. Flushes now run off it, and one due while another is still going is skipped.
- **State written before a pipeline's first snapshot was dropped after a kill.** The empty first snapshot had no text, which counted as a changed text with nothing matching. It now holds the text.
- **Zip's `within` and Expect's timers could stop for good** (`DueQueue`, there before this work). A flush timer's delay is rounded to whole milliseconds, so it can fire a fraction before what it was for is due. Nothing was due yet, and the queue still thought that flush was to come, so it never asked for another. `CombiningTests.Zip_gives_up_on_a_message_past_its_limit_its_time_or_its_deadline` failed 3 runs in 8 on `main` for this, and 6 in 8 on this branch; with the fix, none in 8.

## Questions

**Q498.** The file layout.

- **A snapshot and a log for each generation,** keeping the generation before as a fallback, with CRCs on blocks.
- **One file,** rewritten in place.
- **Only the newest generation,** saving disk.

The first. The fallback costs a second copy on disk, which is small next to what an SD card holds, and saves the state when a card damages the newest snapshot.

**Answer:** The first.

**Q499.** When to write a snapshot.

- **When the log is bigger than the snapshot and than 1 MB, at a clean stop, after a live change, and after opening a store whose log had frames.** `state-snapshot` sets the 1 MB.
- **Every N frames, or every T,** as Akka does.
- **Only at a clean stop.**

The first. It bounds what a restore reads, and an idle pipeline writes nothing.

**Answer:** The first.

**Q500.** A damaged log or snapshot.

- **Carry on with what could be read,** keeping the damaged rest beside it, with a notice; a damaged snapshot falls back to the one before.
- **Refuse to start the pipeline** until someone runs `meep state clear`.
- **A setting,** `state-damaged = carry-on` or `stop`.

The first, for the verbs there are now, whose state is something learned again. When `Change` keeps machines in the store, losing a machine's state is worse, so its design may want the third.

**Answer:** Third. A setting for `state-damaged`.

**Q501.** Saved state that doesn't fit a module's parameters now.

- **The module gives a shape; state of another shape is dropped,** with a notice. Parameters that don't change what the state means stay out of the shape, so it carries on through them.
- **The module is given the old state and its old parameters,** and decides.
- **Any change to the module's parameters drops it.**

The first. It's what live changes already do through `IReconfigurable`, put as data, and a verb's author writes one line.

**Answer:** The first.

**Q502.** Two processes and one pipeline's state, as a daemon and `meep run --state` of the same pipeline.

- **The second is refused,** saying which process has it.
- **The second runs without saving,** with a warning.

The first. Running without saving is what not giving `--state` already does.

**Answer:** The first.

**Q503.** Counting and capping memory.

- **Count bytes as entries are written, only when state is saved; cap with `state-memory` (64 MB a module) and Expect's `limit-bytes=`.**
- **Count always,** writing changed entries at each flush to count them even when nothing is saved.
- **Count with an estimate of each object's size in memory.**

The first. Counting when nothing is saved would cost every `meep run` the writing without the saving; `key-limit` still caps those.

**Answer:** The first.

**Q504.** Should keys age out by default?

- **No:** `forget=` and the caps are enough, and a time limit is there for verbs that need one.
- **Yes, after `state-ttl`** (say 30 days without a message) for every map, Expect's `keys=` excepted.

The first. A key that should age out is the pipeline author's call, and the memory cap stops one that grows without end.

**Answer:** The first.

**Q505.** Batch and Zip hold only messages in flight, which Q414 leaves out. But a message from an `Interval`, a `Watch` or a `Fetch` has no lease: nothing outside will send it again, so a restart loses it for good.

- **Save the messages they hold that have no lease from outside,** and emit them after a restart. A crash between a batch going out and the next flush sends it twice: at least once, not exactly once.
- **As Q414 answered:** nothing.

I'd save them. It's a change to Q414's answer, so I haven't built it.

**Answer:** Okay, let's save them. Can you add a note to Q414 about this?

**Q506.** `meep state clear` on a running pipeline.

- **The daemon stops it, clears its state, and starts it again.**
- **Refused** until the pipeline is stopped.

The first: it's what someone clearing state wants.

**Answer:** The first.

**Q507.** Where `meep run --state` saves.

- **In the same folder as the daemon would,** by the pipeline's name, so a pipeline can be stopped in the daemon and run by hand with its state.
- **In a folder of its own,** `~/.meep/state/run/<name>`.

The first. The lock stops both running at once.

**Answer:** The first.

**Q508.** An `Interval` with `count=` that finished before a restart.

- **Stays finished.** Raising `count=` lets it carry on.
- **Starts again** from its first tick.

The first, since a restart shouldn't redo what was done.

**Answer:** The first.

**Q509.** Where the store's settings go.

- **Under `defaults`,** as `state-flush`, `state-snapshot` and `state-memory`, beside `key-limit`.
- **A `#state flush=5s` line,** as state.md first wrote it.

Under `defaults`. The `#` lines are for security (`#permission`, `#holds`); the others are under `defaults`.

**Answer:** Under `defaults`.

**Q510.** A clean stop, as a daemon restarting or `meep state clear` on a running pipeline, sends a part-filled batch as it is, and makes each message Zip holds an error saying nothing came to pair with it. That's how they behaved before state was saved, when what they held would otherwise be lost. Now a part-filled batch could wait for the restart.

- **When state is saved, a stop keeps them for the restart.** Batch and Zip would need to tell a stop from a pipeline that has finished, as a `meep run` whose sources ran out has; `Finishing` doesn't say which, so the runtime would add `Stopping`.
- **As now:** a stop sends them, and only a crash leaves them for the restart.

I'd take the first. A batch of 100 sent with 37 because the daemon restarted is a surprise, and an error for every message Zip held is noise for something that was meant to carry on. A pipeline that finishes would still send them, as now.

**Answer:** The first.

Built. No new property was needed: `context.Stopping`, the token cancelled when the pipeline is asked to stop, already tells a stop from a finish. In a finishing flush with it cancelled and state saved, Batch and Zip send nothing; what has no lease is in the last snapshot, and what has a lease is let go as the pipeline halts, for its source to send again.

**Q511.** Each saved message is a codec segment of its own, with its own table of types and modules, so it can be read alone and lazily. That made opening much faster but encoding slower: 100,000 of Expect's messages take 1.6 s to encode on the Pi 4 (1.0 s before) and 3.6 s on the Pi Zero (2.7 s), and a saved Expect handles 24% fewer messages on the Pi Zero than an unsaved one (15% before).

- **One table for each container,** written before its entries, that each message's segment refers to. Encoding would be back to what it was, and reading one message would need the table too. It changes the format.
- **As now,** since a snapshot is written only when the log passes 1 MB and at a clean stop.

I'd leave it as it is until a pipeline needs it: the cost falls on snapshots and on flushes of keys that changed, and the pre-release format can still change later.

**Answer:** Leave it as is.

The next new question is Q512.

## Measured

8 December 2026. The Mac has 16 threads. strawberry is a Pi 4 and cranberry a Pi Zero 2 W, both on SD cards with ext4. `main` was built from the same day's commit (5313c14) in a separate copy. Full results are in the hand-over notes.

**Frames,** written and synced one at a time (`meep-bench state`):

| | Mac | Pi 4 | Pi Zero 2 W |
|---|---|---|---|
| synced frame, 1 change, median | 20 ms (`F_FULLFSYNC`) | 0.67 ms | 1.0 ms |
| written to the card for each | | 5 KiB | 5 KiB |
| synced frame, 100 changes, median | 19 ms | 2.3 ms | 3.8 ms |
| unsynced frames a second | 59,000 | 31,000 | 12,600 |

A frame of one change is 58 bytes; of 100 changes, 215. Before the log was made ahead (see "Wear"), a synced frame took 2.9 ms on the Pi 4 and wrote 17 KiB.

**Snapshots** of an Expect's keys, each holding its last message:

| | Mac | Pi 4 | Pi Zero 2 W |
|---|---|---|---|
| 10,000 keys: encode, write and sync | 249 + 62 ms | 575 + 46 ms | 1,547 + 133 ms |
| 10,000 keys: open, restore | 341 + 109 ms | 632 + 141 ms | 1,529 + 351 ms |
| 100,000 keys: encode, write and sync | 1,279 + 193 ms | 1,044 + 322 ms | 2,731 + 1,027 ms |
| 100,000 keys: open, restore | 2,032 + 781 ms | 1,685 + 532 ms | 4,547 + 1,557 ms |
| 100,000 keys without messages: open, restore | 653 + 568 ms | 502 + 496 ms | 1,519 + 1,361 ms |

100,000 keys make a 2 MB file and hold about 34 MB. Messages cost about 10 µs each to write or read, the codec's own speed.

**With messages read lazily** (`StateMessage`, each a segment of its own), the same snapshots, measured again later the same day:

| | Pi 4 | Pi Zero 2 W |
|---|---|---|
| 10,000 keys: encode, write and sync | 717 + 73 ms | 1,782 + 163 ms |
| 10,000 keys: open, restore | 261 + 138 ms | 590 + 347 ms |
| 100,000 keys: encode, write and sync | 1,593 + 360 ms | 3,581 + 1,232 ms |
| 100,000 keys: open, restore | 605 + 784 ms | 1,742 + 1,799 ms |

Opening and restoring 100,000 keys takes 1.4 s rather than 2.2 s on the Pi 4, and 3.5 s rather than 6.1 s on the Pi Zero. Encoding is slower, since each message carries its own tables (Q511); before `RecordedType` was worked out once a type, it was 3.1 s and 7.7 s. The file is the same size. A saved Expect by 1,000 keys handles 244,000 to 256,000 messages a second on the Pi 4, as before, and 93,000 on the Pi Zero, against 102,000 before. The Mac was too busy with other work that afternoon to time.

**A stateful pipeline,** 200,000 messages (1,000,000 on the Mac), best of 5, messages a second. Each run opens the folder, restores what the run before saved, and writes a snapshot at the end, so a short run like this one carries more of that than a long-running pipeline does.

| | main | unsaved | saved |
|---|---|---|---|
| Pi 4: Enumerate stepping | 254,000 | 256,000 | 238,000 (−6%) |
| Pi 4: Expect by 1,000 keys | 329,000 | 318,000 | 245,000 (−26%) |
| Pi Zero 2 W: Enumerate stepping | 119,000 | 118,000 | 108,000 (−9%) |
| Pi Zero 2 W: Expect by 1,000 keys | 120,000 | 120,000 | 102,000 (−15%) |

Unsaved runs match main within the noise, so the containers cost nothing when nothing saves them. On the Mac the same runs vary by ±20% from one to the next, too much to read a difference from. Expect saved was 34% slower on both Pis until it wrote its keys once a flush (`Writing`) rather than at every message. With flushes turned off it matches unsaved, so what's left is the flushes and the restore and snapshot at each end.

## Worth trying

Done: reading big maps lazily, a 5-second `state-flush` on SD cards, and full JSON from `meep state show --json`.

- **A full-disk test,** with a writer made to fail.
- **One table for each container** of saved messages, if encoding matters (Q511).
- **Names for an `IStateEntry`'s fields** in `--json`, which shows them as a list in the order they're written. A verb could give the names once, as `StateOptions` gives a shape.
