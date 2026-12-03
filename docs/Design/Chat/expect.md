# Expect: noticing what didn't happen

Written 3 December 2026, on the branch `claude/expect-verb-cb10a4` from `main` at 90c7725. Idea 3 in [ideas.md](ideas.md). Questions are numbered from Q375. This time nothing is built yet: I'll build to your answers. Please answer inline.

## The problem

Meep reacts to messages that arrive, but has nothing for a message that never comes: a sensor that stops reporting, a backup that didn't run last night, an order that hasn't shipped, an invoice that hasn't been paid. `Zip by= within=` with an `@errors` tap does half of the second case, but it says so with an error, and an error is the wrong shape for something that is often the whole point of the pipeline.

## The idea

`Expect` emits a `Missing` message when a message that should arrive doesn't. It has two forms.

**A quiet key.** Each key should be seen at least once in every period:

```
Listen "http://0.0.0.0:8080/heartbeat/"
    Expect by msg.Query['device'] every=15m
        WriteLine "{msg.Key} has gone quiet since {msg.LastSeen:HH:mm}"
```

**A follow-up.** A message from one module should be followed by one with the same key, from anywhere else, in time:

```
+ Listen "https://0.0.0.0:8443/orders/" as Orders
+ Listen "https://0.0.0.0:8443/shipments/"
Expect by msg.Body.OrderId after=Orders within=48h
    Send "https://hooks.example.com/ops" text="Order {msg.Key} hasn't shipped"
```

"It didn't happen" is a normal result here, not an error, so it goes down the branch like any other message, and `@errors` stays for things that went wrong.

## How it would work

- **Expect remembers, it doesn't keep.** Zip and Batch keep the messages they wait on in flight (`context.Keep`), with their leases open. Expect can't: a heartbeat sent over HTTP would wait 15 minutes for its reply. So each message Expect sees finishes at once, as at any filter, and Expect remembers the last one for each key, with when it saw it.
- **One timer, as Zip has.** Each key has a time it's due. Expect keeps them in a priority queue and asks the runtime to flush it when the soonest is due (`FlushAfter`), as Zip does for `within`. A flush emits a `Missing` for every key past due.
- **A `Missing` descends from the last message seen for its key** (Q379), so `fam.Orders` and `@trust` work on it as on anything else, but it starts a life of its own: it doesn't inherit leases or a deadline from a message that finished long ago.
- **Keys are text**, made from `by=` as Zip makes them.

What it shares with Zip is the shape of the timing code: a queue of what's due, marked gone rather than removed, compacted when it's mostly gone, and one flush asked for at the soonest time. I'd take that into a small class both use (`DueQueue<T>`), rather than copy it.

## Questions

**Q375.** One verb with two forms, or two verbs?

- **One verb, `Expect`.** `every=` makes it a quiet key; `after=` with `within=` makes it a follow-up. Writing `every=` with `after=`, or `within=` without `after=`, is a load error that says which to use.
- **Two verbs,** such as `Expect` for follow-ups and `Watch` (or `Heartbeat`) for quiet keys. Each has fewer parameters, but they share almost everything else: keys, `Missing`, repeats, limits.
- **One parameter for the time,** `within=` in both forms. Fewer names, but `Expect by msg.Topic within=15m` doesn't say "every 15 minutes" as plainly.

I'd use one verb, with `every=` and `within=` as in the idea. They read as what they mean, and the mistakes are easy to catch at load.

**Answer:** Yes, one verb.

**Q376.** What does Expect emit for the messages it receives?

- **Nothing.** It emits only `Missing` (and `Late`, Q382). Its input ends there, as at a filter that drops everything, so a `WriteLine` under it prints only what went missing.
- **Its input, then `Missing` among it,** as a passthrough. Then everything under it needs a `Where msg is Missing`, and the idea's examples would print every heartbeat.

I'd emit nothing for its input. Something that wants the heartbeats too can sit beside Expect under the same module. Its loader role is then a step, and the editor shows it emitting `Missing` and `Late`.

**Answer:** Emit nothing.

**Q377.** What does `after=` name, and which messages count as being from it?

- **A module's name** (`as Orders`), checked at load as `fam.` names are, with the same "There's no module called …" error and suggestions. A message counts as being from it if that module emitted it or it descends from one it did, so `Listen as Orders` then `Extract "$.order"` then `Expect after=Orders` still works. Every other message is a possible follow-up.
- **An input number,** `after=1`, as Zip tells left from right. Shorter, but it changes meaning when someone adds a `+` line above, and it can't see through a module in between.
- **A condition,** `after=msg is OrderPlaced`, so the first message is whatever the condition is true for. The most general, but the usual case (a named source) is wordier.

It can't be a module reference as `Tap`'s is, since that wires the named module to feed Expect, and then `+` lines can't feed it too. I'd add a second kind of name to the SDK, `ModuleName`, that's checked at load but wires nothing, and use that.

By name, the plain case is:

```
+ Listen "https://0.0.0.0:8443/orders/" as Orders
+ Listen "https://0.0.0.0:8443/shipments/"
Expect by msg.Body.OrderId after=Orders within=48h
    Send "https://hooks.example.com/ops" text="Order {msg.Key} hasn't shipped to {fam.Orders.Body.Customer}"
```

A module in between still counts, since the match follows the family:

```
+ Listen "https://0.0.0.0:8443/orders/" as Orders
    Extract "$.order"                       // new messages, descended from Orders' request
+ Listen "https://0.0.0.0:8443/shipments/"
    Extract "$.shipment"
Expect by msg.OrderId after=Orders within=48h
    WriteLine "Order {msg.Key} hasn't shipped"
```

And a mistyped name is caught at load: `after=Order` gives "There's no module called Order. Did you mean Orders?"

But a name can't tell apart messages that come in on the same module, even through named filters:

```
Listen "https://0.0.0.0:8443/events/" as Events
    Where msg.Body.Type == "order" as Orders   // passes on Events' message unchanged
```

`Where` passes on the very message it was given, so that message records `Events` as its maker and never descends from `Orders`, and `after=Orders` would never match. A condition covers that case:

```
Listen "https://0.0.0.0:8443/events/"
    Expect by msg.Body.OrderId after=msg.Body.Type == "order" within=48h
        WriteLine "Order {msg.Key} hasn't shipped"
```

I'd take **a name or a condition**: a bare name is a module, matched through the family and checked at load; anything else is a condition, true for the messages that start the clock. The docs would point out that a filter's name doesn't count, and suggest the condition instead.

**Answer:** Per discussion: a name or a condition

**Q378.** In a follow-up, what does a second message from `after` with the same key do while the first is still waiting?

- **Nothing: the first one's clock keeps running.** A resent order or a reminder doesn't put the alarm off. The `Missing` descends from the first.
- **It starts the clock again** from the second, which then becomes the one `Missing` descends from.

I'd keep the first. "Within 48 hours of the order" means the first order. A follow-up for a key nothing is waiting for is ignored, as a shipment for an order Expect never saw.

**Answer:** Keep the first.

**Q379.** Should `Missing` keep the lineage of the last message seen for its key, and what should it inherit from it?

A `Missing` made with no parents descends from the pipeline's own credential (Q252), and so holds all of the pipeline's permissions. But its `Key` came from the messages, often text from outside, so that would launder `@trust`: a key from an `@trust=none` Listen could choose a file path again. `Batch` and `Zip` make their messages from what they joined, and a gate needs the permission on every line, so they don't have that problem.

- **Descend from the last message seen for its key** (in a follow-up, the message from `after`). `@trust` carries through, `fam.Orders.Body.Customer` works in the message to ops, and `Verify` finds the credential that signed the order. But not its leases (they closed long ago, and a reply on them would fail) or its deadline (a heartbeat with `@expires=1m` would make a `Missing` that's expired before it's sent).
- **Descend from nothing,** and hold the pipeline's permissions. Simpler, but unsafe for the reason above.
- **Descend from nothing, but hold nothing either,** as if `@trust=none`. Safe, but loses `fam` and a signer's credential.

I'd keep the lineage, without leases or deadline. It needs one new thing in the SDK: a way to emit a message made from messages that have already finished, such as `context.EmitLater(message)`, which stamps it with no inherited tracking or expiry. The `Hold` verb in idea 4 needs the same for `Lapsed`. The cost is that Expect holds each key's last message, and with it the message's ancestors, in memory (Q384).

**Answer:** Keep the lineage, without leases or deadline. Can you add something to ToDo.md about its memory burden? It'll come back when we work out how to manage and share pipeline state.

**Q380.** Can a key be expected before it's ever been seen?

A quiet key Expect learns from messages can't be missed until it's been seen once. So a device that is dead when the pipeline starts is never noticed.

- **`keys=` names keys to expect from the start,** as a list (`keys=["bed-1", "bed-2", "greenhouse"]`). Their clocks start when the pipeline does, and a `Missing` for one never seen has no `LastSeen` and descends from the pipeline's own credential, as a source's messages do (the key came from the pipeline, not from outside).
- **Without `by=`, every message has the same key,** and that key is expected from the start. That's the dead man's switch: `Expect every=1h` under a source emits `Missing` if nothing at all came for an hour, whether or not anything ever came.
- **Neither;** keys are only ever learned.

I'd do both. `keys=` only makes sense with `every=`; in a follow-up there's nothing to follow.

**Answer:** Do both.

**Q381.** What happens while a key stays quiet after its `Missing`?

- **One `Missing` per silence,** by default. The key isn't due again until a message for it comes.
- **`again=` repeats it** while the key stays quiet, as `again=1h` for a reminder every hour, each `Missing` with a `Times` count (1, 2, 3, …). `again=` without a value, or `again=true`, repeats at `every=`.
- **Repeat at `every=` always.** A dead sensor would then report itself every 15 minutes for ever.

I'd emit one by default and repeat with `again=`. In a follow-up, `again=` works the same way: "Order 42 still hasn't shipped" every day.

**Answer:** One by default and repeat with `again=`

**Q382.** Should Expect say when a key it reported missing turns up again?

"Back online" is as common a need as "gone quiet", and the only module that knows a key was reported missing is Expect.

- **Emit `Late`** when a message comes for a key Expect has reported missing: a heartbeat that came back, or a shipment after its `Missing`. It carries `Key`, `LastSeen` (before the gap), `MissingSince` (the first `Missing`'s time) and `Times`, and descends from the message that came.
- **`late=true` to turn it on,** off by default, so `WriteLine` under Expect only ever prints what's missing.
- **Nothing;** a pipeline that wants it compares with a `Where` later on.

I'd emit `Late` always. A pipeline that only wants `Missing` writes `Where msg is Missing`, and a pipeline that pages someone about an outage nearly always wants to say when it's over.

**Answer:** Emit `Late` always.

**Q383.** How does a key stop being expected?

- **A follow-up stops** when its follow-up comes, or once its `Missing` has gone out, unless `again=` repeats it. Either way it's then forgotten.
- **A quiet key is expected for as long as Expect runs,** unless `forget=` is given: `forget=7d` forgets a key seven days after its last message, after any `Missing` it was due. A key in `keys=` is never forgotten.
- **`until=` stops any key** when a message for it makes a condition true: `until=msg.Status == "decommissioned"` for a device that said goodbye, or `until=msg.Body.Status == "cancelled"` for a cancelled order. That message emits nothing.

I'd do all three. Without `forget=`, a quiet key costs memory for ever, but the limit (Q384) bounds that, and forgetting by default would hide the case people most want to see: a device gone for good.

**Answer:** Do all three.

**Q384.** How many keys can Expect watch?

Each key costs its last message and that message's ancestors, which for an HTTP request is its body.

- **`limit=`, 10,000 by default.** Past it, a message with a new key becomes an error made from it, "Expect is already watching 10,000 keys, its limit", and its key isn't watched. Keys already watched keep their alarms.
- **The pipeline's buffer size,** as Zip uses. That's 1,024 by default, which is small for open orders, and Expect's keys aren't in the buffer.
- **Past the limit, forget the key seen longest ago,** as Zip gives up on the message that's waited longest. But that key is the one most likely to be missing, so its alarm would be lost without a word.

I'd use `limit=`, 10,000 by default, and refuse new keys past it, as an error.

**Answer:** Use `limit=` with a 10,000 default, part of the defaults that can be changed at the start of a pipeline.

**Q385.** What does Expect do when the pipeline finishes?

When a pipeline's sources finish, the runtime asks each module that keeps messages to flush, and Zip turns everything still waiting into errors.

- **Nothing.** Nothing went missing: the pipeline stopped. Expect emits no `Missing` and doesn't hold the pipeline open waiting for a time to come, so `Read "orders.json"` then `Expect …` ends when the file is read.
- **Emit `Missing` for every key still waiting,** as Zip does. That says "didn't happen" about things that had no chance to.

I'd do nothing.

**Answer:** Do nothing.

**Q386.** What happens to the keys Expect is watching when the pipeline is edited while it runs?

The runtime already keeps a module's instance across an edit that doesn't change it, and lets a module that implements `IReconfigurable` take new parameters without being made afresh.

- **Changes to `every=`, `within=`, `again=`, `forget=`, `limit=`, `until=` or `keys=` keep the keys,** and each one's due time is worked out again from when it was last seen. A key added to `keys=` starts its clock then; one taken out of `keys=` is learned like any other.
- **A change to `by=` or `after=` starts afresh,** since the keys mean something else.
- **Any change starts afresh.** Simpler, but lengthening `every=` from 15 to 20 minutes shouldn't forget every device.

I'd keep the keys where it makes sense, as above.

**Answer:** Keep where it makes sense.

**Q387.** Should Expect save what it's watching, so a restart of the pipeline or the daemon doesn't forget it?

Saving keys and their times is easy (Learn already saves its trees in the pipeline's folder). Saving the messages they came from isn't, and without them a restored key's `Missing` would have no lineage, which is the problem in Q379.

- **Don't save anything for now.** After a restart, learned keys are learned again as messages come, and `keys=` and the key-less form (Q380) cover the things that must never be missed, since their clocks start with the pipeline.
- **Save keys and `LastSeen`,** and make a restored key's `Missing` hold nothing of the pipeline's, as if `@trust=none`, with a note that its lineage was lost in a restart. That catches a device that died while the daemon was down, at the cost of a second kind of `Missing` that behaves differently.
- **Save the messages too.** Messages aren't serialisable as a rule (leases, credentials, plugin types), so this isn't practical.

I'd not save anything now, and come back to the second option if restarts lose alarms in practice. The doc will say so.

**Answer:** Don't save anything at the moment. Saving pipeline state is something we'll come back to in the future.

**Q388.** How should tests control time?

Zip's tests use short real times (`within=300ms`) with generous margins, and a busy machine still makes them slow and, now and then, flaky. Expect's would be worse: every test is about time passing.

- **A `TimeProvider` for the pipeline.** `PipelineOptions` gets a `Time` (default `TimeProvider.System`), `ModuleContext` passes it on as `context.Time`, and `FlushAfter`'s timer uses it. Expect (and Zip and Batch, while I'm there) read the time from it rather than from `Stopwatch`. Tests use `FakeTimeProvider` from `Microsoft.Extensions.TimeProvider.Testing` (in the test project only), send messages in by hand, and move the clock on. They'd run in milliseconds and never be flaky.
- **Short real times,** as Zip's tests use. Nothing new, but slow and occasionally flaky, and `every=15m` can't be tested as written.

I'd add the `TimeProvider`. It also lets a plugin's verbs be tested the same way. `Interval` would use it too, so a test can run `Interval 1m` under fake time.

**Answer:** Add `TimeProvider`.

**Q389.** What do `Missing` and `Late` carry?

- **`Missing`:** `Key` (text), `LastSeen` (when Expect last saw a message for it, or null for a key from `keys=` never seen), `Due` (when it was due), `Times` (1 for the first, more with `again=`).
- **`Late`:** `Key`, `LastSeen` (the last message before the gap), `MissingSince` (when the first `Missing` went out), `Times` (how many `Missing`s were sent).
- **Times are in UTC,** as `Created` is, so `{msg.LastSeen:HH:mm}` shows UTC. Or **in local time with an offset** (`DateTimeOffset`), so templates show what a person expects, and compare correctly.

I'd give them those fields, with times as `DateTimeOffset` in the machine's local time. Every message's `Created` would then be the odd one out, but that's for the runtime; these are for people to read. The message `Missing` was made from is `msg.Parent`, and `fam.Orders` finds the order.

**Answer:** I'd provide the fields, but I prefer conversions to localtime to happen in templates and UIs, with everything UTC internally.

**Q390.** What about a message whose key is null or can't be worked out?

- **`by=` that fails** (an expression error, as for a field the message doesn't have) becomes an error made from the message, as at Zip.
- **`by=` that gives null or empty text** is ignored: the message isn't expected or a follow-up. A heartbeat with no device name has nothing to say.

I'd do both, as above. (Without `by=`, every message has the one key, Q380.)

**Answer:** Do both.

## Order of work (done)

1. `TimeProvider` in the runtime, if Q388 agrees, and Zip and Batch on it, with their tests as they are.
2. `EmitLater` in the SDK (Q379), and `ModuleName` with a name-or-condition parameter (Q377), with tests.
3. `DueQueue<T>`, shared with Zip.
4. `Expect`, `Missing` and `Late`, with tests for each question's answer.
5. `docs/verbs.md`, `docs/troubleshooting.md` for the new load errors, the summary counts, and this file's "What was built".

## What was built

Built 3 December 2026, to the answers above. Nothing is committed yet.

- **`Expect`** (`src/Meep2.Modules/Expect.cs`), with **`Missing`** and **`Late`** (`Messages/Expected.cs`), in both forms, with every parameter the questions settled: `by`, `every`, `after`, `within`, `keys`, `again`, `forget`, `until` and `limit`.
- **`after=` takes a name or a condition** (Q377) through a new SDK type, `ModuleOrCondition`. A bare name that isn't `msg`, `fam` or a constant is a module's, checked as the pipeline loads against the same names `fam.` finds ("There's no module called Clok for after. Did you mean 'Clock'?"); anything else is a condition. It matches a message the module emitted, or one descended from one it did. It wires nothing, so `+` lines still feed Expect.
- **`context.EmitLater`** (Q379) emits a message made from messages that have finished: it descends from them, but the runtime's stamper takes neither their tracking (leases, outcomes) nor their deadlines. `Hold` (idea 4) can use it for `Lapsed`. The stamper's six arguments became a `Stamping` record, with what to inherit.
- **`PipelineOptions.Time`** (Q388), a `TimeProvider`, passed on as `context.Time`. `FlushAfter`'s timer, Interval's ticks, a source's restart delay, Zip and Expect follow it. The tests use a small `FakeTime` of their own (`tests/Meep2.Tests/Support/FakeTime.cs`) rather than the `Microsoft.Extensions.TimeProvider.Testing` package, so nothing new is downloaded or listed in the third-party notices.
- **`DueQueue<T>`** (`src/Meep2.Modules/DueQueue.cs`) holds what Zip and Expect have due, soonest first, with one flush asked for at a time. Zip's own copy of that code is gone; its tests pass as they were.
- **`key-limit` under `defaults`** (Q384), 10,000 unless it's set, as `PipelineOptions.KeyLimit` and `context.KeyLimit`, for any module that remembers something for each key. Expect's `limit=` overrides it.
- **Tests:** `tests/Meep2.Tests/ExpectTests.cs`, 22 of them, run under the fake clock in milliseconds: each form, `Late`, `again`, `keys`, the key-less form, `until`, `forget`, the limit, keys that are null, errors passing through, the `Missing`'s lineage and deadline, finishing, a live change, Interval on the pipeline's clock, and the load errors.
- **Docs:** [Expect](../../verbs.md#expect) in `verbs.md` (23 verbs, 37 inflections), an Expect section in `troubleshooting.md`, and two entries in `ToDo.md` under "Pipeline state": Expect's memory and saving it, as asked in Q379, and message deadlines that still follow the system's clock.

Where it differs from the questions, or adds to them:

1. **`by` is written without `=`,** as `Zip by msg.OrderId` and `Distribute 4 by msg.CustomerId` are: Meeplang says "Write by without =" otherwise. The examples above are corrected.
2. **Two small SDK additions the questions didn't foresee.** `AInflection.StartAsync`, which the runtime calls once for each instance as it starts (when the pipeline starts, or an instance replaces another), so the clocks for `keys=` and the key-less form start with the pipeline even before a message comes (Q380). And `ICheckedParameters`, for a parameters record whose parameters must make sense together: the loader asks it once they're all set. `IChosenByParameters`, which Batch uses, only checks at load when no parameter reads the message, so it couldn't report `Expect by msg.Topic` without `every=` until a message came.
3. **A follow-up that went missing is remembered,** so its late follow-up gives a `Late` (Q382), rather than being forgotten as soon as its `Missing` goes out (Q383). It's forgotten when its follow-up comes, when `until=` says so, or after `forget=`, which works in both forms; `again=` still repeats it. The limit bounds it either way.
4. **`MissingSince` is when the key was first due,** not when the `Missing` went out, and `again=` counts from each due time. They're the same but for how soon the runtime gets to the flush, and the due time doesn't depend on that.
5. **`keys=` is text, separated by commas,** as `origins=` is, since Meeplang has no lists: `keys="bed-1, bed-2"`.
6. **`again=` takes a duration only.** `again=true` (repeat at `every=`) isn't built: Meeplang parameters have one type each, and `again=15m` says the same.
7. **Errors pass through** Expect without counting as a key's message. With `by=`, an error doesn't fit it, so it goes past Expect as it would past any module whose expression doesn't fit; without `by=`, Expect passes it on itself.
8. **Times are UTC** (Q389), as `Created` is; templates and clients turn them into local time.
