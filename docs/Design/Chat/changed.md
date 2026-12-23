# Passing only what changed: `Watch existing=changed` and `Changed`

Written 17 December 2026, on the branch `worktree-changed-since` from `main` at ddf076d. Questions are numbered from Q692. All were answered on 23 December 2026 and built the same day, on `claude/changed-roots-b53ca5`: see [As built](#as-built). Q797, which came up in the building, was answered and built after that. Q796, a change to the state store for every verb, was [built last](#as-built-q796), on `keep-removed-state`. Q798 came up in that, and was answered as built.

## The problem

The cookbook's `agent-chats` recipe turns each Claude Code chat history into Markdown, and on every start it looks at every history again (`Watch … existing=true`), as `Watch` remembers nothing between runs. So the recipe has a Lua function, `Chats.Stale`, ahead of the `Fetch`:

```
Watch "~/.claude/projects/*/*.jsonl" existing=true settle=5s max-wait=1m as Chat
    Where msg.Event != "Deleted"
        Run Chats.Stale @no-errors
            Fetch "{msg.Path}" any-path=true max-size=1073741824 @no-errors
                ...
```

`Stale` does three things to find out whether a history changed since its Markdown was made:

1. It works out the project from the history's folder name (`-Users-me-Projects-Meep2--claude-worktrees-x`), the longest name under `~/Projects` that fits.
2. It lists that project's `docs/AgentChats` for the file ending in the session's first 8 characters, because the date at the front of the name comes from inside the history.
3. It reads that file's first line, `<!-- source-bytes: N -->`, and passes the event only if `N` isn't the history's size.

All of that recovers one fact, what the pipeline did last time, from the pipeline's own output. Meep keeps state for modules already (state-store.md): if a module remembered it, `Stale` would go, and so would the `source-bytes` line in the template.

Other recipes have the same need: a folder of photos to resize, a drop folder of invoices to file, a web page polled to see whether it's up. Each would otherwise write its own `Stale`.

## The proposal

Two ways in, sharing one mechanism.

**`Watch … existing=changed`** remembers each file's `Size` and `Modified` once everything made from its event has finished, and on starting reports only the files that differ from what it remembers, or that it doesn't know. The recipe's top becomes:

```
Watch "~/.claude/projects/*/*.jsonl" existing=changed settle=5s max-wait=1m as Chat
    Where msg.Event != "Deleted"
        Fetch "{msg.Path}" any-path=true max-size=1073741824 @no-errors
            ...
```

**`Changed msg.Size by msg.Path`** is a verb for any source: it passes a message when the value for its key differs from the last one that went through, and remembers it the same way. The watchdog in ideas.md, polling a site with `Interval` and `Fetch`, becomes:

```
Interval 1m
    Fetch "https://example.com/health"
        Changed (msg is ErrorMessage) by "example.com"
            WriteLine "example.com is down: {msg.Error}" @errors
            Where msg is not ErrorMessage
                WriteLine "example.com is up"
```

### Remembering once it's done

What makes this safe is *when* the value is remembered. Remembering a file as soon as it's reported would skip it next time if its `Save` failed, or if the pipeline stopped halfway through it. So both send the message with `EmitTracked` (or, for `Changed`, keep track of the message it passes) and write the value to state only when the outcome is `Completed`. A file whose work failed comes up again on the next start, with nothing in the recipe to arrange it.

The shared part is a small class, say `RememberedOnFinish<TKey, TValue>` in the SDK, over a `StateLatest` container: `Differs(key, value)`, `Passing(key, value, outcome task)`, and what it holds while a message is in flight. Both `Watch` and `Changed` use it, and a plugin verb could too.

## Questions

**Q692. Both, or one?** `existing=changed` on `Watch`, the verb `Changed`, or both. `Watch` alone covers files, the commonest case, and can do two things `Changed` can't: report files deleted while the pipeline was stopped (Q697), and not stat or emit anything for files it already knows about. `Changed` alone covers everything, but the file case would need two lines and still emit an event for every file at each start, only to drop most of them. *Recommendation: both, on the shared class.*

**Answer:** Both.

**Q693. How is it spelled on `Watch`?**

- `existing=changed`: `existing` becomes a choice of `false`, `true` or `changed`. It reads as what it does, "report existing files that changed", and keeps one parameter for what happens at the start.
- `since=last`: a new parameter. It leaves `existing` a plain switch, but `since=last existing=false` would mean nothing.
- `remember=true`: says what it does inside, not what you see.

*Recommendation: `existing=changed`.*

**Answer:** As recommended.

**Q694. What makes a file unchanged?** Its `Size` and `Modified` both the same as remembered. `Size` alone misses a file rewritten to the same length (a config edited in place). A hash of the content would catch a file touched but not changed, but means reading every file at every start, which is what this is for avoiding: 1.1 GB for the chat histories. *Recommendation: `Size` and `Modified`.*

**Answer:** As recommended.

**Q695. What counts as done?** The outcome `Completed` only: not `Dropped`, `Expired` or `Abandoned`, and not `UnhandledError`. But the agent-chats recipe handles its errors (`Save … @no-errors` with a `WriteLine … @errors` beside it), so a failed `Save` is a handled error and the outcome is `Completed`: the chat would be remembered, and not tried again.

- **Any error counts as not done**, handled or not: a new flag, `MessageOutcome.Errored`, set when any error is made from the message. A file that always fails (a history too big for `max-size=`) is then tried again at every start, and says so again each time, which is honest but noisy.
- **Only unhandled errors count**, as `MessageOutcome` has it today. Handling an error then means "I've dealt with it", and a recipe that wants a retry leaves it unhandled.

*Recommendation: any error, with the new flag, as a handled error is still something that didn't get made. A recipe that wants a failure forgotten can drop the error with a `Where` instead of handling it, or the file can be fixed.*

**Answer:** As recommended.

**Q696. While it's running.** `Watch` already compares each settled file with what it saw last, in memory, so nothing changes there except that the remembered value is written once each event finishes. A file whose work fails while the pipeline runs isn't tried again until it changes or the pipeline starts again. Retrying on a timer would be a feature of its own. *Recommendation: as described; no retries while running.*

**Answer:** As recommended.

**Q697. Files deleted while it was stopped.** With a memory of what was there, `Watch existing=changed` can report `Deleted` at the start for each file it remembers that's gone, and forget it once that event finishes. `existing=true` can't, as it knows nothing. That lets a recipe remove what it made from a file that's gone. The agent-chats recipe drops `Deleted` events, so it's unaffected. *Recommendation: report them.*

**Answer:** Report them.

**Q698. The first start.** With nothing remembered, every file is reported, as with `existing=true`. For agent-chats that's one more full catch-up (about 75 s on this Mac); a pipeline with expensive work, such as resizing 50,000 photos, might want to say "everything here now is done". That could be a `meep state` command, or a parameter such as `existing=changed baseline=now`. *Recommendation: report everything, and leave a way of marking files as done until a recipe needs it.*

**Answer:** As recommended. A trusted upstream message could also say which files are done or not done, add files and folders to watch outside the pattern in the pipeline, or give `Watch` everything it watches, with no path in the pipeline at all. Can one inflection be both a source and take messages, or should it be two? See [Watch taking messages](#watch-taking-messages) (Q791–Q795).

**Q699. Without saved state.** Under `meep run` without `--state`, or `@state=none`, the memory goes when the pipeline stops, so `existing=changed` is `existing=true` with extra work. The loader can't know in general whether the pipeline will run with a store, but the runtime does at the start. *Recommendation: a notice at the start, "Watch on line 1 remembers nothing between runs without saved state: run it with --state, or under the daemon", and the cookbook's README says `meep run --state agent-chats.meep`.*

**Answer:** As recommended.

**Q700. What's remembered, and for how long.**

- One entry a file: its path, size and time, about 100 bytes with the path. `limit=` caps how many files `Watch` watches (100,000 by default), so at most about 10 MB.
- Entries for paths the pattern no longer matches, after the recipe was edited, are kept for 30 days, not reported as `Deleted`, and then forgotten. So a pattern mistyped, saved, reloaded and put right doesn't bring every file up again. (This said they were forgotten at the start, which would have done just that.) When `limit=` is reached, these go first.
- State survives edits. This file first said that moving the `Watch` to another line forgets it all, which was wrong. `ContainerId` does hold the module's number, but when the text has changed, `ModuleMatcher` works out which module is which (Q418) and renumbers what was saved, for a live change and for a restart alike. Tried on 23 December with a `Watch`, it was found again after: lines, comments or another source added above it; its pattern edited, even if it moved too; `as` added; a module inserted under it; two Watches swapped; and `Watch` moved under a `Listen`.
- It's still lost, or can go to the wrong module, when:
  - `Watch` is removed or commented out for longer than `state-keep-removed`, or put back unnamed with other parameters (Q796);
  - of two unnamed Watches, one is deleted and the other's pattern edited in the same save: the one left can take the deleted one's memory. With `as` names it doesn't;
  - its inflection is written out where it wasn't before, or the number of copies a `Distribute` above it makes changes.
- `Watch` as a source and `Watch` taking messages (Q791) must share one memory. The matcher pairs them, but `ContainerId` also holds the inflection, and a live change refuses to turn a source into a module that isn't one, so both need a change as part of Q791.

*Recommendation: as described.*

**Answer:** As decribed.

**Q701. How is `Changed` spelled?**

- `Changed msg.Size by msg.Path`: the value first and the key after `by`, as `Batch by` reads. With no value, `Changed by msg.Path` compares whole messages.
- `Changed by=msg.Path value=msg.Size`: as in ideas.md, both named.
- `Changed msg.Size`, with no key: one value for the whole module, as for the watchdog of one site, the same as `by` a constant.

*Recommendation: `Changed <value> by <key>`, with both optional: no value compares the whole message, no key keeps one value.*

**Answer:** As recommended. `Changed <value> by <key>` is the kind of syntax I'd favour whenever it is clear but also precise enough to avoid ambiguities. The `key=value` syntax is best for optional parameters that shape behaviour. I'm not sure if that has been formally documented elsewhere, but can you save that to a memory? 

**Q702. What `Changed` keeps.** The value itself, so it could be shown (`meep state show`), or a 64-bit hash of it (XXH3, as `StableHash` does), so a whole message or a long string takes 8 bytes. A collision would hide one change in about 2⁶⁴. *Recommendation: the hash; a later `meep state show` gives the key and when it last changed, not the value.*

**Answer:** As recommended.

**Q703. Messages in flight.** Two messages for the same key with the same new value can arrive before the first finishes. Comparing only with what's remembered would pass both. *Recommendation:* compare with the latest value passed for the key, whether it has finished or not; if its message doesn't finish (Q695), go back to the last value remembered, so the next message with that value passes. Messages from `Watch` for one file don't overlap, as it waits for a file to settle.

**Answer:** As recommended.

**Q704. The first message for a key** passes, as it's a change from nothing. *Recommendation: as such.*

**Answer:** As such.

**Q705. Forgetting keys.** Keys that stop coming (a site no longer polled) stay forever unless told otherwise. `forget=30d`, as on `Expect`, removes keys not seen for that long, with the map's `Ttl` (state-store.md). It ties to Q504, whether keys should age out by default. *Recommendation: `forget=` with no default.*

**Answer:** As recommended.

**Q706. Pipelines that merge** (`merge = on`). The memory is a `StateLatest`, so it merges with the same pipeline's on other daemons, and `Owners` says which daemon acts on each key, as for `Expect`. A file seen on two daemons isn't the same file, though, so for `Watch` the key would need the daemon in it. *Recommendation: build it for one daemon first and refuse `existing=changed` and `Changed` in a merging pipeline with a load-time error until a recipe needs them there.*

**Answer:** As recommended.

## Watch taking messages

Added 23 December 2026 from the answer to Q698. Numbered from Q791, as `main` uses up to Q790.

One class can't be both today. `ASource` and `AInflection` are separate base classes with their own nodes in the runtime (`SourceNode`, `InflectionNode`), and C# allows one base. A verb can't have one inflection of each either: `ModuleRegistry` refuses it ("inflections have to be all sources or none"), and the loader says a source can't go under another module. That second rule is the one to relax.

An inflection doesn't need to be a source to emit on its own, though. `Expect` takes messages, and later emits a `Missing` that no message is being handled for: it asks for a flush (`FlushAfter`, which can be called from another thread) and emits there with `EmitLater`, descending from the message that started the clock. A `Watch` that takes messages can do the same when a file changes.

**Q791. One class or two?**

- **Two inflections, one engine:** what `Watch` does now (the system's watcher, settling, the snapshot, the limit) moves to a class of its own. `Watch`, the source, and a second inflection that takes messages each drive one. The writer types `Watch` either way, and the loader picks by position: at the start of a line with nothing feeding it, the source; under a module, or fed by `+` lines, the other. It's an `AInflection`, not an `APassthrough`: a passthrough would send the instructions on, mixed with the `FileEvent`s, and everything below would need a `Where msg is FileEvent`. A branch beside it can still use them. Errors pass through, as in `Expect`.
- **One class that may be fed or not:** an `AInflection` the loader allows at the start of a line. Less code in `Watch`, but it loses what `SourceNode` gives a source (restarting after a delay, checking permissions again while it runs), or that has to be built twice.
- **Two verbs:** no change to the loader, but two names for one idea.

*Recommendation: two inflections, one engine. The loader's change helps any later verb that could work both ways.*

**Answer:** As recommended.

**Q792. How does a message say what to do?** Scripts return JSON, not messages of a chosen type, so parameters worked out for each message suit better than a message type of Watch's own:

```
Listen "meep:///Folders"
    Verify
        Watch "~/photos/**" existing=changed add=msg.Folders remove=msg.Dropped done=msg.Done not-done=msg.Redo
            Run ResizePhoto
```

- `path` is optional here, and watched from the start. Without it, `Watch` works only on what it's given. It's still required at the start of a line.
- `add=` and `remove=` take a path or a pattern; `done=` and `not-done=` take files, and need `existing=changed`. Each takes one or a list, and nothing when the message has no such value, so one message can do several.
- A file marked done is remembered as it is when the mark arrives. If an item gives a `Size` and `Modified`, as a `FileEvent` does, it's remembered as those, so a file that changed since is still reported. `not-done=` forgets the file, and reports it at once if it's there.

*Recommendation: as described.*

**Answer:** As described.

**Q793. What makes the message trusted?** What's there already. Each path a message names is checked with `meep.files.read` against that message's credentials, so one from a `Listen` is refused unless a `Verify` or a `@trust` vouches for it, and one your own pipeline made passes. A `FileEvent` for a path a message added descends from that message, so `fam` reaches back to it, and it's trusted with no more than the message was. One for the pipeline's own `path` is trusted as a source's is now. `done=` is checked the same way, since a false mark would hide a file. *Recommendation: as described, with nothing new to learn.*

**Answer:** As described.

**Q794. When does it finish?** A pipeline halts once its sources have finished and nothing is left in flight, so `Read "folders.txt"` above a `Watch` would halt as soon as the list was read. `Expect` accepts that (Q385), but a `Watch` that stopped there would be useless. *Recommendation: a way for a module to hold the pipeline open, which `Watch` uses while it has anything to watch. Such a pipeline runs until it's stopped, as one with a `Watch` source does.*

**Answer:** As recommended.

**Q795. Added paths after a restart.** Either they're saved with the pipeline's state, each with the message that added it, or whatever's upstream must send them again. *Recommendation: save them, and check each again when it's taken back, so one no longer allowed is dropped with a notice. Without saved state they go, as in Q699.*

**Answer:** Save and check, as recommended.

**Q796. A module taken out and put back.** Commenting a module out to try something, saving, and putting it back loses its state, whatever the verb: the store drops what matches no module in the new text.

- **Keep it for a while:** state whose module has gone is set aside with the text it came from, for 7 days, and a module that comes back and matches takes it up again. It counts towards nothing while it waits, and `meep state show` lists it.
- **Leave it:** state goes with its module, as now.

*Recommendation: keep it for 7 days, as a change to the state store for every verb, made separately from `Changed` and after it.*

**Answer:** As recommended, but modifiable with a `defaults` setting.

### As built (Q796)

- **The setting** is `state-keep-removed`, `7d` unless set. `none` or `0s` forgets state with its module, as before.
- **Set aside** by a live change or when a pipeline starts with a changed text, from any module with something saved. Each group keeps the text it was numbered by, so it can be matched to any later text. A live change takes what the module held once it has finished its messages.
- **Taken up again** only by a module the new text has added, and only if it's surely the same one: the same name, or the same parameters without one (Q798). What was set aside last goes first.
- **It counts towards nothing:** not `state-memory`, and a pipeline says once what it set aside, gave back or forgot.
- **`meep state show`** lists it after the rest, with when it will be forgotten, and `meep state clear --removed` forgets it alone.
- **Other daemons:** standby followers get it with the leader's snapshot, except from a module that said `@state=local`. Merging leaves it out.

**Fixed on the way,** each in how a changed text met saved state:

- A follower that had every frame when a live change moved the modules' numbers was given only the frames after it. They didn't fit what it had, so it asked again, and was given the same again. It now starts from a new snapshot.
- After starting with a changed text, changes were written under the new text's numbers after a snapshot with the old text's, until the next snapshot. A crash in between could lose them, or give them to the wrong module. The snapshot is now written first (as the pipeline starts), and as part of a live change rather than at the next flush.
- State saved for a module that hadn't opened it yet kept the module's old number through a live change.

**Q798. How closely must a module match to take its state up again?** A live edit matches generously: an unnamed module whose parameters changed is still the same one, since it's plainly the line that was edited. A module added days after another was taken out isn't so plain.

- **Strictly:** the same name, or the same parameters without one. A module put back with a parameter changed starts afresh, unless it's named.
- **As a live edit does:** a new `Interval 1h` would take up the count of the `Interval 5m` taken out last week.

*Recommendation: strictly, as built. State taken up by mistake is hard to notice, as when a `Changed` stays quiet about what it never saw; starting afresh shows at once, and a name avoids it.*

**Answer:** As recommended. In `tutorial.md` and `verbs.md` Pipeline authors should be encouraged to name modules that keep state and that they expect to change parameters on later. 

## On the library's certificate books

Added 19 December 2026 from [changed-library-handover.md](changed-library-handover.md): the library's Root Certificates book (Q723 in library-expansion.md) is to be watched with `Changed`, to say when a machine's roots change and which of the test Pis differ. Numbered from Q747, as library-expansion.md uses Q714–Q740 and interval-calendar.md Q733–Q746.

**Q747. A root that's gone.** `Changed … by msg.Thumbprint` sees a root added or revoked, but not one removed: a key that stops coming sends nothing.

- **Rounds:** `Changed msg.Revoked by msg.Thumbprint per fam.Tick` says that each message of `Tick` brings the whole set, gathered as `Batch by fam.X` does (Q666–Q673). When everything made from one `Tick` message has gone through, `Changed` sends a `Gone` message (the key, and when it was last seen) for each key it remembers that didn't come, and forgets it once that finishes.
- **Whole sets:** `Batch by fam.Tick` then `Changed` on the batch passes when anything in the set changed, but can't say what, as `Changed` keeps only a hash (Q702); a script would need the previous set too.
- **By age:** `forget=2h` with a notice for each key forgotten. Late, and wrong when a round is slow.

*Recommendation: rounds, with `per`. It's exact, says which root went, and reuses the gathering `Batch by` already has.*

**Answer:** As recommended.

**Q748. Fleet drift.** Which Pis trust a different set of roots is a comparison across machines at one time, not of one machine over time, so `Changed` fits it only in part.

- **Changes sent home:** each Pi runs the roots-changed pipeline, and sends what `Changed` passes over `meep://` to one daemon, which writes them by host. Drift shows as a change one machine had and the others didn't, but a Pi that was different from the start never says so.
- **Sets compared:** each Pi sends its whole set every hour to one daemon, which gathers them by host and reports each thumbprint not on every machine, with the machines that lack it. Then `Changed` on that report (keyed by thumbprint) says only when the drift itself changes, so it isn't repeated every hour.
- **A verb for it,** such as `Compare by msg.Host`, if sets compared turns out to be the common case.

*Recommendation: sets compared, as a cookbook recipe with a short Lua step for the comparison, and `Changed` on its report; a verb only if a second recipe needs one.*

**Answer:** As recommended.

## What else the recipe could lose

Two smaller things from watch.md's Q478 would tidy agent-chats further, and aren't asked here:

- `Fetch` with no address reading the file a `FileEvent` names, so no `"{msg.Path}" any-path=true`.
- `meep.stat(path)` in Lua.

**Response:** Agreed, please implement this.

With `existing=changed`, `chats.lua` loses `Stale` and `project_of_folder` (about 40 lines), and `chat.md.liquid` loses its `source-bytes` line. Chats started outside `~/Projects` are read once each time they change rather than skipped unread, and `Transcript` drops them as it does now.

**Response:** Agreed.

## As built

**`Changed`** (`src/Meep2.Modules/Changed.cs`)

- It passes on a copy of the message, a new one descended from the original, so its outcome is its own.
- A null key counts as "". Messages its expressions don't fit go past it.
- Past `limit=`, messages for new keys go through unremembered, with one error rather than one each.
- `per` needs `by`. A round with a message dropped, expired or in error before it reached `Changed` says nothing is gone. An error made afterwards, from something `Changed` passed on, doesn't count against the round.
- A round that brings nothing isn't noticed, since nothing arrives to say it happened.
- When a key was last seen is kept up to date only with `forget=` or `per`, so without them a repeated value writes nothing.

**`Watch existing=changed`** (`Watch.cs`, `FileWatch.cs`, `WatchMemory.cs`)

- Nothing is reported `Deleted` at the start when the folder watched can't be seen, as when a disk isn't mounted.
- The files there at the start wait for room in the modules below, so a long list doesn't push its own start out of a full buffer.
- A live edit of the pipeline goes on following the events already in flight.

**`Watch` taking messages** (`FedWatch.cs`)

- The loader chooses by where the line is. The two keep their state under one name, so an edit that turns one into the other keeps what's remembered.
- Within a message, `done=` comes first, then `not-done=`, `remove=` and `add=`.
- A message naming any path it may not read is refused whole.
- `remove=` of the pipeline's own path is an error; of something not watched, a notice. `done=` given a `Deleted` event forgets the file.
- An added folder that isn't there is an error when it's added, and a notice after a restart, when it stays saved.
- **Q795 needed a change to saved state.** A verification saved with a message wasn't believed when read back, so every added path would have been dropped at a restart. The pipeline's own saved state now has its credentials checked again, against the trust store as it is then: one that has expired, been revoked or whose authority is no longer trusted doesn't count. That the holder once proved they had its key is taken from the saved state. State merged in from other daemons, recordings and `meep://` don't get this.

**`Fetch` with no address, and `meep.stat`**

- `Fetch` makes nothing of a `Deleted` event. An error would leave the deletion not dealt with, and `existing=changed` would bring it up at every start.
- `meep.stat` gives `Modified` as ISO text, since a script can't return a time.

**Fixed on the way**

- `RememberedOnFinish` could lose an outcome that came just as it was looking.
- A pipeline whose sources finished at once could halt before a module that holds it open had started.
- The loader warned that `per` or `Batch by` couldn't count what comes from another daemon even when it came in above the module named, where it makes no difference.

**A machine's roots** ([roots-changed.meep](../../../examples/roots-changed.meep)) was tested on four Pis (two Pi 4s and two Zero 2 Ws): the first run listed every root (151 or 148), the next none, one with a root taken away exactly that one, and one with it put back that one again.

## Comparing roots across machines

The recipe is two pipelines: [send.meep](../../../examples/roots-fleet/send.meep) on every machine, and [compare.meep](../../../examples/roots-fleet/compare.meep) on one. It names each root that only some trust, once, says nothing while that stays the same, and says when every machine agrees again. As first written it was refused, because the daemon that compares them might not run a script on what another daemon sent.

**Q797. What may a pipeline do with a message from another daemon?**

`verbs.md` says text from outside "can trigger a target the pipeline names in full" and "can run a script", because the pipeline's own credential vouches for those. That holds under an HTTP `Listen`, but not under `Listen "meep://…"`: a `Run` is refused, and so is a `Save` to a file written in full, with "Nothing on one of the lines of this message's family is a verified credential". `@trust` on the `Listen` makes no difference. A message over HTTP descends from the pipeline's own credential. One over `meep://` descends from the sender's modules, whose verifications aren't believed here, and from the proof of the connection. So only a `Verify` whose credential holds the permission lets it do anything, and a peer credential holds only `meep.peer.*`.

- **The same as HTTP:** a message from a peer descends from the receiving pipeline's credential too, narrowed as any `Listen`'s is. It can then run the pipeline's scripts and trigger targets written in full, but can't choose a target or pass a gate unless `@trust` or a `Verify` says so.
- **Only with `@trust`:** nothing until the `Listen`'s line lists it, as `@trust="meep.scripts.run:lua"`. Stricter than HTTP, though a peer has proved who it is and an HTTP client may not have.
- **As it is,** with the docs corrected, and each peer issued a credential that holds what it may do here.

*Recommendation: the same as HTTP. It's what the docs already say, and a peer that has proved who it is shouldn't be able to do less than a stranger over HTTP.*

**Answer:** As recommended.

**As built (Q797)**

- The proof of a connection to a `Listen "meep://…"` now descends from the receiving pipeline's own credential (`ModuleContext.UnderPipeline`), so every message from a peer does too. The `Listen` narrows what's above it, as any `Listen` does.
- Peers stay connected for days, so the proof is made to descend from the pipeline's credential as it is when each batch of messages arrives. A live change to `#holds` then applies to peers already connected.
- What the sending pipeline narrowed stays narrowed: the modules in a message's family bring their `@trust` with them, so a page a peer fetched can't choose a file here even under `@trust=all`. `Verify` can still vouch for it.
- Verifications made on the other daemon still aren't believed.

**`Listen "ws://…"` and `Listen "tcp://…"` too** (23 December 2026, on `listener-holds`). With `challenge=`, or a WebSocket's `client-certificate=`, a connection's messages descended from the pipeline's credential as it was at the first of them. A live change that took a permission out of `#holds` didn't reach connections already open, so a client that stayed connected could still make the pipeline save a file it no longer might. Tests reproduced it for all three. Both Listens now call `UnderPipeline` for each message, and it keeps the client certificate TLS proved above the proof. Without a proof or a certificate, each message takes the pipeline's credential as it's emitted, so those connections were never affected, nor was `Listen "http://…"`, which reads the certificate again for each request.

**A lifetime for each message, not each connection** (23 December 2026, on `proof-expiry`). An older problem found alongside: with `expires` under `defaults`, the proof got the default lifetime when the connection's first message was emitted, and later messages inherited its deadline, so once that passed nothing more was delivered. Tests reproduced it for a WebSocket's and TCP's `challenge=` and for `client-certificate=`. A proof, or a certificate TLS proved, now gets neither the default lifetime nor `@expires` (`Stamper`), though a deadline it has or inherits still counts. Messages from a Meep peer weren't affected, as the sending pipeline's credential, stamped already, comes between them and the proof.

**Tested on four Pis** (two Pi 4s and two Zero 2 Ws, strawberry comparing), over `meep://`, with a copy of each one's own roots. The first round named the three roots only strawberry trusts. Taking a root away from huckleberry gave one line, the next round none, though the comparing pipeline was restarted before it, and putting the root back gave one line. Each sender ran once and finished, which relies on a finishing pipeline flushing again (`Batch` above a `Send "meep://…"`).
