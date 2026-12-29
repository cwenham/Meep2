# To do

Things to come back to, a line or two each, with where they came from.

## Permissions

- **Follow links on Windows for Meep's own folder (Q759, trust-folder-guard.md).** `RealPaths` resolves `..` on Windows but doesn't follow symbolic links or junctions, so a junction into `%USERPROFILE%\.meep` would pass the check that keeps pipelines out of it. Follow them part by part with `FileSystemInfo.ResolveLinkTarget` when Windows is next looked at. Noted 20 December 2026.
- **Which grants count (Q276, permissions phase 2).** A recorded grant counts if any authority trusted for `meep-grant` signed it: this machine's own, and any added with `meep trust add-authority --grants`, such as another Meep's. The alternative is to count a recorded grant only if this machine signed it, with other machines' grants counting only where they're carried as messages. Kept as it is for now, 24 November 2026; decide once grants from other machines are in use (phases 5 and 7). Raised again as Q324 in `permissions-phase-7.md`, 27 November 2026.
- **Consent to a grant (Q300, permissions phase 5).** `Authorise` grants to a credential without its holder taking part, so rights can be pushed onto someone's credential unasked, and onto pipelines that use a bearer credential from a file. An optional `consent=required` could need a passing verification of the subject's own credential among the message's ancestors, for a request-then-approve flow. Left for later, 25 November 2026.
- **Signing grants without a key file (Q304, permissions phase 5).** Grants are signed in the process, from `~/.meep/trust/authority.key`, which must be an unencrypted Ed25519 key. A key encrypted with a passphrase, held only in ssh-agent, or on a security key can't sign grants. Options to explore: signing through ssh-agent, which would need an agent running for the daemon; or a key the daemon unlocks once. Left for later, 25 November 2026.

## Found while writing the tutorial

Found while testing the examples for `docs/tutorial.md`, 3 December 2026. The tutorial explains each as it stands, so it needs a look if they change.

- **Errors reach modules that print or save anything.** An error travels down to every module that takes `Message`, so a `Save`, or a `WriteLine` whose template fits any message (`"{msg}"`), prints or saves it. After a failed `Fetch`, `examples/github.meep` prints `dotnet/runtime has ErrorMessage { … } stars`, and a `Save` under a `Read` of a missing file writes the error's text into the file. The tutorial puts `@no-errors` on them. Consider having outlets like `Save`, and a `WriteLine` whose holes read only `msg` itself, take errors only when marked `@errors`.
- **Relative paths follow the working folder, not the pipeline's.** `Read`, `Fetch.File` and `Save` find a relative path from the folder `meep run` was started in, and in the daemon, from the daemon's own folder, so `meep start examples/tutorial/03-forecast.meep` can't find `forecast.json` beside it. Finding them from the pipeline file's folder (and from the daemon's for standard input or text sent to it) would be less surprising.
- **A format doesn't apply to a number from JSON.** `{msg:N0}` on the `JsonMessage` from `Extract "$.stargazers_count"` gives `18480`, not `18,480`: JSON values are written as their value and the format is ignored. Apply the format to JSON numbers, dates and the like, as to .NET values.
- **A missing file is reported three times.** `Read` of a file that isn't there throws, so the source is restarted (`restart after 100ms up to 3 times`) and the same "Could not find file" error comes three times before "Gave up on Read". Count a missing or unreadable file as one failure that ends the source, and keep restarts for failures that may pass.

## Templates

From building `Render` (`docs/Design/Chat/render.md`), 4 December 2026.

- **Pin templates (Q407).** Template files are covered only by ownership: for a pipeline you vouch for, each must be yours alone, as an `#include`d file must. They aren't pinned, since you'll want to tweak them often without pinning again. Revisit once templates are in use: `meep pin` could hash each template a `Render` line can reach into the pipeline's pin, and parse each as it does, refusing one changed since.
- **Templates for a pipeline from a URL or Git (Q408).** The answer was to fetch them from the same place, at load. Not built yet: such a pipeline can only use templates written on its lines. Git can list the folder at the pipeline's commit, so names with holes would work there; a URL can't be listed, so it could only name templates in full, and each would need a signature or a pin, as an include from a URL does. The URL fetch would have to happen before binding, as `FetchedIncludes` does for includes.
- **Named templates.** `script Header liquid` is refused for now. Named templates, in the pipeline or a library, would let partials be shared without files.
- **The language server and template files.** It completes template names, reports a missing or broken template from the loader, and lists what a name with holes can reach on hover. It doesn't yet notice a template file changing on disk (`workspace/didChangeWatchedFiles`), so its diagnostics catch up only when the pipeline is edited, and it doesn't complete `msg` and `fam` members inside a `.liquid` file.
- **Handlebars and Mustache (Q391).** Through Handlebars.Net, when someone asks, with only its built-in helpers.

## Pipeline state

The plan for a store of module state, saved and shared between daemons, is in `Chat/state.md` (Q409–Q425, 4 December 2026).

- **Expect's memory, and saving it (Q379, Q384, Q387 in `expect.md`).** Expect remembers the last message for each key it watches, so a `Missing` can descend from it, and that message holds its ancestors in memory too: for an HTTP request, its body and everything it came from. With 10,000 keys (the default `key-limit`) of large requests, that adds up, and it isn't counted anywhere. Nothing is saved either, so a restart forgets every learned key. Come back to both when we work out how to manage and share pipeline state: perhaps keeping a message's lineage without its content, counting what a module holds, and saving keys with a lineage that's marked as lost in a restart. Raised 3 December 2026.
- **Encrypted recordings (Q431 in `Chat/record-replay.md`).** Recordings are written readable by the owner only, with secret headers left out, but not encrypted. You'd want encryption, later: with a key in the daemon's folder, and needed most once recordings travel between machines. Noted 5 December 2026.
- **Encrypted trees and state files (Q936 in `Chat/sensitivity.md`).** What `Learn` is taught is saved word for word, and state files hold whole messages, both readable by the owner only but not encrypted. One design should cover these, Raft's logs and the recordings above, with a key from the vault. Noted 28 December 2026.
- **Trained Zstandard dictionaries (Q413 in `Chat/state.md`).** Recordings, `meep://` and state frames use Zstandard without dictionaries. Try dictionaries trained on real frames later, measured on small payloads such as exported deltas and the first frames on a connection. A dictionary isn't stored in what it compresses, so it needs an ID and a way to be fetched. Noted 5 December 2026.
- **A module below a Replay that live input feeds too (`Chat/record-replay.md`, Q447).** Below a Replay, buffers don't drop, and the modules above wait for room. A live source isn't slowed, so a module it feeds as well as the Replay holds everything that comes, and its buffer can grow without end if it's slow. Decide whether such a buffer should drop the live messages only, once a pipeline mixes the two in earnest. Noted 6 December 2026.
- **What recording allocates (`Chat/record-replay.md`, "Benchmarks").** Writing a message allocates about 6–7 KB and reading one back 8–12 KB, several times its size. Look for the waste before recordings carry `meep://` traffic. Noted 5 December 2026.
- **Clocks after Raft (Q419 in `Chat/state.md`).** Restored timers wait until the computer's clock is synchronised, or 2 minutes. Once Raft is built, revisit taking time from the other daemons, measured through Raft's heartbeats, for a daemon whose clock isn't synchronised (state.md, "Clocks" under Raft). Noted 5 December 2026.
- **Correcting the pipeline clock by Raft's offsets (Q525 in `Chat/raft.md`).** Raft now measures each member's clock offset from its heartbeats, keeping the sample with the least round trip in the last minute, and logs a notice past 1 second. On 8 December 2026 it found the Mac 3.98 s behind the Pis, which `sntp` confirmed. Next: give pipelines a clock corrected by the median of the members' offsets, for a daemon whose own clock isn't synchronised, with tests that set clocks wrong on purpose. Noted 8 December 2026.
- **Fewer, larger Raft messages (`Chat/raft.md`, "Sending and saving").** Once the syncs were off the leader's loop, what limits a group is CPU for each message: on a Pi 4 the leader sent about 2.7 messages for each note and took 2 back, each through TLS and a WebSocket, about 2 ms of CPU a note, levelling off near 1,000 notes/s with 3 or 5 members. Send fewer, larger ones: a message that only carries a new commit index could wait for the next append while one is due (followers still need it soon, for notes written on them), and frames for one member could be gathered into one WebSocket message more often. Measure frames sent and received for each note before and after. Noted 9 December 2026.
- **Standby frames more often than the disk is synced (Q573 in `Chat/standby.md`).** A standby pipeline's changes go to followers at each `state-flush`, which is 5 seconds on an SD card, so a failover there can lose up to 5 seconds. Send them every second even on an SD card, syncing the disk only every 5 seconds, since the followers hold a copy meanwhile: a small change to `StateLog`, which writes and syncs together now. The advice meanwhile is SSDs for standby, or `state-flush = 1s`. Answered 10 December 2026.
- **Partitioned state and `Distribute` across daemons (Q594 in `Chat/merging.md`).** A merged pipeline keeps every key's state on every member, and a key's owner only decides who acts on it, so a change of owner moves nothing. That costs every member all the state, which is fine for what's been measured (10,000 `Expect` keys took 1.4 MB on a Pi 4). The other way keeps a key's state only on its owner and forwards each message to it, handing a key's state over when its owner changes and holding its messages until the new owner acknowledges it. That's `Distribute` across daemons, by the same rendezvous hashing, with a forwarding verb over `meep://`, and it would let state that can't merge, such as `Batch` and `Zip`, be partitioned too. Do it as a step of its own. Noted 10 December 2026.

## Meeplang

- **A type and an interface at once, in type flow (Q484 in `Chat/where-narrowing.md`).** Type flow carries one type per message, so it can't say "a `Shape` that's also an `IHasCorners`". A module that declares it emits an unsealed type is refused under one that takes an interface, even under `Where msg is IHasCorners`, though some of its messages would be taken. Built-in modules declare sealed, concrete types, so it only comes up when a plugin declares an unsealed base type and something under it takes an interface. Come back to it if a real verb meets it. Raised 7 December 2026; costed 7 December 2026:
  - **An intersection type (the sound fix, recommended).** A record such as `FlowType(Type Class, IReadOnlyList<Type> Interfaces)`, named "Shape & IHasCorners" in messages. About 9 or 10 files and 300–500 lines with tests, all in the loader and compiler; the runtime routes by each message's real type, so it's untouched. `LoadNode.Inputs`/`Outputs` and most of `TypeFlow.cs` change mechanically (inflection rank as the best over the parts, error checks, names); `TypeTests.Inside` returns the intersection instead of keeping `Shape`; `ICheckedComputed`, `CompiledComputed` and `ExpressionBinder` check expressions against it, with the binder finding `msg.Corners` on the class, then each interface, and converting `msg` to whichever has it (the fiddliest part); `Load.cs`, `PipelineShape.cs` and the daemon's `Graphs.cs` show it on links or flatten it to its parts.
  - **Narrow to the registered concrete types instead.** `Shape` under `is IHasCorners` becomes every registered type made from `Shape` with the interface. About 20 lines in `TypeTests`, but unsound: a type that isn't public, or a plugin's loaded later, could still arrive.
  - **Narrow to the interface itself.** Breaks every module that takes `Message`, since an interface isn't one, and needs special cases in `InflectionOrder.Rank` and the binder: about half the cost of the intersection for less.

- **Text to numbers (Q662 in `Chat/extract.md`).** A CSV's fields, a regular expression's groups and XML's text are all text, so `msg.Price > 10` on a `CsvRow` compares text with a number. Meeplang has no conversion from text to a number in expressions. Wait until we have a better idea of how extracted values are used, then decide between a function (`number(msg.Price)`), converting where a comparison needs it, or a parameter on `Extract` that says which columns are numbers. Noted 13 December 2026.

## Extract

From `Chat/extract.md`, 13 December 2026.

- **HTML (Q661).** HTML isn't XML, so `Extract xpath=` can't read most web pages. An `Extract css="…"` with a real HTML parser, such as AngleSharp (MIT), would read them by CSS selector, and could take XPath over the parsed page too.
- **Our own CSV reader, when streams come (Q663).** `Extract csv=` reads RFC 4180 with a reader of its own, from text already in memory. When Meep handles stream types, so a large file or a response is read as it arrives rather than held whole, revisit it: either make our reader read from a stream, or use Sep (MIT), which does and is very fast.

## Watch

- **A `Renamed` event (Q473 in `Chat/watch.md`).** A rename is reported as a `Deleted` and a `Created`. A `Renamed` event with `OldPath` could come later, for following a file by identity; the system's rename events don't pair reliably across folders, or at all on some file systems, so it would need a fallback, such as matching a deleted and a created file's size and time. Left for later, 7 December 2026.

## Memory

- **ReadyToRun on a Pi Zero 2 W (`Chat/memory.md`).** .NET 11 runs no precompiled code on Linux arm64 without ARMv8.1's LSE atomics, so on the Zero's Cortex-A53 every method is jitted: 8,900 at idle against the Mac's 1,500. This is so with the 11.0.1 runtime, and with Meep's assemblies compiled by crossgen2 for `armv8-a`. Try again with each servicing release, and find out whether it's meant to apply to code compiled for `armv8-a`. Precompiled code there would save about 7–10 MB, and much of the 4.5 s start. Noted 9 December 2026.

## Databases

- **Adding a property to a built-in message type (sql.md, Q775).** A table Meep made for a type has a column for each property it had then, and storing a message with a property the table has no column for is an error. So after the first release, a property added to a built-in message type breaks every `Insert` into tables Meep made for that type. Before the first release, decide whether each such change gets a note in the release's changes with the `ALTER TABLE` to run, or Meep adds the column itself to tables it made (which needs a note of which tables those are). Raised 20 December 2026.
- **Engines other than SQLite (Q781).** Column types are pluggable (`ColumnTypes`, Q767), and a plugin's value types can say how they're stored (`[StoredBy]`, Q782); the rest waits for a first engine plugin, probably PostgreSQL, as inflections of the four verbs chosen by the address. Then lift what isn't SQLite's (`MessageValues`, `RowValues`, the batch's transaction) into the SDK. Raised 20 December 2026.
- **`redact=` on Insert (Q779).** Secret headers are left out of what's stored as JSON, as `Record` leaves them out. Add `redact=` as `Record` has, if someone needs to leave out more or keep them. Raised 20 December 2026.

## Verbs to come

- **`Analyse` (alias `Analyze`): what's in an image.** Asked for 5 December 2026, for the camera in idea 7 (`Chat/ideas.md`, "A camera"). It takes an `Image` and emits what a detector such as YOLO finds: each object's class, confidence and box, with the image's size, so `Where` can ask for a `train` inside a region drawn round a platform. To settle when it's designed:
  - **Who does the work,** one inflection each: ONNX Runtime on the CPU (a NuGet package with builds for Linux on arm64); a Hailo AI HAT on a Pi 5; or the Raspberry Pi AI Camera (IMX500), which runs the model on the sensor and gives detections with each frame, so `Analyse` only reads them.
  - **Licences.** Ultralytics' YOLO models (YOLOv8, YOLO11) are AGPL-3.0, and so are models trained with them. Decided 5 December 2026: YOLO inflections go in a plugin with a repository of its own, under a matching licence, and Meep itself stays MIT. A model file is loaded from where you put it. YOLOX and RF-DETR's Nano to Large sizes are Apache-2.0, if Meep itself ever ships a default.
  - **Speed.** A nano-sized model on a Pi Zero 2 W is likely to take a second or more a frame (to be measured). So the Zero sends frames over `meep://` to a daemon on a faster machine, which analyses them and sends the results back or acts on them itself: two pipelines, written out in Meeplang (idea 9 in `Chat/ideas.md`). Decided 5 December 2026; it waits for the message codec from `Record` and `Replay`.
  - **Classes of your own.** `train` is in COCO, the dataset most detectors are trained on, so detecting a train works out of the box. Telling an aggregate wagon from a passenger carriage needs fine-tuning on frames from the camera itself, and `Record` can collect them.
  - **Trust.** What it emits is still outside input (`[Untrusted]`): a label is chosen by whatever stands in front of the camera.

## Plugins

From `docs/Design/Chat/nuget-feeds.md`, 10 December 2026.

- **Feeds that need signing in (Q624).** `meep feeds` takes `https://` feeds and folders, without credentials, so GitHub Packages or Azure Artifacts can only be used by syncing them into a folder. Decide where Meep keeps secrets such as feed tokens once, then read them for feeds that need them.
- **A feed on the `#plugin` line (Q623).** Not built: a machine's feeds are its own. Revisit if pipelines shared between machines need to say where their plugins come from.
- **Project and item templates for plugins.** A `dotnet new meep-plugin` template (project, sample pipeline, signing and packing set up, tests) and a `meep-verb` item template for each role. Needs `Meep2.SDK` published as a package first, and a `Meep2.Testing` package for `TestRun`; `meep new plugin` could run it and set up signing. Discussed 10 December 2026, left for later.

## Choices

From `docs/Design/Chat/enums.md`, 28 December 2026.

- **Unreadable messages as errors (Q932).** A message with a choice this version doesn't know arrives as a stub, and the Replay or Listen says why in the log. Decide with the sensitivity levels whether one should be an `ErrorMessage`, or stop there, since an unreadable level shouldn't let a message by.
