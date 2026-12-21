# Ideas for pipelines, verbs and inflections

Written 3 December 2026, on the branch `lineage-holds` from `main` at 6391902, from a conversation about what Meep's way of working makes possible. Each idea leans on something Meep has that other pipeline tools don't: message families (`fam`), expiry, gates and the trust store, write-back to Git, and declared roles. Lines marked `// new` use verbs, inflections or parameters that don't exist yet. Nothing here is designed in detail; each idea gets its own design page, with numbered questions, when it's built.

The order is roughly how much each idea leans on what makes Meep different. Idea 2 is being built first: see [lineage-holds.md](lineage-holds.md). You picked out ideas 8 and 9 as favourites.

## 1. Ask: a person in the loop

`Ask` puts a question to a person (a notification on a phone or the Mac, a key lit on a Keybow, Synesthesia, a chat app) or to a program, and emits the answer as a descendant of the question. If the person answers with their own credential, their answer is a verification below the question, so what their credential holds counts on that line, and an ordinary gate checks it. `@expires` gives every question an end.

```
Listen "http://0.0.0.0:8080/print/" signature=required      // a friend asks to use the 3D printer
    Verify from=msg.Headers["Meep-Credential"]
        Ask.Keybow key=3 text="{msg.Subject} wants the printer" @expires=10m   // new
            Where msg.Answer == "yes"
                Send "tcp://printer.local:8899" text=fam.Listen.Text
```

It's also Q300's "request, then approve", with a physical button.

### Your notes on Ask and Hear

From `Ask and Hear.md`, 3 December 2026:

- **Ask and Hear** put questions to an entity and receive its response asynchronously.
- **Hear** emits an `AnswerMessage` that links to the original Ask's message. It can be a source, or receive messages assumed to contain answers.
- **The question carries the verb's name and a random ID** in Base32 with Crockford's alphabet, so a person can read it and type it back reliably. The answer must return it so Hear can match it up.
- **Questions expire**, after an hour by default. Ask lets go of the message, and Hear emits an `ExpiredQuestionMessage` for those IDs.
- **The question's text** comes from a template or an expression.
- **Ways to ask and answer:**
  - a connected UI such as Synesthesia, over TLS only, so passwords and other secrets can be given (for example, a prompt to start `ssh-agent`, or the passphrase for the key Q304 wants);
  - an API;
  - a URL to GET, POST or PUT, with a callback URL a `Listen` provides;
  - a model through the common APIs;
  - a local model over IPC or a Unix socket;
  - `meep answer [name] [ID] [answer]` over the daemon's Unix socket, where passwords can be given.
- **The question can be printed** to `meep`'s standard output, a Unix socket of its own, or a log file whose name comes from an expression on the message. Parameters on Ask choose which.

### Waiting for the answer: holding, not blocking

You asked whether Ask should be asynchronous or block. I'd make it hold the question without blocking anything, and emit the answer under itself:

- **Nothing blocks a thread.** Ask keeps the question as `Zip` keeps a message waiting for its partner, and handles the next message straight away. That's what your notes mean by Ask's hold on the message.
- **The answer comes out under the Ask.** The common case then reads top to bottom like a blocking call, `fam.Listen` and the other ancestors work under it, and a person reading the pipeline sees cause and effect in one staircase. A Hear on its own line, as a source, splits one conversation across two places, and its answers lose the question's family unless Ask keeps the question anyway.
- **Hear delivers answers that arrive another way.** For example, a signed request to a Listen, or a link someone taps on their phone. Hear passes each answer to the named Ask, as `Send "Room"` hands a message to a named Listen, and the Ask emits it:

```
Listen "http://0.0.0.0:8080/print/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Ask "Let {msg.Subject} use the printer?" by=msg.Subject open=20 @expires=10m as Printer   // new
            Where msg.Answer == "yes"
                Send "tcp://printer.local:8899" text=fam.Listen.Text

// Answers that come by another way.
Listen "https://0.0.0.0:8443/answers/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Hear Printer id=msg.Query['id'] answer=msg.Text                                         // new
```

- **The answer's shape matters for permissions.** It should be: the answer, then the answerer's verification, then the question. That's one line, with the answerer's verification below everything the question came from. If the answer instead joined two lines, the question's and the answerer's, a gate would need the permission on both. Then an answer could never vouch for a question built from untrusted text, which is what idea 2 needs it to do.
- **When holding isn't wanted** (`hold=false`), Hear emits the `AnswerMessage` itself, as in your notes. Examples are a question that may wait for days, or one that should survive a restart. The answer is matched to the question by ID rather than by family.

### Many messages, many questions

Your worry is a busy pipeline asking hundreds of questions before anyone answers. Some ways to keep that in hand:

- **`open=`** limits how many questions are open at once. Beyond it, messages wait in Ask's buffer, so the pipeline slows rather than flooding someone with questions. This works like `Zip`'s `limit=`.
- **`by=`** merges questions with the same key: five requests from Bob are one question, and one answer settles all five.
- **`Batch` before `Ask`** asks once about many: "Approve these 12 invoices?"
- **Expiry** gives every question an end, so open questions can't pile up.

### Things to settle when Ask is designed

- **Who answered.** `meep answer` over the Unix socket is the daemon's own user, proven by the socket. A callback URL needs a signed request. An answer from a model is untrusted text, so it should hold nothing by default (idea 2).
- **Secrets in answers.** Passwords given in answers need a message type that taps, telemetry, logs and write-back never show or save.
- **The ID's length.** Eight characters of Crockford Base32 give 40 bits. That's plenty for questions that expire within hours, and still short enough to read aloud.
- **What happens to held questions when the pipeline stops or reloads.**

## 2. Tracking untrusted input by its lineage

Built as `@trust` on the `lineage-holds` branch: see [lineage-holds.md](lineage-holds.md). Below is the idea as first written.

At the moment, a pipeline's own credential vouches for every line in it, so text from the internet holds the same `meep.files.write` as a timer's tick. `@holds` on any module, as `#holds` works for the whole pipeline, narrows what everything descending from that module holds. A verification below it vouches again for what its own credential holds. So untrusted text can't grant itself permissions: a model can draft replies to your mail, but only your answer puts `meep.network.send` back on that line.

```
Listen "imap://me@example.com/INBOX" @holds=none            // new inflection
    Prompt "Draft a short reply to: {msg.Text}"              // new
        Ask.Notification "Send to {fam.Listen.From}?"        // new (idea 1)
            Send "smtp://smtp.example.com" to=fam.Listen.From  // new inflection
```

Gates already walk the family, so this defends against prompt injection with very little new machinery.

## 3. Expect: noticing what didn't happen

Meep reacts to messages that arrive, but has nothing for a message that never comes. `Expect` emits a `Missing` message when a key goes quiet, or when a second message doesn't follow the first in time.

```
Listen "mqtt://strawberry.local/garden/+/moisture"     // new inflection
    Expect by=msg.Topic every=15m                       // new
        WriteLine "{msg.Key} has gone quiet since {msg.LastSeen:HH:mm}"

+ Listen "https://0.0.0.0:8443/orders/" as Orders
+ Listen "https://0.0.0.0:8443/shipments/"
Expect by=msg.OrderId after=Orders within=48h
    Send "https://hooks.example.com/ops" text="Order {msg.Key} hasn't shipped"
```

`Zip by= within=` with an `@errors` tap already does the second case halfway. `Expect` would make "it didn't happen" a normal result rather than an error. It also covers heartbeats, dead man's switches, unpaid invoices, and "you haven't called your mum this week". It may be the most useful building block Meep is missing.

## 4. The fridge: expiry as the data itself

Expiry was designed for deadlines, but it also models anything perishable. `Hold` keeps the latest live message for each key, answers questions about what it holds, and emits a `Lapsed` message when one expires.

```
Listen "http://0.0.0.0:8080/fridge/"                  // a barcode scanner on the fridge door
    Fetch "https://world.openfoodfacts.org/api/v2/product/{msg.Query['code']}.json"
        Hold by=msg.product.code @expires=fam.Listen.Query['best-before']   // new verb; @expires read from the message
            Where msg is Lapsed
                Say "The {msg.product.product_name} went off today"         // new
```

The same verb works as a cache that cleans itself up. For example, a "now board" for a `Listen` to answer from, where bus departures vanish as each bus leaves. Two things it would need: `@expires` taking a time from the message, not only a duration, and `Interval` taking a time of day (see "Things noticed along the way").

## 5. A pipeline that proposes edits to itself

Write-back already turns live changes into commits on `pending`. A `Propose` verb would let a pipeline write such a commit itself, with a reason, for you to merge or drop:

```
Tap Workers @metrics                           // new: tap a module's counts, not its messages
    Where msg.Queued > 1000
        Propose Workers copies=fam.Workers.Copies * 2 reason="Queue over 1000"   // new
```

The `pending` branch's log becomes a diary of what the pipeline wanted to change. Classify could use it too, proposing a higher `min-training` when your corrections keep disagreeing with it.

## 6. Replay and shadow runs

Messages are immutable, sorted by time and carry their families, so a recording loses nothing.

- **`Record`** (an outlet) and **`Replay`** (a source) would let you run yesterday's traffic through the `pending` version of a pipeline before merging it.
- **Outlets already declare their role,** so the runtime could stub every outlet in a replay. Each would emit what it *would* have sent, and nothing leaves the machine. `meep run --dry` would come almost free.
- **A `Compare` verb** could pair the outputs of `main` and `pending` by the message they came from, and emit only the differences.

`Record` and `Replay`'s design questions are Q426–Q440 in [record-replay.md](record-replay.md). They were built to your answers on 5 December 2026, with `meep run --replay`, `--dry` and signed recordings; what was built, what I found, and new questions from Q441 are in its "After your answers".

## 7. Hardware outlets

New pieces:

- `Plot.AxiDraw` and `Plot.SVG`
- `Print` for a thermal receipt printer (ESC/POS)
- `Listen "hid://keybow"`
- `Listen "gpio://17"` on strawberry

A morning paper:

```
Interval 1d at=06:30                                   // new parameter
    + Fetch "https://api.open-meteo.com/v1/forecast?latitude=51.5&longitude=-0.1&daily=temperature_2m_max"
    + Fetch "caldav://calendar.example.com/me/" range=today      // new inflection
    + Fetch "https://feeds.example.com/news.rss"
    Batch 3 within=1m
        Render "morning.txt.template"                  // new
            Print "tcp://receipt-printer.local:9100"   // new
```

Or a diary drawn on the AxiDraw at midnight: a small glyph made from the day's commits, steps and weather.

`Render`'s design questions are Q391–Q408 in [render.md](render.md).

### A camera

Added 5 December 2026. cranberry (a Pi Zero 2 W) has a Raspberry Pi HQ camera (Sony IMX477, 4056×3040) with a zoom lens, looking out over a railway station's platform. Watching the trains is what it's there for.

**A message.** An `Image` holds the JPEG as its body (`IHasBody`, `image/jpeg`), with what the camera reports for each frame as fields: width, height, when it was taken, exposure, gain, light level, colour temperature and its sharpness score. Those are numbers a pipeline can use as they are: `Where msg.Lux < 20` for night, or `Expect` for a camera that has stopped sending.

**Two verbs, chosen by address as `Fetch` is today:**

- `Fetch "camera://0"`: one still for each message that arrives, so `Interval 10m` above it makes a time-lapse.
- `Listen "camera://0" fps=1`: a steady stream of frames, for watching for change.

Both take `width=`, `height=`, `quality=` and `roi=` (a part of the sensor, as for focusing).

**Driving the camera.** libcamera has only a C++ interface, so Meep would run `rpicam-apps` as a helper, kept running while the pipeline runs: starting `rpicam-still` for each shot costs 4–5 seconds on a Pi Zero 2 W. `rpicam-vid --codec mjpeg -o -` writes one JPEG after another to its output, which Meep splits into messages, with the frame metadata through a second pipe; `Fetch` then hands over the newest frame at once. Full-resolution stills need `rpicam-still`'s signal mode, which keeps the camera open and takes a shot when told. On a Mac, or with a USB webcam on Linux, `ffmpeg` (AVFoundation or V4L2) could serve the same `camera://` address.

**Permissions and trust.**

- A camera is a sensitive device, so it gets a permission of its own: `meep.devices.camera`, scoped by device, as `meep.files.read` is scoped by path.
- Its images count as outside input under `@trust` (`[Untrusted]`, as `Fetch` is). A camera reads whatever anyone holds up to it, so once an image goes through OCR or a language model, a sign held up in its view could carry a prompt injection. Agreed 5 December 2026.

**Gaps it shows:**

- `Save` writes only a message's text (`ToText()`), so it can't save an image yet. It should write the body of an `IHasBody` message.
- A full-resolution frame is about 1.3 MB. That's a test for `Record`'s `bodies=` limit (Q430), and for `Batch` and `Zip` holding frames on a Pi Zero's 415 MB.

**Understanding what's in a frame.** `Analyse` (alias `Analyze`), with YOLO or another detector: see the to-do list.

### Pipelines for the camera

- **Trains at the platform.** Detect that a train is standing at the platform (a YOLO `train` inside a region drawn round the platform), and pair each with the live departures feed by time with `Zip`. An `Expect` reports a train that was due and never came, and a train that came but wasn't listed. The destination screens on the carriages would be better still, but they're probably too small to read from this distance with the lenses to hand; knowing a train is there is enough to start.
- **A record of freight.** Freight trains pass each day, most of them open wagons of aggregate for concrete. The camera looks down on the line, so a load is visible. A detector that tells an aggregate wagon from a passenger carriage needs training on frames from this camera: `Record` the frames where a `train` is detected, label a few hundred, and fine-tune. Network Rail's open data (through the Rail Data Marketplace) and services such as Realtime Trains list freight movements, so each sighting could be matched with its train and kept as a record for people who follow freight.
- **How far you can see.** The contrast along the horizon, once a day, as a rough reading of haze.
- **The car park through the day:** how full it is, as a series to plot. An easy first test for `Record` and `Replay`.
- **Telling the neighbourhood.** Train arrivals sent on a Meshtastic channel of their own, over LoRa, for people nearby (next section).

### Serial ports and Meshtastic

ESP32 boards with LoRa radios and Meshtastic firmware, wired to a Pi Zero by UART (or USB).

- **`Listen` and `Send` fit.** A serial port is a byte stream, as a TCP connection is, so `Listen "serial:///dev/serial0?baud=115200"` and `Send "serial://…"` are new inflections of the same verbs, chosen by scheme, with the framing Listen.TCP already has (lines, an end marker, a fixed length). The GNSS on the cellular HAT speaks NMEA over a serial port too, so the same `serial://` reads positions.
- **Meshtastic on top,** as an inflection of its own: `Send "meshtastic:///dev/ttyUSB0"` sends a text message, and `Listen "meshtastic://…"` emits messages heard on the mesh. Meshtastic's serial module has modes for this:
  - `TEXTMSG`: a line written to the port goes out as a text message on the node's default channel, and messages heard come back as `ShortName: text`. Enough to broadcast arrivals, if the ESP32 is given the trains channel as its default. Simple, but it carries no signal strength or hops, and one user has reported messages from the mesh not reaching the port in this mode.
  - `PROTO`: the full client API that the phone apps use, as protobufs. A channel can then be named in the address (`#Trains`), and a message heard carries its sender's node, channel, signal strength and hops.

  `TEXTMSG` for a first version.
- **Messages from the mesh are outside input,** `[Untrusted]` like any `Listen`.
- **Airtime is shared.** LoRa in Europe runs under duty-cycle limits, and a mesh is shared by everyone on it, so arrivals should be short and rate-limited. `Throttle` (idea 10) would be useful here.
- **Things to check when it's designed:**
  - On a Pi Zero 2 W, the GPIO UART is the only full one, and a HAT may already use it. An ESP32 board's own USB serial port (`/dev/ttyUSB0`) avoids that.
  - Meshtastic's protobuf definitions are GPL-3.0. Decided 5 December 2026: the Meshtastic inflections go in a plugin with a repository of its own, under a matching licence, as YOLO's do; `serial://` stays in Meep.

## 8. A MUD where magic is the permission system

- **Rooms** are WebSocket `Listen`s. Players answer the connection challenge with their credential.
- **Spells** are named Lua scripts with `@permission=Fireball`.
- **Learning a spell:** a wizard teaches you with `Authorise permission="Fireball" valid=1d`, so you forget it tomorrow.
- **A curse** is `Revoke`.
- **Items** are messages. A torch with `@expires=30m` burns out. An item's `fam` is its history, and an `Explain` verb would turn a family into prose: "forged by Ann, stolen by Bob, dropped in the well".

Every part of the trust store gets a meaning in the game, so it would also make a good tutorial for the trust store.

## 9. Messages in bottles, and provenance across machines

`Send "meep://studio.local/Bottles"` and `Listen "meep://…"` would carry a message's family and verifications to another daemon, signed.

- **The fantastical version:** a bottle drifts between friends' daemons, `Distribute`d to a random peer, with `@expires=7d`. Whoever finds it reads its route from `fam`.
- **The practical version:** a reading verified on the Pi stays verified on the Mac, so a gate there can check a permission granted on the Pi. That's where Q276 and Q324 are heading anyway.
- **Sharing the work** (5 December 2026). A Pi Zero takes the pictures; a faster machine runs `Analyse` on them, and sends the results back or acts on them itself. Written out as two pipelines, with a `Send`–`Listen`–`Send` between them, so where the work happens is plain in the Meeplang. The address form is idea 9's to settle; this is only the shape:

  ```
  // On cranberry, the Pi Zero with the camera:
  Interval 5s
      Fetch "camera://0" width=640 height=480        // what a detector takes; far smaller than a full frame
          Send "meep://blackberry.local/Frames"
  Listen "meep://cranberry.local/Trains"
      Send "meshtastic:///dev/ttyUSB0" text="Train at platform {msg.Platform}"

  // On blackberry, the Pi 5:
  Listen "meep://blackberry.local/Frames"
      Analyse "~/models/trains.onnx"
          Where msg.Found("train", within="platform")
              Send "meep://cranberry.local/Trains"
  ```

  Two things follow from what's already planned. The result going back to cranberry descends from the frame, but needn't carry it: its family can travel as stubs (Q415, Q428), so a few hundred bytes go back for 100 KB sent. And a frame arriving at blackberry from cranberry is trusted as far as cranberry's credential and Q416 allow, while what's in the picture stays untrusted.

This comes second in the order of work in [state.md](state.md), after `Record` and `Replay`, whose codec it shares. Its design, from Q449, is in [meep-transport.md](meep-transport.md).

## 10. Smaller ones

- **Teaching by doing.** A `Watch` source (file system events) runs `Learn` whenever you move a file into a folder under `~/Documents/Filed`. New downloads go through `Classify`, then `Ask` whether to move them.
- **`Changed by=…`** passes a message only when its value differs from the last one for that key. The watchdog example would then report only when a site goes up or down.
- **`Race 3`** sends a message to several copies of a branch and keeps the first answer, for slow mirrors or providers.
- **`Throttle`** and **`Debounce`**.
- **`Extract` inflections chosen by the query's syntax,** as `Fetch` is chosen by the address's scheme: `$.` for JSONPath, `/` for XPath, `re'…'` for a regular expression, `css'…'` for HTML.
- **More inflections:** `Fetch.Git` (a file at a commit), `Fetch.SQL`, `Save.SQLite` (as the original Meep did), and `Send.Notification`.
- **More library books:** tarot, the I Ching, and moon phases, for the fantastical side of `Enumerate`.

## 11. Switch: first match wins

Added 7 December 2026, from Q483 in [where-narrowing.md](where-narrowing.md). Sibling `Where`s are each worked out on their own, so two can let the same message through, and there's no "none of the above" without writing out every negation. `Switch` sends each message down the first branch whose case is true, as C#'s `switch` does with patterns (`case JsonMessage j when …:`), with an `else` for the rest:

```
+ Interval 1m
+ Read "people.json"
      Extract "$.people[*]"
Switch                                          // new
    case msg is JsonMessage
        Extract "$.name"
            Sink
    case msg is Tick and msg.Count > 10
        WriteLine "tick {msg.Count}"
    else
        Save "other.log" @no-errors
```

- **Narrowing comes free.** Each branch is narrowed by its own case and by the negation of every case above it, so the `JsonMessage` branch sees only `JsonMessage`, and the `else` branch never sees one. `TypeTests` from the Where-narrowing work already does both halves.
- **Matching a value,** as a C# `switch` on a constant, can be shorthand for the same thing: `Switch msg.Event` with `case "Created", "Changed"` means `case msg.Event == "Created" or msg.Event == "Changed"`. With enums (Q469, in `ToDo.md`), the loader could also refuse a case that isn't one of the choices, such as `"Delted"`.
- **Syntax.** `case` and `else` lines are new to the parser, since only modules can be indented under a module today. The alternative is for `Switch`'s children to be ordinary `Where`s, with an `Otherwise` verb for the rest, and `Switch` handing each message to the first whose condition holds, routing as the runtime already does for `Distribute`. That needs less grammar, but reads like independent `Where`s; `case` is clearer.

## Things noticed along the way

- **Waiting for something that never arrives** is the most useful missing building block (idea 3). Most business and home pipelines need it.
- **`Interval` can't say "07:00 on weekdays".** Nearly every personal pipeline above wants a time of day or a calendar rule. Design questions Q733–Q746 are in [interval-calendar.md](interval-calendar.md).
- **Dry runs come almost free,** since outlets declare their role (idea 6).
- **An experiment with parts on hand:** an ESP32 publishing MQTT to strawberry, `Expect` watching for it to go quiet, and a Keybow key as `Ask`'s yes/no button. That would test three of these ideas on real hardware.
