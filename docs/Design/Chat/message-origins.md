# Which module made a message

Written 24 December 2026. Prompt 12 in `~/Projects/Synesthesia/docs/Design/meep2-prompts.md`: a message's ancestors keep the `emittedBy` of the pipeline that made them, which may be another one, so a client can pick out the wrong module of the same name. On the branch `message-origins`, made from `main` at 2497ba4. What a client sees is in [synesthesia-handover.md](../synesthesia-handover.md#which-module-made-a-message-prompt-12-24-december-2026).

## What's built

- **A module's key is on its identity** (`ModuleInfo.Key`), which every message it emits refers to. A key never changes and isn't used again, so it's still right after a live change, or once the module has been taken out. `MessageJson` writes it as `module`.
- **`ModuleInfo.Origin`** says where a module is when it isn't this pipeline's: over `meep://` or in a recording, with the daemon's ID and the pipeline's name. `MessageJson` writes it as `from`, with the key the module has there.
- **It costs nothing for each message**, as both are on the module.
- **Recordings and `meep://`** carry it in a new, optional table in each segment: the keys of the writer's own modules, and all that's known of modules from further back. The reader learns the writer's daemon and pipeline from the recording's header or the `MEEP-HELLO`. An older Meep skips the table, and segments without it are still read.
- **What a peer may not be told isn't sent.** Where a Send doesn't give its origin (S11), it sends no keys, and says of modules from further back only that they're from elsewhere.
- **Saved state** keeps what's known of other pipelines' modules, but not the pipeline's own keys, since they start again at m1 when it's next started.

`emittedBy` is as it was.

## Two faults found on the way

Both were in how a message is written to a recording, saved state or `meep://` (`SegmentWriter`), and both are on `main`:

- **A message with a parent that is also an ancestor of another of its parents couldn't be written.** What a module makes of a message that came over `meep://` is one, so a pipeline couldn't send it on over `meep://`: its Send failed, reconnected and tried again for as long as it ran. The three-pipeline test found it.
- **A message that holds a stub, or one that can't be written,** as `Zipped` can, looks as if it would have been written over and over without end. I found that by reading the code while fixing the first, and didn't run it on `main`. It's now written with the stub in its place. An older Meep refuses a segment that has one.

## Questions

**Q864.** Should a message straight from a `Listen` say which pipeline sent it?

**As built:** no. Its `module` is this pipeline's Listen, which did emit it here, and the Listen's counts by peer say who sends to it. With two senders to one inbox, though, nothing says which of them sent a message that has no ancestors, such as a `Tick`. Saying so needs a field on every message, or a separate identity for the Listen for each sender. I'd do the second if you want it.

**Answer:** No.

**Q865.** Should messages read back from a pipeline's own saved state say which module made them?

**As built:** no: neither `module` nor `from`. The keys start again when the pipeline does, and its text may have changed since, so a saved key could name the wrong module. They could be matched by number, as the state itself is, if it turns out to matter.

**Answer:** No.
