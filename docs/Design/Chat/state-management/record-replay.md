# Record and Replay

Written 5 December 2026, on the branch `pipeline-state` from `main` at b65c57b. Idea 6 in [ideas.md](ideas.md), and the first step of the revised order of work in [state.md](state.md). Questions are numbered from Q426. Nothing is built yet: I'll build to your answers. Please answer inline.

## Why these first

`Record` writes messages to a file with their families, and `Replay` reads them back as the same messages. Writing messages down and reading them back is what `Send "meep://…"` needs between daemons and what the state store needs for `Expect`'s keys, so the codec built here is used by all three:

| | Record and Replay | `meep://` | State |
|---|---|---|---|
| Carries | messages and their families | the same | entries, some holding messages |
| Over | a file, in segments | a connection | a file (the log) and a connection |
| Header | the types used, the pipeline's text | the same, once per connection | the same, per snapshot |
| Trust | a signed recording (Q436) | the connection's credential | the sender's credential (Q416) |

Your answers to four of state.md's questions settle the codec: **Q412**, CBOR; **Q413**, Zstandard without trained dictionaries for now; **Q415**, a held message's own content, its ancestors as stubs, and content for the ancestors the pipeline reads with `fam`; and **Q416**, credentials from elsewhere checked again here. Q428, Q435 and Q436 below now follow from them.

## What they look like

Recording what a Listen receives, as `Save` would save it:

```
Listen "http://:8080/orders" as Orders
    Record "~/recordings/orders-{msg.Created:yyyy-MM-dd}.meeprec" keep=14d
    WriteLine "{msg.Method} {msg.Path}"
```

`Record` is a passthrough, like `Save`: messages carry on at once, and it writes off the pipeline's thread. `Tap Orders` with `Record` under it does the same without changing the tree.

Replaying it into a pipeline written for the purpose:

```
Replay "~/recordings/orders-2026-12-04.meeprec" speed=10
    WriteLine "{msg.Method} {msg.Path}"
```

And the shadow run idea 6 was for: yesterday's traffic through the `pending` version of `orders.meep` (checked out from its `pending` branch), with nothing leaving the machine.

```
meep run orders.meep --replay ~/recordings/orders-2026-12-04.meeprec --dry
```

`--replay` finds the modules whose messages were recorded (`Orders`, here) and stands `Replay` in for them, so the same pipeline text runs on recorded input. Sources that weren't recorded, such as an `Interval`, run as usual on the replay's clock (Q433). `--dry` stubs every outlet (Q437).

## The file

A recording is a header and then segments. Each segment is one Zstandard frame holding a CBOR sequence (RFC 8742): one CBOR item after another, with no array around them, so a file cut off mid-write loses only its last segment.

- **The header:** the format's version, Meep's version, the daemon's ID, the pipeline's name and text (for `--replay` to match modules with `ModuleMatcher`, Q418), and when recording started.
- **A segment** starts with its first message's time, so `Replay from=… to=…` skips to the right place, and its own table of types: each message type's name, the plugin and version it came from, and its field names, numbered. Messages in the segment then use the numbers, so a field's name is written once per segment, not once per message. A segment closes after a minute or 4 MB, whichever comes first.
- **A message** is its type's number, ID, `Created` (as a difference from the last), the module that emitted it (by name or path), its expiry as a UTC time, its parents (as references to entries earlier in the segment, or stubs), and its fields.
- **Values:** text, numbers (`BigDecimal` too), booleans, bytes, times, GUIDs, lists, dictionaries, JSON (as CBOR, which holds everything JSON does), nested records, and messages held as fields (`Zipped`'s `Left` and `Right`), which are references like parents.
- **Not written:** leases, streamed bodies (Q430), the runtime's internal fields (`GateAnswers`, tracking) and anything internal to a type, such as `HttpRequest.Streamed`.

A reader that meets a field it doesn't know skips it, and a field the current type has but the recording doesn't gets the type's default. A type that isn't loaded at all, such as a plugin's, is replayed as a dynamic message (`IHasDynamicMembers`), so `msg.Total` still works on it (Q429).

`meep replay --print FILE` writes a recording out as JSON, one message per line, for looking at and for `jq`.

## Questions

**Q426.** The order of work in [state.md](state.md): `Record`/`Replay`, then `meep://`, then the local state store, then Raft, then `Change`/`Check`, then standby built on Raft. You put Raft before `Change`; I've added the local store before Raft. Is that right?

- **Store before Raft:** Raft's own log, snapshots and compaction are the store's files, built once; and `Change` keeps its machines in the store from the start.
- **Raft before the store,** with a log of its own, and `Change` keeping machines in fields until the store comes.

I'd put the store first.

**Answer:** Store first.

**Q427.** How is `Record` placed?

- **A passthrough outlet, like `Save`,** put where the messages are, or under a `Tap`.
- **A modifier,** `@record="file"`, on any module, recording what it emits.
- **A setting,** `#record "file"`, recording what every source and inlet emits.

The verb. A `Tap` already puts it anywhere without changing the tree. `#record` could come later as a shorthand, if shadow runs turn out to need recordings of every source.

**Answer:** A passthrough outlet verb.

**Q428.** How much of each message's family is recorded?

- **As Q415 decided for state:** stubs for the ancestors (ID, type, emitter, time, what was verified or narrowed), with content for any ancestor the pipeline names in a `fam.X` (the loader knows which), and `family=full` for all of them.
- **Stubs only,** with `family=full` for content.
- **Everything,** always.
- **Nothing:** only the messages and their parents' IDs.

The first, revised to match your answer to Q415, so recordings and state keep families by one rule and share the code. A recording at a source has no ancestors anyway. A replay into a version of the pipeline that reads an ancestor the recorded one didn't finds a stub there, which `family=full` avoids.

**Answer:** First option, matching answer to Q415.

**Q429.** How does the codec read and write each message type?

- **Reflection, with a way to opt out:** a record's constructor parameters and public `init` properties, matched by name. A type that needs its own way (a `Credential`, kept as the bytes it was parsed from) implements `IRecordable<T>` with a static `Write` and `Read`. Types that aren't loaded come back as dynamic messages.
- **A source generator** for every message type now, as round 3 planned for JSON.
- **Each type opts in;** others are written as stubs.

Reflection, with property lists cached weakly so plugins can still unload, as `MessageJson` does. With AOT dropped there's no need for a generator, and plugin types work without their authors doing anything.

**Answer:** Reflection.

**Q430.** Bodies?

- **Bodies in memory are recorded up to `bodies=`, 1 MB by default;** a longer one is cut there, with its full length and a SHA-256 hash, and replayed with what was kept. A streamed body (`stream=true`) is recorded as its length only, since reading it would use up the one read the module after `Record` needs.
- **Every body, whole,** with streamed bodies copied through a tee as they're read.
- **No bodies at all.**

The first. Copying a streamed body as someone else reads it can come later if a shadow run needs large uploads.

**Answer:** First option, with configurable default of 1 MB.

**Q431.** Secrets in recordings.

- **Leave out `Authorization`, `Proxy-Authorization`, `Cookie` and `Set-Cookie` headers by default,** replacing them with `[left out]`; `redact=` names more, and `redact=none` keeps everything. Values from `secret()` are masked wherever the runtime can track them, as round 3 planned for taps. Files are written readable by the owner only.
- **Encrypt recordings** with a key in the daemon's folder.
- **Record everything,** and leave care to the author.

The first. A `Meep-Credential` header is kept, since a credential is public (Q253) and a replay may verify it again. Encryption can come when recordings travel between machines.

**Answer:** The first. I would want encryption, but it can come later.

**Q432.** How fast does `Replay` go?

- **As recorded by default** (`speed=1`), with `speed=10` and `speed=max`.
- **As fast as it can by default.**

As recorded for the verb, since it's a source in a pipeline that may be live. `meep run --replay` runs on the replay's clock (Q433), where speed means little.

**Answer:** As recorded by default.

**Q433.** Whose clock does a replayed pipeline run on?

- **The recording's, under `meep run --replay`:** the pipeline's clock (`PipelineOptions.Time`) is set to each recorded message's time as it's replayed, and jumps forward when the pipeline is idle. `Batch within=`, `Expect every=` and an unrecorded `Interval` then behave as they did on the day, and a day's traffic replays in seconds.
- **The real clock,** with messages sent at their recorded pace.

The recording's. It's what makes a shadow run tell you what the pending version *would* have done. It needs two things the runtime doesn't do yet: message deadlines on the pipeline's clock (Q388, in the to-do list), and `Created` from the pipeline's clock (see below).

**Answer:** The recording's.

**Q434.** Do replayed messages keep their recorded IDs?

- **Yes, for the messages Replay emits.** Two runs of the same recording then make children of the same IDs, so `Compare` can pair what `main` and `pending` did with each message by the one it came from. Messages made from them get new IDs, as always.
- **No:** each replayed message is new, with the recorded one as its parent.

Yes. IDs only need to be unique within a run, and the recorded ones are.

**Answer:** Yes.

**Q435.** `meep run --replay` stands `Replay` in for the modules whose messages were recorded. How does it find them?

- **By `ModuleMatcher`,** against the pipeline text in the recording's header, as live changes and Q418 match modules. One it can't match is reported, and its messages aren't replayed.
- **By name only:** only modules written `as Name` can be stood in for.

`ModuleMatcher`, so a pending version that renamed or moved a module still gets its input. Your answer to Q418 chose it for state, so this follows unless you want replays to differ.

**Answer:** `ModuleMatcher`

**Q436.** Does a replay keep the trust its messages had? Verifications in the family, and `Verify` run again downstream, both meet things only the recording daemon saw: the challenges its `Listen` issued, the TLS certificates its clients showed, the time.

- **Only for a signed recording from a daemon trusted here.** `Record sign=true` signs each segment with the daemon's key (an SSH signature, namespace `meep-recording`). Replaying one, `Verify` accepts a challenge the recording says was issued, and checks dates against the recording's clock and revocations against today. Anything else replays as untrusted input, so gates refuse it.
- **Always untrusted.** Simple and safe, but a shadow run can't test anything behind a gate.
- **Always as recorded.** Anyone who can write a file could then make one that passes every gate.

The first. It's your answer to Q416 applied to files: credentials and grants in a recording are checked again against this daemon's trust store, today's revocations included, whoever signed the recording; the signature only vouches for what nobody can check again, such as which challenges were issued.

**Answer:** First option.

**Q437.** What does `--dry` stub?

- **Every outlet** (`Send`, `Save`, `WriteLine`, `Record`, answers to requests) **and `Run`.** Instead of acting, each emits a `WouldHave` message with its input and the target it worked out, so the output of a dry run says what *would* have been sent where. `Fetch` still fetches, since a pipeline can't do much without what it reads; `--dry=all` stubs it too.
- **Every outlet, `Run` and `Fetch`.**
- **Outlets only.**

The first. `Fetch.HTTP` with a method other than GET is stubbed even without `=all`, since it usually changes something.

**Answer:** The first.

**Q438.** Rotation and keeping.

- **As `Save` does:** holes in the path make a new file when they change (one a day, say), with `keep=14d` and `max=1GB` deleting the oldest recordings the module made.
- **Rotation built in,** with a fixed naming scheme.

As `Save` does, plus `keep=` and `max=`, which only ever delete files matching the module's own path.

**Answer:** As `Save` does.

**Q439.** What happens to a message `Record` can't write, such as one whose property throws?

- **It's written as a stub with the reason,** and counted, so the recording stays whole and says what's missing.
- **It's left out,** with a notice.
- **It's an error**, emitted as any module's would be.

As a stub with the reason.

**Answer:** A stub with the reason.

**Q440.** An `ErrorMessage` holds its .NET `Exception`, which can't be written as it is.

- **Its type, message and stack trace as text,** replayed as a `RecordedException` that prints the same.
- **Its message only.**

The first. It's what a person reading a replayed error needs.

**Answer:** The first.

## Found along the way

- **Message deadlines read `Stopwatch`,** not the pipeline's clock (Q388 in the to-do list). A replay on the recording's clock needs them moved, which also lets tests make messages expire under a fake clock.
- **`Message.Created` reads `DateTime.UtcNow`,** and the ID is made from it. Messages made during a replay would be stamped with today's time. The runtime already stamps a message's emitter and expiry as it's emitted; it could stamp `Created` from the pipeline's clock too, when the module didn't set it.
- **A streamed body can only be read once,** so any module that records or copies messages has to leave streamed bodies alone, or copy them as they're read.
- **`MessageJson` can't be reused for recording:** it cuts long text short and nests only four levels, by design for display. The codec is a reader and writer of its own; `meep replay --print` can then share its JSON writer with `MessageJson`.
- **`WebSocketConnected` and `TcpConnected` keep their connection in their lease,** not their fields, so they record cleanly. A replayed one has no connection, and a `Send` without an address that answers it is stubbed in a dry run, or reports that the connection isn't there.

## Order of work (done)

1. **The codec.** Types, values, families and stubs in CBOR, segments in Zstandard, secrets left out. Tests write and read back every built-in message type and a plugin's, and read files cut off and tampered with. Benchmarked: messages a second, and bytes a message, for `HttpRequest` and `JsonMessage`, here and on cranberry.
2. **`Record`**, with `keep=`, `max=`, `bodies=`, `redact=` and `family=`, and `meep replay --print`.
3. **`Replay`**, with `speed=`, `from=` and `to=`.
4. **`meep run --replay`:** standing in for recorded modules, on the recording's clock (with deadlines and `Created` moved onto the pipeline's clock).
5. **`--dry`.**
6. **Signed recordings** and the trust they carry (Q436).

`Compare` (idea 6's third piece) would follow, with its own questions.

## After your answers

Built 5 December 2026, in the worktree `pipeline-creation-tutorial-59648d` on the branch `claude/record-replay-eefd87`, to your answers to Q426–Q440. Nothing is committed yet. `docs/verbs.md` has Record's and Replay's reference, and `docs/troubleshooting.md` a section for them.

### What was built

- **The codec,** a project of its own (`src/Meep2.Codec`), so `meep://` and the state store can use it without the modules:
  - `RecordingWriter` and `RecordingReader`: a header, then segments, each a Zstandard frame of CBOR, then a closing block.
  - `SegmentWriter` and `MessageBuilder` write a message's family and make it again, with its recorded ID, `Created`, emitter, parents and lifetime.
  - `IRecordable<T>` in the SDK, for types that write themselves: `Credential`, `Grant`, `Certificate`, `ConnectionProof` and `VerifiedMessage` do.
  - `RecordingPrinter` for `meep replay` and `meep replay --print`.
  - `RecordingSignature` and `RecordingTrust` for signed recordings.
- **`Record`** (`src/Meep2.Modules/Record.cs`), with `bodies=`, `redact=`, `family=`, `keep=`, `max=`, `sign=`, `root=` and `any-path=`. `RecordingFiles` finds and deletes its old recordings.
- **`Replay`** (`src/Meep2.Modules/Replay.cs`), with `speed=` (a number or `max`), `from=` and `to=`, and wildcards in the file's name.
- **`meep run --replay <file> <pipeline>`:**
  - `ReplaySession` reads the recordings and replays them through stand-ins.
  - `ReplayClock` is the recording's clock.
  - `ReplayMatching` matches recorded modules with `ModuleMatcher`.
  - `ReplayRun` in the CLI puts them together.
  - `PipelineOptions.StandIns` runs a source in a module's place.
  - `Pipeline.WhenQuietAsync` says when the pipeline has nothing left to do.
- **Q388.** Deadlines and `@expires` follow `PipelineOptions.Time`. A `Deadline` carries its clock. The stamper stamps `Created`, and so the ID, from the pipeline's clock when the module didn't set it.
- **`--dry` and `--dry=all`** (`src/Meep2.SDK/Modules/DryRun.cs`). The loader puts a stub in place of each module it stubs. The stub emits a `WouldHave` (`Module`, `Target`, `Input`), and `meep run` writes it out.
- **Signed recordings.**
  - `Record sign=true` signs with this machine's authority key, in the `meep-recording` namespace.
  - `meep trust init` trusts its own key for that namespace too.
  - Every reader checks the signatures.
  - A replay believes a recorded challenge or TLS handshake only from a run signed by an authority it trusts for recordings.
  - `PipelineOptions.VerifyTime` is the clock `Verify` and gates check dates on.
- **Tests:**
  - `CodecTests`, 22: every built-in type and a plugin's, files cut off and tampered with.
  - `RecordTests`, 9.
  - `ReplayTests`, 17: Replay, `meep run --replay` and `--dry`.
  - `SignedRecordingTests`, 11.
  - The full suite: 1,201 tests. All pass but the TLS tests known to fail under load (Listen over HTTPS, a WebSockets answer under TLS, client certificates), which pass alone, and `Zip_gives_up_on_a_message_past_its_limit_its_time_or_its_deadline`. That one fails alone too, about half the time, on `main` as well as here: its 300 ms timing is too tight for this Mac today.
- **A benchmark:** `dotnet run -c Release -- recording` in `benchmarks/Meep2.Benchmarks`.

### Decisions I made while building

The codec:

1. **One file can hold several runs.** `Record` continues a recording that's there with a new header, after cutting off a block left half-written. Each segment says which run it's from, since a pipeline changed between runs numbers its modules differently.
2. **A recording without a closing block reads fine.** Its daemon stopped without closing it. A block cut short is an error at that point.
3. **Credentials, verifications, grants, certificates and proofs are always recorded whole,** whatever `family=` says. Without them, a replay couldn't check anything again.
4. **Live things aren't written:** a `BuiltPipeline`'s pipeline, leases, streams, tasks, delegates. A message holding one is recorded as a stub with the reason.
5. **A value cut at `bodies=` replays as what was kept.**

Record:

6. **Segments close at a minute or 4 MB,** a recording after 5 minutes with no messages. At most 16 are open at once, for a path whose holes differ between messages.
7. **`keep=` and `max=` delete only recordings of this pipeline** that the path matches, with any hole standing for any text. Never one that's open. Each is checked against the pipeline's `meep.files.write`.
8. **Sizes count in 1024s,** so `1KB` is 1,024 bytes, as elsewhere in Meeplang.
9. **`redact=` adds to the four secret headers,** and `redact=none` clears them.

Replay:

10. **Replay is an inlet, and untrusted** (`[Untrusted]`), as Listen is.
11. **A replayed message is stamped as Replay's;** its ancestors keep the modules that emitted them, so `fam` finds them.
12. **A message's recorded lifetime starts again when it's replayed.** Its ancestors' deadlines are dropped: the recorded lifetime already took them in.
13. **`speed=` takes a number or a bare `max`.** Meeplang's binder now lets a parameter type of its own take a bare word or a number. Text now converts to a time, for `from=` and `to=`, in UTC unless it says otherwise.
14. **Recordings are replayed in the order they started.** Gaps between them are kept at `speed=1`.
15. **A replayed `ErrorMessage` is an error again,** so `@errors` handles it.

`meep run --replay`:

16. **An inlet nothing was recorded from, such as a Listen, doesn't run,** with a warning. A replay's input comes from the recording alone, and a Listen would bind its port. See Q441.
17. **The recording's pipeline text is parsed without its includes.** It may have come from elsewhere, and it's only matched, never run.
18. **A header without pipeline text** matches modules by name only.
19. **The recording's clock starts at the earliest run's start,** and moves only forward. Each timer due fires after the pipeline is quiet, in order. So an `Interval` that wasn't recorded ticks on the recording's time.
20. **Once everything is replayed and dealt with, the pipeline stops** (`Pipeline.Stop()`): sources are cancelled, and kept messages flushed as at any finish.
21. **`--replay` doesn't go with `--detach` or `--watch`.**

`--dry`:

22. **The stub's target is the module's positional parameter,** worked out from the message as written, without `root=` or `~` expanded. See Q446; changed after the answers, below.
23. **A stub doesn't check permissions.** See Q445; changed after the answers, below.
24. **Passthrough stubs (Save, Record, WriteLine) report and pass the message on.** Others (Send, Run, Fetch) emit their `WouldHave` downstream. A stub ignores another stub's `WouldHave`.
25. **A plugin's outlet is stubbed by its role.** A verb that isn't an outlet but acts on the world says so with `[StubbedWhenDry]`, as Run does.
26. **`--dry` works without `--replay`.**
27. **"Fetch.HTTP with a method other than GET" has nothing to stub yet.** Fetch.HTTP only GETs. `Send.HTTP` POSTs, and it's an outlet.

Signed recordings:

28. **`sign=true` needs no permission** beyond the file's. It signs only what the runtime made. See Q444.
29. **A proof that wasn't genuine when it was recorded never is.** The codec records whether a `ConnectionProof` was genuine and whether TLS proved a `Certificate`. So replaying an unsigned file into a pipeline that records with `sign=true` can't turn a forged proof into a believed one.
30. **A run whose header names a key must sign every block, and one that doesn't must sign none.** A bad signature stops the read there, as tampering does.
31. **Trust is judged per run,** by the replaying machine's trust store: an authority whose namespaces include `meep-recording`.
32. **`Verify` checks dates on the recording's clock only if every run is vouched for.** Otherwise it checks them against today. A signed request's signature can be checked again, but its time can be believed only from a recording someone vouches for, so an unsigned recording's signed requests are stale. Gates check grants' dates on the same clock.
33. **Stand-ins for a vouched run are trusted as the module would be.** Others are untrusted, as Replay is.
34. **The `Replay` verb believes vouched runs too,** but it stays untrusted and runs on today's clock. A replayed challenge from a trusted recording passes `Verify`; a replayed signed request is stale.
35. **A verification recorded below `Verify` isn't believed.** `Verify` must run again in the replay, so record at the inlet. See Q442.
36. **Another daemon's recordings are trusted by editing `authorities`** for now. See Q443; changed after the answers, below. A store set up before today needs `meep-recording` added to its own key's line too.

### Benchmarks

On this Mac (16 processors, x64), 5 December 2026, best of five. 100,000 messages of each kind. Each `HttpRequest` is a POST with eight headers and a JSON body of about 600 bytes. Each `JsonMessage` is that body parsed, with its request as a stub.

| | written a second | signed | read back a second | bytes each | allocated, write / read |
|---|---|---|---|---|---|
| `HttpRequest` | 101,800 | 99,300 | 40,500 | 84 | 7.0 KB / 7.6 KB |
| `JsonMessage` | 81,900 | 81,200 | 29,400 | 63 | 6.0 KB / 11.9 KB |

- **Bytes each are small because the messages are alike,** as an API's requests are. Zstandard over a 4 MB segment finds what they share.
- **Signing costs about 2%,** one signature for each segment.
- **Reading allocates several times a message's size.** It's fast enough for replays, but worth a look before the codec carries `meep://`. It's in `ToDo.md`.

The runtime against `main` (b65c57b, built the same day in a worktree of its own), with the `gates` benchmark: a source and four steps, 200,000 messages, two runs each.

| | `main` | this branch |
|---|---|---|
| no gate | 3,253–3,906 ns, 518 B | 3,709–3,727 ns, 558 B |
| a gate on the last module | 4,253–4,376 ns, 653–658 B | 4,257–4,572 ns, 705–706 B |
| a gate on every module | 6,018–6,227 ns, 1,151–1,156 B | 5,922–6,064 ns, 1,236–1,239 B |

- **Time is the same within this Mac's noise.**
- **Each message is 8 bytes bigger:** the clock its deadline is on. Five messages a run make the 40 bytes.

**On strawberry and cranberry,** 7 December 2026, once their router was back. Three builds, each self-contained for linux-arm64 and run from `~/meep-bench/record-replay/`: `main` before Record/Replay (b65c57b), Record/Replay (165f415), and `main` that day (cd54a1d: Record/Replay, the answers below, meep:// and Watch). Neither Pi throttled (`get_throttled` 0x0, 40–53 °C).

`recording`, best of five, with 100,000 messages of each kind on strawberry and 20,000 on cranberry, which has 415 MB of memory. Record/Replay's build and that day's were within 2% of each other; that day's are shown.

| | written a second | signed | read back a second | bytes each |
|---|---|---|---|---|
| strawberry, `HttpRequest` | 32,088 | 32,192 | 16,454 | 84 |
| strawberry, `JsonMessage` | 31,758 | 31,895 | 13,333 | 64 |
| cranberry, `HttpRequest` | 11,619 | 11,504 | 6,355 | 85 |
| cranberry, `JsonMessage` | 9,822 | 9,919 | 4,945 | 65 |

- **Strawberry writes about a third as fast as this Mac, and cranberry about a ninth.** Reading back is 40% and 16% of the Mac's.
- **Signing costs nothing measurable on either,** being one signature for each segment.
- **Allocation is the Mac's,** as the code is the same: 7.0 KB / 7.6 KB and 6.0 KB / 11.9 KB.

`gates`, 50,000 messages, three rounds with the builds taking turns; the range of the rounds:

| | b65c57b | Record/Replay | that day's `main` |
|---|---|---|---|
| strawberry, no gate | 4,897–5,628 ns | 5,097–5,730 ns | 4,794–5,254 ns |
| strawberry, a gate on the last module | 6,581–7,074 ns | 6,866–7,424 ns | 7,070–7,443 ns |
| strawberry, a gate on every module | 9,212–9,891 ns | 10,189–10,236 ns | 10,161–10,469 ns |
| cranberry, no gate | 11,095–12,905 ns | 11,896–13,386 ns | 10,964–11,950 ns |
| cranberry, a gate on the last module | 15,198–16,750 ns | 15,862–17,006 ns | 14,299–17,095 ns |
| cranberry, a gate on every module | 23,937–24,201 ns | 24,175–25,439 ns | 24,527–25,391 ns |

- **With a gate on every module, Record/Replay costs strawberry about 7%** (medians 9,552 and 10,197 ns, with ranges that don't overlap) and cranberry about 3%. On the Mac it was lost in the noise. It came with 165f415, which made each message bigger; nothing since has added to it.
- **Q447's check costs nothing measurable on either Pi:** that day's figures match Record/Replay's.
- **A gate's walk up 100 or 1,000 generations to a verification** took 12–18% longer with Record/Replay on both Pis (on strawberry, 53.6–53.9 µs for 1,000 before and 60.0–60.3 µs after), as each message is bigger. That day's build took 85.6–85.8 µs on strawberry, in all three rounds, but the code the walk runs (`Gates.cs`, `GateAnswers`, `PermissionLines`, `Message`, `Parents`) hadn't changed since 165f415. Cranberry's went the other way (163.9–164.2 µs, against 180–200), and this Mac showed nothing between fb4ef62 and the answers. So it looks like where the runtime laid out code or the chain in memory, not a cost of the changes. A chain of 1,000 generations is far longer than a real pipeline's.

### Found along the way

- **A segment's position was the end of its block,** not its start, so errors named the wrong byte. Fixed.
- **`fam` read inside a script or template isn't seen** by `family=named`, so those ancestors are recorded as stubs. See Q448.
- **A replay at `speed=max` waits for room only in the modules right under it.** Full buffers drop their oldest message, so a slow module further down can still lose messages. See Q447.
- **`Pipeline.WhenQuietAsync` has to look twice, 1 ms apart.** Work a timer starts can't be seen until it reaches the pipeline.
- **`Verify` read `DateTime.UtcNow`,** and gates too. Both now go by `PipelineOptions.VerifyTime`, the system's clock unless a replay sets it.

### New questions

**Q441.** In `meep run --replay`, an inlet nothing was recorded from, such as a second Listen, doesn't run.

- **It's left out, with a warning.** A replay's input comes from the recording alone.
- **It runs as usual,** so the pipeline takes live input and recorded input at once. A Listen would bind its port.
- **It's an error,** unless `--live-inlets` is given.

The first, as built. A shadow run shouldn't take live traffic or need a free port.

**Answer:** It's left out, with a warning.

**Q442.** A recording made below `Verify` holds verifications, which a replay doesn't believe. Gates behind them refuse.

- **As built:** record at the inlet, so `Verify` runs again in the replay.
- **Check each recorded verification again** on replay, with today's trust store and the recording's clock, and believe it if it passes. `Verify`'s parameters, such as `audience=`, aren't recorded, so it would check with the defaults.

The first for now. It's simple, and recording at the inlet is what a shadow run wants anyway.

**Answer:** The first. The `Record` verb should be used after the inlets.

**Q443.** How does a daemon come to trust another daemon's recordings?

- **By hand,** adding its key to `authorities` with `namespaces="meep-recording"`, as built.
- **`meep trust add-authority <name> <key> --recordings`,** as `--grants` adds `meep-grant`.

The second. It's one line of code, and editing `authorities` by hand is easy to get wrong.

**Answer:** Second option, with `meep trust`.

**Q444.** Should `Record sign=true` need a permission? Any pipeline on the daemon can sign recordings with the machine's key. It can only sign what the runtime made, so it can't make a forged challenge believed.

- **No permission,** as built.
- **A permission, `meep.recordings.sign`,** which the owner's pipelines hold, as they hold `meep.files.*`.

The first. The signature says "this daemon saw this", which is true of whatever pipeline recorded it.

**Answer:** No permission.

**Q445.** In a dry run, stubs don't check permissions.

- **As built:** a dry run says what would have been tried.
- **Check them,** and say in the `WouldHave` that it would have been refused, and why.

The second. Running a pending version dry is the natural way to find a permission it lacks.

**Answer:** Yes, check them.

**Q446.** A stub's target is the module's positional parameter as written, so `Save "{msg.Name}.txt" root="~/inbox"` says `alice.txt`, not `~/inbox/alice.txt`.

- **As built.**
- **Worked out as the module would,** through an interface outlets implement (`IDryTarget`), so Save and Record say the real path and Send the real address.

The second, for the verbs whose target differs from what's written. The others can stay as built.

**Answer:** Worked out as the module would, with an `IDryTarget` interface.

**Q447.** `Replay speed=max` and `meep run --replay` wait for room in the buffers of the modules right under them. A slow module further down can still drop messages, since a full buffer drops its oldest.

- **As built.**
- **Wait for room anywhere downstream.** Costs a walk of the branch for each message.
- **Buffers wait instead of dropping during a replay.** A replay is then never lossy, at the cost of a different runtime path for replays.

The third. A replay that loses messages isn't a faithful one.

**Answer:** The third. Buffers wait instead of dropping during a replay.

**Q448.** `family=named` records whole the ancestors the pipeline reads with `fam.X`, but it can't see `fam` read inside a Lua script or a template.

- **As built:** those ancestors are stubs. Write `family=full` for such a pipeline.
- **Keep whole families when any script or template mentions `fam`,** with a notice at load saying so.

The second. It's cheap to detect, and the failure is silent otherwise.

**Answer:** The second.

## Built on the answers

6 December 2026, on the branch `claude/record-replay-answers`, after merging `claude/meep-transport-963feb` into it.

**Q441, Q442 and Q444** were answered as built, so nothing changed.

**Q443.** `meep trust add-authority <name> <key> --recordings` trusts a key to sign recordings, as `--grants` does for grants, and the two go together. For a key trusted already, it now adds what's asked that the key lacks, saying so. Before, it said "You trust … already" and changed nothing, though the troubleshooting guide told people to put `meep-grant` back that way. So `meep trust add-authority home ~/.meep/trust/authority.key.pub --recordings` mends a store set up before 5 December. `TrustFolder.AlsoTrustFor` rewrites the key's `namespaces=` in place, under the store's lock, and leaves a line with no `namespaces=` alone, since it's trusted for anything.

**Q445 and Q446.** An outlet can say what it would act on, and check it, through `IDryTarget.Dry(message, context)`, which returns a `DryAction` (`Target`, `Refused`).

- `DryAction.Demanding(target, demand)` runs the module's own `DemandFile` or `DemandEndpoint`, and turns a `PermissionDeniedException` into `Refused`.
- Save, Record, Fetch.File, Fetch.HTTP, Send.HTTP, Send.TCP, Send.WebSocket and Send.Meep implement it. They share one way of working out the target with their own handling: `MessagePath` for files, `MessageAddress.DryWeb` for web addresses, and `ConnectionSend`'s `WhyNot`, `DemandReach` and `Join`, split out of `ClientFor`.
- The stub makes the real module with its parameters, never starts it, asks it for each message, and disposes it with itself.
- `WouldHave` gains `Refused`, and prints as `Save #3 would have been refused, for /srv/out/alice.txt: …`. A path the module refuses itself, as one outside `root=`, prints with no target.
- WriteLine, Run, Send's reply and broadcast, and plugins' outlets still name their positional parameter as written. A plugin can implement `IDryTarget` too.

**Also found under Q445:** a stub lost its module's `[RequiresPermission]`, because the runtime read the attribute off the stub's own class. So in a dry run, a plugin's outlet that requires a permission let everything through. `AInflection.ModuleType` now names the stubbed class, so the stub stands behind the same gate.

**Also found under Q445:** a dry replay of an unsigned recording now says that `Save "tick-{msg.Count}.txt"` would be refused. The ticks are untrusted input, so they can't choose a path without `@trust`. That's what the replay would really do, and it's the case Q445 was for: the dry run shows a permission the pending version lacks.

**Q447.** A source marked `[Lossless]` (Replay), and every stand-in in `meep run --replay`, makes the modules below it lossless (`NodeOptions.Lossless`), down to the end of each branch.

- A lossless module's buffer doesn't drop. Its channel is unbounded, and `Capacity` is the size at which the modules above it wait.
- Before a module takes its next message, it waits until each lossless module right under it has room. It polls every millisecond on the real clock, since a replay's clock is held while the pipeline is busy. So the wait reaches the source a step at a time.
- A lossless module that leads back to the waiting one, through a reference, isn't waited for, so a loop can't wait on itself.
- A pipeline with no lossless module pays one `bool` read per message (`Pipeline.HasLossless`).
- **Test:** 200 messages at `speed=max` into `Tally`, then a `Dawdle @buffer=2` that takes a millisecond each. Without the change, 4 arrived; with it, all 200.
- A module fed by a Replay and by live input too holds everything that comes, from either, since the live source isn't slowed. It's in `ToDo.md`.

**Q448, a step past the answer.** Lua scripts can't read `fam` at all; they're given `msg` alone. So it's templates.

- A Liquid template's `fam.Weather` and `fam["Weather"]` now count as `fam.X` does in a parameter. `LiquidLibrary` reads them off the parsed template, as it reads partials. So `family=named` keeps those ancestors, and no more.
- Only a template that reads `fam` by a value (`fam[msg.Kind]`, `{% for a in fam %}`, `{% assign f = fam %}`) keeps whole families. It does it by adding `*` (`ModuleContext.AnyFamName`) to the pipeline's `fam` names. Loading then warns, if the pipeline has a Record or a meep:// module, since only those keep families.
- A Listen.Meep's welcome carries the same names, so a receiving pipeline whose template reads `fam` by a value asks its senders for whole families too, with no change to the transport.
- `meep replay` prints such a recording's family as "named (every ancestor, as a template reads fam by a value)".
- If you'd rather any mention of `fam` kept whole families, as answered, it's a one-line change in `NoteTemplatesFam`.

**Also found, 26 December 2026: `fam.X` read after `msg` wasn't always counted.** The names were noted as each expression was compiled for a type of message. Where the loader doesn't know the type, as below a `Listen "meep://…"`, that stopped at the first member of `msg`, so in `"{msg.Text}: {fam.Clock.Count}"` Clock arrived as a stub. A machine's conditions and actions aren't compiled until the pipeline runs, so their names were never counted. `CompiledComputed` now tells its scope every name in the expression as it's made (`CompileScope.ReadsFam`), whatever type it's for.

**Also found, 27 December 2026: what a replay brought in couldn't trigger anything.** Below a `Replay`, `Save "~/named.log"` was refused with "Nothing on one of the lines of this message's family is a verified credential", though text from outside may trigger a target named in full (Q372), and `@trust` on the Replay made no difference. A recorded message's lines end at the recorded pipeline's credential, which isn't genuine here, and nothing tied them to the replaying pipeline's own. The codec had a place for that (`BuildOptions.Root`), which `Listen.Meep` and saved state filled in, but `Replay` and `meep run --replay` didn't. Both do now, through `BuildOptions.Under`. The tests missed it because their recordings were made by hand, of messages with no parents, which the pipeline ties to its credential itself.

**Also found: a replay could move its clock past a source that hadn't started.** `Meep_run_replay_runs_a_pipeline_on_a_recording_and_its_clock` failed under load. The unrecorded `Interval 45s` started after the replay had moved the clock to 09:02, so its first tick said 09:02. A source now counts as busy (`Pipeline.Busy`) from when it's started until its `RunAsync` reaches its first wait, so `WhenQuietAsync`, and with it the replay, waits for it.

**For meep://:**

- Q466 noted the same gap in a meep:// Listen's backpressure. `[Lossless]` on Listen.Meep would make the modules below it hold everything, but nothing would slow the other daemon except its window. So I've left it for the transport work: an unacknowledged window is the natural brake there.
- Send.Meep changed only by moving its address check and demands into `TryAddress` and `Demand`, which its handling and `Dry` share.

**Tests added:**

- `Add_authority_trusts_a_key_for_recordings_and_adds_what_a_key_trusted_already_lacks`
- `A_templates_fam_names_count_and_one_reading_fam_by_a_value_keeps_every_ancestor`
- `A_dry_run_says_where_outlets_would_really_go_and_what_would_be_refused`
- `A_dry_runs_stub_stands_behind_the_gate_its_module_would`
- `A_replay_at_full_speed_loses_nothing_to_a_slow_module_further_down`

`A_dry_run_says_what_outlets_would_have_done_and_fetches_anyway` and `A_dry_replay_runs_the_pending_version_on_yesterday_and_changes_nothing` now expect the full path and the refusal.

**Benchmark.** The per-message cost of Q447's check, on this Mac, the same day: `gates` from fb4ef62 against this branch, both Release builds, three rounds each, medians of the rounds. A source and four steps that each make a new message, 200,000 messages:

| | before | after | allocated, before → after |
|---|---|---|---|
| no gate | 3,181 ns | 3,316 ns | 559 → 567 B |
| a gate on the last module | 3,898 ns | 4,015 ns | 705 → 702 B |
| a gate on every module | 5,692 ns | 5,748 ns | 1,240 → 1,240 B |

The differences, 1 to 4%, are smaller than the spread between one round and the next (before's "no gate" ran from 3,023 to 3,448 ns), and allocation is the same, so the check costs nothing this can measure. The Mac was under heavy load from other work that evening (load average about 25 to 35), so the absolute figures run high; the rounds alternated, so the comparison holds. The Pis are under Benchmarks, above.
