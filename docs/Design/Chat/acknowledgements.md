# Acknowledgements and confirms: `Ack`, `Reject` and `Confirm`

Written 17 December 2026, on the branch `ack-confirm` from `main` at ff848c4. Questions are numbered from Q684. Built for the MeepQ plugin, whose `Listen.RabbitMQ` and `Send.RabbitMQ` follow RabbitMQ's "Consumer Acknowledgements and Publisher Confirms", but nothing here knows about RabbitMQ: Kafka offsets, SQS receipts, MQTT's PUBACK and Meep's own `Send "meep://…"` can use the same two verbs. Each question says what was built, so an answer that differs is a change to make.

## The problem

A message taken from a queue has to be acknowledged, or the broker delivers it again; a message published to one isn't safe until the broker confirms it. Where in a pipeline a message counts as dealt with is the pipeline author's call, so both need to be verbs the author places, not something a plugin does on its own.

Two things in Meep got in the way of making them inflections each plugin adds:

- **Choosing the inflection.** A verb's inflections are chosen by message type, then in the order they were registered (`InflectionOrder`, Q20). By the time a message reaches `Ack` it has usually been reshaped, by `Extract` say, so it's no longer the plugin's delivery type; only its lease says where it came from. A core `Ack` taking any `Message` would be registered first and win every time, so a pipeline's `Ack` would do nothing and every message would be redelivered forever.
- **Send goes on before it sends.** Every `Send` is a passthrough (Q157): the message goes downstream as it's put in the Send's buffer. A module under a Send gets the message before it's been sent, let alone confirmed.

## What was built

```
#plugin nuget:MeepQ.RabbitMQ 0.1.0

Listen "amqp://localhost" queue="orders" secret="rabbit" as Orders
    Extract "$.items[*]"
        Send "amqp://localhost" exchange="shipping" routing-key="{msg.region}"
            Confirm within=5s
                Batch by fam.Orders
                    Ack
```

- **`IAckLease`** (SDK, `Meep2.SDK.Messages`): a lease a source emits its messages with when they want acknowledging. `AckAsync` and `RejectAsync(requeue, reason)`, each returning whether it settled the message, so the first wins.
- **`Ack`** (core): finds `IAckLease`s on the message (on it or anything it was made from, since leases are inherited) and acknowledges them, or rejects an error. It passes the message on. A plugin adds no inflection; its lease is enough, as `IReplyLease` is for `Send` (Q633).
- **`Reject`** (core): rejects a message the pipeline decides against without anything having failed, optionally requeued after `delay=` (Q691).
- **`SendReceipt`** (SDK, `Meep2.SDK.Modules`): whether a passthrough module has done its work for one message. The loader marks the passthrough modules above any verb with `[WaitsForSends]` (`NodeOptions.Receipted`, `Loading/Confirmations.cs`). The runtime gives each message a receipt as it's put in a marked module's buffer, before it goes on, in `Pipeline.DeliverTo`; messages made from it inherit their parents' receipts when they're stamped (`Stamper`), in an internal field on `Message`. `InflectionNode` settles the receipt when the module has handled the message (failed if it threw or emitted an error), or when the message is dropped, expires or is abandoned instead.
- **`ModuleContext.DeferReceipt()`**: a passthrough that learns later whether it worked, as a publisher learns from a broker's confirms, takes the receipt while handling and settles it itself. Null when no Confirm waits, so the module needn't keep track.
- **`ModuleContext.ReceiptsFor(message)`**: the receipts on a message from modules above the asking module; ones from modules in other branches, which the same message also reached, are left out (`InflectionNode.Reaches`).
- **`Confirm`** (core, `[WaitsForSends]`): keeps each message until its receipts are settled, then passes it on, or emits an error made from it naming the Send and why. `within=` (30 s) bounds the wait.

## Questions

**Q684. Ack as inflections each plugin adds, or one core verb and a lease interface?** Built as one core verb, `Ack`, and an SDK interface, `IAckLease`, that a plugin's lease implements, as `IReplyLease` lets `Send` reply through a plugin's protocol. Inflections can't be chosen reliably (above), and every queue's acknowledgement is the same act: settle this delivery, positively or not. A queue that needs something more, such as Kafka committing an offset per partition, does it inside its lease. *Recommendation: the lease.*

**Answer:** The lease (agreed in chat before building).

**Q685. How does Confirm know a message was sent?** Built with receipts: the runtime gives a message a `SendReceipt` as it passes each passthrough module above a Confirm, and settles it when the module has handled the message, unless the module took it (`DeferReceipt`) to settle once the broker answers. Confirm waits for the receipts on the message from modules above it. The alternatives were a `Send` parameter that makes it wait (no longer a passthrough, against Q157, and every Send's inflections must agree on that), or Send emitting a `Confirmed` message (two messages for one, and the original has already gone on). *Recommendation: receipts.*

**Answer:** Receipts.

**Q686. Which modules does Confirm wait for?** Every passthrough module above it that the message, or what it was made from, went through: Send, but also Save, WriteLine and Record, so `Save … / Confirm / Ack` acknowledges only what was written. Not modules in sibling branches the same message reached, nor modules below another Confirm further up (their receipts are settled by then anyway). The loader warns of a Confirm with no passthrough above it. *Recommendation: as built.*

**Answer:** As built.

**Q687. What does Ack do with a message that has nothing to acknowledge?** An error says so, since a pipeline that expects to acknowledge and doesn't would have its messages redelivered without anyone noticing. An error with no lease is passed on as it is, as it isn't a delivery. *Recommendation: as built.*

**Answer:** As built.

**Q688. When does Ack reject, and does it requeue?** It rejects an error, or a `Batched` holding one (what `Batch by fam.X` makes when a piece failed), unless `reject=` says otherwise for each message. A rejected message isn't requeued unless `requeue=` says so: one that failed once usually fails again, and a dead-letter queue is where to look at it, while a requeue loops. An error Ack rejects is still logged, but doesn't count towards stopping the pipeline (`Answered`, as Send's are, Q100), so bad messages can't stop a consumer. *Recommendation: as built.*

**Answer:** As built.

**Q689. An error from the Send itself, and errors in general, at Confirm?** A Send that fails emits an error made from the message, which reaches Confirm too; Confirm also makes an error of the message whose receipt failed. Passing both on would report one failure twice, and an `Ack` below would settle the delivery on whichever came first. Confirm drops an error emitted by a module whose receipt it waits for, since its own error says the same and carries the message; any other error is passed on at once. *Recommendation: as built.*

**Answer:** As built.

**Q690. What happens at the end, and in what order do messages go on?** When the pipeline has nothing else to do (a `meep run` of a finite pipeline), Confirm waits for receipts still unsettled, each up to its `within=`, since the broker's confirms come from outside and nothing in the pipeline would wake it. When the pipeline is asked to stop, it doesn't wait: what's unconfirmed becomes "The pipeline stopped before … confirmed it was sent", and an Ack below rejects it, or the broker redelivers it when the connection closes. Messages go on as they're confirmed, not in the order they came, so one slow confirm doesn't hold up the rest. *Recommendation: as built; an `ordered=true` could come if a recipe needs it.*

**Answer:** As built.

**Q691. A verb to reject a message that isn't an error?** Added after Q684–Q690 were answered, for a message the pipeline decides against, or can't deal with yet, without anything having failed. `Ack reject=… requeue=…` could already do it, but a pipeline decides by branching, and an expression buried in `Ack` that can't be checked when the pipeline loads makes messages skip it silently. Built as `Reject` (`Reject.cs`), which settles leases through the same code as `Ack` (`Verdict.cs`) and passes the message on; the rejection isn't an error. Its parameters:

- `requeue=`, false unless given, as on `Ack`: a plain `Reject` gives the message up to the dead-letter queue, for "valid, but we won't take it".
- `delay=`, none unless given: holds the message that long before rejecting it. A requeued message comes back near the head of the queue, so without it a "not now" rejection loops at once, and on a quorum queue each requeue counts towards its delivery limit (20 by default), so the message's tries are used up in moments. While held, it takes up a prefetch slot, which slows the consumer as well. When the pipeline finishes or stops, held messages are rejected at once, since nothing is left to redeliver them to.
- `reason=`: for a queue that records why; an error's own text unless given.

`Ack` keeps `reject=` for overriding its default for errors, as `reject=false` to acknowledge failures anyway. Every branch gets every message and the first settlement wins, so a `Reject` needs a `Where` above it that keeps its messages from the branch that acknowledges; the loader can't easily tell, so the docs show the pattern. *Recommendation: as built.*

**Answer:** Agreed in chat before building, with `requeue=false` by default.

## Left for later

- `Send "meep://…"` already holds each message until the other daemon acknowledges it. It could defer its receipt until then, so `Confirm` under it means "the other daemon has it".
- `Send.HTTP` could fail its receipt for a status of 400 or more; today it's confirmed once a response comes, whatever its status.
- `Save` confirms once it has written; a `fsync` option could defer it until the file is on disk.
