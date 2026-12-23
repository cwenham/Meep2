# What a live change to `#holds` reaches

Written 23 December 2026, on the branch `fed-watch-holds` from `main` at c0202c7. Questions are numbered from Q811 (Q799–Q810 are in web-apis.md, on its own branch). Both were answered and built the same day: see [As built](#as-built).

## The problem

Every message descends from the pipeline's own credential (Q252), which holds what `#holds` leaves it. A live change verifies the pipeline's credential again and gives the new one to every message made from then on that has no other parent. A message made before the change goes on descending from the old one, and so does everything made from it, however much later.

So taking `meep.files.write` out of `#holds` doesn't stop this pipeline writing, for as long as it runs:

```
#holds meep.files.read meep.files.write
Listen "http://127.0.0.1:8080/folders/" @trust=meep.files.read
    Watch add=msg.Text
        Save "~/changes.log"
```

Each `FileEvent` descends from the message that named its folder (Q793), and that message from the credential the pipeline had when it came. Q797 fixed the same thing for the connections of `Listen "meep://…"`, `"ws://…"` and `"tcp://…"`, by putting a connection's proof under the new credential. That doesn't fit here: the parent is a real message, which `fam` must still find, along with any `@trust` or `Verify` above it.

## What has it

Tests on `main`, each with a `Save` below the module and `meep.files.write` taken out of `#holds` by a live change:

| What was kept from before the change | Saved after it? |
|---|---|
| A path a message gave `Watch add=` | yes, for as long as the pipeline runs |
| The same path, taken back from saved state by a restart before the change | yes |
| A key's last message in `Expect`, for its `Missing` | yes, for as long as the key is watched |
| Messages in a part-filled `Batch` | yes, once |
| A message on its way through the pipeline | yes, once |

From reading, `Zip` (the message left without its pair), `Batch by`, `Changed … per` (a `Gone`) and `Reject delay=` are like `Batch`: they keep a message for a while and make something from it once. A plugin's module that keeps messages has the problem too. A source, and a `Watch`'s own path, use the credential as it is.

## What already happens in similar cases

- **A restart** gives everything taken back from saved state the credential the pipeline starts with. So after stopping the pipeline, editing `#holds` and starting it, an old path in `Watch` holds what the new `#holds` says, more or less than before. Only a live change differs.
- **A revoked key** stops messages already made, at the next gate (Q259, Q318).
- **`#permission` lines, and the trust store's definitions,** apply to messages already made, at the next gate.
- **A source** is checked again when `#holds` changes, and stops (Q319).
- **`@trust`** is the exception: a message keeps the narrowing its module had when it made it (lineage-holds.md). That says where a text came from, which an edit doesn't alter, and I'd leave it as it is.

## Questions

**Q811. Which credential should a gate judge a message by, when its line ends at one the pipeline no longer has?**

- **(a) The pipeline's current one.** When a gate's walk up a message's family reaches the pipeline's own verification, it asks what the pipeline holds now, not what it held then. One change, in `PermissionLines`, covers every module in the table, plugins' included. The family isn't touched, so `fam`, `@trust` and `Verify` work as they do. Answers kept on messages are already dropped when a pipeline's options change, so it costs nothing per message.
- **(b) Both: what it held then, and what it holds now.** As (a), but adding a permission to `#holds` doesn't reach old messages. A folder added to `Watch` before the edit would go on being refused until it was added again, or until a restart, which would let it through.
- **(c) Each module puts what it emits later under the current credential,** as the Listens do. Every such module has to remember to, plugins' too, and the parent has to be copied, with everything above it, to give it another ancestor. `fam` would then find copies, and `Batch by fam.X`, which knows a message by being the same object, would lose count.

*Recommendation: (a). `#holds` then says what the pipeline may do now, which is how it reads, and a live change does what a restart does.*

**Answer:** a.

**Q812. Should messages already on their way through at the change keep what they had?**

With (a) or (b) they don't: a message between a `Fetch` and a `Save` when `meep.files.write` goes is refused at the `Save`, as a `PermissionDenied`. Letting them keep it would mean marking what's made later from an old message, and a pipeline can take minutes over a message (a slow `Fetch`, a `Batch within=1h`), so "already on its way" could last a long while.

*Recommendation: no. Someone who takes a permission away while the pipeline runs wants it to stop, and revoking a key works that way. The refusal is an error like any other, so nothing is lost silently, but the edit can cut a piece of work in half: something fetched, and not saved.*

**Answer:** No, as recommended.

## As built

- **The pipeline's verification as it is now** stands in for every one it had before, wherever a walk up a message's family ends at one (`PermissionLines`, given it by `Gatekeeper.Lines`). Gates, the checks verbs make in code, scripts' checks and `Verify` of a permission all ask that walk, so they all follow it. The messages aren't touched: `fam` shows the verification a message was made under.
- **Answers kept on messages** need nothing new. They're kept for a requirement, and a change to the pipeline makes its requirements again. The new verification is in place before that, so an answer worked out for a new requirement never rests on the old one.
- **It goes both ways.** A permission added to `#holds` counts for messages from before it. It doesn't undo a `@trust` on their way.
- **Somebody else's credential** that a `Verify` checked, or a daemon client's that sent the message in, is judged as before.
- **`UnderPipeline`** (Q797) stays, so a connection's messages descend from the credential the pipeline had when each came. Permissions no longer depend on it.
- **Tests:** [HoldsAfterChangeTests.cs](../../../tests/Meep2.Tests/HoldsAfterChangeTests.cs).
