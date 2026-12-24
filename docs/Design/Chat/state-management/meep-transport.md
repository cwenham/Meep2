# meep:// between daemons

Written 5 December 2026, on the branch `claude/meep-transport-963feb` from `main` at dbc823a. Idea 9 in [ideas.md](ideas.md), and step 2 of the order of work in [state.md](state.md). Questions are numbered from Q449. I've built to my own recommendations where a different answer would be cheap to change later; "After the design" at the end says what's built and what waits. Please answer inline.

## Why now

`Record` and `Replay` gave Meep a codec that writes messages down with their families and reads them back. `meep://` sends the same thing over a connection, so one daemon's pipeline can hand messages to another's. It's also the link the later steps ride on:

| | Record and Replay | `meep://` | State (step 3) | Raft (step 4) |
|---|---|---|---|---|
| Carries | messages and families | the same | entries, some holding messages | log entries, votes, heartbeats |
| Over | a file | a connection | a file and a connection | a connection |
| Trust | a signed recording (Q436) | each side's credential | the sender's credential (Q416) | each side's credential |
| Order and gaps | file order | sequence numbers, acknowledged | sequence numbers, snapshot on a gap | the log's own index |

So the connection is built to carry more than pipeline messages: requests that wait for answers, the daemon's own inboxes, and flow control that keeps a big transfer from holding up a heartbeat. Not all of that is built now, but nothing here should rule it out.

## What it looks like

Idea 9's camera, written out. cranberry, the Pi Zero, takes the pictures; blackberry, the Pi 5, looks at them and sends back what it finds.

```
// On cranberry:
Interval 5s
    Fetch "camera://0" width=640 height=480
        Send "meep://blackberry.local/Frames"
Listen "meep:///Trains"
    Send "meshtastic:///dev/ttyUSB0" text="Train at platform {msg.Platform}"

// On blackberry:
Listen "meep:///Frames"
    Analyse "~/models/trains.onnx"
        Where msg.Found("train", within="platform")
            Send "meep://cranberry.local/Trains"
```

- **`meep://host/Inbox`** names a daemon and one of its inboxes. An inbox is a name a `Listen` takes on its daemon, unique there. It isn't the pipeline's name or the module's, so a pipeline can be renamed or rewritten without its senders changing.
- **`Listen "meep:///Frames"`**, with no host or port, takes the inbox on its daemon's own `listen` address (the one the API uses for other machines, 7380 in the examples in [clients.md](../../clients.md)). `Listen "meep://:7390/Frames"` listens on a port of its own instead, which `meep run` needs, since it has no daemon. A host, as in idea 9's `Listen "meep://blackberry.local/Frames"`, is allowed if it's one of this machine's names, as a note to the reader (Q449).
- **`Send "meep://blackberry.local/Frames"`** reaches the daemon's `listen` port unless the address gives one.
- **What arrives is the message that was sent:** an `Image` on cranberry is an `Image` on blackberry, so `msg.Width` works on both. It's stamped as the `Listen`'s, and descends from what it descended from on cranberry, as far as the family travelled (Q455), so `fam.Fetch.Width` works too when blackberry's pipeline reads it.
- **`Send` passes each message on at once,** as Send.WebSocket does. It doesn't wait for the other daemon.

Sending one way only is the common case. Answers come back on a `Send` of their own, as in the example, so where each piece of work happens is plain in the Meeplang. A `Fetch "meep://…"` that waits for the other pipeline's answer, as `Fetch` waits for an HTTP reply, can come later (Q464).

## The wire

### A connection

A WebSocket over TLS, to `/meep/<Inbox>` on the receiver's port. That's what the daemon's API already speaks, so Kestrel, keep-alive pings, the challenge, TLS and client certificates come with it, and one port serves the API and every inbox (Q450).

Opening one, in text messages:

```
receiver: MEEP-CHALLENGE 1 <nonce R>
sender:   MEEP-PROOF 1 meep://blackberry.local:7380/Frames <credential> <signature over R, the address and the certificate's hash>
sender:   MEEP-HELLO 1 {"nonce": "<nonce S>", "session": "<id>", "clock": <ms>, "origin": "<daemon>/<pipeline>/<key>", …}
receiver: MEEP-PROOF 1 meep://blackberry.local:7380/Frames <its credential> <signature over S, the same address and hash>
receiver: MEEP-WELCOME 1 {"through": <last sequence it has>, "window": 256, "fam": ["Fetch"], "clock": <ms>, …}
```

The hello's `origin` is the Send its messages come from, for the Listen to count them by, given only to hosts HTTP would tell ([flows.md](../flows.md), Q813).

The first two lines are [the connection challenge](../../clients.md#the-connection-challenge) as it is. The other two do the same the other way, so each side proves who it is to the other. After the welcome, everything is binary.

### Frames

Each binary WebSocket message is the next piece of one Zstandard stream that lasts as long as the connection, flushed after each frame (Q413). The stream's window remembers what came before, so a message much like the last costs a few bytes: in a test, 79-byte messages after the first took 12 or 13. The decompressed stream is a run of frames, each its length and then a CBOR array:

| Frame | From | Holds |
|---|---|---|
| Messages | sender | the channel, the first sequence number, the sender's clock now, and a segment: the codec's table and entries for one or more messages |
| Ack | receiver | the channel, the highest sequence it has taken, and how many more it will take (its window) |
| Ping, Pong | either | the four times that give the clock offset and the round trip (state.md, "Clocks") |
| Close | either | why |

- **A segment per frame.** A frame of messages is one `SegmentWriter` segment, as a recording's is: its own table of types, modules and field names, then its entries. The table repeats in every frame, but Zstandard's window makes a repeat almost free, and it means each frame can be read alone, with no state carried between frames but the compression's. Send puts every message waiting at that moment into one frame, up to 64 messages or 1 MB, so a busy Send pays for a table once in many messages.
- **Ancestors are written again in each frame** in which a message needs them. Writing each one once per connection and referring to it after that (state.md's plan) would save encoding time, but needs both ends to agree on what the receiver still holds. Zstandard already removes most of the bytes. It's in "Later", with a measure to decide by.
- **Channels.** Every frame names a channel. Today each connection has one, channel 0. They're there so that one connection between two daemons can later carry many Sends, Raft's traffic and state transfers, each with its own window (Q461).
- **Limits.** The receiver holds each frame to 16 MB decompressed, unless the inbox's `max-size=` says more, and every segment to the codec's limits (nesting, items, entries). A frame past them closes the connection with the reason. Unknown frame kinds close it too, so a newer sender learns at once that this receiver is older; the hello says each side's version, so a newer one can avoid them.

### What of a family travels

Q415 and Q428 set the rule: the message's own content, stubs for its ancestors, and content for the ancestors the pipeline reads with `fam.X`. On a connection the pipeline that reads them is the *receiver's*, which the sender can't see. So the receiver's welcome lists the names its pipeline reads (`"fam": ["Fetch"]`), as the loader already works them out for `Record`, and the sender keeps content for those (Q455). Credentials, verifications, grants, certificates and proofs always go whole, as in recordings, since a stub can't be checked again.

In the camera example, the `Image` goes to blackberry whole, since it's the message. The answer that goes back descends from it, but blackberry's pipeline doesn't name it in a `fam`, and cranberry's doesn't either, so it travels as a stub: a few hundred bytes go back for 100 KB sent.

### Types

The codec makes each message into its recorded type when that type is loaded here, by reflection, as `Replay` does (Q429), and into a dynamic `RecordedMessage` when it isn't, so `msg.Platform` still works on a plugin's message where the plugin isn't installed. A type holding something live (a pipeline, a lease, a stream) is a stub, as in a recording. That lets a peer choose which loaded message type is made, which state.md wanted to avoid for state; for messages it's what makes them useful at the other end (Q463).

## Who's on the other end

### Each side proves who it is

- **The sender** answers the receiver's challenge with its credential, exactly as a Send answers a Listen's today. The receiver checks it against *its own* trust store, revocations included, as its API checks a client's.
- **The receiver** answers the sender's nonce with its credential, over the same address and the same certificate's hash. The sender checks it against *its own* trust store.
- **TLS keeps it private, and the credentials say who's who** (Q451). The receiver's certificate doesn't need to chain to anything: both signatures cover its hash as the sender saw it, so a machine in the middle showing its own certificate makes the receiver's signature fail. So a daemon makes a self-signed certificate for itself when it isn't given one, and nobody manages X.509 for `meep://`.

### Whose credential

Each daemon has a peer identity: a key and a credential in its trust store, `~/.meep/trust/peer.key` and `peer.credential`, made by `meep trust peer` and issued by its own authority, holding the `meep.peer.*` permissions below (Q452). Another daemon accepts it once it trusts that authority (`meep trust add-authority cranberry <key>`), and can narrow what it accepts with the store's definitions, as for any credential. `credential=` and `identity=` on `Send` or `Listen` use another, as on Send.WebSocket today.

Setting two daemons up to trust each other is several steps on each machine. As your note on Synesthesia's connection screen says, people give up on that. So `meep peer add blackberry.local` should do it over SSH, showing each step, with the manual steps beside it (Q467). Not built yet.

### Permissions

| Permission | Who must hold it | Checked by | Scope |
|---|---|---|---|
| `meep.network.send` | the sending pipeline's message | the sender, as for every Send | host and port |
| `meep.network.listen` | the receiving pipeline (own port only) | the receiver, as for every Listen | host and port |
| `meep.peer.send` | the sender's credential | the receiver, before anything else is read | the inbox, as in `meep.peer.send:Frames` |
| `meep.peer.receive` | the receiver's credential | the sender, before anything is sent | the host name in the address |
| `meep.peer.vouch` | the sender's credential | the receiver | none |

`meep.peer.send` and `.receive` are checked as the connection opens, so a stranger can't make a daemon read a single frame, and a daemon never hands its messages to an impostor (Q453). The pipelines' own permissions are checked as they are today.

### What the receiver believes

Your answer to Q416, applied to a connection (Q454):

- **Every message from a `meep://` Listen is outside input.** The Listen is `[Untrusted]`, as every Listen is, so under `@trust` its messages can't choose files or addresses unless the Listen's `@trust` lists them.
- **Each message also descends from this daemon's proof of the connection:** the sender's credential, checked here. So `Verify` without `from=` checks it, and a gate behind it sees what the sending *daemon* may do here.
- **Credentials, grants and certificates in the family are checked again here,** against this store and today's revocations, by `Verify` as for any message.
- **A verification made on the other daemon is never believed as it is.** It travels whole, so `Verify` here can check what it verified, but it isn't genuine here, just as in a recording (decision 35 in record-replay.md).
- **A connection proof or TLS certificate in the family** can't be checked again, since only the other daemon issued that challenge or saw that handshake. It's believed only if the sender's credential holds `meep.peer.vouch`, as a recording's is only if it's signed by a trusted authority (Q436). So the reading verified on cranberry, from a sensor that answered cranberry's challenge, stays verified on blackberry only if blackberry trusts cranberry to vouch.

## Delivery

### Acknowledgement and guarantees

Each message gets a sequence number on its channel. The receiver takes them in order, and acknowledges the highest it has taken. The sender keeps every message it hasn't had acknowledged, and after a reconnect sends them again from the lowest. The receiver remembers, for each sending session, the highest it has taken, and drops any it has taken before (Q456).

- **While both daemons keep running,** each message reaches the Listen once, in order, whatever the network does.
- **If the sending daemon stops,** what it hadn't had acknowledged is lost, since it's only in memory. The state store (step 3) gives a queue on disk, and `Send` can use it then.
- **If the receiving daemon stops,** what it had acknowledged but not yet handled is lost, as for any message in a pipeline that stops.

"Taken" means the Listen has emitted it into its pipeline, not that the pipeline has finished with it (Q457). A message's tracking (`EmitTracked`) could wait for that, at the cost of a window held open longer; it can be `ack=handled` later.

### Backpressure

- **The receiver's window** says how many more messages it will take: 256 unless the Listen says otherwise. It acknowledges a message only once there's room for it in the modules below the Listen (`WaitForRoomAsync`, which Replay uses), so a slow pipeline on blackberry slows cranberry's Send, rather than blackberry's buffers dropping messages.
- **The sender's window** is the same 256 messages. When it's full, `Send` waits. Its own input then fills, and Meep's usual rule applies there: the oldest message is dropped, and counted (Q458).

So a slow receiver costs the sender's buffer, not the network's or the receiver's. One gap remains: below the modules right under the Listen, buffers still drop their oldest. That's Q447 again.

### While the other daemon is down

`Send` keeps up to its window of messages, and tries to connect again after 1 second, then 2, 4, up to 30, for as long as the pipeline runs. A message that expires while it waits is dropped, and counted as expired, not as an error (Q459). Messages keep their order: the window goes first, then what came after (Q460).

`connections=true` on Send emits `MeepConnected` and `MeepDisconnected` messages, as the WebSocket Send does, so a pipeline can watch a peer come and go, or an `Expect` can.

### Time across machines

The Pis' clocks can be wrong for a while after they start (state.md, Q419). So nothing on the wire depends on two clocks agreeing (Q462):

- **A deadline travels as the time it has left,** worked out on the sender's clock just before the frame is written, and set on arrival against the receiver's clock. A message waiting in the window has its time left worked out again each time it's sent. The time on the network counts against neither side; on a home network that's a few milliseconds.
- **`Created` keeps the sender's time,** as information, and the ID made from it. Nothing should order messages from two daemons by `Created` alone.
- **Each side's hello and welcome carry its clock,** so the receiver can note the offset. A daemon more than a second off says so, once, in its log. Pings and pongs measure it better, and Raft will want that.

## What Raft and the state store will need

Not built now, but the format leaves room:

- **Requests and answers.** Raft's `AppendEntries` and `RequestVote` are calls with replies. A messages frame has room for a reply-to sequence number, so an answer can name the message it answers. `Fetch "meep://…"` would use the same (Q464).
- **The daemon's own inboxes.** `meep://host/@raft` and `@state` would be the daemon's, not a pipeline's, each with its own permission. Names starting with `@` are kept for them now (Q465).
- **Many channels on one connection,** each with its own window, so a snapshot moving to a new member doesn't hold up heartbeats, and two daemons need one TLS handshake, not one per Send (Q461). That matters on a Pi Zero.
- **Big transfers in pieces.** A snapshot can be larger than a frame may be. A message split across frames, put together by the receiver, fits the same channel and window.
- **Clock offsets** from pings and pongs, for the notice and for the median clock in state.md's "Clocks".
- **Terms and epochs.** A frame of state carries the leader's term, and a frame from an older term is refused. That belongs in the state frame, not the connection's, so nothing is needed here.
- **A queue on disk** for Send, from the store's log.
- **Raft's messages are Meep messages,** signed by each daemon's credential through the connection's proofs, as state.md said.

## Questions

**Q449.** Where does an inbox listen, and how is it named?

- **On the daemon's own `listen` address by default,** at `meep:///Frames`, or on a port of its own when the address gives one, `meep://:7390/Frames`. Senders write `meep://host[:port]/Inbox`, the inbox being unique on its daemon and not tied to the pipeline's name.
- **Always on a port of its own,** like every other Listen.
- **Named by pipeline and module,** as in `meep://blackberry.local/Cameras/Frames`.

The first. One port and certificate serves the API and every inbox, which is one hole in a firewall, and renaming a pipeline doesn't break the daemons that send to it. A port of its own is still there for `meep run`.

**Answer:** The first, on the daemon's own `listen` address by default.

**Q450.** What carries it?

- **A WebSocket over TLS,** as the daemon's API is: Kestrel, pings, the challenge and client certificates all come with it.
- **TCP and TLS with framing of our own:** a few bytes less on each frame, and all the rest to write.
- **QUIC** (`System.Net.Quic`): streams of its own, so channels for free, but it needs `libmsquic` installed on Linux, and UDP through firewalls.

The WebSocket. QUIC is worth another look when Raft needs channels, if `libmsquic` is easy to have on the Pis by then.

**Answer:** Websocket over TLS.

**Q451.** TLS and certificates?

- **Always TLS; the certificate needn't chain to anything,** since both sides sign its hash with their credentials. A daemon makes a self-signed certificate for itself if it isn't given one.
- **Always TLS, with certificates that chain to a root in the trust store,** as clients' do.
- **TLS optional,** with plain WebSockets allowed, at least on this machine.

The first. Credentials already say who each daemon is; asking for X.509 too would be a second set of keys to manage for nothing.

**Answer:** The first, always TLS.

**Q452.** Which credential does each side present?

- **The daemon's peer identity,** a key and credential in `~/.meep/trust/`, issued by its own authority with the `meep.peer.*` permissions; `credential=` and `identity=` choose another.
- **Always `credential=` and `identity=`,** written on every Send and Listen.

The first. Two daemons that talk are mostly one machine talking to another, so one identity per daemon is what people expect; the parameters stay for a pipeline that should speak for someone else.

**Answer:** The first: the daemon's peer identity.

**Q453.** Which permissions?

- **`meep.peer.send`,** scoped by inbox, held by the sender's credential and checked by the receiver; **`meep.peer.receive`,** scoped by host name, held by the receiver's and checked by the sender; and the pipelines' own `meep.network.send` and `.listen`, as now.
- **The daemon's own `meep.daemon.inject`** for sending, since that's what sending into a pipeline is.
- **No new permission:** any credential the store trusts may send and receive.

The first. `inject` lets a client into any pipeline, where an inbox is one a pipeline chose to open; and checking the receiver too means a daemon whose name was taken over can't collect what was meant for the real one.

**Answer:** The first: `meep.peer.send`, scoped by inbox.

**Q454.** What does the receiver believe of a message's family?

- **As Q416 decided:** credentials, grants and certificates checked again here; another daemon's verifications never believed as they are; its connection proofs and TLS certificates believed only if its credential holds `meep.peer.vouch`. Every message also descends from this daemon's own proof of the connection.
- **Proofs always believed** from a daemon this one trusts at all.
- **Proofs never believed.**

The first. It's your answer to Q416 and to Q436 again. I'd use `meep.peer.vouch` for the state store too, rather than a `meep.state.vouch` of its own, since state will travel over `meep://`.

**Answer:** The first, with `meep.peer.vouch`.

**Q455.** Which ancestors travel with their content?

- **Those the receiver's pipeline names in `fam.X`,** which it lists as the connection opens; stubs for the rest, as Q415 decided; `family=full` or `stubs` on Send to choose otherwise.
- **Those the sender's pipeline names.** It can't know what the other daemon reads.
- **Stubs only,** unless `family=full`.

The first. It's Q415's rule, with the names from where they're read.

**Answer:** The first, with `family=full` or `stubs` as options.

**Q456.** What does Meep promise about delivery?

- **Each message once, in order, while both daemons run:** sequence numbers, acknowledgements, sending again after a reconnect, and the receiver dropping what it's seen. What the sending daemon hadn't had acknowledged is lost if it stops, until the store gives it a queue on disk.
- **At most once,** as Send.WebSocket: whatever's in flight when the connection drops is lost.
- **Saved to disk before it's acknowledged,** from the start.

The first, with the disk when the store comes. A dropped Wi-Fi connection is the common failure between Pis, and it covers that.

**Answer:** The first, but without promising they'll be in order. Each message must be sent at least once while both daemons run, and in order by default. It should also be idempotent so sending the same message again--per the message ID--will be received and acknowledged but not passed down the pipeline.

**Q457.** When does the receiver acknowledge a message?

- **Once its Listen has emitted it** into a pipeline that had room for it.
- **Once the pipeline has finished with it,** through its tracking.
- **The first by default, the second with `ack=handled`.**

The third, building the first now. Waiting for the pipeline holds the window open for as long as the slowest message takes.

**Answer:** The first. Sending a `Handled` message with the outcome would be asynchronous, and the `Handled` message would be saved in the central store of states so it can be resent in the case of duplicate messages by making it the parent of a `DuplicateMessage`, informing the sender of both the fact of a duplicate and what the original outcome had been.

Support for distributed ACID and BASE transactions is on my roadmap for Meep, so I want the flexibility to do this and some of the parts already in place.

**Q458.** What happens when the receiver can't keep up?

- **The sender waits, and Meep's usual rule applies to its input:** the receiver takes only what its pipeline has room for; the sender holds at most 256 messages and 4 MB it hasn't had acknowledged; when that's full, Send waits, its own input fills, and the oldest is dropped and counted there.
- **The sender drops new messages** once its window is full.
- **The sender keeps everything,** without a limit.

The first. It puts the loss where the pipeline's author can see it and size it (`window=`, or the module's buffer), on the side that's producing too much.

**Answer:** The first: the sender waits.

**Q459.** What does Send do while the other daemon is down?

- **Keeps its window, tries again after 1, 2, 4… up to 30 seconds, for as long as the pipeline runs,** dropping and counting messages that expire meanwhile.
- **Gives up after `tries=`,** as Send.WebSocket does, with an error for each message.
- **Both:** keep trying, and also emit an error for each message after `timeout=`.

The first. Between daemons a peer being away for a while is normal, and the pipeline can watch for it with `connections=true` and `Expect`.

**Answer:** Full jitter across 30 seconds. Exponential backoff can still result in waves of requests that overwhelm the receiver each time it tries to recover. [See this article](https://dev.to/speed_engineer/exponential-backoff-isnt-enough-the-retry-storm-hiding-in-your-recovery-path-2ll2).

**Q460.** What order do messages arrive in?

- **The order they were sent, from each Send to each inbox,** across reconnects too. Nothing between different Sends or daemons.
- **No promise,** so a connection could later send in parallel.

The first. It costs nothing with one connection per Send, and `Change` will want it.

**Answer:** The first for now, but not promised. We should aim to send them in order, but I won't want to make it contractual. We'll work out how to handle out-of-order messaging when it comes to that.

**Q461.** How many connections?

- **One for each Send and inbox now,** with every frame naming a channel, so one connection between two daemons can carry them all later without changing the format.
- **One between each pair of daemons now,** shared by every Send, each with a channel and window of its own.

The first now, the second when Raft needs it. Sharing means one Send's credential and window decisions affect another's, which is more to get right than this step needs.

**Answer:** The first.

**Q462.** How do deadlines cross between clocks that disagree?

- **As the time left,** worked out on the sender's clock as the frame is written, and set against the receiver's on arrival. `Created` stays the sender's time.
- **As a UTC time,** as recordings keep them.
- **As the time left, less half the round trip.**

The first. It doesn't depend on the clocks agreeing at all, and the round trip on a home network is too small to matter.

**Answer:** The first unless overridden by an option.

**Q463.** Which types may a peer have made here?

- **Any message type loaded here,** by reflection, as `Replay` does (Q429); a dynamic message for one that isn't loaded; a stub for one that holds something live.
- **Only types from Meep itself and the plugins this pipeline loads;** dynamic messages for the rest.
- **Always dynamic messages:** `msg.X` works, but nothing is its own type.

The first. Making a type only runs its constructor and setters with values the codec has already checked, and `Replay` already does the same for files that came from anywhere. Typed messages are what let `Analyse` or `Send.Meshtastic` take them as they are.

**Answer:** The first. If it has to be converted to a dynamic message, it should identify the original type so it can be reconstituted if passed on to a third peer.

**Q464.** Should there be a `Fetch "meep://host/Inbox"` that waits for the other pipeline's answer, as `Fetch` waits for an HTTP reply?

- **Later, with frames that leave room for it now:** a reply-to number in each messages frame, and a `Send` without an address answering, as it does for HTTP.
- **Never:** answers always go back by a Send of their own, as in the camera example.

Later. Raft needs the same thing, and building it twice would be a waste.

**Answer:** Later.

**Q465.** Should the daemon have inboxes of its own?

- **Yes, named with `@`,** as `meep://host/@raft` and `@state`; a Listen can't take a name starting with `@`.
- **No:** Raft and state use their own routes.

Yes. It keeps one way in, with one set of checks, for everything that comes from another daemon.

**Answer:** Yes.

**Q466.** Do Q441–Q448 from [record-replay.md](record-replay.md) change for `meep://`? Four bear on it:

- **Q441** (an inlet nothing was recorded from is left out of a replay): a `meep://` Listen is an inlet, so it's left out too, and doesn't bind its port. Record at it, and its messages replay.
- **Q442** (verifications recorded below `Verify` aren't believed): the same rule holds over `meep://`, since verifications from another daemon aren't believed either. `Verify` belongs after the Listen.
- **Q443** (`meep trust add-authority … --recordings`): peers need the same. I'd make it one flag for both, `--peer`, which trusts the authority's credentials and its recordings.
- **Q447** (buffers that drop during a replay): the same gap is in `meep://`'s backpressure. Whatever you choose there, I'd do for a `meep://` Listen too, so a pipeline fed from another daemon doesn't lose messages below the first module either.

**Answer:** I didn't realise there were more questions in `record-replay.md` so I've answered them now. Please tell me what's still left over from that.

**Q467.** How do two daemons come to trust each other?

- **`meep peer add blackberry.local`,** which, over SSH, swaps their authorities' public keys, adds each to the other's store as a peer, and makes each daemon's peer identity if it hasn't one, showing each step; with the manual steps beside it, as your note on Synesthesia's setup asked.
- **By hand,** with `meep trust add-authority` on each machine.

The first, after this step. By hand works for now, and the test script for two daemons on this Mac does it that way.

**Answer:** With `meep peer add blackberry.local`.

## After the design

Built on the recommendations, 5 December 2026, on the branch `claude/meep-transport-963feb`. Nothing waits on an answer yet: each answer that differs is cheap to change, except Q456's guarantees, which Raft will lean on.

**What's built:**

- `Listen "meep://:7390/Inbox"` on a port of its own, with a self-signed certificate it makes once per process, or `certificate=`; and `Listen "meep:///Inbox"` on the daemon's own `listen` address, which the daemon hands `/meep/Inbox` WebSockets to before its API's admission (Q449). Names starting with `@` are kept for the daemon's own inboxes (Q465), which aren't built.
- `Send "meep://host/Inbox"`, with the handshake both ways, sequence numbers, acknowledgements, resending after a reconnect, backoff, `connections=`, `drain=`, `family=`, `bodies=` and `window=`.
- `meep.peer.send`, `.receive` and `.vouch`, checked as the connection opens. `meep trust peer [--vouch]` makes the daemon's peer identity.
- The wire: one Zstandard stream each way, with a frame of up to 64 messages flushed at a time; each message travels as Record writes it, with the ancestors the receiving pipeline names in `fam.X` (it says which in its welcome) and stubs for the rest.
- Deadlines travel as time left (`ReadMessage.Arrived`).
- Every received message descends from the Listen's own `ConnectionProof`, so `Verify` checks the sending daemon's credential.

**Changed as it was built:**

- **The peer identity lives in the trust store,** as `peer.key` and `peer.credential`, beside the authority that issued it, not in `~/.meep/peer/`. `meep trust peer` makes it, rather than `meep peer init`, since it's the trust store's job.
- **The window counts messages only.** A byte limit can come with channels.
- **Send keeps each message until it's acknowledged** (`ModuleContext.Keep`). So the pipeline stays open for it, and Send's final flush waits up to `drain=` (10 s) for the other daemon before the pipeline ends. Without that, a pipeline whose source had finished stopped Send before it had connected.
- **Send batches as Nagle's algorithm does:** a frame goes at once when nothing sent is waiting to be acknowledged, and otherwise once it holds 64 messages or the acknowledgement comes. Sending each message as it came made frames of one message, and five times fewer messages a second with the 256 window.
- **`fam.X` may name a module of the other pipeline.** A pipeline with a verb marked `[BringsFamily]` (Listen.Meep, and Replay) accepts `fam.X` names it has no module for, checks them only as messages arrive, and tells the sender to keep their content. Before, the receiver could only name its own modules, so every ancestor arrived as a stub.
- **`MeepConnected` and `MeepDisconnected`** are queued and emitted at Send's next flush (`FlushAfter`), since a module emits only while it handles a message or flushes; and dropped once the pipeline is stopping.
- **The sender doesn't use a proxy,** since its reach is checked against the address it connects to.

**Tested:** the codec's frames, addresses and the outbox; and Send to Listen between two pipelines with separate trust stores, in order and with named ancestors, with each refusal, with the receiver started late, and with a deadline (`MeepTransportTests`). Two daemons in the test process, set up with `meep trust init`, `meep trust peer` and `meep trust add-authority`, send to `meep:///Ticks` on one's listen address. Two daemon processes on this Mac, each with its own `MEEP_HOME`, trust store and port, sent both ways, to the daemon's address and to a port of its own; and when the receiving daemon was stopped mid-stream and started again, all 60 messages arrived once each, in order.

**Measured** on this Mac (16 cores, `dotnet run -c Release -- meep`): about 31 bytes a message on the wire for a small Tick with a stub parent; packing about 115,000 messages a second, reading 210,000; Send to Listen over loopback about 110,000 a second, each acknowledged, with the 256 window or a 4,096 one. The `gates` benchmark matches main, built the same day, within run-to-run noise (two runs each).

**Worth trying on the Pis** once they're reachable: the end-to-end rate on cranberry (Pi Zero 2 W) to strawberry (Pi 4) over Wi-Fi, where the 256 window may matter; the self-signed certificate's start-up time on cranberry (1.5 s on this Mac, where macOS's keychain makes it slow); reconnecting through a Wi-Fi drop; and a Pi's clock being wrong just after it boots (Q462). Not on blackberry, whose power supply under-volts. See "On strawberry and cranberry" below.

## After your answers

Built 7 December 2026, after Record/Replay's answers were merged to main and from there into this branch. Where an answer took the recommendation, nothing changed.

- **Q456: at least once, each ID taken once.** Send still numbers messages and sends again after a reconnect. Each inbox now also remembers the IDs of the last 16,384 messages it took (`remember=` on Listen), from any sender, and acknowledges and drops one that comes again: by another Send, or again after a session it can't match. A message isn't remembered until it's emitted, so one cut off by a stop can come again. The sequence numbers stay, since they're what acknowledgements count.
- **Q457: acknowledged once emitted.** Nothing changes now. The duplicate check is the place a `DuplicateMessage`, with the original's `Handled` outcome as its parent, would come from once the store keeps outcomes (in Later, below).
- **Q459: full jitter.** Each wait before trying again is a random time up to a limit that starts at 1 second and doubles to 30 (`MeepBackoff`), as in the article. A random time up to 30 seconds from the first try would have made a moment's Wi-Fi drop cost 15 seconds on average, so I read "across 30 seconds" as the limit.
- **Q460: in order, not promised.** The code sends in order as before; the docs and comments now say it aims to, not that it promises to.
- **Q462: `deadlines=`** on Send: `left` (the default), `trip`, the time left less half the round trip measured as the connection opened, or `utc`, the time each expires, read on the receiver's clock. For `utc` a frame leaves out the sender's clock, which the receiver takes as "read deadlines on your own clock", so the choice is the sender's alone. The round trip includes the time the receiver takes to sign its answer, a millisecond or so here, more on a Pi Zero.
- **Q463: a type not loaded here goes on as the type it was.** That was so already: a `RecordedMessage` keeps its `RecordedType`, and is written again under it, so a third daemon that has the type makes it. There's a test now.
- **Q465:** `@` names were kept already; nothing serves them yet.
- **Q467: `meep peer add [<user>@]<host> [--recordings]`.** Over SSH, it runs `meep` on the other machine, with `~/.local/bin` on the PATH, since a command run over SSH doesn't read the profile that adds it. Each machine gets a trust store and a peer identity if it hasn't one, then trusts the other's authority. Each step is shown as it's done; one that fails says why and gives the command to do it by hand. Running it again changes nothing: `meep trust peer` now succeeds when there's a peer identity already, and `add-authority` already did. A new `meep trust authority` prints this machine's authority as the other's `add-authority` takes it, which is also the manual way. The running daemons see the change without a restart, since they watch their trust stores. Two machines whose authorities have the same name, such as two Pis both called `raspberrypi`, stop at step 5: give one another name by hand, as the step says.

**Q466: what's left from record-replay.md.**

- **Q441:** nothing. A meep:// Listen is an inlet, so `meep run --replay` leaves it out, with a warning, unless something was recorded from it.
- **Q442:** nothing to build. Verifications made on another daemon aren't believed here either, so `Verify` goes after the Listen.
- **Q443:** nothing. You chose `--recordings` on `add-authority`, rather than one flag for peers, and `meep peer add --recordings` passes it on to both machines.
- **Q447:** one question, Q468 below.

**Q468.** Should the modules below a meep:// Listen never drop, as those below a Replay don't (Q447)?

- **No: the Listen waits for room in the modules right under it, and further down a full buffer drops its oldest,** as with any Listen. A slow module further down loses messages there, counted.
- **Yes, `[Lossless]` as Replay is.** Every module below waits for room, so a slow one slows the sender and nothing is dropped on this side. But a Listen runs for good, where a replay ends: a module fed by the Listen and by a live source too holds everything both send, without limit, as `[Lossless]` is built now.
- **`lossless=true` on the Listen,** off by default, for a pipeline whose author knows nothing else feeds its branch.

The third. The second is right for a pipeline fed by one Listen alone, and wrong for one that joins it with a timer, which is common. A setting puts that choice with the person who can see the pipeline.

**Answer:** Okay, third option.

Built 7 December: `lossless=true` on a meep:// Listen. A source's parameters can now ask for what `[Lossless]` gives always, through `ILosslessParameters`, and the loader treats such a source as it does Replay. A test sends 200 messages through a module with a buffer of 2: all arrive with `lossless=true`, and some are dropped without it.

## On strawberry and cranberry

7 December 2026, with main at d690e27 and the fixes below. strawberry (Pi 4) is on Ethernet, cranberry (Pi Zero 2 W) and this Mac on Wi-Fi. Neither Pi throttled. The test build ran from `~/meep-bench/mt` on each Pi, with a home of its own there, so the installed daemons and their trust stores were left alone.

**`meep peer add` over real SSH** set up the Mac with each Pi: six steps each, all done. A second run changed nothing, and an unknown host stopped at step 3 with SSH's reason and the manual command. strawberry and cranberry were set up with each other by hand, through `meep trust authority` and `add-authority`.

**Rates,** with `meep-between`, a mode of the benchmark that runs a Listen on one machine and a Send on another, with the trust stores `peer add` made. Each run is timed until the last message is acknowledged.

| From → to | messages a second, warm | loopback on the receiver |
|---|---|---|
| Mac → strawberry | 33,000–35,500 | 24,600 |
| cranberry → strawberry | 9,900–10,400 | |
| strawberry → cranberry | 6,000–7,800 | 10,700 |
| Mac → cranberry | 4,800–6,500 | |

- **The Pis' CPUs set the rate, not the network.** strawberry takes more from the Mac than its own loopback carries, since there it runs both ends. cranberry sends at about its loopback rate.
- **`window=4096` changed nothing:** the Listen's own window (256) is what a sender gets.
- **The first connection to a Pi that had just started took 5.5–6.9 s,** as the JIT compiled the handshake. Later ones took about 0.5 s, most of it this Mac starting the sender.
- **Every message arrived exactly once** in the runs above: 750,007 on strawberry and 300,002 on cranberry, as sent.

**Through trouble,** with the Mac sending 300,000 to strawberry:

- **The listener paused for 15 s** (`kill -STOP`), as a stalled network would leave it. The send finished 15 s late, and all 300,000 arrived exactly once.
- **The listener killed (`kill -9`) and started again 3 s later.** The Send reconnected through its backoff. Nothing was lost: the listener marked each message's number in a memory-mapped file, which a killed process keeps. 34 arrived twice, those in flight at the kill, since a new process doesn't remember what the old one took. That's the at-least-once delivery Q456 chose.
- **Not tried:** a real Wi-Fi drop on cranberry, and a clock that's wrong after boot. Both need `sudo` on cranberry, which asks for a password.

**Starting up on cranberry,** `meep run` until the port is open: a `tcp://` Listen 7.4 s, an `http://` one 8.8 s, a `meep://` one 11.3 s. The certificate is ECDSA, which is quick to make, so the extra 2.5 s is TLS and Kestrel being compiled on first use. The JIT does that on these Pis, since .NET 11's ReadyToRun code needs LSE, which they lack.

**Found and fixed:**

- **A Listen on a slow machine said the sender's clock was behind.** cranberry's own loopback reported its clock as 1 second behind itself. The Listen read the hello's clock only after checking the sender's answer, which takes over a second on a Pi Zero that has just started, while the hello waited in the socket. It now compares with the time the answer arrived, which the hello follows at once.
- **The same wait made `deadlines=trip` take too much off.** The round trip the Send measured included the receiver's checking and signing. The welcome now says how long the receiver held the handshake (`held`), and the Send takes that off.
- **The manual command `meep peer add` prints wasn't quoted.** Pasted into a shell here, `$HOME` and `$PATH` would have been this machine's. The command for the other machine is now quoted whole, and a test runs it through `sh` to check.

## Later

- **Ancestors once per connection,** referred to by ID after that, if a benchmark shows the encoding time matters (it's about 10 µs a message now, by the recording benchmark).
- **Channels** (Q461) and **`Fetch "meep://…"`** (Q464).
- **Outcomes for duplicates** (Q457): once the store keeps each message's `Handled` outcome, an inbox that gets a message again sends back a `DuplicateMessage` whose parent is that outcome, so the sender learns both that it was a duplicate and how the original went. It's a step toward distributed transactions. The inbox's remembered IDs then come from the store, not memory.
- **A queue on disk** for Send, from the state store.
- **Trained Zstandard dictionaries** for the first frames on a connection (Q413's to-do item).
- **`Listen "tcp://:7391"` is refused,** where `meep://:7391` takes the same form for any network. TCP needs `0.0.0.0` written.
