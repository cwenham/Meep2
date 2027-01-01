# Verbs and inflections

The verbs Meeplang has so far, as of 19 December 2026, from the `[Verb]` attributes in `src/Meep2.Modules`, and the security verbs `Verify`, `Parse`, `Authorise` and `Revoke`, which the runtime provides itself (`src/Meep2.Runtime/Verifying`), since only the runtime may make a verification, and the others work with the trust store beside it. A verb with more than one inflection has a class for each. The runtime picks one by the message's type or by the parameters (usually the address's scheme), and `Verb.Inflection` names one directly, as in `Fetch.HTTP`.

Parameters are written in kebab case (`max-size`, `save-every`). The positional parameter, written straight after the verb without a name, is shown in the Positional column.

## Summary

| Verb | Inflections | Kind | Role |
|---|---|---|---|
| Interval | — | Source | source |
| Read | — | Source | source |
| Watch | — (one at the start of a line, one that takes messages) | Source, or Inflection | source |
| Listen | HTTP, Meep, TCP, WebSocket | Source | inlet (declared) |
| Replay | — | Source | inlet (declared) |
| Fetch | HTTP, File, Event | Inflection | step |
| Extract | JSON, Split, Regex, CSV, XPath | Inflection | step |
| Enumerate | — | Inflection | step |
| Where | — | Filter (emits its input) | filter (declared) |
| Changed | — | Filter (emits its input, and `Gone` with `per`) | filter (declared) |
| Tap | — | Emits its input | tap (declared) |
| Mark | — | Emits its input | step |
| Batch | — | Inflection | step |
| Zip | — | Inflection | step |
| Expect | — | Inflection | step |
| Distribute | — | Routes its input | router |
| Change | — | Inflection | step |
| Check | — | Inflection | step |
| Learn | — | Emits its input | step |
| Classify | — | Inflection | step |
| Run | — | Inflection, and emits its input | step |
| Render | — | Inflection | step |
| Forget | — | Emits its input | step |
| Query | — | Inflection | step |
| Insert | — | Passthrough | outlet (declared) |
| Update | — | Passthrough | outlet (declared) |
| Delete | — | Passthrough | outlet (declared) |
| Audit | — | Inflection | step |
| Verify | Credential, Certificate, Permission | Inflection | step |
| Parse | Text | Inflection | step |
| Authorise (or Authorize) | Permission, Certificate, Authority | Inflection | step |
| Revoke | Credential, Grant, Certificate | Emits its input | step |
| WriteLine | — | Passthrough | outlet (declared) |
| Save | — | Passthrough | outlet (declared) |
| Record | — | Passthrough | outlet (declared) |
| Send | Reply, Broadcast, HTTP, Meep, TCP, WebSocket | Passthrough | outlet (declared) |
| Confirm | — | Emits its input | step |
| Ack | — | Emits its input | step |
| Reject | — | Emits its input | step |

39 verbs, 61 inflections in all, counting `Authorise` and `Authorize` once. Plugins add more: MeepQ, for example, adds `Listen.RabbitMQ` and `Send.RabbitMQ`, which `Confirm`, `Ack` and `Reject` work with.

Verbs that touch the machine need Meep's own permissions, which every pipeline you run holds unless it starts with less: see [Meep's own permissions](#meeps-own-permissions).

The role says what a verb does with messages, so tools can show it without knowing its name: a source makes messages itself, an inlet receives them from outside, a filter passes on some of what it receives, an outlet sends messages out of the pipeline, a tap receives another module's messages without being indented under it, a router spreads messages over copies of a branch, and a step is anything else. Sources, routers and steps are worked out from the class, and the rest declared with `[Role]`. See [Roles](writing-verbs.md#roles) in the guide to writing verbs.

## Sources

### Interval
Emits a `Tick` every period, or at the times a schedule names, until stopped or until it has emitted `count` ticks. Can be reconfigured while running. See [interval-calendar.md](Design/Chat/interval-calendar.md) for the design.

- Positional: `schedule`: a period, as in `Interval 5m`, which ticks straight away and then every period; or a schedule in quotes, as in `Interval "07:00 on weekdays"`, which waits for the first time it names.
- Parameters: `count`, `count-start`, `payload`, `range`, `seed`, `missed`, `missed-within`, `zone`
- `payload=` puts text in each tick, or a new UUID (GUID) in each tick when written as a keyword: `UUID` for version 7, or `UUIDv1`, `UUIDv4`, `UUIDv6` or `UUIDv7` for another version. Keywords are case-insensitive; any other text, even one that starts with UUID, is put in each tick as written. Versions 2, 3, 5 and 8 can't be chosen this way: version 2 is obsolete, versions 3 and 5 need a namespace and a name, and version 8 is for a layout of the maker's own.
- `payload=RandomInt` puts a random whole number in each tick, and `payload=RandomFloat` a random decimal number. `range=x..y` constrains it to x through y, both ends included: without it, `RandomInt` uses -2147483648 to 2147483647 and `RandomFloat` uses 0 to 1. `seed=` gives a decimal number for the same sequence every time, or `"now"` to use the current UTC time; without it a seed is chosen at random. Both `range=` and `seed=` are only allowed with `RandomInt` or `RandomFloat`.
- Emits: `Tick` (`Count`, `Payload`, `Due`), where `Due` is when the tick was due, in UTC: a tick emitted late, as after a restart, says which time it stands for.
- A schedule's clauses can come in any order, each once, and words can be in any case:

  | Clause | Examples |
  |---|---|
  | `every …` | `every day`, `every week`, `every other Thursday`, `every 2 weeks`, `every 3rd month`, `every weekday`, `every 15m`, `every 2 hours`; `daily` is `every day` |
  | `at …` | `at 07:00`, `at 7am`, `at 10:30pm`, `at noon`, `at 07:00 and 19:00`; a time first needs no `at`, as in `07:00 on weekdays` |
  | `on …` | `on weekdays`, `on weekends`, `on Mon, Wed and Fri`, `on the 1st and 15th`, `on the last day of the month`, `on the first Monday`, `on the last Friday`; days named first need no `on` |
  | `in …` | `in December`, `in Jun, Jul and Aug` |
  | `between … and …` | `every 15m between 09:00 and 17:00`: a window for a step, both ends included. It can't cross midnight: write two Intervals, one for each side, each with the days it's for |
  | `from …` (or `beginning`, `starting`) | `from 2027-01-01`, `from Jan 1st, 2027`, `from 1 January 2027` |
  | `until …` (or `ending`) | `until 2027-06-30`: the last day it can tick; then it finishes |

- A schedule with no time of day, and no step such as `every 15m`, ticks at midnight. A step counts from midnight, or from the start of its window, so `every 15m` ticks at :00, :15, :30 and :45. Counted in weeks, months or years without naming days, it ticks on the day it starts counting from: `every 2 weeks at 10:00` on the same day of the week.
- "Every other" and the like count from the first time on or after `from`: `every other Thursday from Jan 1st, 2027` ticks on 7 January, then 21 January. Without `from`, from its first tick after it was first started, kept in its saved state.
- Weeks run Monday to Sunday unless `week-start` under `defaults` names another day, as in `week-start = sunday`. It matters to comparisons of days, as in [`msg.Created.DayOfWeek < friday`](expressions.md#choices), and to a schedule counted every two or more weeks that names days either side of the start: starting on Monday, `every other week on Sun and Mon` puts that Sunday and Monday in different weeks; starting on Sunday, `every other weekend` ticks on a Sunday and the Saturday after. Where it matters, the hover and `meep check` say where weeks start.
- Times are in the daemon's time zone unless `zone=` names one, as `zone=UTC` or `zone="Europe/London"`. When the clocks go forward, a time they skip ticks at the first time after it that does happen; when they go back, a time that happens twice ticks the first time. A step such as `every 15m` is elapsed time, and carries on every 15 minutes through a change.
- Dates are written year first (`2027-01-01`) or with the month's name; numeric dates such as `01/02/2027` are refused, since they mean different days in different countries. `Interval 07:00` is refused too: unquoted, it would be a period of seven hours.
- Hovering on an Interval in the editor shows the next three times it will tick, and `meep check` prints them; the pipeline drawing shows a short form, such as `07:00 Mon–Fri`. When a schedule starts, and after a change to it, it says what it waits for, as "Interval #1 waits until Mon 21 Dec 07:00 (Europe/London)": `meep run` prints it and the daemon logs it. One past its `until` says it won't tick again.
- Where the pipeline's state is saved (see [Saved state](#saved-state)), a restart carries on the same count and schedule. `missed=` says what happens to the ticks due while it wasn't running: `one` (the default) emits one tick at once, numbered as if none were missed; `skip` carries on with the next tick due; `all` emits every tick missed, at once, up to 1,000. `missed-within=` leaves out ticks due longer ago than it, so `missed-within=1h` doesn't turn the lights on hours late. Either way the next tick keeps the old schedule's timing. One that had reached its `count` stays finished.
- A new period or schedule taken while it runs carries on the count; a new schedule works out its next time afresh from now. Changing between a period and a schedule starts it again.
- Examples: `Interval 500ms count=3`, `Interval "07:00 on weekdays"`, `Interval "every other Thursday at 10am from Jan 1st, 2027" payload="bins"`, `Interval "every 15m between 09:00 and 17:00 on weekdays" zone="Europe/London"`, `Interval 5s payload=UUID`, `Interval 10m payload=UUIDv7`, `Interval 1s payload=RandomInt range=1..6 seed=42`, `Interval 1s payload=RandomFloat range=-0.5..0.5 seed="now"`

### Read
Reads a text file once and emits it as `FileText`.

- Positional: `path`
- Example: `Read "~/notes.txt"`
- Needs: `meep.files.read` for the file, held by the pipeline. Without it, Read emits a `PermissionDenied` and stops.

### Watch
Watches files, and emits a `FileEvent` when one is created, changed or deleted. With `existing=true` it also emits one for each file there when it starts, and with `existing=changed`, one for each that changed since it was last dealt with. It can also [take messages](#watch-taking-messages) that say what to watch. See [watch.md](Design/Chat/watch.md) and [changed.md](Design/Chat/changed.md) for the design.

- Positional: `path`: a file, a folder (every file under it), or a pattern written as a file scope is (see [Scopes](#meeps-own-permissions)): `*` for any run of characters in a name, `?` for any one, and a part that is only `**` for any number of folders.
- Parameters: `existing` (`false`, `true` or `changed`), `settle` (`1s`), `max-wait` (`30s`), `poll`, `hidden` (`false`), `limit` (`100000`)
- Example: `Watch "~/.claude/projects/**/*.jsonl" existing=true`
- Emits: `FileEvent` (`Path`, `Event`, `Size`, `Modified`, `Relative`, `Name`), where `Event` is `Found`, `Created`, `Changed` or `Deleted` (one of a [set of choices](expressions.md#choices): `Where msg.Event != deleted`). `Relative` is the path from the folder watched, `Name` the file's name. A deleted file's `Size` and `Modified` are as last seen. Times are in UTC.
- Needs: `meep.files.read` for the folder it watches (the pattern's start, up to its first wildcard), held by the pipeline, or it emits a `PermissionDenied` and stops; and for each file, by its real path, or the file is left out without a word. So `#holds` can keep a Watch out of a folder inside the one it watches, and a link can't lead it elsewhere.
- A file is looked at once it has been quiet for `settle=`, and its size and time of last change compared with what was seen before, so a burst of writes is one `Changed`, and an event that changed nothing is nothing. A file written to all the time is looked at once `max-wait=` has passed since its first event.
- A rename or a move is a `Deleted` for the old path and a `Created` for the new. A folder moved in reports each file in it as `Created`; one moved away, each as `Deleted`. Folders themselves aren't reported.
- When the system says events were lost, and every `poll=` if set, every file is looked at again; only what changed is reported. Use `poll=` on file systems that don't send events, such as some network shares.
- Files and folders whose names start with `.` are left out below the folder watched, unless `hidden=true`. The temporary files `Save mode=overwrite` makes are always left out. A path written without wildcards, or a folder named before the first wildcard, is watched whatever its name. Links to folders aren't followed.
- The folder watched must be there when it starts, or it emits an error and stops. A single file named without wildcards needn't be there yet, but its folder must.
- `limit=` is how many files it watches at once. Past it, it says so once, as an error, and watches no more until some are deleted.
- What it emits isn't text from outside, as `Read`'s isn't, but file names in a folder others write to are theirs to choose: write `@trust=none` on such a Watch.
- With `existing=false` or `true`, nothing is saved: a pipeline started again knows nothing of what changed while it was stopped.

**Only what changed: `existing=changed`.** Watch remembers each file's `Size` and `Modified` once everything made from its event has finished without an error. When the pipeline starts again, it reports only the files that differ:

```
Watch "~/invoices/*.csv" existing=changed
    Fetch
        Save "~/filed/{fam.Watch.Name}"
```

- At the start, `Event` is `Found` for a file it doesn't know, `Changed` for one that differs, and `Deleted` for one that has gone. So the first start reports every file, as `existing=true` does.
- A file whose work failed, was dropped from a full buffer or was cut short when the pipeline stopped isn't remembered, so it's reported again at the next start. It isn't tried again while the pipeline runs, unless it changes.
- It needs [saved state](#saved-state): the daemon, or `meep run --state`. Without it, it says at the start that it will remember nothing between runs.
- When the pattern changes, files it no longer matches are remembered for 30 days, in case it's changed back, and aren't reported `Deleted`. They're the first to go when `limit=` is reached.
- What it remembers follows it when the pipeline's text is edited, even when it moves to another line, or starts or stops taking messages.
- It can't be used in a [merged](#merging) pipeline without `@state=local`, as each machine's files are its own.

#### Watch, taking messages
Under another module, or fed by `+` lines, `Watch` takes messages that say what to watch, or which files have been dealt with. Its `path` is then optional: without one, it watches only what messages add.

```
Read "~/projects.json"
    Extract "$.folders[*]"
        Watch add="{msg}/**/*.md" existing=changed
            Fetch
                Save "~/notes/{fam.Watch.Name}"
```

- Parameters: those above, and `add`, `remove`, `done` and `not-done`, of which it needs at least one. Each is worked out for each message, as a path or a list of them. A message with no such value does nothing for it.
- `add=` watches a file, folder or pattern as well, and `remove=` stops watching one a message added, written as it was then. It can't take away the pipeline's own `path`.
- `done=` remembers files as dealt with, and `not-done=` forgets them, so they're reported again at once. Both need `existing=changed`. Each takes a path, or something with a `Path`, such as a `FileEvent` or what `meep.stat` returns: with a `Size` and `Modified`, the file is remembered as it was then, and otherwise as it is now. Folders aren't taken.
- Needs: `meep.files.read` for each path, held by the message that names it. A message naming any path it may not read is refused whole. Text from outside can't choose a path unless `@trust` says so.
- It keeps the pipeline running, as a source does.
- Added paths are saved with the message that added them, and its credentials are checked again when they're taken back after a restart. One that has since expired or been revoked no longer counts. Up to `key-limit` paths can be added.

### Listen
Receives messages from the network: HTTP, TCP and WebSocket each with a lease so `Send` can reply, and Meep from another daemon's `Send`. Chosen by the address's scheme. HTTP, TCP and WebSocket can be reconfigured while running.

| Inflection | Addresses | Emits | Parameters |
|---|---|---|---|
| HTTP | `http://`, `https://` | `HttpRequest` | `certificate`, `key`, `client-certificate`, `max-size`, `stream`, `default-status`, `default-reply`, `signature` |
| Meep | `meep://` | the messages another daemon sent, as they were | `certificate`, `key`, `window`, `max-size`, `remember`, `lossless`, `ping` |
| TCP | `tcp://` | `TcpMessage`; `TcpConnected`/`TcpDisconnected` with `connections` | `end`, `length`, `challenge`, `connections`, `max-size` |
| WebSocket | `ws://`, `wss://` | `WebSocketText`, `WebSocketBinary`; `WebSocketConnected`/`WebSocketDisconnected` with `connections` | `certificate`, `key`, `client-certificate`, `challenge`, `origins`, `connections`, `max-size`, `ping`, `idle-timeout`, `max-queued` |

- Positional: `url`
- Example: `Listen "ws://0.0.0.0:8080/chat/" as Room`
- Needs: `meep.network.listen` for its host and port, as written (`0.0.0.0:8080`), held by the pipeline, and for https, `meep.files.read` for its certificate and key. Without them, the Listen emits a `PermissionDenied` and stops, before it binds.
- `signature=required` on an HTTP Listen refuses, with 401, a request that has no `Signature-Input`, `Signature` and `Meep-Credential`, before it reaches the pipeline, and counts it as `denied`. It only keeps anonymous requests out; `Verify` still checks the signature and the credential. `signature=optional`, the default, lets every request in.
- `certificate=` on a Listen is a PEM file, with its key in it or in `key=`, or a PKCS#12 file (`.pfx` or `.p12`) without a password. The file may also have the certificates between the Listen's own and its root, as a public authority's full chain does, with the Listen's own first in a PEM file. Listen sends them all, so a client that trusts only the root can check it.
- `client-certificate=optional` or `required` on an https:// or wss:// Listen asks clients for a certificate (mutual TLS); `required` refuses, in the TLS handshake, a client without one. Listen takes any certificate: each request, or each message from a WebSocket, descends from the client's certificate, marked as proven by TLS (a mark only Meep can make), and `Verify` without `from=` checks it against the trust store's `roots/`, with `Proof` `Tls`. Listens sharing an address and port must agree on it.
- `challenge=required` or `optional` on a TCP or WebSocket Listen challenges each connection to prove who opened it: Listen sends `MEEP-CHALLENGE 1 <nonce>`, and the client answers `MEEP-PROOF 1 <address> <credential> <signature>`, an SSH signature in the `meep-connection` namespace over the nonce, the address it connected to and, under TLS (wss://), the SHA-256 of the server's certificate, which ties the answer to this server. Every message from a connection that answered descends from its `ConnectionProof`, so `Verify` without `from=` checks it, once for the connection, with `Proof` `Connection`. A challenge can be answered only once, within a minute. `required` closes a connection whose first message isn't an answer, counts it as `denied`, and notes it in the log, without sending anything into the pipeline; `optional` takes it as an ordinary message. Over ws:// and tcp://, someone in the middle could take a connection over after it answered, and `Verify` notes that. `Send` with `credential=` and `identity=` answers for you; see [the challenge's protocol](clients.md#the-connection-challenge).
- `Listen "meep:///Frames"` is an inbox on the daemon's own `listen` address, at `/meep/Frames`; `Listen "meep://:7390/Frames"` listens on a port of its own (any network), and `meep://127.0.0.1:7390/Frames` on one address. Another daemon sends to it with `Send "meep://host/Frames"`. Inbox names are letters, digits, `-`, `_` and `.`; those starting with `@` are kept for the daemon. See [meep-transport.md](Design/Chat/state-management/meep-transport.md) for the design.
- A Meep Listen challenges each connection, and the sending daemon's credential must verify against this trust store and hold `meep.peer.send` for the inbox (`meep.peer.send:Frames`) before anything is read. It then answers the sender's challenge with this daemon's peer identity, which `meep peer add` or `meep trust peer` makes. Its own port needs `meep.network.listen`; the daemon's address needs nothing more.
- Each message arrives as the message that was sent, emitted by the Listen, with the ancestors the pipeline names in `fam.X` (which may be modules of the sending pipeline) and stubs for the rest. Each descends from the Listen's proof of the connection, so `Verify` without `from=` checks the sending daemon's credential. Verifications made on the other daemon aren't believed here; its connection proofs and TLS certificates are only if its credential holds `meep.peer.vouch`.
- What a peer sends is [text from outside](#meeps-own-permissions), as with any Listen: it can run the pipeline's scripts and trigger what's named in full, but can't choose a file or a host, or pass a gate, unless `@trust` or a `Verify` says so. What the sending pipeline itself brought in from outside, or narrowed with `@trust`, stays narrowed here, even under `@trust=all`.
- A Meep Listen takes each message once: it remembers the IDs of the last `remember=` (16,384) it took, from any sender, and acknowledges and drops one that comes again. It takes each sender's in the order sent, though that isn't promised. It acknowledges one once the modules under it have room for it, so a slow pipeline slows the sender instead of dropping messages. Further down, a full buffer drops its oldest, as with any Listen, unless `lossless=true`: then every module below waits for room in the one below it, and nothing is dropped on this side. Use it only where nothing else feeds those modules, since a timer joined to the same branch would have everything it sends held while they wait. `window=` (256) is how many a sender may send ahead. A message that arrives with no time left is dropped, and noted.
- HTTP and WebSocket Listens tell a client that asks with `Meep-Host: ?` the daemon's ID only if it's on this machine or a private address, unless the daemon's settings have `meep-host-public = true` (or `meep run` or `meep daemon` is given `--meep-host-public`). An origin a client gives is counted as it says; it's a claim, not proof.

### Replay
Emits the messages a recording holds, as `Record` recorded them: each with its recorded ID, time, content and family. See [record-replay.md](Design/Chat/state-management/record-replay.md) for the design.

- Positional: `path`. A `*` or `?` in the file's name replays every recording it matches, in the order they started.
- Parameters: `speed` (`1`, as recorded, by default; `10`, ten times as fast; `max`, as fast as the pipeline takes them), `from` and `to` (times, in UTC unless they say otherwise)
- Example: `Replay "~/recordings/orders-2026-12-04.meeprec" speed=10`
- Needs: `meep.files.read` for each recording, held by the pipeline.
- Each message keeps its recorded ID and `Created`. It's stamped as Replay's, and its ancestors keep the modules that emitted them, so `fam` reaches them as it did, even by names this pipeline has no module for. Its recorded lifetime starts again when it's replayed. A type that isn't loaded here, such as a plugin's, replays as a dynamic message, so `msg.Total` still reads its field. One that can't be made here, such as a message with a [choice](expressions.md#choices) only a later version of Meep has, replays as a stub with no content, and the Replay says why. A replayed error is an error again.
- What it replays is [text from outside](#meeps-own-permissions), as what a Listen receives is: it can trigger what's named in full, such as `Save "~/replayed.log"`, but can't choose a file or a host, or pass a gate, unless `@trust` or a `Verify` under it says so. `@trust` on the Replay takes the place of the `@trust` of the module each message was recorded from. What a module further up narrowed stays narrowed, even under `@trust=all`.
- A recording signed by a daemon this machine trusts to sign recordings (`Record sign=true`) is also believed about what can't be checked again: which challenges its Listens issued, and which client certificates TLS proved. Credentials and grants are always checked again, against today's trust store. Dates are checked against today.
- A recording cut short replays up to the cut, then emits an error naming the file. So does one tampered with, or whose signature doesn't hold. The next file carries on.
- Gaps between recordings are kept at `speed=1`. Use `speed=max` to skip them.
- Nothing it replays is dropped: below a Replay, a full buffer holds what comes, and the module above it waits for room before it takes another message, so a slow module further down slows the replay instead of losing messages. A module fed by a Replay and by live input too holds everything that comes.
- `meep run --replay <file.meeprec> <pipeline.meep>` runs a pipeline on a recording instead of writing a Replay into it. Each module whose messages were recorded is stood in for by the recording, found by matching the recording's pipeline text against this one, as a live change matches modules, so a version that renamed or moved a module still gets its input. Sources that weren't recorded, such as an `Interval`, run on the recording's clock; inlets that weren't, such as a `Listen`, don't run. The pipeline stops once everything has been replayed and dealt with.
- `meep run --dry` (with or without `--replay`) stubs every outlet and `Run`: instead of acting, each writes what it would have done, and emits a `WouldHave` (`Module`, `Target`, `Input`, `Refused`). `Fetch` still fetches; `--dry=all` stubs it too.
- Save, Record, Send and Fetch say what they'd really act on, worked out as they would: Save's file with `root=` and `~` applied, and Send's address. A stub stands behind the gates its module would, and checks what the module would check for the message, such as `meep.files.write` for the file: one that would be refused says so, and why, as `Save #3 would have been refused, for /srv/out/alice.txt: …`. So a pending version run dry shows the permissions it lacks.
- `meep replay <file.meeprec>` says what a recording holds, and who signed it. `meep replay --print` writes its messages as JSON, one a line, for `jq`.

## Getting and reshaping data

### Fetch
Fetches something for each message it receives.

| Inflection | Addresses | Emits | Parameters |
|---|---|---|---|
| HTTP | `http://`, `https://` (GET) | `HttpResponse` | `timeout`, `stream`, `max-size` |
| File | file paths, `file://` | `FileText` | `timeout`, `max-size`, `root`, `any-path` |
| Event | none: the file a `FileEvent` names | `FileText` | `timeout`, `max-size`, `root` |

- Positional: `url`
- Example: `Fetch "https://api.example.com/stops/{msg.StopId}"`
- Needs: `meep.network.send` for the host and port (HTTP), checked again for every redirect it follows, or `meep.files.read` for the file (File). A message that doesn't hold it becomes a `PermissionDenied`.
- What a `{msg…}` hole gives can't make a file path absolute, start it with `~`, climb out of its folder with `..`, or be part of a `file://` address, unless `any-path=true`. So `Fetch "~/stops/{msg.Name}.json"` reads only files in `~/stops`, whatever the message says. Holes that don't read the message, such as constants, aren't limited.
- With no address, under a `Watch`, it reads the file each `FileEvent` names, wherever it is, with no `any-path=true`. It makes nothing of a `Deleted` event.
- `root=` keeps every path inside a folder: relative paths start from it, and a path that leads anywhere else becomes an error. A Fetch with `root=` only reads files.
- HTTP Fetches (and Sends) tell where a message comes from, or ask whether the other end is Meep, and `meep://` Sends say which Send they are, only to hosts the daemon's `meep-hosts` names, this machine, and hosts on private addresses. An API on the internet hears nothing about the pipeline calling it. Private means this machine, 10/8, 172.16/12, 192.168/16, link-local, and IPv6's unique-local range; a name is private if every address it has is. The range carriers share, 100.64/10, isn't, though Tailscale gives its machines addresses there: name those in `meep-hosts`, or for `meep run`, with `--meep-hosts`, as in `--meep-hosts studio.local,10.0.0.5:8080`.
- **A proxy isn't used to reach this machine.** HTTP and WebSocket requests go through the proxy that `http_proxy`, `https_proxy` and `no_proxy`, or the system's settings, name. (One allowed only by `meep.network.send:public` or `:private` [uses no proxy](#meeps-own-permissions).) But `localhost`, any name ending in `.localhost`, and the loopback addresses are always connected to directly, after a redirect too, whether or not `no_proxy` lists them. That goes for Fetch, Send, a script's `meep.fetch`, plugins, telemetry, and pipelines, includes and plugins from a URL. Everywhere else, the proxy can read what's sent to an `http://` address, but only the host and port of an `https://` one.

### Extract
Takes a message's text apart and emits a message for each piece it finds, in order, each descended from the message it came from. Which way it reads the text is chosen by what the line gives: a JSONPath, or `split=`, `regex=`, `xpath=` or `csv=`. Give one; to read text two ways, put one Extract under another. See [extract.md](Design/Chat/extract.md) for the design.

| Inflection | Written | Emits, one for each |
|---|---|---|
| JSON | `Extract "$.departures[*]"` | `JsonMessage`: value the JSONPath matches; `$` is the whole value |
| Split | `Extract split=lines`, `Extract split=","` | `TextPart` (`Text`, `Index`): piece between separators |
| Regex | `Extract regex='(?<level>\w+): (?<text>.*)'` | `RegexMatch`: match, its groups as members |
| CSV | `Extract csv=","`, `Extract csv="\t" header=false` | `CsvRow`: row after the header, its fields as members |
| XPath | `Extract xpath="/rss/channel/item"` | `XmlNode`: node the query finds |

- Parameters: `from` (all); `skip-empty` (`true`, Split); `timeout` (`1s`), `engine` (`backtracking`, Regex); `header` (`true`), `quote` (`"`, CSV); `namespaces`, `max-size` (`16MB`, XPath).
- `from=` reads an expression's value instead of the whole message, for each message: `Extract regex='(?<year>\d{4})' from=msg.Date` under a CSV, or `Extract "$.items[*]" from=msg.body`, where JSON is read as it is. Nothing is extracted when it's null.
- Every piece has an `Index`, counting from 0, so `Where msg.Index > 0` skips the first. `TextPart`, `RegexMatch` and `CsvRow` refer to the text they came from rather than copying it, so splitting a large text doesn't copy it.
- Extract waits for room in the modules under it before each piece, so a text that becomes thousands of messages doesn't make a slow module drop any.
- **JSON** reads JSON as before; a `JsonMessage` is read as it is. JSON lines are split first: `Extract split=lines`, then `Extract "$"` under it.
- **Split.** `split=lines` splits at any line end, `\r\n`, `\n` or `\r`; any other text, of one or more characters, splits at itself (`"\t"`, `" | "`, `"\n\n"`). Empty pieces are left out unless `skip-empty=false`. A line end at the very end of the text makes no empty last piece. Pieces keep their spaces: `msg.Text.Trim()` takes them off.
- **Regex.** Write the pattern in single quotes, so a backslash is itself, and its flags inside it: `(?i)` to ignore case, `(?m)` for `^` and `$` at each line, `(?s)` for `.` to match line ends. It emits each match in the text. Named groups are members, matched ignoring case (`msg.level`), and every group is there by number (`msg[1]`), where `msg[0]` is the whole match; .NET numbers the groups without names first. A group that didn't take part is null. `RegexMatch` also has `Text` (the match), `Position` (where it starts) and `Count` (groups). A mistake in the pattern is reported when the pipeline loads.
- Text from outside can make a pattern that matches the same text many ways take minutes, so each message gets `timeout=`: past it, Extract emits an error for that message and goes on. `engine=linear` uses .NET's other engine, which finds any one match in time proportional to the text, but has no lookarounds or back-references, for patterns on text nobody vouches for.
- **`timeout=` and the two engines.** With the usual engine, `timeout=` is the longest it may take to find each match, and a search that passes it is stopped. With `engine=linear` it's the longest all the searches of one message may take together, not counting time spent waiting for the modules below. It's checked before looking for each next match, so a search under way is finished and what it finds is emitted. If the time is up, Extract then emits an error saying how many matches it found and that the rest of the text wasn't searched. Set it longer for a text of many megabytes with a great many matches.
- **CSV.** `csv=` is the character between fields. Fields may be quoted, with a quote doubled inside one, and a quoted field may hold separators and line ends (RFC 4180). With a header, fields are members by its names, matched ignoring case (`msg.Zone`, `msg['Station code']` in a hole); without, by position only (`msg[0]`). A name used twice becomes `Name`, `Name 2`; an empty one is reached only by position. A row shorter than the header has nulls for the rest; a longer one has the rest by position. `CsvRow` also has `Text` (the row as written) and `Count`, but a column of the same name, or called `Id` or `Created`, comes first, as a JSON member does (Q768); `{msg}` is still the row as written. Every field is text, so compare it with text: `msg.Zone == "1"`. Empty lines aren't rows, and a byte-order mark is skipped. A quote that's never closed is an error naming the row.
- **XPath** reads XPath 1.0. An element's child elements are members by name (`msg.title`, the text of the first) and its attributes by `@` and name (`msg['@href']` in a hole), matched exactly. `XmlNode` also has `Text`, `Xml` (the node as XML) and `Name`. A query that gives a number, text, or true or false, such as `count(//item)`, emits one `XmlNode` with that `Value`.
- Elements in a namespace are reached only with a prefix, which `namespaces=` gives: `Extract xpath="/a:feed/a:entry" namespaces="a=http://www.w3.org/2005/Atom"`. When a query finds nothing in a document whose elements are in a namespace without a prefix, Extract says once how to reach them.
- XML with a DTD is refused, and nothing outside the text is fetched, so a document can't read files or grow without end; nor is one longer than `max-size=` read. HTML isn't XML, so most web pages can't be read this way.
- Example: `Extract split=lines`, then under it `Extract regex='^(?<time>\S+) (?<level>\w+) (?<text>.*)$'`

### Enumerate
Emits an item from a book in the library for each message it receives, or every item with `all=true`. Each item is a `BookItem` (`Book`, `Index`, `Text`), or the book's own kind of item with fields of its own, such as a `TarotCard`'s `Suit`, which the loader checks below it. Without `index` it steps through the book in order; the index counts from 0 and wraps round both ways. Book names are matched ignoring case. Plugins add more with `[LibraryBook]`. With `all=true`, the loader warns if a module after it has too small a buffer for the book.

| Book | Items | Looked up by |
|---|---|---|
| Lorem Ipsum, Common Passwords, Common Last Names, Countries, Reindeer, Encodings | text | text |
| ISO 3166 | `Name`, `Code` (249 countries and territories) | code or name |
| US States | `Name`, `Abbreviation` | abbreviation or name |
| Subdivisions | `Name`, `Code`, `Country`, `Type`, `Within`, `Level`: every country's in ISO 3166-2 (5,045), by country and level; Crimea and Sevastopol are Ukraine's, and Taiwan's are its own | code or name |
| Cities | `Name`, `AsciiName`, `Country`, `Subdivision`, `Population`, `Latitude`, `Longitude`, `TimeZone`, `GeoNameId`: places of 15,000 people or more (34,295, from GeoNames), largest first | name |
| Rivers | `Name`, `Length` (km), `Countries`, `Mouth`, `Wikidata`: rivers of 100 km or more (7,011, from Wikidata), longest first | name or Wikidata ID |
| Tarot | `Name`, `Number`, `Arcana`, `Suit`, `Rank` (78 cards, Rider–Waite–Smith order) | name |
| I Ching | `Name` (pinyin), `Number`, `Chinese`, `English`, `Symbol`, `Lines`, `Upper`, `Lower` (64 hexagrams, King Wen's order) | any of its names |
| Fibonacci | `Value`, F(0) to F(4,786) | position |
| Primes | `Value`, from 2, without end | position; `.Contains(n)` tests a number |
| Moon Phases | `Phase`, `Time`, `Illumination`, `Age`, `Elongation`: new moons, quarters and full moons without end either way, item 0 the new moon of 6 January 2000 | position, or a time for the Moon then |
| Root Certificates | `Subject`, `Issuer`, `NotBefore`, `NotAfter`, `SerialNumber`, `Thumbprint`, `KeyAlgorithm`, `KeySize`, `KeyHash`, `Revoked`, `RevokedBy`, `Der`: the roots this machine trusts, for audits | thumbprint or key hash |
| CA Certificates | as Root Certificates, with `Owner` and `IssuedBy`: every intermediate disclosed to CCADB under the public root programs (about 2,500), fetched | thumbprint or key hash |
| Revoked Certificates | `Source` (`OneCRL`, `Microsoft` or `system`), and what that list names a certificate by: `Issuer` and `SerialNumber`, `Subject` and `KeyHash`, or `Hash` and `HashOf`; with `Reference` and `Listed` where the list says. Mozilla's OneCRL and Microsoft's disallowed list, fetched, and the machine's own | serial number, key hash or hash |

- Positional: `book`
- Parameters: `index`, `all`, `sort`, `sort-by`, `country`, `from`, `to`, `where`, `seed`
- `sort=ascending` or `descending` orders the book by its own field (its `Number`, say, or the text) or `sort-by=`'s. `from=` and `to=` keep items whose field is at least or at most a number or date; `country=GB` or `country="JP, KR"` keeps a country's items, for books that have countries; `where=` is a condition on each `item`, as in `where=item.Suit == 'Cups'`. They're worked out once when the pipeline loads, and the index and its own place count within what's left. A setting that doesn't fit the book, or leaves nothing, is reported then.
- `sort=shuffled` puts the book in a new random order for each pass through it, so stepping draws every item once before any comes again, as cards from a deck; with `all=true`, each message deals the whole book in a new order. `seed=42` gives the same orders every time, as for tests; without it, a seed is chosen at random and kept with the pipeline's state, so a restart carries on through the same pass. It can't be used with `sort-by=` or on a book without end.
- A book fetched from outside Meep makes items marked as a `Fetch`'s are: they can trigger what the pipeline wrote in full, such as a `Save` to a file named in full, but can't choose a file or a host unless the line's `@trust` says so.
- Without `index`, its place in the book is saved with the pipeline's state, so a restart carries on from it. Changing the sort or a filter starts it again.
- Primes and Moon Phases have no end: they never wrap, can't be sorted, filtered or brought out with `all=true`, and `from=` says where to start (the first prime at or above a number, the first phase at or after a time). Counting by itself, Moon Phases starts at the next phase after the pipeline starts.
- Fibonacci stops at F(4,786), the last number with no more than Meeplang's 1,000 digits. An `index` past it is an error; counting by itself, Enumerate wraps back to F(0) after it.
- Root Certificates are read from the machine and read again a couple of minutes after they were last used, so an OS update shows. They're for audits; no root from here vouches for a Meep peer. `Save … format=pem` writes them as a bundle, as it does CA Certificates.
- CA Certificates and Revoked Certificates are fetched: from CCADB, Mozilla (OneCRL) and Microsoft, which Windows fetches over plain HTTP, so its list is taken only signed by Microsoft's certificate list CA. Meep keeps the last good copy of each, compressed, in `~/.meep/library`, and fetches again when it's six hours old. If fetching fails, the last copy serves, and the pipeline is warned when it loads how old it is; with no copy at all, that list is left out, with a warning. `MEEP_LIBRARY_OFFLINE=1` stops Meep fetching. Their items come from outside, so they're marked as a `Fetch`'s are. `Revoked` on Root and CA Certificates comes from all three lists. Revoked intermediates leave CCADB's list, so eMudhra's are in Revoked Certificates, not CA Certificates.
- The bundled books are stored compressed and read a block at a time, kept in memory a couple of minutes after they were last used.
- Example: `Enumerate "Countries" index=msg.Count`, `Enumerate "Tarot" where=item.Arcana == 'Major'`, `Enumerate "Tarot" sort=shuffled` for a reading, or `Enumerate "Rivers" country=GB from=100 to=200`

## Flow

### Where
Passes on only the messages a condition is true for. Messages the condition doesn't fit, such as a `Tick` for `msg.minutesAway < 30`, are dropped too, and the loader warns which types it will drop; errors it doesn't fit go past it. See [Types](expressions.md#types-checked-at-load-or-when-a-message-arrives) in the expressions reference.

Its type tests narrow what reaches the modules under it: below `Where msg is JsonMessage`, the loader counts only `JsonMessage` as arriving, so a `Tick` that reaches the `Where` isn't refused by an `Extract` under it. See [What gets past a `Where msg is …`](expressions.md#what-gets-past-a-where-msg-is-).

- Positional: `condition`
- Example: `Where msg.minutesAway < 30`, or `Where msg is JsonMessage` to keep other types away from the modules under it

### Changed
Passes on a message only when its value differs from the last one that went through for the same key.

- Positional: `value`. Without it, the whole message is compared, but for its `Id`, `Created` and family.
- Parameters: `by` (the key), `per`, `forget`, `limit` (`key-limit`, 10,000 unless it's set)
- Example: `Changed msg.Size by msg.Path`
- A value is remembered once everything made from its message has finished without an error. If something fails, the next message for the key goes through even if its value is the same.
- The first message for each key always goes through.
- It keeps a hash of each value, not the value itself, so it can't say what it was before. What it remembers is [saved](#saved-state), and starts afresh when `value` or `by` changes.
- Errors go past it, and so do messages its `value` or `by` doesn't fit.
- `forget=2h` forgets a key that long after its last message, without a word.
- Past `limit=`, messages for new keys all go through, unremembered, and it says so once, as an error.
- It can't be used in a [merged](#merging) pipeline without `@state=local`.

**What has gone: `per`.** `per fam.X` says that each message of module `X` brings the whole set. When everything made from one has finished, `Changed` emits a `Gone` (`Key`, `LastSeen`) for each key it remembers that didn't come:

```
Interval 1h as Hour
    Enumerate "Root Certificates" all=true
        Changed msg.Revoked by msg.Thumbprint per fam.Hour
            Where msg is Gone or msg is ErrorMessage
                WriteLine "No longer trusted: {msg.Key}"
            Where msg is not Gone
                WriteLine "Trusted: {msg.Subject}"
```

- `per` needs `by`.
- The key is all that's kept of what has gone, so put what you'll want to read in it, as in `by "{msg.Subject} ({msg.Thumbprint})"`.
- A round in which something failed or was dropped before it reached `Changed` says nothing is gone, since it may not have come whole.
- A round that brings nothing at all isn't noticed.
- `Where msg is Gone` on its own drops errors, and a dropped error isn't reported. Let them through one of the branches, as above.
- See [roots-changed.meep](../examples/roots-changed.meep) for the whole pipeline, and [roots-fleet](../examples/roots-fleet/compare.meep) for one that compares several machines' roots over `meep://`.

### Tap
Receives everything another named module emits, as if indented under it.

- Positional: `from` (a module name)
- Example: `Tap Schedule @errors`

### Mark
Raises how [sensitive](#how-sensitive-a-message-is-sensitivity) messages are, where they're found to be so part-way down a pipeline.

- Positional: `level`: `delicate`, `compromising`, `classified` or `grave`
- `where`: which messages to mark, as in `Mark classified where msg.Text.Contains("PRIVATE KEY")`. Without it, all of them.
- Every message goes on. It isn't a filter: one the condition is false for, or doesn't fit, goes on as it was.
- It never lowers a level. A message that's as sensitive already goes on as it is.
- What goes on is a copy with a new `Id`, whose parent is the message that came. Modules above keep the message as it was, so mark it as early as you can: with `@sensitivity` on the line it comes in by, if everything from there is sensitive.
- If the condition can't be worked out for a message, an error goes on in its place, since the message might have needed marking.

### Batch
Gathers messages into a `Batched` message: so many at a time, whatever came within a while of the first, or everything that came from one message further up.

- Positional: `size`
- Parameters: `within`, `by` (with `within`, not a size)
- Example: `Batch 100 within=1s`
- When the pipeline is stopped, a part-filled batch goes out as it is, so an HTTP request waiting in one is answered by what's below, or gets its Listen's default reply. With saved state, it's kept for the restart instead, apart from messages with a lease, such as that request: see [Saved state](#saved-state).

**Gathering back:** `by fam.X` gathers what came from each of module `X`'s messages, through any modules between, into one batch, sent once nothing else made from that message is left in the pipeline. It's how a message split into many, as `Extract` splits a file into lines, comes back together after each piece has been worked on:

```
Fetch "orders.csv" as Orders
    Extract csv=","
        Where msg.Status == "shipped"
            Batch by fam.Orders
                WriteLine "{msg.Count} of the orders in {fam.Orders.Path} have shipped"
```

- Only what reaches `Batch` is in the batch: lines a `Where` dropped aren't, but they're waited for. A message none of whose pieces reached it makes no batch.
- The pieces are in the order they arrived. `X` can be written without `fam.` (`Batch by Orders`), and is any module above with that `as` name, or that verb if it has none.
- The batch waits for everything made from the message, wherever it went, so a slow module on another branch under `X` holds it up too.
- `within=` sends what has come that long after the first piece, if the rest haven't finished, and says so on standard error or in the daemon's log: `Batch by fam.Orders within=1m`. Anything from that message that comes later makes another batch. `by` can't go with a size.
- The pieces held stay in flight until the batch has finished, and aren't saved with the pipeline's state, so after a restart whatever made them has to make them again.
- What goes to another daemon and comes back isn't counted as from `X`, so the loader warns when a `Listen "meep://…"` feeds a `Batch by`. Gather on the daemon where the pieces end up.

### Zip
Pairs a message from its first input with one from its second, as a `Zipped` message, in order or by a shared key.

- Parameters: `by`, `limit`, `within`
- Example: `Zip by msg.OrderId`

### Expect
Notices a message that didn't come, and emits a `Missing` message. "It didn't happen" is a normal result, not an error, so it goes down the branch like any other message. It has two forms:

- **A key that goes quiet:** `every=` says how often a message for each key should come. `Expect by msg.Topic every=15m` emits a `Missing` for a topic 15 minutes after its last message, if no other has come.
- **A follow-up:** `after=` says which messages start the clock, and `within=` how long their follow-up has. Every other message with the same key is a follow-up. `Expect by msg.Body.OrderId after=Orders within=48h` emits a `Missing` for an order that nothing with its `OrderId` followed within 48 hours. A second message from `after` with a key that's already waiting doesn't start its clock again.

```
+ Listen "https://0.0.0.0:8443/orders/" as Orders
+ Listen "https://0.0.0.0:8443/shipments/"
Expect by msg.Body.OrderId after=Orders within=48h
    Send "https://hooks.example.com/ops" text="Order {msg.Key} hasn't shipped to {fam.Orders.Body.Customer}"
```

- Parameters: `by`, `every`, `after`, `within`, `keys`, `again`, `forget`, `until`, `limit`, `limit-bytes`
- Emits: `Missing` (`Key`, `LastSeen`, `Due`, `Times`) when a key is missing, and `Late` (`Key`, `LastSeen`, `MissingSince`, `Times`) when a message comes for a key it reported missing: a heartbeat that's back, or a shipment after its time. Write `Where msg is Missing` under it to leave out `Late`. Times are in UTC.
- Nothing else it receives goes on, apart from errors, which pass through. It doesn't keep messages in flight: a heartbeat sent over HTTP gets its reply at once.
- `after=` takes a module's name, or a condition, as in `after=msg.Body.Type == "order"`. A name picks out the messages that module emitted, and messages descended from them, so a module in between, such as an `Extract`, doesn't matter. A filter such as `Where` passes on the message it was given, so a filter's name picks out nothing: use a condition instead.
- Without `by`, every message has the same key, and it's expected from the start, so `Expect every=1h` emits a `Missing` if nothing at all came for an hour, whether or not anything ever came. With `by`, `keys="bed-1, bed-2"` (separated by commas) names keys to expect from the start; only with `every`.
- `again=1h` repeats the `Missing` every hour while a key stays missing, with `Times` counting up. Without it, there's one `Missing` for each silence.
- A follow-up's key is forgotten when its follow-up comes. A quiet key is watched for as long as Expect runs, unless `forget=7d` forgets it seven days after its last message (after any `Missing` it was due). A key from `keys` is never forgotten. `until=msg.Status == "gone"` stops watching the key of a message the condition is true for; that message emits nothing.
- `limit=` is how many keys it watches at once: the pipeline's `key-limit` under `defaults`, 10,000 unless it's set. Past it, a message with a new key becomes an error ("Expect is already watching 10,000 keys, its limit, so it isn't watching …"), and keys already watched keep their clocks.
- A `Missing` descends from the last message seen for its key (for a follow-up, the one that started the clock), so `fam` reaches back through it, and it holds only what that message held: `@trust` carries through. But it doesn't inherit that message's leases, which closed long ago, or its deadline. A key from `keys` that was never seen has a `Missing` that descends from the pipeline's own credential. A message whose `by` is null or empty is ignored.
- `limit-bytes=` is how much its saved keys may take, their last messages included: the pipeline's `state-memory` under `defaults`, 64 MB unless it's set. Past it, a new key becomes an error, as past `limit`.
- When the pipeline finishes, nothing is reported missing. Where the pipeline's state is saved (see [Saved state](#saved-state)), the keys it watches are saved, each with its last message, and a restart times them from when each was last seen. One that went missing while the pipeline wasn't running is reported once the restarted pipeline starts, with one `Missing` however many `again=` were due. A new `by` or `after`, or a change between `every` and `after`, drops what was saved. Changing `every`, `within`, `again`, `forget`, `until`, `limit` or `keys` while the pipeline runs keeps the keys it's watching, and times them again from when each was last seen; changing `by` or `after` starts afresh.
- Example: `Expect by msg.Query['device'] every=15m again=1h`

### Distribute
Spreads messages across copies of the branch below it; messages with the same key take the same copy.

- Positional: `copies`
- Parameters: `by`
- Without `by`, messages are spread by their ids, so they don't keep their order.
- A key takes the same copy in every process, on every machine and in a replay of a recording, so two daemons running the same pipeline agree on it. The hash is XXH3 (64 bits, seed 0) over the key's text in UTF-8, or over the message's id when there's no key; the copy is chosen from it by jump consistent hashing. Keys that are equal have the same text: the number 1 and the string "1" are one key, as are 1.5 and 1.50.
- Changing the number of copies from n to n + 1 moves only about 1/(n + 1) of the keys, all to the new copy; the others stay where they were.
- It makes at most 256 copies, and the copies a pipeline's Distributes make add at most 2,048 modules to it, nested Distributes included (Q713).
- Example: `Distribute 4 by msg.CustomerId`

## State machines

A machine is a set of states, the moves between them, and what to do on entering and leaving each, written in a `machine` block beside the pipeline's modules or in a file it includes. `Change` moves one machine of a model by a message, and `Check` says where one is. A model can track any number of machines, one for each name, such as each device or each order. The design, and what's still to decide, is in [change-check.md](Design/Chat/state-management/change-check.md).

```
machine Microwave
    start closed
    closed
        on msg.Door == "open" -> open
        on msg.Button == "start" -> cooking
    open
        on msg.Door == "closed" -> closed
    cooking
        entry Heat power=800
        exit Stop
        on msg.Door == "open" -> open
        on msg.Timer == "done" -> closed
```

A machine block:

- **A state** is a name alone on its line, and the states under it, indented, are its substates. A state's name can't hold a colon. Any word can be a state, `on` and `off` included, except `remember`.
- **`start name`** says which substate a state is entered at, the first listed unless it says. **`remember`** enters it at the substate it was last in instead, one level down.
- **`on condition -> state`** is a move. The condition is an expression on `msg`, or a quoted string alone, matched against the message's text. The state is named by its chain from the machine's top, as `radio:station2`, or by its name alone where only one state has it.
- **`entry Name field=value …`** and **`exit Name …`** are actions, emitted as `Action` messages when the state is entered or left. Fields are written as a module's parameters are, holes and expressions on the message included.
- **`script = lua:`**, with its lines indented under it, or `script = lua'…'` or `script = Name` for a script defined elsewhere, picks a move in Lua: it's given `msg` and `state` (the machine's `Value`, `Path`, `Model`, `Name`, and the state whose script is running), and returns a state's name, or nothing. It may pick only the states its own `on` lines move to and those its `to` line lists (`to shipped, refunded`), or any with `to *`.
- **`unhandled error`**, on the machine itself, makes a message no state picks a move for an `InvalidTransition`. By default it's `State` unchanged.

How a message moves a machine:

- The innermost state the machine is in is asked first: its `on` lines in order, then its script. The first to pick a move wins. One that picks none passes the message to its parent, and so on up.
- A move exits states up to the nearest one it shares with where it's going, and enters down from there; a move to the state it's in leaves it and enters it again. Exit actions come innermost first, then entry actions outermost first, then `State`, all once the move is saved. If an action's fields can't be worked out, nothing comes out, the machine doesn't move, and there's an error.
- When a pipeline's model is edited and a machine is in a state it no longer has, its next `Change` moves it to the start of the nearest state that's still there, with a `ModelChanged` message and the entry actions of what it enters, before handling the message.

### Change

Moves a machine by the message, and emits its actions and its new `State`.

```
Listen "http://0.0.0.0:8080/microwave/"
    Change Microwave name=msg.Query['oven']
        Where msg is Action
            Send "http://{msg.Machine}.local/{msg.Name}"
```

- Parameters: the model (positional), and `name`, the machine's name. The model can come from the message too, as `Change msg.Kind name=msg.Id`: it must name a machine block the pipeline has.
- Emits: `Action` (`Name`, `Model`, `Machine`, `State`, `Entry`, `Kind` as `entry` or `exit`, `Transition`, and its fields, read as `msg.power`) for each action, then `State`. `ModelChanged` (`Model`, `Name`, `From`, `To`) comes first when the model was edited under the machine. Errors pass through.
- `State` has `Model`, `Name`, `Value` (the chain, as `radio:station2`), `Path` (the chain as a list), `Changed` (false when no state picked a move), `From`, `Moves` (how many times the machine has moved), `Since` (when it last moved, in UTC) and `Transition`. `msg.In("radio")` is true in `radio` and anything under it. Its text is its `Value`.
- A move the model doesn't allow is an `InvalidTransition` error (`Model`, `Name`, `From`, `Picked`), and the machine doesn't move.
- Actions and `State` descend from the message that caused the move. Each action carries the move's `Transition` ID, for anything downstream that must not act twice.
- Machines are kept by the daemon, shared by all its pipelines: on its disk, in `~/.meep/machines`, or in its Raft group's log while it's in one, where every member agrees on each machine. A move is saved only if the machine hasn't moved since it was worked out; if another pipeline or daemon moved it first, the message is worked out again, up to 10 times, waiting a little longer each time. In a group, after two such tries the daemon asks the leader to work the move out instead, which it does from the latest place, so it can't lose; its scripts then run on the leader. The leader can only do this if it runs a pipeline with the same model; if it doesn't, the daemon keeps trying on its own. Only the daemon that got the message emits, and its actions' fields are worked out there. `meep run` keeps machines in memory, or where the daemon does with `--state`.
- When two pipelines load different models of one name, the last to load is the one in use, and a `Change` with the other is an error until its pipeline is loaded again with the same model.

### Check

Says where a machine is, as a `State`, without moving it or emitting actions.

```
Interval 1m
    Check Microwave name="kitchen"
        WriteLine "The kitchen's microwave is {msg.Value}"
```

- Parameters: as `Change`'s, and `consistency`: `local`, the default, or `leader`.
- Emits: `State`, with `Changed` false, or unset for a machine no message has moved yet, which is in its start state.
- On a daemon in a Raft group, it reads the daemon's own copy, which can be a moment behind the leader's. With `consistency=leader`, it sees every move committed before the message came, by asking the leader to confirm where the log is, at the cost of a round trip; with no leader, it's an error after 15 seconds.

`meep machines` lists a daemon's machines, where each is and how many times it has moved, with `--model <name>` for one model's and `--json` for all of it. One that a [marked message](#how-sensitive-a-message-is-sensitivity) has moved is listed without its name unless you add `--reveal=<level>`. `meep machines forget <model> [<name>]` forgets one machine, or every machine of a model, so the next `Change` starts it at its start. In a Raft group they're the group's, and forgetting goes through its log. Through the daemon, these need `meep.state.read:machines` and `meep.state.write:machines`; with no daemon running, they open `~/.meep/machines` themselves.

## Scripts

### Run
Runs a script for each message, sandboxed, and emits what it returns: the message it was given, passed on as it is; text, a number, a boolean, a list or a table, as a JSON message; or, for `nil`, nothing, so a script can filter as well as compute. Another message, or a message inside a table, is an error.

- Positional: `script`: a script on one line (`lua'…'`), one under it (`script = lua:`, its lines indented or between ```` ``` ```` lines), or a named one (`Fahrenheit`, `Conversions.Fahrenheit`).
- Parameters for the script, on Run's line: `holds` (Meep's permissions a script written there may use, as `#holds` lists them; a named script has its own), `timeout` (default the pipeline's `script-timeout`, 1 s) and `memory` (bytes, default the pipeline's `script-memory`, 16 MB).
- Needs: `meep.scripts.run` for the script's language, for each message and for the pipeline, to start; and any `@permission` and `@proof` a named script has.
- A script whose `holds=` lists `meep.network.send` may return a page it fetched, so it brings in text from outside: what Run makes from it is trusted with nothing verified before it unless Run's line says `@trust` (see "Text from outside" under Permissions).
- Example:
  ```
  Run lua'return msg.size / 1024'
  Run Conversions.Fahrenheit timeout=250ms
  Run holds="meep.files.read:~/notes/**"
      script = lua:
          return meep.read("~/notes/" .. msg.name)
  ```

A script reads the message as `msg`, read-only: its properties, JSON members by name, lists from 1. It has Lua's `string`, `table`, `math`, `utf8` and `coroutine`, and Meep's `meep`, each checked against both the message and the script's `holds=`:

| | Needs | Gives |
|---|---|---|
| `meep.read(path)` | `meep.files.read` on the file | its bytes |
| `meep.stat(path)` | `meep.files.read` on the file | its `Path`, `Size`, `Modified` (as ISO text) and `IsFolder`, or nil if nothing is there |
| `meep.exists(path)` | `meep.files.read` on the path | whether there's a file or folder |
| `meep.list(folder)` | `meep.files.read` on the folder | its names, sorted, folders with `/` |
| `meep.fetch(url)` | `meep.network.send` on the host and port | the body and the status, following up to five redirects, each checked |
| `meep.demand(name)` | — | refuses the run unless the message holds it |
| `meep.holds(name)` | — | whether the message holds it |

A refusal the script doesn't catch with `pcall` makes a `PermissionDenied`. A script can't write files or send messages: what it makes goes in what it returns. Named scripts, libraries and script files are written as `docs/Design/Chat/scripts.md` sets out:

```
script Fahrenheit lua holds="meep.files.read:~/data/**" @permission=ReadData
    return msg.celsius * 9 / 5 + 32

library Conversions
    script Kelvin lua
        return msg.celsius + 273.15

#include "units.lua" as Units
```

Under `defaults`, `script-timeout` (a duration) and `script-memory` (bytes) set the pipeline's limits, at most what whoever runs it allows: the daemon's settings take `script-timeout-limit` and `script-memory-limit`, 10 s and 256 MB unless they say.

### Render
Renders a template for each message and emits the text it makes as a `Rendered` message, which carries its media type (`ContentType`), so `Send` and `Save` can use the text as it is.

- Positional: `template`: a Liquid template file's name in quotes (`"morning.md.liquid"`), with holes if each message chooses (`"mail/{msg.Kind}.html.liquid"`); a template on one line (`liquid'Hello, {{ msg.Name }}'`, or `meep'Hello, {msg.Name}'` for Meeplang's holes); or one under it (`template = liquid:`, its lines indented).
- Parameters: `type` (the media type to make, instead of the one the file's name gives), `escape` (`auto`, the default, or `none`), `max-size` (characters, default 1 MiB), and `timeout` (default the pipeline's `script-timeout`).
- Needs: nothing. A template only reads the message.
- Example:
  ```
  Render "morning.md.liquid"
  Render "mail/{msg.Body.Kind}.html.liquid"
  Render liquid'{{ msg.day }}: high of {{ msg.high }}°' type="text/markdown"
  ```

A template file's name is relative to the pipeline's file. Whatever wrote it, the name can't be absolute, start with `~`, or climb out of the folder with `..`, and it must end in `.liquid`, written on the line, so a message can only choose a template, never another file. Every file a name can reach is read and parsed when the pipeline loads, with the partials each renders, so a mistake in any of them is a load error, and nothing is read while the pipeline runs. A name with holes reaches the files its pattern matches when the pipeline loads: `mail/{msg.Kind}.html.liquid` reaches `mail/*.html.liquid`, where each hole stands for part of one file or folder name. A message naming one outside that set makes an error. With `meep run --watch`, a changed, added or removed template reloads the pipeline. A pipeline you vouch for as its owner can use only template files that nobody else can change, as with `#include`d files. A pipeline from a URL or Git can only use templates written on its lines, for now.

The media type comes from the extension before `.liquid`: `.txt` is `text/plain`, `.md` `text/markdown`, `.html` `text/html`, `.svg` `image/svg+xml`, `.json` `application/json`, `.xml` `application/xml`, `.csv` `text/csv`; anything else, and a template written on the line, is `text/plain`.

A template reads the message as `msg`, its ancestors as `fam`, and the pipeline's constants by name, spelt as in Meeplang (`msg.Items`, `fam.Weather.daily`). It reads what a Lua script can: properties, JSON members, dictionary entries and list items, counting from 0 as Liquid does, and never calls a method. The `json` filter writes what's in a message, not what it was made from. A member the message doesn't have renders as nothing, so `{% if msg.Note %}` copes with what's optional. After a `Batch`, `fam` finds each message by the `as` name of the module it came from, wherever it came in the batch. Partials are named relative to the pipeline's folder, in full, and get `.liquid` if they don't end with it: `{% render "parts/header" %}` is `parts/header.liquid`.

Values written into the output are escaped for its media type: HTML and XML (SVG included) escape `&`, `<`, `>` and quotes; JSON escapes quotes, backslashes and line breaks; Markdown puts a backslash before its marks (`` \ ` * _ { } [ ] ( ) # + - ! | < > ~ = ``), so a headline with `**` in it prints its stars; and every type drops control characters except tabs and line breaks. The template's own text is never escaped. Liquid's `raw` filter lets one value through as it is; `escape=none` lets them all through. Use either only when you know what the messages hold: a value from outside, such as a headline from a feed, could then put its own markup into a page, or commands into what goes to a printer or a terminal.

## Classification

### Learn
Teaches a named naive Bayes tree that each message belongs to a class, then passes it on.

- Positional: `tree`
- Parameters: `class` (required), `text`, `file`, `save-every`
- Example: `Learn "topics" class="Science"`
- Needs: `meep.files.read` for the tree's file when `file=` names one, and `meep.files.write` for it when it saves (`save-every` above 0, the default 5), for each message it learns from. A tree in its own place in `~/.meep/trees` needs neither.
- A tree stays in memory while any Learn, Classify or Forget uses it. When the last lets go, as when its pipelines end, it's saved (unless every Learn had `save-every=0`) and leaves memory, to be loaded from its file when it's next named. A tree kept in memory only, with `save-every=0`, is gone once no pipeline uses it.
- If you have a vault (`meep secrets init`), a tree keeps a hash of each word in place of the word, made with a key that's in the vault, so its file alone doesn't show what it learned from. The answers are the same. The names of its classes stay readable. Without a vault, the file holds the words.
  - A tree from before you made the vault is changed over the next time it's used and saved, and Meep says so once. Older copies of the file, as in a backup, still have the words.
  - It can't be changed back, and it needs that key from then on. A tree whose words are hashed gives an error on a machine with another vault, or with none: `Forget "topics"` starts it afresh there. So to move one, take `~/.meep/secrets` along with it.
  - If the vault is locked, a pipeline with `Learn`, `Classify` or `Forget` asks for its passphrase as it starts.

### Classify
Emits a `ClassifiedMessage` with the class and score a named tree gives each message.

- Positional: `tree`
- Parameters: `text`, `file`, `min-training`, `against`
- Example: `Classify "mail" against="Ham"`
- Needs: `meep.files.read` for the tree's file when `file=` names one.

### Forget
Makes a named tree forget everything, or one class, then passes the message on.

- Positional: `tree`
- Parameters: `class`, `file`
- Example: `Forget "topics" class="Science"`
- Needs: `meep.files.write` for the tree's file when `file=` names one, since it saves at once; nothing for a tree in its own place.

## Security

### Audit
Checks certificates for weaknesses and emits an `AuditFinding` for each one it finds, with the certificate as its parent. A certificate with nothing wrong makes nothing. It takes a `Certificate` or anything that carries one, such as a Root Certificates item, and reads the key from the certificate's own bytes, so a key the platform would refuse to load is still checked.

Each finding has a `Check`, a `Severity` (`Notice`, `Weak` or `Broken`, from the least, so `Where msg.Severity >= weak` leaves out the notices), the certificate's `Subject` and `Thumbprint`, and a sentence saying what's wrong as its text.

| Check | Severity | Finds |
|---|---|---|
| `ec-small-key` | broken | An elliptic-curve private key of 4,096 or less (or the curve's order less that), as eMudhra's intermediates' were in 2026 |
| `ec-off-curve` | broken | A public key that isn't on its curve |
| `rsa-small-factor` | broken | An RSA modulus with a prime factor below 100,000 |
| `rsa-close-primes` | broken | RSA primes close enough together for Fermat's method |
| `rsa-roca` | broken | The fingerprint of Infineon's weak RSA key generator (ROCA, CVE-2017-15361) |
| `rsa-shared-factor` | broken | With `across=true`, an RSA modulus sharing a prime with one seen earlier |
| `rsa-exponent` | broken or notice | An exponent of 1 or an even one (broken), or one below 65,537 (notice) |
| `small-key` | weak or broken | RSA below 2,048 bits (broken below 1,024) |
| `weak-signature` | weak | Signed by its issuer with MD2, MD5 or SHA-1 (a root's signature on itself is left out) |
| `expired`, `revoked`, `unknown-curve` | notice | Past its end date, on a revocation list, or on a curve Audit doesn't know (P-256, P-384 and P-521 are checked) |

- Parameters: `across` (compare RSA keys with every one seen before; it keeps them for as long as the pipeline runs)
- The first elliptic-curve check on each curve works out its small keys once, which takes a moment.
- Example: `Enumerate "Root Certificates" all=true` → `Audit across=true` → `WriteLine "{msg.Severity} {msg.Check}: {msg.Subject}: {msg}"`

### Verify
Checks a credential, a certificate or a permission against this machine's trust store (`~/.meep/trust`, kept by `meep trust`) and emits a `VerifiedMessage` saying whether it passed, every reason it didn't, and the permissions it established. A failed check is a result, not an error, so a pipeline can answer it, such as with a 401. Only Verify can make a `VerifiedMessage`, and a gate (`@permission`, below) counts only one Verify made.

The inflection is chosen for each message by what it's given: the message itself if it's a `Credential`, `Certificate` or `Permission`; otherwise the text `from=` reads from it; otherwise what the message's connection proved, the nearest answer to a Listen's challenge or TLS client certificate among its ancestors; or else the message's own text. PEM, or DER in base64, is a certificate; a permission's name or a `#permission` line is a permission; anything else is read as a credential, and fails as `Malformed` if it isn't one.

| Inflection | Checks | Proof of possession |
|---|---|---|
| Credential | An OpenSSH user certificate: issued and signed by an authority in `authorities`, in date, no unknown critical options, not revoked (the `revoked` file and KRLs). Its permissions are its `name@meep` extensions, and the grants that apply to it, recorded or carried among the message's ancestors. | A request signed with the credential's key (HTTP Message Signatures, below); an answer to the challenge of the connection the message came on (a Listen's `challenge=`), in which case the credential is the one the answer presented; or with `bearer=true`, a credential whose issuer allows it with `permit-bearer@meep`. |
| Certificate | An X.509 chain to a certificate in `roots/` (any of them is an anchor, an intermediate too), every certificate in date and allowed to do what it does (`usage=`), none revoked by the `revoked` file or CRLs, and every issuer's CRL in date. | A TLS handshake (a Listen's `client-certificate=`), or `bearer=true`. |
| Permission | That it's well defined by `permissions.meep`, and, when the message has verified credentials among its ancestors or `against=credentials`, that they meet it: every line of the message's family passes through a verified credential holding it, conferred by an authority it allows, with everything it requires. A name written as text narrows the definition, as a pipeline's `#permission` does. | None needed. |

- Parameters: `from`, `bearer`, `window`, `audience`, `usage` (`client`, `server` or `any`), `against` (`auto`, `definition` or `credentials`)
- Examples: `Verify from=msg.Headers["Meep-Credential"]`, `Verify bearer=true` under `Read "~/me.credential"`, `Verify from="ReadNotes"`
- A passing verification expires when the earliest thing it relied on does: the credential, a grant, a certificate on the chain, or a CRL that's due. It records the trust store's version and revocation version.
- A signed request carries `Meep-Credential` (the certificate's base64), `Content-Digest` (RFC 9530, needed when there's a body), and `Signature-Input` and `Signature` (RFC 9421) labelled `meep`, covering at least `@method`, `@authority`, and `@target-uri` or `@path` and `@query` (for behind a proxy that ends TLS, where the scheme changes), with `created`, `nonce` and optionally `keyid`. The signature is an SSH signature of the signature base in the `meep-request` namespace, as `ssh-keygen -Y sign -n meep-request` makes, by the credential's key; a security key's (`sk-`) needs a touch. It must be made within `window` of now (60 s by default), its nonce unseen in that time, and addressed to one of the names in the daemon's `meep-names` setting, or else one of this machine's names, or one in `audience=` (which takes the place of this machine's own, but not of `meep-names`). A streamed body (`stream=true` on Listen) can't be checked, and fails.
- A result also has `Notes`: what was found that isn't a failure but might explain a missing permission, such as a grant left out and why.
- When a check fails and the reason isn't clear, see [troubleshooting.md](troubleshooting.md).

### Parse
Reads text as a credential, certificate, permission, grant or authority's key, and emits it as that message, for the verbs that take only typed messages: `Authorise` and `Revoke`. Text that's none of them becomes an error saying what it found, such as "This is an SSH public key, not a certificate." It reads with the same reader as `Verify`, so the two never disagree about what text is.

- Parameters: `from` (the text, read from the message; without it, the message's own text), `kind` (`any`, the default, or `credential`, `certificate`, `permission`, `grant` or `authority`: anything else becomes an error)
- An SSH public key, as a `.pub` file has it (`ssh-ed25519 AAAA… comment`), is an `AuthorityKey`, for `Authorise.Authority`. Read as a credential, it's an error saying it's a public key, not a certificate.
- With `kind=`, it emits only that type, so the modules under it need take only that type. Without it, the loader expects all five, and a module under it that takes fewer, such as `Authorise permission=…`, which takes credentials, is an error when the pipeline loads.
- A message that's already one of the five is passed on as it is. A credential it emits is only read, not checked: `Verify` checks one.
- Examples: `Parse kind=credential from=fam.Listen.Text`, `Fetch "~/bob.credential"` then `Parse kind=credential`

### Authorise
Grants a permission to a credential, or trusts a certificate authority, X.509 or SSH, in this machine's trust store. `Authorize` is the same verb; tools and errors use the name you wrote. The inflection is chosen by the message's type, so put a `Parse kind=…` above it.

| Inflection | Takes | Needs | Emits | Parameters |
|---|---|---|---|---|
| Permission | `Credential`: the credential to grant to | `AuthorisePermission` | `Grant` | `permission` (required), `valid` |
| Certificate | `Certificate`: a CA's certificate | `AuthoriseCertificate` | the certificate | `name` |
| Authority | `AuthorityKey`: an SSH certificate authority's public key | `AuthoriseAuthority` | the key | `name`, `grants` |

- `Authorise.Permission` signs a `Grant` with this machine's authority key (`~/.meep/trust/authority.key`, made by `meep trust init`) and records it in the trust store's `grants`, so it applies whenever the credential is verified, here or after a restart. It emits the grant too, so it can be sent back or carried. The credential isn't reissued, and the grant can be revoked alone.
- `permission=` is the permission to grant, with a scope if it has one: `permission="WriteNotes"`, `permission="meep.files.write:~/notes/**"`, or from the message, as in `permission=fam.Listen.Query['permission']`. `valid=` is how long the grant lasts, as in `valid=30d`; without it, as long as the credential.
- Whoever authorises is the credential the message's family was verified with, as at any gate. It must have been proven, by a signed request, a connection or TLS, not only presented: `Authorise` and `Revoke` act as if `@proof=signed` were written on them. A line's own `@proof` replaces that, and `@proof=any` accepts a bearer credential, as when an administrator's credential is read from a file.
- It can pass on only what it holds itself, with a scope no wider, unless it holds `AuthoriseAny`; otherwise the message is refused with a `PermissionDenied`. The permissions over the trust store itself, `AuthorisePermission`, `AuthoriseAny`, `AuthoriseCertificate`, `AuthoriseAuthority` and `RevokePermission`, can be granted only by a credential holding `AuthoriseAny`, so an authoriser can't make more authorisers.
- What it grants, and to whom, must come from a part of the signed request the signature covers: the body (covered by `content-digest`), the address (`@target-uri` or `@query`), or a header the client listed in `Signature-Input`. Read from a header the signature doesn't cover, it could have been changed on the way, so `Authorise` refuses it with an error naming the header. What didn't come from the request, such as a file the pipeline reads, isn't affected.
- The credential granted to must be one this machine trusts: issued by a trusted authority, in date and not revoked. If not, it's an error saying why, and nothing is recorded.
- The grant names the credential that authorised it, and falls when that credential is revoked: `Verify` leaves it out, and gates refuse it at once. That goes one level only. The grant doesn't fall when the authoriser's credential expires or loses `AuthorisePermission`, and grants made by someone a grant was given to don't fall with that grant.
- `Authorise.Certificate` adds a CA's certificate to `roots/`, so certificates that chain to it verify. Any CA will do, an intermediate too. `name=` is what to call its file; without it, its common name and the start of its thumbprint. One trusted already is passed on without writing it again.
- `Authorise.Authority` trusts an SSH CA's key to issue credentials, adding it to `authorities` as `meep trust add-authority` does, and with `grants=true`, to sign grants too. `name=` is the name definitions use in `authority=`; without it, the key's comment if that's one word, or `authority-` and the start of its fingerprint. A key trusted already is passed on; a name in use for another key is an error. It needs `AuthoriseAuthority`, which `AuthoriseCertificate` doesn't give, so trusting X.509 roots and trusting credential issuers can be given apart. Put `Parse kind=authority` above it.
- `@permission` on `Authorise` adds to what it needs: both are needed. No pipeline can remove what it needs.
- What it changes is in force at once, in the pipeline that changed it, and in a running daemon or `meep run` as soon as their watcher notices, within about a second.
- Examples: `Authorise permission="WriteNotes" valid=30d`, `Authorize permission=fam.Listen.Query['permission']`, `Authorise name="department"` under `Parse kind=authority`

### Revoke
Revokes a credential, a grant or a certificate in this machine's trust store, and emits what it revoked. Gates notice at once: a message verified before the revocation is refused at the next gate it reaches. It needs `RevokePermission`, whatever it's given, and `@permission` adds to that. As with `Authorise`, the credential holding it must have been proven unless the line's `@proof` says otherwise, and what to revoke must come from a covered part of a signed request.

| Inflection | Takes | Revokes by |
|---|---|---|
| Credential | `Credential` | its authority and serial, or with `whole-key=true`, its key and so every credential for it |
| Grant | `Grant` | its ID, leaving its credential and other grants alone |
| Certificate | `Certificate` | its SHA-256 hash |

- Parameters: `whole-key` (Credential only)
- Something revoked already is passed on without writing it again.
- Under `Authorise`, it revokes the grant just made. Otherwise put a `Parse kind=…` above it.

### A small authorisation system

These verbs, `Verify` and gates are the pieces; Meep has no users or accounts of its own. Here is a notes service whose administrator lets others read the notes, and can take that back. The trust store's `permissions.meep` defines the permission:

```
#permission ReadNotes
```

The administrator's credential holds `AuthorisePermission`, `RevokePermission` and `ReadNotes` (`meep trust issue admin.pub --permission AuthorisePermission --permission RevokePermission --permission ReadNotes`). Everyone else's holds none of them until the administrator grants `ReadNotes`.

```
// Reading the notes needs ReadNotes.
Listen "http://0.0.0.0:8080/notes/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Fetch "~/notes/today.txt" @permission=ReadNotes
            Send error-status=403 error-reply="{msg.Error}"

// Granting: the administrator posts someone's credential to /grants/?permission=ReadNotes, and gets the grant back.
Listen "http://0.0.0.0:8081/grants/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Parse kind=credential from=fam.Listen.Text
            Authorise permission=fam.Listen.Query['permission'] valid=90d
                Send error-status=403 error-reply="{msg.Error}"

// Revoking: the administrator posts the grant, as granting sent it back.
Listen "http://0.0.0.0:8082/revoke/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Parse kind=grant from=fam.Listen.Text
            Revoke
                Send text="Revoked." error-status=403 error-reply="{msg.Error}"
```

- Anyone who can reach these ports can try, but only a signed request from a credential the store trusts gets past `Verify`, and only one holding the right permission gets past each gate. A refusal, or anything else that goes wrong, is answered with 403 and the reason. `Authorise` and `Revoke` also need the administrator's credential proven, not only presented, and take the credential and grant from the body, which the signature covers.
- A request is text from outside, so it's trusted with none of the pipeline's own permissions (see [Text from outside](#meeps-own-permissions)). It can't choose which file the `Fetch` reads, but the pipeline names that file in full, so the request only triggers the read, once `ReadNotes` lets it through.
- Each `Send` answers what reaches it: the note's text, the grant (as `meep-grant-v02 …`), or "Revoked.". Errors from `Parse` pass `Authorise` and `Revoke` by, since those take only typed messages, and reach the `Send`.
- The administrator can grant `ReadNotes` because their own credential holds it. To let them grant anything, give them `AuthoriseAny` instead.
- A grant lasts 90 days here. Revoking it takes effect at the next gate, even for a request already under way.
- To make it stricter, narrow in the pipeline: `#permission ReadNotes authority=home` at the top would accept `ReadNotes` only from the `home` authority, whoever else the store trusts.

### Gates: `@permission`
Not a verb, but a modifier any module can have: `@permission=Name` makes the module a gate. A message reaches it only if every line of its family, back to where it began, passes through a `Verify` of a credential that passed and holds the permission, conferred by an authority the permission's definition allows, with everything the definition requires. A message made by joining others, as `Zip` and `Batch` do, needs the permission on every line it came from.

```
Listen "http://0.0.0.0:8080/notes/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Send text="Welcome." @permission=ReadNotes
            Send error-status=403 error-reply="{msg.Error}" @errors
```

- Write it more than once to need several; all are needed. A scope goes in quotes: `@permission="meep.files.write:~/notes/**"`, and the credential must hold a scope at least as wide.
- A permission defined in the trust store's `permissions.meep` must be held as its definition says. One that isn't defined can still be needed: any trusted authority confers it, and it requires nothing, unless the pipeline's own `#permission` line narrows it. `meep lsp` warns about a name the store doesn't define, in case it's misspelt.
- A refused message becomes a `PermissionDenied` error from the module, with the message as its parent, saying which permissions it lacked and why (`Needed`, `Reasons`). It follows the error policy as other errors do, so an `@errors` module can answer it. One nothing handles is logged, but refusals never count towards `stop-pipeline`, so unwelcome requests can't stop a pipeline. An error refused at a gate passes the module by instead, still looking for a module that takes errors.
- A refused message goes no further along that path, even past a passthrough module or `Distribute`.
- Each module counts what it refused as `denied`, and as `received`, since it reached the module, in `meep` and Synesthesia (a Listen with `signature=required` counts its 401s there too), and the OpenTelemetry metric `meep.module.messages` has `meep.event = denied`. Each refusal is also a short span of its own, named after the module's verb, as in `Save.denied`, under the span the message came from, with the permissions, the reasons and `meep.outcome = denied`, and an event, `meep.permission.denied`, saying the same. Its status isn't an error, since a refusal isn't a fault. The `PermissionDenied` it becomes hangs under it, so an `@errors` branch answering with a 403 is its child. A refusal straight after a source has a span too.
- `@proof=signed` on a gate needs its credentials to have been proven, not only presented: by a signed request, a connection's proof, or TLS. A bearer credential (`Verify bearer=true`, taken without proof) is refused, saying so, and so is the pipeline's own credential. `@proof=request`, `@proof=connection`, `@proof=tls` or `@proof=pipeline` (the pipeline's own) needs that kind; write more than one to accept any of them. It applies to every permission the module needs, its verb's included, and to its checks in code. On a module that isn't a gate it's an error.
- A verb can need proof by default, as `Authorise` and `Revoke` need `signed`. A line's own `@proof` replaces the default, and `@proof=any` accepts a bearer credential.
- A verb can require a permission itself, which no pipeline can remove; `@permission` adds to it. `meep lsp` shows what a module needs when you hover over `@permission`, and the graph lists it as `permissions`, so a drawing can put a lock on it.
- On a source, `@permission` means the pipeline's own credential must hold the permission for the source to start. It holds only Meep's own permissions, so a source gated on any other stops its pipeline starting: gate the module under it instead.
- A credential revoked after it was verified is refused at the next gate, which looks again whenever the trust store has changed since.
- A gate's answer is kept on the message, so later gates needing the same permission, for it or the messages made from it, don't walk its family again.
- A line that passes a module with `@trust` passes a gate only on what that `@trust` lists, of what was verified above that module: see [Text from outside](#meeps-own-permissions).

A pipeline can narrow a definition for its own gates and `Verify`s with a `#permission` line at the top, before its modules, written as in `permissions.meep`: a narrower scope, only some of the authorities, or more requirements. It can't widen one; a gate that needs a permission a pipeline widens refuses every message, saying how.

```
#permission WriteNotes:~/notes/inbox/** authority=home requires=ReadNotes
```

When a refusal's reason isn't clear, see [troubleshooting.md](troubleshooting.md#a-message-is-refused-with-permissiondenied).

### Meep's own permissions
What Meep does on the machine is gated by permissions Meep defines itself, under `meep.`, a prefix kept for them. They're defined without a trust store, with no requirements; a `#permission meep.…` line in `permissions.meep`, or in a pipeline, narrows them as it narrows any other.

| Permission | Needed by | Scope matched against |
|---|---|---|
| `meep.files.read` | Read, Watch, Fetch.File, Replay, Learn and Classify with `file=` | the file's real path |
| `meep.files.write` | Save, Record, Learn when it saves, Forget | the file's real path |
| `meep.network.listen` | every Listen (a Meep Listen only on a port of its own) | its host and port, as written |
| `meep.network.send` | Fetch.HTTP, and Send.HTTP, Meep, TCP and WebSocket (not a reply, nor a broadcast to a Listen's clients) | the host and port it sends to, and each redirect's |
| `meep.data.read` | Query, on a database in Meep's folder | the database's name, as in `meep.data.read:shop` |
| `meep.data.write` | Insert, Update and Delete, on a database in Meep's folder | the database's name |
| `meep.peer.send`, `.receive`, `.vouch` | a daemon's peer credential, for `meep://`: checked by the other daemon, not held by pipelines | `send`: the inbox; `receive`: the host name the sender wrote |
| `meep.scripts.run` | Run, and any verb that takes a script, scoped by the script's language | the language, as in `meep.scripts.run:lua` |
| `meep.sensitivity.reveal` | [`reveal`](#how-sensitive-a-message-is-sensitivity) under `defaults` | the level: one held for `compromising` covers `delicate` too. `grave` can't be held |
| `meep.sensitivity.lower` | [`@lower` and `@expose`](#lowering-a-level) | the level lowered from: one held for `compromising` covers those below it too. `grave` can't be held |
| `meep.sensitivity.send` | sending a `classified` message to another machine, with [`@clear=classified`](#leaving-the-pipeline-clear) | the level, `classified`. `grave` can't be held |
| `meep.daemon.observe`, `.inject`, `.control` | the daemon's clients: see [the daemon's clients](#the-daemons-clients) | — |

**A pipeline's own credential.** Every message a source emits descends from a verification the runtime makes when the pipeline starts, of the pipeline's own credential. So the messages hold what the pipeline does, and a gate, or a check in a verb, finds it on every line. Which credential a pipeline gets depends on where it came from:

- yours, as the owner, for a file on this machine that's yours alone, standard input, text sent to the daemon, an unsigned pipeline from a URL on this machine in developer mode (you turned it on), or a URL or Git address that pins its content (`#sha256=`, a commit's full SHA). A file is yours alone when it belongs to you, nobody else can change it, and every folder above it, up to the root, belongs to you or root and nobody else can change it either, as OpenSSH asks of `authorized_keys`; a sticky folder such as `/tmp` may be anyone's. Every file it `#include`s from this machine must be yours alone too;
- its signer's, for one signed by a key you trust, unless that key has been revoked in the trust store (`meep trust revoke`), which takes the credential from pipelines already running as well;
- none, for one nobody vouches for, such as a file, or an include, someone else could have written or changed. It can compute, but not touch files or the network. A pipeline built in code holds none unless the code that builds it says who vouches for it.

The owner's and a signer's hold every `meep.files.*`, `meep.network.*`, `meep.data.*`, `meep.scripts.run` and `meep.sensitivity.*` permission, unscoped, but never a name people define: a gate on `ReadNotes` still needs a verified credential of its own, even though a Listen's requests descend from the pipeline too. A message sent in through the daemon's inject descends from whoever sent it: the pipeline's own credential for the daemon's own user, or the verified credential of the client that sent it, so it holds no more than that client's credential does. A pipeline a client starts holds no more of Meep's permissions than the client's credential does, as if `#holds` listed them, and nothing once that client's key is revoked.

`meep trust init` isn't needed for any of this: Meep's permissions and a pipeline's credential work without a trust store. But a store that's there and can't be read, such as one others could change, holds everything back, Meep's own permissions included, until it's fixed, since it might narrow them.

**Meep's own folder.** No pipeline may read or write `~/.meep` (or `MEEP_HOME`, or the daemon's home), whatever it holds and however its permissions are scoped, except its `trees` folder: the trust store, plugins, and the daemon's settings change only through `meep trust`, `Authorise`, `Revoke` and Meep itself. Saving a certificate into `~/.meep/trust/roots` would otherwise make it a trust anchor for `Verify.Certificate` and the daemon's client gate. A path is judged by its real form, with `~`, `..` and links followed, so a link into `~/.meep` from elsewhere is refused too, and ignoring case, so `~/.MEEP` is refused even before `~/.meep` exists. A path written in full, such as `Save "~/.meep/trust/roots/x.pem"`, or whose fixed start is in Meep's folder, as in `Save "~/.meep/trust/roots/{msg.Name}.pem"`, stops the pipeline loading; one worked out for each message is refused when it's used, with a `PermissionDenied`. Scripts are refused the same way when they `meep.read`, `meep.list` or `meep.exists` there. A tree in its own place, in `~/.meep/trees`, needs no permission at all. A database in `~/.meep/databases` is reached by its name, with `meep.data.read` and `meep.data.write`, not by its file.

**A pipeline's permissions and `authority=`.** A pipeline's own credential confers Meep's permissions as a reserved authority, `pipeline`, which needs no trust store, and which no authority in one can be called. A definition with no `authority=` allows pipelines. `#permission meep.files.write authority=home` in `permissions.meep` allows only messages whose line passes through a credential `home` conferred it to, and not pipelines on their own; `authority=home authority=pipeline` allows both.

**Running sources are checked again.** When the trust store changes, or a live change gives the pipeline new `#holds` or `#permission` lines, each running source is checked again for what it needed to start and what it checked then, such as a Listen's address. One that no longer holds it emits a `PermissionDenied`, the log says "… stopped, as the pipeline no longer holds …", and it stops.

**Starting with less.** `#holds` at the top of a pipeline, before its modules, keeps only what it lists of what its credential holds, with scopes as narrow as you like; `#holds none` keeps nothing. Lines add up. What it lists but the credential doesn't hold is noted on the verification, not held.

**Changing `#holds` while the pipeline runs** reaches every message at its next gate or check, those made before the change included: one on its way through, one a `Batch` or an `Expect` has kept, or one that gave a `Watch` a path. A message counts on what the pipeline holds now, not on what it held when the message was made, as it would after a restart. So a permission taken away can stop work halfway, with something fetched and not saved, as a `PermissionDenied`. What `@trust` narrowed stays narrowed, and a credential a `Verify` checked holds what it did.

```
#holds meep.files.read "meep.files.write:~/notes/**" meep.network.send:api.example.com:443
```

**Text from outside: `@trust`.** `#holds` narrows what the whole pipeline holds. `@trust` narrows what the messages one module makes, and everything made from them, are trusted with of what was verified before them, so text you don't vouch for, such as a request from the network, a web page or a model's reply, can't steer your permissions.

Text from outside is dangerous when it chooses what Meep touches: a file, a host, a script's call. When it only triggers what you wrote, it can't do much harm. So a message that isn't trusted with a permission:

- **can't choose a target for it:** a file named through a `{msg…}` hole, an address worked out from the message, or anything a script reaches with `meep.read` or `meep.fetch`, since a script's arguments can come from the text;
- **can't pass a gate on it,** since a gate asks who vouches for the message;
- **can trigger a target the pipeline names in full,** such as `Save "~/requests.log"` or `Fetch "https://api.example.com/data"`. The pipeline's own credential, as `#holds` narrows it, vouches for those, as it would without `@trust`. An address counts as named in full when its host and port are, so `Fetch "https://api.example.com/search?q={msg.Query['q']}"` is one: the request chooses what to ask, not where;
- **can run a script.** `meep.scripts.run` isn't narrowed, but what the script does, and what it returns, are.

Verbs that bring in text from outside do it without being asked: what each `Listen` makes, what `Fetch` gets from the web, and the replies `Send` gets over HTTP, WebSockets and TCP are trusted with nothing verified before them, the pipeline's own permissions included. `@trust` on their line lists what to trust them with, and `@trust=all` trusts them with everything. On any other module, `@trust` narrows what it makes in the same way, for text that comes in by some other road, such as a file someone else writes. It takes `none`, `all`, a permission's name, or names in quotes separated by spaces, each with a scope if it has one; written more than once, the lists add up.

```
Listen "http://0.0.0.0:8080/notes/" signature=required
    Fetch "https://{msg.Query['host']}/feed"       // refused: the request chose the host
    Save "~/requests.log"                          // saved: the request triggers it, but didn't choose the file
    Verify from=msg.Headers["Meep-Credential"]
        Fetch "~/notes/{msg.Query['name']}.txt"    // only for a credential that holds meep.files.read on ~/notes
            Send error-status=403 error-reply="{msg.Error}"

Listen "http://127.0.0.1:8081/inbox/" @trust="meep.files.write:~/inbox/**"
    Save "~/inbox/{msg.Query['name']}.txt"         // the request may choose a file in ~/inbox, and nowhere else
        Send text="Saved."
```

- **What brings in text from outside:** each `Listen`, `Replay`, `Fetch.HTTP`, the replies of `Send.HTTP`, `Send.WebSocket` and `Send.TCP`, and a `Run` whose script may fetch: its `holds=`, or a named script's, lists `meep.network.send`. Not `Read`, `Watch` or `Fetch.File`, whose files are on your machine, nor a script that can't fetch, whose results are made from its message: write `@trust=none` on a `Read` of a folder others write to. Their errors are narrowed too, since an error can quote what came in. `meep lsp` says which verbs do it when you hover over one, and a plugin's verb declares it with `[Untrusted]`.
- **Answering needs no permission,** so a `Listen` whose requests are only answered, by `Send` under it, needs no `@trust`, and neither does one whose requests go through `Verify` to a credential that holds what's needed.
- **A redirect** to the same host and port needs nothing more, and an upgrade from `http://` to `https://` on the same host, from port 80 to 443, is the same target, checked for its new port as the first address was. One anywhere else was chosen by what came back, so it's checked as the message's own choice would be.
- **It narrows every permission,** Meep's own and those people define. A credential verified above the module, before the text came in, doesn't vouch for what's made from the text.
- **A verification below it isn't narrowed.** A credential verified after the text, by `Verify` under the module, holds what it holds, so a person can vouch for the text again, up to what their own credential holds. Issue one with Meep's permissions as with any other, as in `meep trust issue alice.pub --permission "meep.files.read:~/notes/**"`.
- **A message joined from several lines,** by `Batch` or `Zip`, is trusted with a permission only if every line is, so one narrowed line is enough to keep it from the joined message.
- **The module's own work isn't narrowed,** only what it makes: the `Listen` above still binds, and a `Fetch` with `@trust` still fetches with what its input holds. To limit what a module does, narrow the module above it, or gate it.
- **Each message keeps the narrowing in force when it was made,** so a live change to `@trust` applies to messages made after it.
- **It's an error on a module that only passes on what it receives,** such as `Where`, `Tap`, `WriteLine` or `Save`, since those messages keep the module that made them. Put it on the module the text comes in by. A verb that makes messages of its own as well, such as `Run`, takes it. `@trust=all` is an error on a verb that doesn't bring in text from outside, since it would do nothing there.
- **A refusal says where the permission was dropped,** as in "This pipeline's own credential, the owner's (alice), holds meep.network.send, but Listen #1 brings in text from outside, so what's made from its messages can't choose example.com:443 for meep.network.send unless its @trust lists it." At a gate it says "doesn't hold ReadNotes" instead, and for a `@trust` the line wrote, "but Listen #1 has @trust=none". The graph lists each module's `trust`, so a drawing can mark where text from outside comes in, and `meep lsp` describes `@trust` when you hover over it.

**Scopes.** A file scope is matched against the path's real form: whole, with symbolic links and `..` followed, and in the case it has on disk, so `~/Notes/a.md` matches `~/notes/**` on a Mac's disk, and a link inside `~/notes` that leads elsewhere doesn't. The scope's fixed start, up to its first wildcard, is read the same way, so `/tmp/**` on a Mac means `/private/tmp/**`. A network scope is a host and port, as in `*.example.com:443`; without a port, as in `meep.network.send:*.example.com`, any port. The host is matched as the address writes it, in lower case and its ASCII form, not the addresses it resolves to, so `localhost` and `127.0.0.1` are different. Listening on every network is written `0.0.0.0` or `[::]`, and `*:8080` matches any host on that port.

**Public and private addresses.** `meep.network.send:public` allows sending only to addresses on the internet, and `meep.network.send:private` only to this machine and private networks (loopback, 10/8, 172.16/12, 192.168/16, link-local, 100.64/10, and IPv6's unique-local and link-local ranges), with a port after them if you like, as in `public:443`. They're checked against the address actually connected to, not the name: a name is resolved as the connection is made, and only addresses of the right kind are tried, so a request can't steer a Fetch at the router by naming something that resolves there. A connection limited this way is never shared with one that isn't, and never goes through a proxy, since only the proxy would know which address it went on to. So where only a proxy can reach the internet, allow the host by name, as in `meep.network.send:api.example.com`. An address written as one, such as `127.0.0.1`, is checked when it's named. `0.0.0.0` and `::` are neither. For a Listen, `meep.network.listen:private` allows binding only to a private address.

**Gates on them.** A verb checks Meep's permissions in its own code, against what it's about to touch, so only scoped ones cost more than a kept answer. `meep lsp` shows what each verb checks when you hover over it, as in "Checks meep.files.write, on each file it writes". `@permission=meep.files.write` on any module works too, and `@proof=signed` there means only a proven request may cause it, not the pipeline itself.

## How sensitive a message is: `@sensitivity`
Every message has a level, `msg.Sensitivity`, saying how bad it would be if it got out. Meep uses it to keep text out of places it would leak from. It says nothing about whether the text can be trusted: that's [`@trust`](#meeps-own-permissions).

| Level | For | Examples |
|---|---|---|
| `benign` | Nothing sensitive at all | A bus timetable, a timer's tick |
| `unmarked` | Nobody has said, so it isn't a promise that it's harmless | What most messages are |
| `delicate` | Low-threat details | Names, email addresses |
| `compromising` | High-threat details | API keys, passwords, phone numbers, personal photos, chat logs |
| `classified` | For your eyes only, and catastrophic if leaked | Medical histories, unpublished vulnerabilities, trade secrets |
| `grave` | Could endanger a life. For [extreme cases](#grave-is-for-extreme-cases), not to be used casually: it locks everything down | The whereabouts of dissidents |

They're in that order, so `Where msg.Sensitivity < compromising` works.

**Marking.** `@sensitivity` on a line gives everything the module makes a level, its errors included. [`Mark`](#mark) raises messages part-way down.

```
Interval 1h
    Fetch "~/chats/today.md" @sensitivity=compromising
        Extract split="\n\n"                        // compromising too: it's made from the above
            Mark classified where msg.Text.Contains("PRIVATE KEY")
```

- **What's made from a message is at least as sensitive as it is.** A `Batch` or `Zip` is as sensitive as the most sensitive message in it. Only [`@lower`](#lowering-a-level) says otherwise.
- **A verb can say so itself.** What it makes is then at that level whatever the line says, and `@sensitivity` only raises it.
- **`benign` lasts only while nothing is added.** `Interval`, `Extract`, `Render`, `Batch` and other verbs that bring in nothing of their own keep the level of what they were given. A `Fetch` or a `Read` brings in a file or a page nobody has spoken for, so what it makes is `unmarked` unless its line says `@sensitivity=benign`.
- **It's an error on a module that only passes on what it receives,** such as `Where` or `Save`. Use `Mark`.
- **Recordings, saved state and `meep://`** carry each message's level. Files, tables and other programs don't, so what's read back from them is `unmarked`, unless [the file or database is marked](#marking-databases-and-files-meep-mark).

**What it does.** It decides [where a message may go](#leaving-the-pipeline-clear). And from `delicate` up, the text of an error is left out of the log, `meep run`'s output and traces, since it may quote the message:

```
error from Save #2, on a compromising message (01a2a974-…): IOException. Its text is hidden, as it may quote the message.
```

The same goes for what a module says of itself once it has taken such a message, and for the target in a dry run. The `ErrorMessage` keeps its text, so an `@errors` branch can still handle it. Counts, types, times and IDs are always shown.

**Showing it while you debug:**

- **`meep run --reveal=compromising`** shows errors about messages up to that level, for that run.
- **`reveal = compromising`** under `defaults` does it whenever the pipeline runs. The pipeline needs `meep.sensitivity.reveal` for that level, which your own have, since others may read the daemon's log. Without it, the text stays hidden and the log says why.
- **Nothing shows a `grave` message's.**

<a id="watching-marked-messages"></a>
**Watching from outside the pipeline.** `meep tap`, `meep state show --json`, `meep machines` and the [daemon's other clients](clients.md#what-a-client-sees-of-marked-messages) show a marked message's type, ID, times and level, but not its content until you ask:

```sh
meep tap chats Fetch --reveal=compromising
meep state show chats --json --reveal=compromising
meep machines --reveal=compromising
```

- **You have to ask each time,** even as the daemon's own user, so that nothing private is shown by surprise while others can see your screen.
- **A client with a credential needs `meep.sensitivity.reveal`** for that level as well, as in `meep.sensitivity.reveal:compromising`, which covers `delicate` too.
- **A tap's `--where` isn't tried on what's hidden,** since whether a guess was right would give the content away. The tap says that some messages were held back.
- **An assistant using [`meep-mcp`](meep-mcp.md) never sees it,** as it can't ask.

### Lowering a level

What's made from a compromising message is compromising, even if it's only a count. `@lower` says how sensitive what a line makes is, once whatever was private has been left out:

```
Interval 1h
    Fetch "~/chats/today.json" @sensitivity=compromising
        Extract "$" as Chat
            Render liquid'{{ msg.text | size }} characters' @lower=benign
                Save "~/status/{fam.Chat.project}.txt" @expose="fam.Chat.project"
```

It's your word for it: Meep can't tell whether anything private is left.

- **It's the most sensitive the result is.** What's less sensitive already stays as it was. It takes `benign`, `delicate` or `compromising`, written on the line, so nothing in a message can choose it.
- **It covers what the module makes, not its errors,** which may quote what it was given.
- **It's an error on a module that passes on what it receives,** such as `Where`, `Save` or `Mark`, or makes something that holds it, such as `Batch`. Put it on a `Render`, `Extract` or `Run`.
- **The pipeline needs `meep.sensitivity.lower`** for the level it lowers from, which your own have up to `classified`. If it doesn't hold it, the message goes on at the level it had, and the log says so once.
- **Nothing lowers a `grave` message.**

**What can be read below it.** `fam.Chat` is still the whole chat, and what's made from it there would be marked `benign`. So an expression, template or script can't read a message that's more sensitive than its own, whether by `fam`, `msg.Parent` or `msg.Parents`: it's an error, for `fam?.Chat` too. A template can still ask whether there is one (`{% if fam.Chat %}`).

**`@expose`** names the members that are fit to use on its line, in quotes, separated by spaces. Each exposes everything inside it, so `fam.Chat.project` covers `fam.Chat.project.name`. It works on any line, in Meeplang's expressions and Liquid templates but not in Lua, and needs the same permission as `@lower`, for the ancestor's level. It never exposes a `grave` one.

**What leaves the pipeline** leaves such ancestors behind too: `Record` and `Send "meep://…"` write them as stubs, without content, even with `family=full`. The pipeline's own saved state keeps them.

### Leaving the pipeline: `@clear`

A message that's too sensitive for where a module would put it doesn't go: nothing of it is written or sent, and the module emits a `NotCleared` error about it. The message itself still goes on to the lines below, as it does past any `Save` or `WriteLine`, and each of those that would let it out asks again. Without anything on the line, this is what may leave:

| Level | `WriteLine` | `Save`, `Record`, `Insert`, `Update`, or another program on this machine | Another machine | `Learn` |
|---|---|---|---|---|
| `benign`, `unmarked` | yes | yes | yes | yes |
| `delicate` | yes | yes | yes, with a warning as it loads | yes |
| `compromising` | only to your terminal | yes | no | no |
| `classified` | only to your terminal | no | no | no |
| `grave` | never | never | never | never |

`@clear` says what may leave by one line, where it writes or sends:

```
Interval 1h
    Fetch "~/chats/today.md" @sensitivity=compromising
        Send "https://example.com/in" @clear=compromising
        Render liquid'{{ msg.text | size }} characters' @lower=benign
            WriteLine @clear=benign
```

- **It's exact, below what's usual as well as above it.** With `@clear=benign`, even an unmarked message is refused, so a line that should only ever publish what somebody has called harmless can say so.
- **It doesn't change the message.** To say that what's left is less sensitive, use [`@lower`](#lowering-a-level).
- **Only what would leave counts.** `WriteLine "one came"` and `Fetch "https://example.com/feed"` say nothing of the message that set them off, so they need no `@clear`. `Fetch "https://example.com/?who={msg.Name}"` does. An `Insert` counts by the values it stores.
- **Nothing from `compromising` up goes to another machine unencrypted,** whatever `@clear` says. Use `https://`, `wss://` or `meep://`. Another machine is any address but `localhost` and the loopback ones, and [a proxy isn't used to reach those](#fetch).
- **To send a `classified` message to another machine** the pipeline needs `meep.sensitivity.send:classified` as well, which your own have.
- **`WriteLine` in the daemon writes to its log,** which others may read. Under `meep run` it's your own terminal, unless you send the output to a file or another program, or use `--detach`.
- **Files, folders and databases made for `compromising` messages and above** can be read only by your account. A file that's there already keeps its permissions, and the log says so if others can read it.
- **A file or database that's been marked** has [a limit of its own](#marking-databases-and-files-meep-mark), in place of the table's.
- **A `Run` whose `holds=` lists `meep.network.send`** counts as sending to another machine, since its script could, unless that's scoped to this machine's addresses.
- **A reply to a `Listen`'s request** goes wherever the request came from, over its connection. Behind a proxy on the same machine, such as nginx or Caddy, that's another machine if the proxy adds `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, `X-Real-IP` or `Via`. Have yours add one, or its clients look like programs on this machine. Behind any proxy that adds one of these, wherever it is, the reply counts as encrypted only if it says `https` in `Forwarded` or `X-Forwarded-Proto`, and in both if it sends both.
- **An error that's too sensitive for an `@errors` line** goes past it to the next, rather than becoming another error, and the log says so once.
- **A verb from a plugin that doesn't say where messages go** is taken at its worst: one that sends is held to send unencrypted, and an outlet to send anywhere.

**State that goes to other daemons.** With [`standby = on`](#standby) or [`merge = on`](#merging), the group's other daemons get a copy of what a module remembers, so from `compromising` up its line needs `@clear`, as `Changed` does here:

```
defaults
    standby = on

Interval 5m
    Fetch "https://example.com/rota.json" @sensitivity=compromising
        Changed by msg.Text @clear=compromising
            Save "~/rota/today.json"
```

- **Or write `@state=local`,** which keeps its state on the daemon that runs it. After a failover the module starts afresh.
- **Without either, it's an error** if everything that reaches the module is that sensitive. If only some might be, it's a warning, and copying stops when the first one comes: the other daemons drop what they have of that module's state, and the log says so once.
- **`Change`** keeps its machines in the group's log, so in a group it needs `@clear` from `compromising` up as well.
- **State keeps the level** of the most sensitive message that went into it, over a restart too, unless the module had nothing left in it when the pipeline stopped. `meep state clear` forgets both. A machine keeps its level until it's forgotten.
- **A `grave` message's state is never saved or copied.**

**A tree remembers.** What `Learn` is taught stays in the tree, which may be shared, so it needs `@clear` from `compromising` up. If a class's name came from a message, as in `class=msg.Sender`, the tree remembers that message's level, and any verdict that lists the class is as sensitive. The words don't count, or a spam filter taught on private mail could never give a harmless answer. So somebody who can send many messages and see the scores could test whether a word they've guessed is in the tree. The tree's file [doesn't show its words](#learn) if you have a vault.

**Text that gives orders.** Some verbs from plugins follow instructions in the text they're given, as [MeepAgent](https://github.com/cwenham/MeepAgent)'s `Prompt` does when it asks a language model. Whoever wrote the text can then try to talk the model into giving away something else it was given. So there's a warning as the pipeline loads where three things meet at such a verb: text from outside, something `delicate` or above, and a line below it that could send that to another machine:

```
digest.meep(5,1): warning: Prompt follows instructions in the text it's given, and text from outside reaches it, from Fetch on line 2. So does something compromising, from Fetch on line 4, and Send on line 6 can send what Prompt makes off this machine. Whoever wrote the text could have Prompt put what's compromising in there. Keep one or the other from reaching Prompt, or take the details out on a line between Prompt and Send, and say so there with @lower.
```

`@lower` on the `Prompt` line itself doesn't stop the warning, since the text could ask for the details to be left in. On a line below it, such as an `Extract` that takes only a yes or a no from the answer, it does. What the model's own provider gets is a separate matter, which `@clear` on the `Prompt` line decides.

**Before it runs.** Meep works out how sensitive what reaches each module can be as the pipeline loads. If a message would always be refused, it's an error:

```
chats.meep(3,9): error: What reaches Send is compromising, from Fetch on line 2, and Send isn't cleared for it. Take the details out above it and say so there with @lower, or write @clear=compromising if example.com may have them.
```

If only some might be, as below a `Mark … where`, or only in the daemon, it's a warning. `Where msg.Sensitivity < compromising` above the line answers both. Each message is checked as it comes either way. `meep check --verbose` gives the most sensitive message at each module, and so does hovering over a verb in the editor. The [graph beside a file](../editors/vscode/README.md#the-pipeline-graph) marks each line that can carry something `compromising` or above, and draws the way to a line that would refuse it in red.

### Marking databases and files: `meep mark`

`@sensitivity` covers one line of one pipeline. `meep mark` says how sensitive a database or some files are, for every pipeline that runs from this Meep folder:

```sh
meep mark database shop compromising              # one of Meep's own, as in database="shop"
meep mark database ~/data/clinic.db classified    # any other, by its path, with a / in it
meep mark files "~/Medical/**" classified         # a path or a pattern, in quotes
meep mark list
meep mark remove database shop
```

The level is `delicate`, `compromising`, `classified` or `grave`, or `benign` for [a place that's public](#a-public-place).

**What's read** is at least as sensitive as the mark, whatever the line says:

- Every row that `Query` reads from a marked database is, even a count or a sum.
- So is what `Read`, `Fetch` and Lua's `meep.read` make from a marked file, what `Replay` replays from a marked recording, each file `Watch` finds, and the verdicts of a `Classify` whose `file=` is marked. An error about reading it is too.
- [`@lower`](#lowering-a-level) works as it does on any line.

**What's written** can be no more sensitive than the mark. The mark takes the place of the [usual limit](#leaving-the-pipeline-clear) for `Insert`, `Update`, `Save`, `Record`, and `Learn` with `file=`:

- A database marked `compromising` refuses a `classified` row, which would come back out as only `compromising`. One marked `classified` takes it, with no `@clear` on the line.
- With `@clear` too, the lower of the two is the limit.
- Nothing `grave` goes in, whatever the mark.
- What's made in a place marked `compromising` or above can be read only by your account.

**Mark the whole database, not a row.** If one table in it is classified, treat all of it as classified. If a pipeline only needs something harmless from it, put `@lower` on the line that leaves the rest out.

**When you store something `compromising` in a database with no mark,** the pipeline warns as it loads, with the command that marks it, since what's read back would be `unmarked`. Marking the database ends the warning, and so does `@clear` on the line.

- **Running pipelines follow a change within a second or so,** without a restart. If a line of one that the daemon is running would now be refused, `meep mark` names the line.
- **Lowering a mark needs `--lower`,** so a slip can't take protection away.
- **A mark is on the file, however it's named:** by a link, by another way of writing the path, or by `file=` instead of `database=`. If more than one mark is on a file, the highest counts.
- **It isn't part of the file.** If you copy or move the file, or take it to another machine, mark it there.
- **You can mark something that isn't there yet.** The command says that it isn't, in case the name was mistyped.
- **The list is `~/.meep/marks`,** which no pipeline can read or write. If a line in it can't be understood, no pipeline loads, and the error names the line. Those already running keep the marks they had.
- **It covers what verbs read, not programs.** Meep can't see which files a program started by `Run` opens, so put `@sensitivity` on that line.

<a id="a-public-place"></a>
**A public place,** such as a folder in a public repository, can be marked `benign`:

```sh
meep mark files "~/Projects/*/docs/AgentChats/**" benign
```

Then no pipeline can write anything there that hasn't been called `benign`, not even an `unmarked` message, whatever `@clear` says. So the line that makes what's written needs `@sensitivity=benign`, or `@lower=benign` once the private part is out.

- What's read from there is still `unmarked`, as other programs may write there too.
- It counts over any other mark on the same file, since what's in a public folder is public.
- To mark the place as sensitive later, take the `benign` mark off first.

**In one pipeline,** say the same under `defaults`, each as a level and what's at that level:

```
defaults
    sensitive-databases = "compromising shop, classified ~/data/clinic.db"
    sensitive-files = "classified ~/Medical/**"
```

It goes with the pipeline to other machines. What's read is as sensitive as the higher of this and `meep mark` says. For what's written, `meep mark` is the limit if it marks the place, since other pipelines read from there too.

### `grave` is for extreme cases

`grave` is there for a message whose contents have to be handled like plutonium. Most pipelines will never need it, and it isn't for things that are merely very private: that's `classified`. Marking a message `grave` makes Meep lock everything down and post a guard at every exit, and none of them can be talked round:

- It can be filtered, counted, transformed and dropped, and that's all.
- It can't be written, saved, recorded, sent, learned or shown. `@clear`, `@lower`, `@expose`, `reveal` and the permissions behind them all stop at `classified`.
- What's made from it is `grave` too, even a count of its words.
- It doesn't move a [state machine](#change), whose store would remember it.
- A module that has taken one keeps its state only in memory, so a restart loses it. The pipeline warns of that as it loads; `@state=none` says it's all right.

What does get out is that it was there: counts, times and IDs, and the fixed text of a `WriteLine "one came"`.

## Databases

Four verbs read and write SQLite databases, which come with Meep. The lazy way needs nothing but the verb: `Insert` under a source stores each message in a table named after its type, in the pipeline's own database, making both if they aren't there, and `Query` reads them back. A database with a schema of its own works too, made with whatever tool you like; Meep then matches messages to its columns by name. Design: [sql.md](Design/Chat/sql.md).

```
Interval 1m
    Insert                                   # each Tick in the table Ticks

Listen "http://localhost:8080/ticks"
    Query "SELECT * FROM Ticks WHERE Count > {msg.Query['since']}"
        Send

Interval 1h
    Delete from Ticks where "Created < datetime('now', '-7 days')"
```

**Which database.** Without `database=` or `file=`, each pipeline has its own, named after it: `~/.meep/databases/<pipeline>.sqlite`. `database="shop"` names one in the same folder, which any pipeline on the machine, or in the daemon, can name too, so a pipeline that collects and one that answers can share one; `database="collector"` reads the database of the pipeline called `collector`. `file="~/data/shop.db"` names one anywhere else. `database = "shop"` under `defaults` is the one a pipeline's lines use when they name none. A database in Meep's folder needs `meep.data.read` or `meep.data.write`, scoped by its name; a file, `meep.files.read` or `meep.files.write`, as Save's does. Databases Meep makes, and those in its folder, use SQLite's write-ahead log, so a reader never waits for a writer.

**Which table.** `Insert into Orders`, `Update Orders` and `Delete from Orders` name one, as SQL does, by a bare name or, for one with a space, text: `into "Order Lines"`. Without one, a message goes to its type's table: the one its type's `[Table]` attribute names (`Tick` is stored in `Ticks`), or one named after the type. A `Row` that `Query` read goes back to the table it came from, when all its columns came from one.

**The convention.** A table `Insert` makes for a message has a column for each of its type's data properties: its constructor's parameters and the properties it can be given, but not those worked out from others, nor messages inside it, nor live things such as streams. `[Column("…")]` renames one and `[NotStored]` leaves one out. Every message's `Id` and `Created` are stored too, `Id` as the key unless the type marks properties `[Key]`, since a message's `Id` traces where a row came from. `[Indexed]` asks for an index. A message whose members are only known when it arrives, such as JSON or a CSV row, is stored by those members, and a member called `id` is its key. These attributes are in the SDK, in `Meep2.SDK.Tables`, for a plugin's own types.

| .NET type | Column | Stored as |
|---|---|---|
| `bool` | `BOOLEAN` | 0 or 1 |
| whole numbers | `INTEGER` | integer |
| `double`, `float` | `REAL` | real |
| `decimal` | `DECIMAL` | a number, exact to 15 digits |
| `string`, an enum (by name) | `TEXT` | text |
| `DateTime`, `DateTimeOffset` | `DATETIME` | UTC text, `2026-12-19 10:00:00.5`, which SQLite's date functions read |
| `Guid` | `UUID` | text |
| bytes | `BLOB` | bytes |
| lists, dictionaries, records, JSON | `JSON` | JSON text, which `json_extract` reads |

A value matches a column by SQLite's type affinity: numbers go into number columns (an `INTEGER` one only when the number is whole); text into text columns, and into ones declared as dates, times, UUIDs or JSON; bytes into `BLOB` columns; anything into a column declared without a type; and null anywhere. A value that doesn't match its column is an error that says so.

**Holes are values.** In `Query`'s SQL and in `where`, each `{…}` hole is worked out for the message and passed to SQLite as a parameter, never pasted into the SQL, so nothing a message holds can change what the SQL says. So a hole is written without quotes, `Name = {msg.Name}`: a hole inside quotes is refused when the pipeline loads, since it would only be text there. To put text around one, join it: `Name LIKE '%' || {msg.Name} || '%'`. A hole can't be a table's or column's name. SQL a message chooses, as in `Query msg.Sql`, needs the message itself to hold the permission, so text from outside, from an `[Untrusted]` source such as a Listen, can't choose SQL unless a module above it trusts it with `@trust`. SQL written in the pipeline can be triggered by anything, as a Save to a path written in full can.

**SQL reaches one database.** Whether in `Query` or a `where`, SQL uses only the database its module names, so a permission for one database is only for that one: `ATTACH` and `VACUUM`, which reach other files, are errors. To use a second database, name it with `database=` or `file=` on a module of its own. A `PRAGMA` can ask something, as `PRAGMA table_info(Orders)` does, but not set anything, since some settings reach every pipeline in the process, or other files.

**Batches.** A `Batched` message reaching Insert, Update or Delete is taken as its messages, in one transaction: all of them, or, if one fails, none, with an error saying which failed. `Batch 100 within=1s` above an `Insert` stores many messages quickly. This works when nothing on the line reads the message, since `column=value`s and holes are worked out for the message that arrives.

**Errors.** Errors reaching Query are passed on. Update and Delete leave them for the error policy, since they name no row. `Insert` stores an error only on a line with `@errors`, which takes nothing else: `Insert @errors` puts each in its own table, `Errors`, and `Insert into Problems text=msg.Error @errors` where you say. Elsewhere it leaves them for the error policy, so a table is never made from an error.

### Query
Runs SQL, usually a `SELECT`, and emits a `Row` for each row, in order. Put `Batch` under it to take them as one message.

- Positional: `sql`
- Parameters: `database`, `file`
- Example: `Query "SELECT Name, Total FROM Orders WHERE Customer = {msg.Customer} ORDER BY Total DESC"`
- Emits: `Row`, whose columns are read by name, as `msg.Total`, or by position, as `msg[0]`. A column wins over a member every message has, so `msg.Id` on a row of stored messages is the stored one. Values follow the column's declared type: `BOOLEAN` is true or false, `DECIMAL` a decimal, `DATETIME` a UTC time, `UUID` a UUID, and `JSON` a value whose members can be read in turn (`msg.Address.City`); other values are as SQLite holds them. Its text, as `{msg}` gives it, is the row as a JSON object.
- Needs: `meep.data.read` for a database in Meep's folder, or `meep.files.read` for a file, for each message.
- Its rows are as sensitive as the database is marked: with [`meep mark database`](#marking-databases-and-files-meep-mark), for every pipeline, or `@sensitivity=` on this line.
- The database is opened read-only, so SQL that would change it fails: change it with Insert, Update and Delete. A database or table that isn't there is an error, not an empty answer. No rows emit nothing.

### Insert
Adds a row for each message. A passthrough: messages carry on downstream at once.

- Parameters: `into` (written without `=`), `database`, `file`, `existing` (`error`, `ignore` or `update`), and `column=value`s
- Examples: `Insert`, `Insert into Orders existing=update`, `Insert into Readings sensor=msg.Name value=msg.Value`
- Needs: `meep.data.write` for a database in Meep's folder, or `meep.files.write` for a file, for each message.
- Without `column=value`s, the message's values are stored in the columns of their names, and a property with no column there is an error, saying how to add the column, mark the property `[NotStored]`, or name the columns. With them, only those are stored, and each must name a column.
- A table that isn't there is made, as [the convention](#databases) says; one made from `column=value`s has those columns, typed by the first message's values, and an `Id` key: the message's `Id`, or the value of an `Id=` among them, as in `Insert into Books Id=msg.Isbn title=msg.Title`. Into a table that has no `Id` column, or one the message's `Id` doesn't fit, only the values named are stored.
- `existing=` says what to do with a row that has the message's key already: `error` (unless set), naming the key; `ignore`, keeping the row; or `update`, changing it to the message's values.

### Update
Changes rows. A passthrough: messages carry on downstream at once.

- Positional: `table`
- Parameters: `where` (written without `=`), `database`, `file`, and `column=value`s
- Examples: `Update`, `Update Orders status="shipped"`, `Update Orders where "Customer = {msg.Customer}" status="on hold"`
- Needs: as Insert.
- Without `where`, it changes the row with the message's key: the table's key columns, read from a `column=value` of that name, as in `Update Books Id=msg.Isbn price=msg.Price`, or from the message's members of those names. `where` picks the rows instead, and then a key column named is changed like any other.
- Without `column=value`s, it sets each column named like one of the message's own values, other than the key, and leaves the rest. With them, it sets only those.
- Finding no rows isn't an error, as in SQL; `Insert existing=update` adds a row that isn't there. A table that isn't there is an error.

### Delete
Deletes rows. A passthrough: messages carry on downstream at once.

- Parameters: `from` and `where` (written without `=`), `database`, `file`
- Examples: `Delete`, `Delete from Orders where "Total = 0"`
- Needs: as Insert.
- Without `where`, it deletes the row with the message's key; `where` picks the rows instead. Deleting nothing isn't an error; a table that isn't there is.

## Output

### WriteLine
Writes a line for each message to standard output.

- Positional: `text`
- Example: `WriteLine "{msg.route} in {msg.minutesAway} min"`

### Save
Saves each message's text to a file, appending by default.

- Positional: `path`
- Parameters: `mode` (`Append` or `Overwrite`), `root`, `any-path`, `format` (`text` or `pem`), `wait-for-disk` (`false`)
- Example: `Save "~/bus/{msg.Created:yyyy-MM-dd}.jsonl"`
- `mode=overwrite` replaces the file with each message, all at once: the text goes to a temporary file in the same folder, which then takes the old one's place. So whoever reads the file finds all of the old text or all of the new, even if Meep is killed part-way or the disk fills up.
  - The file keeps its owner, group and permissions, and one that's read-only isn't replaced. Where the path is a symbolic link, the link stays and the file it leads to is replaced.
  - `meep.files.write` is needed only for the file itself. `Watch` reports the file as `Changed`, and never reports the temporary one.
  - Some things are written over where they are, and could be left cut short: a device or named pipe, such as `/dev/stdout`; a file in a folder where you can't make new ones; another user's file; and a file with hard links.
  - If Meep is killed outright, a hidden file called `.meep-….saving` may be left in the folder. It's safe to delete.
- `wait-for-disk=true` makes Save wait until the disk has what it wrote before it takes the next message. A power cut then can't lose what's been saved, or leave an overwritten file cut short. Without it, a power cut can lose what was saved in the last half a minute or so, as with any program's files. It works in both modes, and does nothing for a device or a named pipe.
  - Each save takes longer: on a Raspberry Pi 4's SD card, about 11 ms more to overwrite a file and 3.5 ms more to add a line; on a Mac's SSD, 37 ms and 19 ms. Messages still go on downstream at once, but if they come faster than that for long, Save's buffer fills and drops the oldest. It also wears an SD card sooner.
  - A `Confirm` under it waits for the disk too, so an `Ack` under that acknowledges a queue's message only once it's safely saved.
- `format=pem` writes a certificate (a `Certificate`, or an item of Root Certificates) as PEM, so appending builds a bundle, such as a trimmed CA bundle for a microcontroller: `Enumerate "Root Certificates" all=true where=item.KeyAlgorithm == 'ECDSA'`, then `Save "roots.pem" format=pem` under it. Any other message becomes an error.
- Needs: `meep.files.write` for the file, for each message. A message that doesn't hold it isn't saved, becomes a `PermissionDenied`, and carries on downstream all the same, as every message through a passthrough does.
- What a `{msg…}` hole gives can't make the path absolute, start it with `~` or climb out with `..`, unless `any-path=true`, so behind a Listen, `Save "~/inbox/{msg.Query['name']}.txt"` only writes in `~/inbox`. Holes that don't read the message, such as constants, aren't limited.
- `root=` keeps every path inside a folder: relative paths start from it, and a path that leads anywhere else becomes an error, as in `Save "{msg.Name}.txt" root="~/inbox"`. It goes by the path as written, so a link inside the folder that points out of it is followed.

### Record
Records each message, with its family, to a file that `Replay` and `meep run --replay` read back as the same messages. A passthrough, as Save is: messages carry on downstream at once.

- Positional: `path`
- Parameters: `bodies` (1MB), `redact`, `family` (`named`, `full` or `stubs`), `keep`, `max`, `sign`, `root`, `any-path`
- Example: `Record "~/recordings/orders-{msg.Created:yyyy-MM-dd}.meeprec" keep=14d`
- Needs: `meep.files.write` for the file, for each message, as Save does, and for the recordings `keep=` and `max=` delete. The path's holes, `root=` and `any-path=` work as Save's.
- A path that changes, as one with a date does each day, starts a new recording. A recording already there is continued with another run. Files and folders it makes are readable by their owner only.
- Messages are written in segments, compressed, each closed after a minute or 4 MB. Text and bytes longer than `bodies=` are cut there, with their whole length and a hash.
- The values of `Authorization`, `Proxy-Authorization`, `Cookie` and `Set-Cookie` are left out. `redact="X-Api-Key, X-Token"` leaves out more; `redact=none` leaves out nothing.
- An ancestor more sensitive than the message, above an [`@lower`](#lowering-a-level), is always a stub, whatever `family` says.
- `family=named` records a message's ancestors as stubs, but for those the pipeline reads with `fam.X`, and credentials, verifications and proofs, which are always recorded whole. A Liquid template's `fam.Weather` and `fam["Weather"]` count. A template that reads `fam` any other way, as `fam[msg.Kind]` or `{% for a in fam %}`, could read any ancestor, so every one is recorded whole, and loading the pipeline says so. `full` records every ancestor whole; `stubs`, none.
- `keep=14d` and `max=1GB` delete this module's oldest recordings: files its path matches, with any hole standing for any text, that are recordings of this pipeline. The one being written is never deleted.
- `sign=true` signs each segment with this machine's authority key (`meep trust init` makes it), as an SSH signature in the `meep-recording` namespace. A daemon that trusts the key for recordings (`meep trust add-authority <name> <its authority.key.pub> --recordings`) then believes, on replay, what only this one saw: which challenges its Listens issued, and which client certificates TLS proved.
- A message that can't be written is recorded as a stub with the reason, and counted. Live things, such as a connection, aren't written.

### The daemon's clients
`meep daemon` answers its API on a local socket, and with the settings' `listen`, at an https:// address for other machines. A client presents a credential with each request, in `Meep-Credential`, and signs the request with its key, as for `Verify` (HTTP Message Signatures, covering at least `@method`, `@authority`, `@path` and `@query`, and `content-digest` with a body). The daemon verifies both, and its credential's permissions, as a gate finds them, say what it may do:

| Permission | Lets a client |
|---|---|
| `meep.daemon.observe` | list pipelines, watch their counts, read their graphs and source, tap modules, subscribe |
| `meep.daemon.inject` | send messages into a running pipeline, which hold no more than the client's credential does |
| `meep.daemon.control` | start, stop, reload and edit pipelines, and stop the daemon. A pipeline it starts holds no more of Meep's permissions than its credential does; it may edit only a pipeline that holds nothing its credential doesn't |

- Over the local socket, the daemon's own user may send requests without a credential and do everything; anyone else needs one. From another machine, every request needs one.
- A WebSocket (`/ws`) is opened with a signed upgrade, or, by a client that can't sign one, such as a browser's page, without a credential and then answering the daemon's challenge as for a Listen's. Every request over it is then that client's.
- `meep daemon client <name> --permission meep.daemon.observe …` makes a key and a credential for a client in one step, issued by this machine's authority, and says how to use them.
- What a client opened, a stream or a WebSocket, ends when its credential is revoked (`meep trust revoke`), when a grant or a definition change takes away what it was given, and when it expires.
- `permissions.meep` can narrow these as any other, as in `#permission meep.daemon.control authority=home`. The daemon's own user, on its socket, isn't bound by them.
- The protocol, for a client of your own such as Synesthesia, is in [clients.md](clients.md). `meep` and other clients take `MEEP_DAEMON` (an https:// address), `MEEP_CREDENTIAL` and `MEEP_IDENTITY` (a credential and its key), `MEEP_CLIENT_CERTIFICATE` and `MEEP_CLIENT_KEY` (for mutual TLS) and `MEEP_DAEMON_CA` (the authority to trust the daemon's certificate by).

The daemon's settings file (`~/.meep/daemon/daemon.meep`) has, under `defaults`:

```
defaults
    meep-names = "meep.example.com, proxy.example.com:443"   // names this host answers to besides its own
    listen = "https://0.0.0.0:7380"       // the API for other machines, over TLS
    certificate = "server.pem"            // its certificate, and key = "server.key" if the key is apart
    client-certificate = "required"       // clients must also show a certificate from a root in roots/
```

`meep-names` counts for every `Verify` on the host too: a signed request or a connection's answer addressed to one of them is to this host.

### Send
Sends messages on. Every Send is a passthrough: messages carry on downstream before the send has finished. Chosen by whether there's an address, and its scheme.

| Inflection | Positional | Emits | Parameters |
|---|---|---|---|
| Reply | none: replies through the message's lease | — | `text`, `status`, `content-type`, `error-reply`, `error-status`, `details`, `end`, `final` |
| Broadcast | `to`: a Listen.WebSocket's name | — | `text` |
| HTTP | `url`: `http://`, `https://` (POST) | `HttpResponse` | `text`, `content-type`, `timeout`, `max-size` |
| TCP | `url`: `tcp://` | `TcpMessage`; `TcpConnected`/`TcpDisconnected` with `connections` | `text`, `end`, `length`, `credential`, `identity`, `timeout`, `tries`, `retry-delay`, `connections`, `max-size` |
| Meep | `url`: `meep://` | `MeepConnected`/`MeepDisconnected` with `connections` | `credential`, `identity`, `window`, `family`, `bodies`, `drain`, `deadlines`, `connections`, `ping` |
| WebSocket | `url`: `ws://`, `wss://` | `WebSocketText`, `WebSocketBinary`; `WebSocketConnected`/`WebSocketDisconnected` with `connections` | `text`, `credential`, `identity`, `timeout`, `tries`, `retry-delay`, `connections`, `max-size`, `ping`, `max-queued` |

- Examples: `Send text="Hello"`, `Send "Room"`, `Send "https://api.example.com/claims"`
- Needs: `meep.network.send` for the host and port, for HTTP (and each redirect), TCP and WebSocket. Replies and broadcasts need nothing: they answer connections a Listen accepted. With `credential=`, `meep.files.read` for the credential and its key.
- **Only HTTP follows a redirect,** checking first that the message may go where it leads: `meep.network.send`, and [how sensitive it is](#leaving-the-pipeline-clear). A server that answers a `ws://`, `wss://` or `meep://` Send's handshake with one isn't followed, not even to another path or from `ws://` to `wss://`, so nothing is sent. A WebSocket Send gives an error for the message, after its `tries=`: "The server redirected the connection to wss://example.com, and a WebSocket doesn't follow a redirect." A Meep Send says so in the log, holds its messages and keeps trying. The error names the scheme, host and port, but not the path, which may have a token in it. If that's where the messages should go, put the address in the pipeline.
- `credential=` (a `-cert.pub` file) and `identity=` (its private key) make a TCP or WebSocket Send answer a Listen's `challenge=` when it connects, so the Listen's `Verify` knows who sent what. Both or neither. A Send with them expects every connection it opens to start with a challenge, and doesn't share connections with Sends that answer as someone else. An unencrypted Ed25519 key is used by Meep itself; any other, through `ssh-keygen -Y sign`, which can use ssh-agent.

- `Send "meep://blackberry.local/Frames"` sends each message, with its family, to an inbox on another daemon (a `Listen "meep://…"`), at the port in the address or 7380, the daemon's usual one. It proves who it is with this daemon's peer identity (`meep trust peer`), or `credential=` and `identity=`, and the other daemon's credential must verify here and hold `meep.peer.receive` for the host name written, before anything is sent. Both daemons trust each other's authority: `meep trust add-authority`. A message the other daemon can't make, such as one with a [choice](expressions.md#choices) its version doesn't have, arrives as a stub with no content, and its Listen says why.
- A Meep Send holds each message until the other daemon acknowledges it, up to its `window=` (256), so each arrives at least once while both daemons run: after a reconnect it sends again from the first not acknowledged, and the other daemon drops any it took already. It sends them in order, though that isn't promised. While the other daemon is down it tries again after a random wait of up to 1 second, then up to 2, 4 and so on to 30, so senders that lost the same daemon don't all come back at once. A deadline travels as the time the message had left; `deadlines=trip` takes off half the round trip, and `deadlines=utc` sends the time it expires, for daemons whose clocks agree. A message that expires while it waits is dropped. When the pipeline finishes, it waits up to `drain=` (10 s) for what it holds to be acknowledged. When the pipeline is asked to stop, it doesn't wait. What it holds is in memory, so it's lost if this daemon stops.
- `family=` says which ancestors travel with their content: `named` (the default), those the other pipeline names in `fam.X`; `full`; or `stubs`. One more sensitive than the message, above an [`@lower`](#lowering-a-level), is always a stub. Text and bytes longer than `bodies=` (1 MB) are cut, as Record cuts them. A deadline travels as the time it had left, so clocks that disagree don't change it.

## Acknowledging and confirming

A message taken from a queue has to be acknowledged, or the broker delivers it again; a message published to one isn't safe until the broker confirms it. `Ack`, `Reject` and `Confirm` let a pipeline say where that happens. Neither knows any one broker: a plugin's Listen gives its messages a lease `Ack` and `Reject` can settle, and a plugin's Send tells `Confirm` when the broker has answered. See [acknowledgements.md](Design/Chat/acknowledgements.md) for the design.

```
Listen "amqp://localhost" queue="orders" secret="rabbit" as Orders
    Extract "$.items[*]"
        Send "amqp://localhost" exchange="shipping" routing-key="{msg.region}"
            Confirm within=5s
                Batch by fam.Orders
                    Ack
```

Here each order is acknowledged only once every item made from it has been published and confirmed, so nothing is lost if the pipeline stops part way: the broker delivers the order again.

### Confirm
Holds each message until the Send above it has finished with it, and the broker has confirmed it where the Send can tell, then passes it on; or emits an error made from it, saying which Send failed and why, if the send failed or wasn't confirmed within `within=`.

- Parameters: `within` (30 s)
- Example: `Confirm within=5s`, indented under the `Send` it confirms
- Every Send is a passthrough: without `Confirm`, modules under it get each message before it's sent, so an `Ack` there acknowledges a message whose Send may yet fail.
- It waits for every passthrough module above it that the message, or what it was made from, went through: a Send that learns later, as `Send.RabbitMQ` does from publisher confirms, once the broker answers; any other Send, `Save`, `WriteLine` or `Record` once it has handled the message without an error. Modules in other branches the same message reached aren't waited for. The loader warns of a `Confirm` with nothing above it to wait for.
- Messages go on as they're confirmed, not necessarily in the order they came. An error goes on at once, except one from a Send it waits for, which its own error for that message already tells.
- When a pipeline has nothing else left to do, `Confirm` waits for what's still unconfirmed, each up to `within=`; when it's asked to stop, it doesn't wait, and what's unconfirmed becomes an error saying the pipeline stopped first.

### Ack
Tells the queue a message came from that it has been dealt with, so it isn't delivered again; or rejects it. It then passes the message on.

- Parameters: `reject`, `requeue`
- Example: `Ack`, or `Ack requeue=true`, or `Ack reject=msg.Status >= 500`
- It acknowledges a message, and rejects an error, or a batch holding one, unless `reject=` decides for each message. A rejected message isn't delivered again unless `requeue=` says so; the queue's dead-letter queue, if it has one, gets it instead.
- It works with any source whose messages carry a lease that wants acknowledging (`IAckLease`), found on the message or anything made from it. A message with none is an error, since nothing would be acknowledged; an error with none is passed on.
- A message is settled once, by whichever `Ack` reaches it first. Where a message is split into pieces, gather them back with `Batch by fam.X` first, or the first piece acknowledges it for all.
- An error it rejects is still logged, but doesn't count towards stopping the pipeline, so bad messages can't stop a consumer.
- What happens to a message nothing acknowledges is the plugin's to say: `Listen.RabbitMQ`, for one, rejects it unless its `unacked=` says otherwise.
- To reject a message that isn't an error, use `Reject` in the branch that decides to.

### Reject
Tells the queue a message came from that the pipeline won't take it, for a message the pipeline decides against without anything having failed. It then passes the message on; the rejection isn't an error.

- Parameters: `requeue` (false), `delay`, `reason`
- Example: `Reject`, or `Reject requeue=true delay=30s reason="warehouse {msg.warehouse} is closed"`
- A plain `Reject` gives the message up, to the queue's dead-letter queue if it has one. With `requeue=true` it's delivered again; give `delay=` with it, or the message comes straight back, over and over, and a queue with a delivery limit (as RabbitMQ's quorum queues have) soon drops it.
- `delay=` holds the message that long before rejecting it. While it's held, it takes up one of the messages the source may have in flight (`prefetch=` on `Listen.RabbitMQ`), which slows the consumer too. When the pipeline finishes or stops, what it's holding is rejected at once.
- `reason=` is for queues that record why; an error's own text is the reason unless it's given.
- A message is settled once, by whichever `Ack` or `Reject` reaches it first, and every branch gets every message. Put a `Where` above `Reject` that keeps its messages out of the branch that acknowledges:

```
Listen "amqp://localhost" queue="orders" as Orders
    Where msg.warehouse == "closed"
        Reject requeue=true delay=30s reason="warehouse closed"
    Where msg.warehouse != "closed"
        Send "amqp://localhost" queue="shipping"
            Confirm
                Ack
```

## Saved state

The daemon saves each pipeline's state, so a pipeline that stops or a daemon that restarts carries on where it was. `meep run --state` saves it too, in the same place, so a pipeline can be stopped in the daemon and run by hand with its state. It's kept in `~/.meep/state/<pipeline>`, by the pipeline's name.

What's saved:

- `Interval`: its count, and when its last tick was due.
- `Enumerate`: its place in the book.
- `Expect`: the keys it watches, each with its last message.
- `Watch` with `existing=changed`: each file's size and time of last change, and the paths messages added.
- `Changed`: a hash of the last value for each key.
- `Batch`: the messages in a part-filled batch that carry no lease, as from an `Interval` or a `Fetch`. After a restart they start the batch again, which goes out `within` after the restart.
- `Zip`: the messages waiting for a partner that carry no lease, with their keys. After a restart they wait again, their `within` counted from the restart. A changed `by` starts afresh.

A message with a lease, as from a queue or an HTTP request, isn't saved by `Batch` or `Zip`: whoever gave the lease sends it again, as a queue redelivers what wasn't acknowledged. This is at least once, not exactly once: a crash or power cut after a batch or pair goes out, and before the next write, sends its saved messages again. When the pipeline is stopped, as when the daemon restarts, a part-filled batch isn't sent and nothing `Zip` holds becomes an error: they're kept for the restart, and what has a lease is let go for its source to send again. A pipeline that finishes, as a `meep run` whose sources have run out, still sends a part-filled batch and gives up on what `Zip` holds, as do both when the state isn't saved. `Learn` and `Classify` keep their own files, except in a merged pipeline (see "Merging").

State follows its module when the pipeline's text changes: a module added above it, or a module renamed, doesn't lose it, as for a live change. A module whose parameters change what its state means, such as Expect's `by`, starts afresh, with a notice. A module in a branch that `Distribute` copies keeps its state only while the number of copies is the same.

Changes are written once a second, or once every 5 seconds on an SD card, as a Raspberry Pi's is, since a card wears with what's written to it. The files are synced to the disk, so at most that long is lost when the machine loses power. Times are saved in UTC. After a restart, if the computer's clock isn't synchronised yet, as on a Raspberry Pi without a real-time clock, restored timers wait for it, up to 2 minutes.

Under `defaults`:

- `state-flush`: how often changes are written, `1s` unless it's set, or `5s` when the state is on an SD card or eMMC (an `mmcblk` device on Linux).
- `state-snapshot`: how long the log of changes may grow before it's folded into a new snapshot, `1MB` unless it's set.
- `state-memory`: the most one module's state may take, `64MB` unless it's set.
- `state-damaged`: what happens when a saved file is damaged, as by a failing SD card. `carry-on`, the default, starts with what could be read: a damaged snapshot gives way to the one before it, and a damaged log keeps the changes before the damage. The damaged rest is kept beside it, named `.damaged-` and the time, and the daemon says what was lost. `stop` leaves the files as they are and doesn't start the pipeline, saying what's damaged, until `meep state clear` forgets the state or the setting is changed. A write a crash or power cut left unfinished at the end isn't damage, and is cut off either way.
- `state-keep-removed`: how long the state of a module taken out of the pipeline is kept, `7d` unless it's set. `none` forgets it at once. See below.

A module can be commented out to try something, and put back. While it's gone its state is set aside, and counts towards no limit; when it's back it carries on from there, wherever it is in the pipeline, whether the text was changed live or between runs. An `Interval` that was away treats the ticks it missed as it would after a restart. A module put back is known by its name (`as`), or, without one, by having the parameters it had: another `Enumerate`, of another book, starts afresh, and the first one's place goes on waiting.

**Name the modules that keep state, if you expect to change their parameters later,** as in `Interval 5m as Poll` or `Expect by msg.Topic every=15m as Heartbeats`. A name tells Meep which module is which when the text no longer does: when one is taken out and comes back with a new period, or when one of two alike is deleted and the other edited in the same save. Without a name, the first starts afresh, and in the second the module left can take the deleted one's state. A parameter that changes what the state means, such as `Expect`'s `by`, still starts it afresh, named or not.

On a module, `@state=none` keeps its state in memory only, forgotten on a restart, as it was before state was saved. `@state=local` saves it but will never send it to another daemon. State that's [too sensitive for the other daemons](#leaving-the-pipeline-clear) is treated the same unless the line has `@clear`.

`meep state show <pipeline>` lists what's saved; with `--json`, every entry too, its value as JSON: times in UTC, durations as Meeplang writes them, bytes in base64, a verb's own records as a list of their fields, and each saved message whole, as a tap shows it. The entries of a container that [marked messages](#watching-marked-messages) went into are left out unless you add `--reveal=<level>`. `meep state clear <pipeline>` forgets it, or one module's with `--module`, or with `--removed` only what's set aside from modules taken out, which `meep state show` lists last with when each will be forgotten. It doesn't touch the daemon's Raft log, which is in `~/.meep/raft` (see `clients.md`). Through the daemon, these need `meep.state.read` and `meep.state.write` for the pipeline, as in `meep.state.read:greenhouse`. A pipeline the daemon is running is stopped, cleared and started again.

### Standby

In a Raft group (`clients.md`, "A group of daemons"), a pipeline can run on one daemon while the others keep its state, ready to take over. Load it on every member, with this under `defaults`:

```
defaults
    standby = on
    state-flush = 1s
```

- The group's leader runs it. Each other voter builds it but starts none of its modules: it connects to the leader and follows the pipeline's state into its own `~/.meep/state/<pipeline>`. `meep list` there says `standby`, and why, as in "following strawberry.local, at frame 1204 of term 3".
- When the leader goes, the member elected in its place starts the pipeline from the state it followed, and the others follow it instead. Election takes 2 to 4 seconds after a leader fails. A witness never runs or follows a standby pipeline, and neither does a daemon in no group, which runs it as it would any other.
- The leader sends what changed each time it writes it, so `state-flush` sets how much a failover can lose: what changed since the last write. As with a restart, that's at least once: whatever the lost changes recorded happens again on the new leader, such as items `Enumerate` had already emitted. A shorter `state-flush` loses less. On an SD card it's 5 seconds unless set, and every write wears the card, the followers' too, so give standby pipelines machines with an SSD where you can.
- `standby-grace` under `defaults`, such as `standby-grace = 5s`, holds `Expect`'s `Missing` reports for that long after the pipeline starts on a member, since nothing could be seen during the failover. A key that comes in time isn't reported; one that doesn't is reported when the grace ends. Without it, each key whose time fell during the failover is reported at once.
- A planned move loses nothing. `meep raft lead <member>`, and stopping the daemon that leads, stop its standby pipelines first and wait up to 5 seconds for the member taking over to have their last changes, then hand leadership over. A stopping daemon hands it to the voter furthest along.
- Each change carries the leader's term. A follower refuses changes from a term older than one it knows of, and tells the daemon that sent them, which stops the pipeline: a leader cut off from the group can't overwrite what the new one has done.
- Times in the state, such as when an `Interval` was last due, are moved by the difference between the leader's clock and the follower's when it's 50 ms or more, as Raft measures it. Times in held messages are left as they were.
- A module with `@state=local` keeps its state on the daemon that runs it, and starts afresh on another. So does one that took a message [too sensitive for its line](#leaving-the-pipeline-clear) to send there.
- Only members of the group can follow, each proving who it is with its peer identity (`meep trust peer`), at the daemon's `@standby` inbox. A follower that falls more than 4,096 changes or 64 MB behind is cut off and starts again from a copy of the whole state, as one may after a failover, when it had changes the new leader didn't.
- `meep raft status` lists the standby pipelines: those running here, with how far behind each follower is, and those followed here. `meep state show <pipeline>` says the same for one.
- `meep run` doesn't stand by: it isn't in a group, so the pipeline just runs.

### Merging

A pipeline can also run on every member of a Raft group at once, each writing the same state, which merges. Load it on every member, with this under `defaults`:

```
defaults
    merge = on
    state-flush = 1s
```

- Every member that loads it runs it, witnesses included. Each connects to the others' `@merge` inbox, takes a copy of their merged state, and then each change as it's written. What it takes is merged into its own state and written to its own `~/.meep/state/<pipeline>`, so it also passes on what it heard to a member that can't reach the first.
- Only state made to merge does: counters, which each daemon adds to, and latest values, where the latest write wins. Each write is stamped with a hybrid clock, the wall clock moved past anything already seen from another daemon, and the daemon's ID. A removal is kept for 7 days (`merge-tombstones` under `defaults`), so it beats the writes before it; a member away for longer drops what it had from before that.
- `Learn`, `Classify` and `Forget` keep their trees in the pipeline's state as counters, one for each word in each class and one for each class's documents, instead of in files. What every member learns adds up, so `Classify` gives the same answer on each once their changes have merged: learn everywhere, classify anywhere. The words are kept as they are, since each daemon's vault has a key of its own, and a tree file whose words are hashed can't be taken in. The first time a tree is opened this way, a tree file from before is taken in once as this daemon's own counts, and left where it was; a copy of the same file taken in on two members counts twice. `Forget` takes away what this daemon has seen of a class, so what another member learned meanwhile stays. A tree named `shared:`, or kept in a file of its own with `file=`, can't be used in a merged pipeline, and `save-every` does nothing there.
- `Expect` keeps the last sighting of each key as a latest value, so a key seen on any member counts as seen on all. Each key has an owner among the group's voters, chosen by rendezvous hashing of the key and the voters' IDs, and only the owner reports it `Missing` or `Late`: once, not once per member. A member that joins or leaves takes or gives up only its own share of the keys. An owner not heard from for 5 seconds is stood in for by the next in line, so during a partition both sides may report a key: at least once, never not at all. So is a member that doesn't run the pipeline yet, 5 seconds after this one started: start a merged pipeline on every member at about the same time, or the first stands in for the rest until they do. `standby-grace` holds reports for that long after the pipeline starts here, as for standby.
- `Batch`, `Zip`, `Interval`, `Enumerate`, `Changed` and a `Watch` with `existing=changed` can't merge: in a merged pipeline each must say `@state=local`, so each member keeps its own (each member's `Interval` ticks), or `@state=none`. A plugin's verb that keeps state that doesn't merge keeps it on each member, and says so once.
- What's [too sensitive for its line](#leaving-the-pipeline-clear) isn't merged. Counts that other members had merged from a module before it took such a message stay with them.
- Members merge only while they run the same text of the pipeline, and of the files it includes. While a rolling upgrade is under way, `meep raft status` says which don't, and they catch up in full when the texts match again.
- Only members of the group can merge, each proving who it is with its peer identity. Merging needs no grant beyond that; `meep.state.read` and `.write` still guard `meep state show` and `clear`.
- `meep raft status` lists merged pipelines, each with the members it merges with, when each was last heard from, and how many entries came from each. `meep state show <pipeline>` marks containers `counters` or `latest`, with how many daemons wrote to them, how many removals they hold, and how many of their keys this daemon owns. `meep list` gives whom a merged pipeline merges with as its reason.
- A daemon in no group, and `meep run`, run a merged pipeline alone, owning every key.
- A pipeline starts merging as it starts, and stops as it stops. Adding `merge = on` to one that's running, or taking it out, waits until it's stopped and started again; the reload, the edit and the daemon's log say so.

## Not counted here

- `Parse`, `Build` and `Host` in `src/Meep2.Meeplang/Hosting/HostingModules.cs` are modules the host uses to run pipelines, not verbs written in Meeplang.
- `Shout` in `tests/Meep2.TestPlugin` is a test plugin's verb.
