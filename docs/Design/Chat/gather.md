# Gathering back: `Batch by fam.X`

Written 13 December 2026, on the branch `gather-by-origin` from `main` at 180da70. Questions are numbered from Q666. Built first, to the recommendations, because the cookbook's `agent-chats` recipe was waiting on it; each question says what was built, so an answer that differs is a change to make.

## The problem

`Extract` takes one message apart into many: a file into lines, a response into records. Often each piece is worked on and then they're wanted together again: the lines of a chat history rendered as one Markdown file, the rows of an export summed. Nothing could put them back. `Batch 100` gathers by count and `within=` by time, but neither knows when the pieces of one message have all come, so the recipe that needed it read and decoded the whole file in one Lua script instead, which ran out of time on an 88 MB history.

## What was built

`Batch by fam.X` (or `Batch by X`) gathers what came from each of module `X`'s messages, through any modules between, into one `Batched`, sent once nothing else made from that message is left in the pipeline.

```
Watch "~/.claude/projects/*/*.jsonl" existing=true as Chat
    Fetch "{msg.Path}" any-path=true
        Extract split=lines
            Extract "$"
                Where msg?.type == "user" or msg?.type == "assistant"
                    Batch by fam.Chat
                        Run Chats.Transcript
```

How it works:

- The loader finds every parameter of type `OriginReference` (the SDK type `by` binds to) and marks the module it names (`NodeOptions.Gathered`).
- When a marked module emits a message, the runtime gives it an `OriginScope`, a `TrackingScope` like the one behind `EmitTracked`. Everything made from the message inherits it, so its count is the number of descendants in flight, and the emitter holds one until the first delivery is done, so it can't finish early.
- `Batch by` keeps each piece with `ModuleContext.KeepUntilDone(piece, origin, done)`. That keeps the piece as `Keep` does but takes it out of the origin's count. When the count reaches zero, everything still made from the origin is held by gathering modules, and `done` asks for a flush, which sends that origin's batch.
- Letting go of a piece puts it back in the count before releasing it, so the scopes stay balanced.

## Questions

**Q666. A Batch inflection, or a verb of its own (`Gather by fam.X`)?** Built as an inflection of `Batch` (`Batch.Origin`), chosen by `by=`. It emits the same `Batched`, so what's under it reads `msg.Items` and `msg.Count` as for any batch, and it's one less verb to learn. `Gather` reads better on its own, but a reader who knows `Batch` knows what comes out. *Recommendation: keep it in Batch.*

**Answer:** Keep it as `Batch`

**Q667. What does "done" wait for?** Every descendant of the origin, wherever it went: pieces a `Where` dropped, errors, and pieces on another branch that never come to this `Batch`. So a slow `Save` on a sibling branch holds the batch until it finishes. Counting only the pieces bound for this module would need the runtime to know the graph's reachability for each message. *Recommendation: keep it simple and waiting for everything, and say so in verbs.md (done).*

**Answer:** Keep it simple, mention it in `verbs.md` documentation.

**Q668. `by` with a size or `within=`?** Refused for now. `within=` would be the natural way to send what has come after a while if a piece is stuck (a hung `Fetch`); a size would split a big origin into several batches, which needs a "last batch of this origin" mark to be useful. *Recommendation: add `within=` as a timeout when a recipe needs it; leave size out.*

**Answer:** Please add `within=` timeout now.

**Q669. Saved state.** The pieces held aren't saved: the origin's scope is a count in memory, and after a restart the message it counted for is gone, so a saved half-batch could never finish. Whatever made the pieces (a `Watch` with `existing=true`, say) makes them again. *Recommendation: leave it so.*

**Answer:** Leave it so.

**Q670. Pieces that cross to another daemon.** The scope doesn't cross a `meep://` send: the piece counts as done locally once it's sent, so the batch can go without what comes back. A batch gathered on the far side has its origin there too, which works. *Recommendation: warn at load when something between `X` and `Batch by fam.X` sends to another daemon; built: nothing yet.*

**Answer:** Warn at load.

**Q671. A piece that didn't come from `X`.** Each is reported as an error and goes on: "Batch by fam.Chat was given a message that didn't come from Chat…". The loader can't tell in general, as `fam` is found per message. *Recommendation: as built.*

**Answer:** As built.

**Q672. The cost to the module named.** Every message `X` emits gets a scope: one object, and a slot in each descendant's `Tracking`, whether or not anything comes to be gathered. Only modules a `Batch by` names pay it: reading `fam.X` anywhere else, in a `Where`, a hole or a template, costs nothing more than it did, as the loader marks only modules a parameter of type `OriginReference` names. *Recommendation: as built.*

**Answer:** As built.

**Q673. Messages from `X` that make no batch.** When nothing from a message reaches the `Batch` (all its lines dropped), no batch is sent, rather than an empty one. An empty `Batched` has no `fam.X` to say which origin it was for, as its items are its parents. *Recommendation: as built.*

**Answer:** As built. No batch sent.

## Built to the answers

Built 14 December 2026, on the same branch.

- **Q668:** `Batch by fam.X within=1m` sends what has come from a message that long after its first piece reached the `Batch`, if the rest haven't finished, and tells whoever runs the pipeline (`ModuleContext.Notice`). Each origin has its own deadline, and the module asks for a flush at the soonest. A piece that comes from it afterwards starts another batch, with its own deadline, which goes when the origin is done. `by` still can't go with a size.
- **Q670:** the loader warns when a gathering module can be reached through a `Listen "meep://…"`, or through a `Send "meep://…"` below the module it names: "Batch by fam.Chat can't count what goes to another daemon and comes back, as through Listen on line 2: the batch could go without it." The marking and this check are `Meeplang/Loading/Gatherings.cs`, moved out of `Load`.
- **Q667:** verbs.md says the batch waits for everything made from the message, wherever it went.
- Tests use a new test verb, `Hold "text" for=…`, which holds up one piece.

## Also changed

- When none of a verb's inflections fits a line, and they take different parameters, the loader now gives the verb's `Usage` rather than one inflection's complaint, picking the inflection with a place for every parameter given when there is one. So `Batch` alone says "Batch takes a size, as in Batch 100, a time, as in Batch within=1s, or the module to gather back by, as in Batch by fam.Chat." (`VerbResolver.BindEach` and `ChooseByParameters`).
- The test source `Prose` emits all its messages at once, without waiting for each to finish, so tests have several origins in flight together.
