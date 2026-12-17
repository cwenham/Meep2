# Passing only what changed: `Watch existing=changed` and `Changed`

Written 17 December 2026, on the branch `worktree-changed-since` from `main` at ddf076d. Questions are numbered from Q692. Nothing is built yet: these are questions first.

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

**Answer:**

**Q693. How is it spelled on `Watch`?**

- `existing=changed`: `existing` becomes a choice of `false`, `true` or `changed`. It reads as what it does, "report existing files that changed", and keeps one parameter for what happens at the start.
- `since=last`: a new parameter. It leaves `existing` a plain switch, but `since=last existing=false` would mean nothing.
- `remember=true`: says what it does inside, not what you see.

*Recommendation: `existing=changed`.*

**Answer:**

**Q694. What makes a file unchanged?** Its `Size` and `Modified` both the same as remembered. `Size` alone misses a file rewritten to the same length (a config edited in place). A hash of the content would catch a file touched but not changed, but means reading every file at every start, which is what this is for avoiding: 1.1 GB for the chat histories. *Recommendation: `Size` and `Modified`.*

**Answer:**

**Q695. What counts as done?** The outcome `Completed` only: not `Dropped`, `Expired` or `Abandoned`, and not `UnhandledError`. But the agent-chats recipe handles its errors (`Save … @no-errors` with a `WriteLine … @errors` beside it), so a failed `Save` is a handled error and the outcome is `Completed`: the chat would be remembered, and not tried again.

- **Any error counts as not done**, handled or not: a new flag, `MessageOutcome.Errored`, set when any error is made from the message. A file that always fails (a history too big for `max-size=`) is then tried again at every start, and says so again each time, which is honest but noisy.
- **Only unhandled errors count**, as `MessageOutcome` has it today. Handling an error then means "I've dealt with it", and a recipe that wants a retry leaves it unhandled.

*Recommendation: any error, with the new flag, as a handled error is still something that didn't get made. A recipe that wants a failure forgotten can drop the error with a `Where` instead of handling it, or the file can be fixed.*

**Answer:**

**Q696. While it's running.** `Watch` already compares each settled file with what it saw last, in memory, so nothing changes there except that the remembered value is written once each event finishes. A file whose work fails while the pipeline runs isn't tried again until it changes or the pipeline starts again. Retrying on a timer would be a feature of its own. *Recommendation: as described; no retries while running.*

**Answer:**

**Q697. Files deleted while it was stopped.** With a memory of what was there, `Watch existing=changed` can report `Deleted` at the start for each file it remembers that's gone, and forget it once that event finishes. `existing=true` can't, as it knows nothing. That lets a recipe remove what it made from a file that's gone. The agent-chats recipe drops `Deleted` events, so it's unaffected. *Recommendation: report them.*

**Answer:**

**Q698. The first start.** With nothing remembered, every file is reported, as with `existing=true`. For agent-chats that's one more full catch-up (about 75 s on this Mac); a pipeline with expensive work, such as resizing 50,000 photos, might want to say "everything here now is done". That could be a `meep state` command, or a parameter such as `existing=changed baseline=now`. *Recommendation: report everything, and leave a way of marking files as done until a recipe needs it.*

**Answer:**

**Q699. Without saved state.** Under `meep run` without `--state`, or `@state=none`, the memory goes when the pipeline stops, so `existing=changed` is `existing=true` with extra work. The loader can't know in general whether the pipeline will run with a store, but the runtime does at the start. *Recommendation: a notice at the start, "Watch on line 1 remembers nothing between runs without saved state: run it with --state, or under the daemon", and the cookbook's README says `meep run --state agent-chats.meep`.*

**Answer:**

**Q700. What's remembered, and for how long.**

- One entry a file: its path, size and time, about 100 bytes with the path. `limit=` caps how many files `Watch` watches (100,000 by default), so at most about 10 MB.
- Entries for paths the pattern no longer matches, after the recipe was edited, are forgotten at the start.
- State is kept by module number and verb (`ContainerId`), so moving the `Watch` to another line forgets it all, as for any verb with state, and everything is reported again.

*Recommendation: as described.*

**Answer:**

**Q701. How is `Changed` spelled?**

- `Changed msg.Size by msg.Path`: the value first and the key after `by`, as `Batch by` reads. With no value, `Changed by msg.Path` compares whole messages.
- `Changed by=msg.Path value=msg.Size`: as in ideas.md, both named.
- `Changed msg.Size`, with no key: one value for the whole module, as for the watchdog of one site, the same as `by` a constant.

*Recommendation: `Changed <value> by <key>`, with both optional: no value compares the whole message, no key keeps one value.*

**Answer:**

**Q702. What `Changed` keeps.** The value itself, so it could be shown (`meep state show`), or a 64-bit hash of it (XXH3, as `StableHash` does), so a whole message or a long string takes 8 bytes. A collision would hide one change in about 2⁶⁴. *Recommendation: the hash; a later `meep state show` gives the key and when it last changed, not the value.*

**Answer:**

**Q703. Messages in flight.** Two messages for the same key with the same new value can arrive before the first finishes. Comparing only with what's remembered would pass both. *Recommendation:* compare with the latest value passed for the key, whether it has finished or not; if its message doesn't finish (Q695), go back to the last value remembered, so the next message with that value passes. Messages from `Watch` for one file don't overlap, as it waits for a file to settle.

**Answer:**

**Q704. The first message for a key** passes, as it's a change from nothing. *Recommendation: as such.*

**Answer:**

**Q705. Forgetting keys.** Keys that stop coming (a site no longer polled) stay forever unless told otherwise. `forget=30d`, as on `Expect`, removes keys not seen for that long, with the map's `Ttl` (state-store.md). It ties to Q504, whether keys should age out by default. *Recommendation: `forget=` with no default.*

**Answer:**

**Q706. Pipelines that merge** (`merge = on`). The memory is a `StateLatest`, so it merges with the same pipeline's on other daemons, and `Owners` says which daemon acts on each key, as for `Expect`. A file seen on two daemons isn't the same file, though, so for `Watch` the key would need the daemon in it. *Recommendation: build it for one daemon first and refuse `existing=changed` and `Changed` in a merging pipeline with a load-time error until a recipe needs them there.*

**Answer:**

## What else the recipe could lose

Two smaller things from watch.md's Q478 would tidy agent-chats further, and aren't asked here:

- `Fetch` with no address reading the file a `FileEvent` names, so no `"{msg.Path}" any-path=true`.
- `meep.stat(path)` in Lua.

With `existing=changed`, `chats.lua` loses `Stale` and `project_of_folder` (about 40 lines), and `chat.md.liquid` loses its `source-bytes` line. Chats started outside `~/Projects` are read once each time they change rather than skipped unread, and `Transcript` drops them as it does now.
