# Hand-over: what Synesthesia needs to know from Meep2

Started 25 November 2026, for a session that updates Synesthesia (`~/Projects/Synesthesia`) to match Meep2. It lists what changed in what the daemon and `meep lsp` send and accept, so that session needn't read every design doc. Add to it as Meep2 changes more.

**Since 25 December 2026, one session works in both repositories,** so this is a reference rather than something to pass on. Synesthesia is up to date with everything here, as of Meep2's bdef38a (2.0.74), on its branch `claude/meep-in-step`. What's still open between the two is listed in one place, the top of `docs/Design/meep2-prompts.md` there.

- **Phases 1–7, the permissions work** (`docs/Design/Chat/permissions/permissions.md`), are done in Synesthesia: its b1791dd (29 November 2026) follows Meep2's fa6b467, and its de42a26 (1 December) finds daemons that start with the machine. They're kept here for reference.
- **[Since phase 7](#since-phase-7-29-november-to-24-december-2026)** is what's new for Synesthesia, up to Meep2's 6640a07 (23 December 2026), `meep://` flows and its own asks, from [the first four](#four-of-synesthesias-asks-24-december-2026) to the end (24 December).

## Phases 1–3: credentials, the trust store and `Verify`

- **A new verb, `Verify`**, with inflections Credential, Certificate and Permission, from the runtime's own assembly (`RuntimeModules.Assembly`) beside the core modules. `meep/verbs` and the daemon's verb catalogue list it; it emits `VerifiedMessage`.
- **New message types** a tap or a graph link may show: `Credential`, `Certificate`, `Permission`, `Grant` and `VerifiedMessage` (with `Success`, `Failures`, `Permissions`, `Notes`, `Proof` and `IsGenuine`). A `VerifiedMessage` can't be injected, nor anything descended from one; the daemon's inject makes only text and JSON, so nothing Synesthesia does today is affected.
- **The daemon reads `~/.meep/trust`** when it starts and logs `[trust]` lines about it. `meep trust` manages it; nothing in the API does yet.

## Phase 4: gates

- **Subscriptions: a new count, `denied`**, the last of each module's counts, after `refused`. So module counts are now `received, handled, emitted, passed, busy, queued, dropped, filtered, failed, restarts, expired, refused, denied`, and among a pipeline's or the host's totals, `sourced`, `bytesReceived` and `bytesSent` each move one place along (to 13, 14 and 15, counting from 0). `hello` gives the names in order; if Synesthesia reads any count by its position, it needs changing (Q294).
- **`GET /pipelines/{name}/graph` and `meep/graph`: `permissions` on each module**, a list of names such as `["ReadNotes", "meep.files.write:~/notes/**"]`, or absent when the module isn't gated. It's what a message needs to reach the module: its `@permission`s, then what its verb always requires. On a source, it's what the pipeline must hold for the source to start. A drawing can put a lock on such a module.
- **`ModuleStats` has `Denied`**, so the pipeline detail the daemon sends (`modules[].counts`) has `denied` too: messages refused at the module's gate, refusals by its own checks in code, and for a Listen with `signature=required`, requests it answered with 401.
- **A new error type, `PermissionDenied`**, with `Gate`, `Needed` and `Reasons`, which taps and unhandled-error logs will show. In a tap's JSON, `Gate` is the module's label and `Needed` a list of `{Name, Scope}`. A good thing to make readable, such as listing the reasons one to a line.
- **New Meeplang:** the `@permission=Name` modifier, written more than once for several; `#permission` lines at the top of a pipeline; and `signature=required` on `Listen` for HTTP. Synesthesia's editor, if it highlights or completes Meeplang itself, should know them; `meep lsp` already does.
- **OpenTelemetry:** `meep.module.messages` has `meep.event = denied`, and a refusal adds a `meep.permission.denied` event to a span (phase 5 makes it a span of its own, Q298).
- **The daemon's unhandled-error log** has a `PermissionDenied` for each refusal nothing handled. Refusals never stop a pipeline.

## Phase 6: Meep's own permissions and a pipeline's own credential

- **Every message from a source now has a parent**: a `VerifiedMessage` with `Kind` `Pipeline` and `Proof` `Pipeline`, whose `Subject` is a `PipelineCredential` (`Vouch`: `Owner`, `Signer` or `Nobody`, `Holder`, `KeyFingerprint`, `Why`, `Permissions`). A tap's ancestors (`MessageJson`'s fam) show it at the top of every message's family, and a message sent in through the daemon's inject gets it as its parent too. It's emitted by a module info of its own, `Pipeline` number 0, which isn't in the graph. A drawing of a message's family may want to show it as the pipeline, not as a module.
- **New refusals** from Read, Save, Fetch, Send, Listen, Learn, Classify and Forget, as `PermissionDenied`, when a pipeline doesn't hold Meep's own permissions (`meep.files.read`, `meep.files.write`, `meep.network.listen`, `meep.network.send`). A pipeline you run holds them, so they only appear for one nobody vouches for (an unsigned URL in developer mode) or one that starts with less (`#holds`). A refused source logs a notice, "… stopped, as it needs …", and stops.
- **New message type, `AuthorityKey`**, from `Parse`, and a new inflection, `Authorise.Authority`, in the verb catalogue.
- **New Meeplang:** `#holds` lines at the top of a pipeline, `@proof=pipeline`, and the network scopes `public` and `private`.
- **The verb catalogue** has `checks` on each inflection: what it checks in its own code, as "meep.files.write, on each file it writes". Good for a verb's description in a palette.
- **A running source can stop** when the trust store changes under it, with a `PermissionDenied` from it and a notice in the log, "… stopped, as the pipeline no longer holds …".

## Phase 5: `Parse`, `Authorise` and `Revoke`

Phase 5's verbs (`Parse`, `Authorise`, `Revoke`), refusal spans and `@proof` gates are in its doc, `docs/Design/Chat/permissions/permissions-phase-5.md`; nothing in them changes how Synesthesia connects.

## Phase 7: the daemon's clients, mutual TLS and connection challenges

This is the phase that changes how Synesthesia connects. The protocol is written out in `docs/clients.md`; this is what changed.

- **`meep daemon client <name> --permission …`** makes a client's key and credential on the daemon's machine, for testing Synesthesia as a client that isn't the daemon's own user.
- **Tokens are gone.** No `Authorization: Bearer`, no `MEEP_TOKEN`, no `meep daemon token` or `meep daemon revoke`, no `POST /tokens/reload`, and no `~/.meep/daemon/tokens`. A client that isn't the daemon's own user, on its local socket, presents a credential instead.
- **Over the local socket as its own user, nothing changes**, through an SSH tunnel too: no credential is needed, and everything is allowed. That's how Synesthesia connects today, so it keeps working unchanged.
- **A credential, and a signature on every request.** `Meep-Credential` (an OpenSSH certificate), and `Signature-Input` and `Signature` (RFC 9421) labelled `meep`, covering `@method`, `@authority`, `@path` and `@query`, and `content-digest` with a `Content-Digest` header when there's a body; `created`, a fresh `nonce` and `keyid`. The signature is an SSHSIG in the `meep-request` namespace, made within 60 s of the daemon's clock. Over the socket, `Host: localhost`. A Secure Enclave key (`ecdsa-sha2-nistp256`) can sign; `docs/clients.md` gives the SSHSIG layout, so Synesthesia needn't run `ssh-keygen`.
- **`/ws` is opened with a signed upgrade**, and every request over it is the signer's: frames aren't signed one by one. Or, for a client that can't sign the upgrade, opened without a credential, after which the daemon's first frame is `MEEP-CHALLENGE 1 <nonce>` and the client's first must be `MEEP-PROOF 1 …`, as `docs/clients.md` describes (Q326). The daemon's own user on its socket gets no challenge. The socket closes when the credential is revoked, expires, or no longer holds what it was given, with the close reason "Its credential was revoked, expired, or no longer holds what it was given."
- **Permissions, not capabilities.** `GET /` now answers `permissions` (`["meep.daemon.observe", "meep.daemon.inject", "meep.daemon.control"]` or fewer) where it answered `capabilities` (`["observe", …]`), and adds `client`: the credential's key ID, or "…, the daemon's own user". A 403 says "That needs meep.daemon.inject, and your credential holds meep.daemon.observe." A 401 has `details`, one line per failure, each starting with its code (`StaleSignature: …`).
- **Remote daemons.** With `listen` in its settings, a daemon also answers at an https:// address, perhaps needing a client certificate (mutual TLS) from a root in its trust store. Synesthesia could reach a remote daemon this way rather than through an SSH tunnel; it would need the daemon's address, the certificate to trust it by, a client certificate if asked, and the credential and its key. Try a name's addresses together or IPv4 first: a `.local` name's IPv6 link-local address often doesn't answer, and a signature held up a minute is stale.
- **Injected messages hold what the injector does.** A message Synesthesia injects as the daemon's own user descends from the pipeline's own verification, so a Save or Send it reaches works as for the pipeline's own messages (in phase 6 it held nothing and was refused). One injected by a client with a credential descends from that credential's verification, a `VerifiedMessage` of `Kind` `Credential` emitted by `Client` number 0, which a family drawing may show as the client.
- **Pipelines started by a client** hold no more of Meep's permissions than its credential; their `PipelineCredential` has `StartedBy` and `StarterFingerprint`, and the log says "[name] was started by …, so it holds no more than …". A client may edit only a pipeline that holds nothing its credential doesn't (403 otherwise).
- **New message types** a tap may show: `ConnectionProof` (`Nonce`, `Address`, `Binding`, `Credential`, `Encrypted`, `IsGenuine`), at the top of every message from a connection a Listen challenged, and `Certificate` with `ProvenByTls` at the top of requests to a Listen that asked for client certificates. `VerifiedMessage.Proof` may now be `Connection` or `Tls` in practice.
- **New Meeplang:** `client-certificate=` on https:// and wss:// Listens, `challenge=` on TCP and WebSocket Listens, and `credential=` and `identity=` on TCP and WebSocket Sends. `meep lsp` knows them. A Listen that closes an unanswered challenge counts it as `denied`.
- **New daemon settings** (`daemon.meep`): `meep-names`, `listen`, `certificate`, `key`, `client-certificate`.

## Since phase 7 (29 November to 24 December 2026)

Nothing here stops Synesthesia connecting: the protocol, the subscription's shape and the order of the counts are as phase 7 left them. `GET /`, the lists, the graph, `meep/verbs`, the subscription and the new `GET` routes were tried against a daemon and a `meep lsp` built from `main` at 5ae3c08. Flows over `meep://` are tested between two daemons in Meep2's own tests. What needs a group of daemons (`standby`, merging, `members` in `GET /raft`), the routes that change things and the refusals are described from the code and docs.

### What could look wrong today

- **A new pipeline state, `standby`**, beside `running`, `restarting` and the rest, in `GET /pipelines`, the subscription's `list` and the host's `states`. The pipeline is loaded, with a graph, but runs on another member of a Raft group; none of its modules are started, so its counts stay at 0. It isn't a fault. `reason` says what it's doing: "following strawberry.local, at frame 1204 of term 3".
- **`reason` on a `running` pipeline.** A merged pipeline's says whom it merges with. Don't take a reason to mean something failed.
- **The family of a message from another daemon.** Messages that come by `meep://`, or from `Replay`, bring their ancestors, whose `emittedBy` names modules of the pipeline that made them, not this one. A probe that picks out a module by an ancestor's `emittedBy` (`ProbeViews.swift`) could pick out a namesake, or nothing. The JSON now says which module it was (prompt 12, below).
- **Names that aren't unique.** The copies `Distribute` makes of a named module now share its name (Q711); before, such a pipeline didn't load. The graph tells them apart by `key` and `copyOf`. Asking for one by name, as in `/modules/Page/tap`, gets a 400, "x has more than one Page: Page (#4), Page (#5). Say which by number.", so ask by number.
- **`Interval`'s first parameter is `schedule`**, not `period`, in `meep/verbs`. It takes a period (`5m`) or a schedule in quotes (`"07:00 on weekdays"`), so an editor that takes only a duration there is too strict.
- **`meep://` flows look like HTTP's, from 24 December 2026.** A daemon built before then leaves `Send "meep://…"` out of `sending`, and counts only `bytes` at each end.
  - **Declared:** the Send is in `sending` and `sends`, with its `endpoint` (`blackberry.local:7380` when the address gives no port). Match it with a Listen's `meep://…:7380/Frames` in `listening` by port and by path, the inbox's name.
  - **Observed:** the Listen's `arrivals` are keyed `meep://<daemon ID>/<pipeline>/<key>`, and the Send's `destinations` by endpoint, with the other daemon's ID in `peers`.
  - **Not every flow names its origin.** One from an older daemon, or to a host that's neither on a private network nor in the sending daemon's `meep-hosts`, is counted by the client's address. If such an arrival has `received` messages, they still came from a peer whose credential the Listen's daemon trusts, not from outside Meep. One with only `rejected` could be anyone.
  - **Counts are of what crossed:** a message sent again after a reconnect counts twice in `sent`. A try that can't connect is one `failed`, and one the other daemon refuses is one `rejected` (Q813 and Q814 in `flows.md`).

### The graph (`GET /pipelines/{name}/graph` and `meep/graph`)

- **`trust` on each module** (Q363–Q374, `lineage-holds.md`): what the messages it makes are trusted with of what was verified before them. `[]` means nothing, as for any `Listen` or web `Fetch` whose line doesn't say otherwise; a list such as `["meep.files.write:~/inbox/**"]` is what `@trust` allows; absent means it doesn't narrow anything. A drawing can mark where text from outside comes in, such as with a funnel on the module's outgoing links.
- **`summary` on each module** (Q745): a short form of what its parameters mean, for its tile, such as `07:00 Mon–Fri` for an Interval's schedule. Absent for most.
- **Keyword arguments.** `into`, `from`, `where` and `per` join `by` as parameters written without `=`, as in `Insert into Orders` and `Delete from Orders where "Total = 0"`. In the graph they're parameters with those names, and `meep/applyEdits` writes them properly, so set them as any other. Text the canvas writes itself mustn't add an `=`.
- **What it leaves out:** `machine` blocks, `script` blocks and libraries aren't in the graph. A module that uses one names it in its parameter, as `Change Door` does.
- **How to draw it** is now a shared convention with the VS Code extension's graph preview, `docs/drawing-pipelines.md` (Q710). Synesthesia's canvas hasn't been compared with it. What's most likely to differ: a Tap's line and mark in a pastel shared by the Taps of one module, turning dull brown past two Taps of a kind; message types on the arrows into inlets and out of outlets; no role in red or brown; copies marked as copies; and a sentence beside the drawing saying what a brown line means and how to fix it.

### `meep lsp`

- **`untrusted` on each entry of `meep/verbs`:** the inflection brings in text from outside. Good for the palette, beside `requires` and `checks`.
- **New words for a parameter's `type`:** `duration or schedule`, `time zone` and `module or condition` (Expect's `after`). Some newer parameters give a C# type's name instead, such as `TextWithValues` (SQL), `TableName`, `Template`, `EmbeddedScript`, `MachineChoice`, `RegexPattern` and `OriginReference`. Treat any word you don't know as text to be written as Meeplang.
- **A verb's inflections can differ in role:** `Watch` is a source at the start of a line, and `Watch.Fed`, a step, under another module.
- **It never goes silent.** If loading throws, the file has a problem on its first line, "Meep couldn't build this pipeline: …", in `publishDiagnostics` and in `meep/graph`'s `problems`, with `current: false` (Q711).
- **Hover** says more: an Interval's next three times, the templates a `Render` name can reach, and `@trust`. Inside a script's lines there's no hover or completion, and no semantic tokens: colour those as Lua.
- **Completion** knows `@trust`, `@state` and, after `Render "`, the template files.

### The daemon's API

New routes, over HTTP and `/ws` alike. None has a subscription, so ask when they're on screen, a few seconds apart.

| Route | Needs | Gives |
|---|---|---|
| `GET /pipelines/{name}/state` | `meep.state.read:{name}` | the pipeline's saved state: each module's `containers` (`module` is its number, not its key), with `count`, `bytes`, `changed` and `kind`; `setAside`, the state of modules taken out, with when it's forgotten; `snapshot`, `notices`, `standby`, `merging`. `?entries=true` adds every entry. A running pipeline writes its state first, so don't ask often. |
| `DELETE /pipelines/{name}/state` | `meep.state.write:{name}` | forgets it: all of it, `?module=` one module's, or `?removed=true` what's set aside. A running pipeline is stopped and started again; one with unsaved edits is refused with 409. |
| `GET /machines` | `meep.state.read:machines` | the daemon's state machines: `store` ("this daemon", or its group), `models`, and each machine's `model`, `name`, `value` (`radio:station2`), `moves` and `since`. `?model=` for one model's. |
| `DELETE /machines/{model}`, `/machines/{model}/{name}` | `meep.state.write:machines` | forgets them |
| `GET /raft` | `meep.daemon.observe` | the group of daemons this one is in: `inGroup`, `leader`, `term`, `members` (`role`, such as `voter` or `learner (to be a voter)`, `address`, `leader`, `connected`, `roundTripMs`, `suspect`), and its `standby` and `merging` pipelines |
| `GET /raft/notes`; `POST /raft/init`, `members`, `leader`, `notes`, `leave`; `DELETE /raft/members/{id}` | observe to read, `meep.daemon.control` to change | managing the group, as `meep raft` does (`docs/clients.md`) |
| `GET /mcp` | `meep.daemon.observe` | the pipelines' own MCP servers, as entries of `listening` |
| `GET /verbs`, `GET /verbs?pipeline={name}` | `meep.daemon.observe` | `verbs`: the entries `meep/verbs` gives, for the daemon's own build, or for a pipeline with its plugins (24 December 2026, below) |
| `GET /listener` | `meep.daemon.observe` | where the daemon takes clients from other machines, and its certificate ([below](#a-daemons-tls-listener-24-december-2026)) |

- **The `meep.state.*` permissions aren't in `GET /`'s `permissions`**, which still lists only the three `meep.daemon.*` ones. The daemon's own user holds them all; a client with a credential finds out from the 403, "That needs meep.state.read for greenhouse. …". Synesthesia's credentials would need them issued.
- **`listening` entries may have `protocol` and `token`**, in `GET /` and the subscription's `listens`: `protocol` is `mcp` for a pipeline's MCP server, and `token` the *name* of the vault secret that opens it, never its value. Addresses may be `meep://`.
- **Members' `id`s in `GET /raft` are daemons' IDs**, the same as `hello` and `GET /` give, so a host-and-mesh view can draw a group's leader, voters and witnesses on the hosts it already has.
- **Versions mean something now:** `version` is `2.0.N`, where N counts the merges to `main` since fa6b467 (2.0.60 at 5ae3c08). It was `1.0.0` on every build. A build from a branch counts that branch's commits, so two builds can share a number.
- **New settings in `daemon.meep`:** `socket-group`, `raft-join`, `script-timeout-limit`, `script-memory-limit`, `library-idle` and `library-memory`.
- **The daemon's log** starts each line with the time, and says why it stopped, including who asked (Q784–Q787).

### Permissions

- **New ones a pipeline can hold**, and be refused for: `meep.data.read` and `meep.data.write` (databases, by name), `meep.scripts.run` (by language) and `meep.secrets.read` (by the secret's name).
- **New ones for credentials:** `meep.state.read` and `.write` for clients, above, and `meep.peer.send`, `.receive` and `.vouch` between daemons.
- **Refusals caused by `@trust`** are `PermissionDenied` like any other. A request that chose a file or a host, or reached a gate, without being trusted to is refused even though the pipeline holds the permission; the reason says which module narrowed it.
- **A live change to `#holds` reaches messages made before it** (Q811, Q812), so an edit can make refusals appear at once, part way through a piece of work.
- **`~/.meep` is out of bounds** to every pipeline, but for its `trees` folder: a path written in full is an error when the pipeline loads, and one worked out per message a `PermissionDenied`.

### New verbs and message types

`meep/verbs` lists them all, and `docs/verbs.md` describes them. By what a tap may show:

| Verbs | Emit |
|---|---|
| `Watch` (files), `Changed` (passes on only what differs) | `FileEvent`; `Gone`, with `per` |
| `Expect` (notices what didn't come) | `Missing`, `Late`: normal results, not errors |
| `Change`, `Check` (state machines) | `State`, `Action`, `ModelChanged`, and the error `InvalidTransition` |
| `Run` (Lua), `Render` (Liquid templates) | `JsonMessage`; `Rendered`, with its `ContentType` |
| `Query`, `Insert`, `Update`, `Delete` (SQLite) | `Row`, from Query; the others are outlets |
| `Extract` by `split=`, `regex=`, `csv=` or `xpath=` | `TextPart`, `RegexMatch`, `CsvRow`, `XmlNode` |
| `Enumerate`, `Audit` (certificates) | an item's own type, such as `Iso3166Country`; `AuditFinding` |
| `Record`, `Replay` | the messages recorded, as they were |
| `Listen` and `Send` with `meep://` | the messages sent, as they were; `MeepConnected`, `MeepDisconnected` |
| `Confirm`, `Ack`, `Reject` (queues) | what they were given |

- **`RecordedMessage`** is a message from a recording or another daemon whose type isn't loaded here, such as a plugin's; its fields are still there. **`MessageStub`** is an ancestor sent or recorded without its content.
- **`Batch by fam.X`** gathers back what came from each of X's messages. A drawing could show which module it gathers to.

### New Meeplang

For an editor that colours or completes Meeplang itself; `meep lsp` knows all of it.

- **Blocks at the top level:** `machine`, `script` and `library`, with `#include "units.lua" as Units`.
- **Text in another language:** `lua'…'`, `liquid'…'` and `meep'…'` on a line, or `script = lua:` and `template = liquid:` with indented lines under them.
- **Modifiers:** `@trust=none`, `all` or permissions; `@state=none` or `local`.
- **Expressions:** `?.`, `??`, `library["Countries"]["FR"]`, and sizes such as `16MB`. `docs/expressions.md` is a reference for all of it.
- **Under `defaults`:** `standby`, `standby-grace`, `merge`, `merge-tombstones`, `state-flush`, `state-snapshot`, `state-memory`, `state-damaged`, `state-keep-removed`, `script-timeout`, `script-memory`, `key-limit`, `week-start` and `database`.
- **`Where` drops a message its condition doesn't fit** (Q362), such as one without the member it tests. It used to pass it by, to what's under it. Errors it doesn't fit still go past. The simulated host should do the same.
- **`Where msg is T` narrows** the types that reach what's under it, and so the `types` on the graph's links.
- **State follows a module by its name.** When the canvas makes a module that keeps state (`Interval`, `Expect`, `Changed` and others), offering a name helps: a named one keeps its state when its parameters change, or when it's taken out and put back within 7 days.

### Four of Synesthesia's asks (24 December 2026)

Designed in `docs/Design/Chat/synesthesia-asks.md`.

- **The commit a daemon was built from** (prompt 9): `GET /` and `hello`'s `host` have `commit`, in full, and `uncommitted`, true if it was built with changes that weren't in it. Both are absent from a build made without git, and from an older daemon. Put the host's `commit` in place of this Mac's in a module's SourceLink address to read the C# the host runs; with `uncommitted`, it may differ. The commit may not be on GitHub yet, so expect a 404.
- **`meep lsp`'s version** (prompt 9): `serverInfo` in the answer to `initialize` has `version`, `commit` and `uncommitted`, so there's no need to run `meep --version`.
- **`machine` blocks have semantic tokens** (prompt 13), with the token types there were: `machine` and the words its lines start with are `keyword`; the machine's name is `type.declaration`; a state is `variable.declaration` where it's declared and `variable` where a move, `start` or `to` names it, chains such as `radio:station2` in one token; an action is `function` and its fields `parameter`. `lua` is a `keyword` in `script = lua:` and `lua'…'`, and a script's own lines have no tokens.
- **What a gate refuses is counted as `received`**, as well as `denied` (`meep2-security.md`, question 7), so messages into a module include those it turned away. What a Listen turned away before it was a message (its 401s) is still only `denied`.
- **A second `meep daemon` leaves the first one's socket alone.** It used to delete it, so the running daemon couldn't be reached. `meep daemon status` and the like are now an error rather than a daemon with a pipeline called `status`.

### Which module made a message (prompt 12, 24 December 2026)

Designed in `docs/Design/Chat/message-origins.md`. In a tap's JSON, a message and each entry of its `fam` has, beside `emittedBy`, one of these:

- **`module`**: the key, such as `"m5"`, of the module of this pipeline that made it. It's the graph's key, so `Distribute`'s copies are told apart, and one that isn't in the graph any more was a module since taken out.
- **`from`**: where the module is, if it's in another pipeline: `{"via": "meep", "daemon": "<ID>", "pipeline": "greenhouse", "module": "m2"}`. `via` is `meep` or `recording`, for `Replay`. `daemon` is the ID `GET /` gives, and `module` the key there, so the module can be picked out on that host's canvas. In a recording, it's the key it had when it was recorded.
- **Neither**, when this pipeline's own module can't be told: a message read back from its saved state, or the pipeline's or client's own verification (`emittedBy` `Pipeline` or `Client`), which no module made. An older daemon gives neither for any message.

What to expect:

- **An ancestor from further back keeps its own `from`.** Through three pipelines, the third tells the first's messages from the second's.
- **A `MessageStub` says as much as any other message**: only its content was left out.
- **A message straight from a `Listen` or `Replay` has `module`**, since that module emitted it here. Its ancestors have `from`. The message itself doesn't say which pipeline sent it; the Listen's counts by peer do (prompt 11).
- **`daemon`, `pipeline` and `module` may be missing from `from`.** A Send tells a host which pipeline it is only where HTTP would (S11), and a recording made by `meep run` has no daemon. An older sender doesn't give `module`.
- **It's what the other end says of itself**, so it's for showing, not for trusting.

### Each host's own verbs (prompt 9, 24 December 2026)

Designed in `docs/Design/Chat/host-verbs.md`.

- **`GET /verbs`** gives `{"verbs": […]}`, the same entries as `meep/verbs`, for the daemon's own build. `?pipeline=greenhouse` gives those that pipeline can use, its plugins' included, each with `plugin`. It's about 120 kB, and changes only when the daemon does: keep it by the host's `commit` (when `uncommitted` is false). A pipeline's can change with its graph's version, when a `#plugin` line is added.
- **It's refused** with 404 for a pipeline that isn't there, and 409 for one that has ended or isn't running yet: its plugins aren't loaded. An older daemon answers 404 to `GET /verbs` itself.
- **`source` has `path`**, the file's path in its repository, such as `src/Meep2.Modules/Fetch.cs`, or only its name if the assembly has no SourceLink. The daemon leaves out `file`, the path on the machine that built it; `meep lsp` still gives it, so `file` may now be absent.
- **`source.handler`** is the line of the method that handles each message (`HandleAsync`), or that runs a source (`RunAsync`), so a canvas can open the C# there. It's absent when the class inherits the method, as `Send.TCP` does. `meep/verbs` has it too.
- **`line` and `handler` may be a few lines late from a daemon.** The declaration's own line is found by reading the file, which a host that didn't build Meep doesn't have, so they're then the first lines of code: `line` that of the class's first method, `handler` that of the method's body. Having the file from `url`, look upwards for `class <name>` or the method's name.

### A daemon's TLS listener (24 December 2026)

Prompt 10, designed in `docs/Design/Chat/daemon-listener.md`.

- **`meep daemon listener --json`**, over SSH, gives `listen`, `addresses`, `names` (`meep-names`), `clientCertificate` (`none`, `optional` or `required`), `certificate` (PEM), `chain` (a list of PEMs), `fingerprint` (SHA-256 in upper-case hex), `expires`, `id` (the daemon's ID) and `from`. A daemon without `listen` gives only `id` and `from`.
- **`from`** is `daemon` when the running daemon answered, so the certificate is the one it's serving. It's `settings` when none is running, or it's an older one: then a note on standard error says so.
- **For the Auto tab:** compare the certificate shown with `certificate`, or its SHA-256 with `fingerprint`, and refuse one that differs. `addresses` are guesses for filling in the address: try the host name used for SSH, with `listen`'s port, first. On Linux they have the machine's bare name (`workshop`), which other machines may not find. The daemon also answers to that name with `.local`.
- **For a system service** the command has to run as the daemon's user, as in `sudo -u meep -H meep daemon listener --json`, or with `MEEP_DAEMON` and a credential holding `meep.daemon.observe`.
- **The whole chain is sent** by the daemon and by https:// and wss:// Listens (Q861), when their certificate file has it. So a client that trusts only a private authority's root can check them.
- **An older `meep`** has no such command. From 2.0.70 it says so and exits with 2, but before that it takes `listener` for a pipeline and starts a daemon, which doesn't end, so check `meep --version` first.

### Still open

Synesthesia keeps the list, at the top of its `docs/Design/meep2-prompts.md`: `meep lsp` over the daemon's `/ws` for the iPad (prompt 8), sampled traces (Q219, designed in `docs/Design/Chat/flows.md`), `meep run` joining a daemon (prompt 6), and a plugin's source text (prompt 9, not advised yet).
