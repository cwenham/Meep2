# Meep security review: networking and trust boundaries

Review of the source at `f6afff1` (branch `change-check-spec`), done on branch `security-audit` in the worktree
`Projects/Meep2.worktrees/security-audit`, December 2026.

This is a source review, not a penetration test. I read the networking and security-sensitive code, followed the
permission model through the runtime, and checked a few behaviours on this machine (macOS 15.8, APFS, .NET 11).
Nothing below was exploited against a running daemon; findings are ranked by the impact I believe they would have
if they were. I did not review every module in depth — the focus is the network surfaces: the daemon's control
socket and API, `Listen`/`Send` over HTTP, WebSocket, TCP and `meep://`, the codec that frames those, the trust
store and signature code they rely on, Raft's wire, plugins, and scripts.

## Summary

The security architecture is unusually deliberate for a project of this size. Request signatures are real
RFC 9421 signatures with a freshness window, a nonce and an audience check; credentials are OpenSSH certificates;
permissions are carried by the message family and checked by walking it, with `@trust` narrowing; file scopes are
matched against real paths; the codec has explicit limits; Lua runs in a carefully built sandbox; and the daemon's
local socket uses OS peer credentials. I found no memory-safety issue (the code is managed and the unsafe code is
confined to Lua interop), no authentication bypass, and no way for an unauthenticated remote client to reach the
daemon API or a `meep://` inbox. A plain HTTP Listen takes anonymous requests by design, but its messages are
`[Untrusted]` and do nothing without permissions. The problems are mostly **resource exhaustion, one
cross-pipeline naming confusion, and some information disclosure** — the kinds of issue that are cheap to fix now
and awkward later.

| # | Severity | Finding |
|---|---|---|
| M1 | Medium | Request bodies are read before authentication or capability checks, allowing pre-auth memory/bandwidth amplification |
| M2 | Medium | Pipeline names that differ only in case share one state folder on macOS and Windows, crossing name-scoped permissions |
| M3 | Medium | The API WebSocket has no cap on in-flight requests, streams, or queued answers, so one credential can exhaust the daemon |
| M4 | Medium | Unauthenticated connections can exhaust the global challenge store; the resulting `InvalidOperationException` is unhandled and leaks sockets |
| L1 | Low | `GET /` needs no capability and discloses pipeline and machine topology |
| L2 | Low | Pipeline/include loading fetches any `https://` host, including loopback and private addresses, outside the network permission model |
| L3 | Low | Raft accepts an unbounded number of log entries in one message, and an invited daemon will connect to an address a peer supplies |
| L4 | Low | Unauthenticated peers can inject control characters into the daemon log through addresses, key IDs and close reasons |
| L5 | Low | On Windows, any local user is treated as the daemon's owner, because peer credentials are unavailable |
| I1 | Info | A Listen's client certificates are accepted unchecked at TLS; `client-certificate=required` is not authentication by itself |
| I2 | Info | `meep://` accepts any server certificate by design; the challenge binding is what stops a man in the middle, so it must never be optional on TLS |
| I3 | Info | `meep.daemon.observe` taps carry whole message content, including `Authorization`, cookies and `Meep-Credential` headers |

**Post-merge update:** `main` was merged at `3159a2f` after this review. None of the findings above was fixed, and
the merged peer protocols add three more (L6–L8). See the post-merge check below.

## Post-merge check: main at `3159a2f`

After the review above, `main` gained the merging, standby, change/check, writing-plugins and NuGet-feeds work.
`security-audit` was fast-forwarded from `f6afff1` to `main` at **`3159a2f`** (20 commits, 126 files,
+14,175/−152) on 10 December 2026. The merge was clean, and `dotnet build Meep2.slnx` succeeds with no warnings
or errors. This section re-checks every finding against the merged code and records the new network surface.

**None of the findings was fixed by the merge.** The files behind M1, M3, M4, L1, L2, L5 and I1–I3 are unchanged
(only `StateFolder.cs`, `DaemonApi.cs`, `MeepDaemon.cs` and `RaftHost.cs` moved among the files these findings
cite), and `StateFolder.For` still keeps ASCII case as it did. The merged work adds three findings of its own, all
in the new peer protocols.

### Status of the findings

| # | At `3159a2f` | Note |
|---|---|---|
| M1 | **Fixed on `fix-m1-preauth-body`** | `HttpListen` checks `MissingSignature` before the body; the daemon raises its body limit only for a credential that says it may start a pipeline, and `Bodies.ReadAsync` no longer allocates `Content-Length` up front. |
| M2 | **Still present; impact wider** | `StateFolder.For` is now at `StateFolder.cs:193-207`, unchanged. Standby and merge state replication now make a case collision affect replicated state too; see L8. |
| M3 | **Still present** | `SocketSession.cs` is untouched. `/machines` and the wider `GET /raft` add work an observe client can request, with the same lack of caps. |
| M4 | **Still present; more call sites** | `ConnectionProof.cs`, `ControlSocket.cs`, `MeepListen.cs`, `MeepLink.cs`, `TcpListen.cs` and `WebSocketListen.cs` are untouched, and the new `@standby`/`@merge` inboxes add two more challenge consumers. |
| L1 | **Still present** | `GET /` is still `Capabilities.None` (`DaemonApi.cs:39`); `About` is now at `DaemonApi.cs:257`. |
| L2 | **Still present** | `PipelineSources.cs` and `MeepHttp.cs` are untouched. The new `NuGetFeeds` enforces the right rule and is a good model for the loader. |
| L3 | **Still present; refs moved** | `RaftHost.cs:523-524` still calls `Reach` with an invited frame's `Reply`. `RaftWire.cs` is unchanged. The new `MachineFrame` path adds L6. |
| L4 | **Still present; more call sites** | `MeepDaemon.Log` is now `MeepDaemon.cs:464`, still unsanitised; the new standby and merge logs interpolate peer-supplied reasons (below). |
| L5 | **Still present** | `PeerCredentials.cs` and `DaemonAccess.cs` are untouched. |
| I1, I2, I3 | **Still present** | `HttpServer.cs`, `ConnectionProving.cs`, `MeepSend.cs` and `MeepLink.cs` are untouched; taps are unchanged. |

### New findings from the merged work

#### L6. A machine's answer is accepted from any trusted peer, not the leader that was asked

**Where**

- `src/Meep2.Daemon/Raft/RaftHost.cs:967-995`: `AskLeaderAsync` sends a `MachineAsk` to the leader and keeps a
  `TaskCompletionSource` under a sequential id (`_askId`), then waits for it.
- `src/Meep2.Daemon/Raft/RaftHost.cs:998-1024`: `Asked` handles a `MachineAnswer` with
  `_asks.TryGetValue(answer.Id, out var waiting)` and `waiting.TrySetResult(answer)` **without checking that the
  connection belongs to the leader**.
- `src/Meep2.Codec/Machines/MachineCodec.cs:486-493`: the ask and answer records carry only an id, status, outcome
  and optional text.

**What happens**

`@raft` is open to any peer the trust store admits to the inbox, not only to the group's members. A follower, or
a trusted daemon outside the group, can open a connection, guess the next ask id (they are small and sequential),
and send a `MachineAnswer` with `Done` and an outcome, or with `Failed`/`NotLeader`. The waiting `Change`/`Check`
takes it as the leader's answer. `Asked` for an answer does not even check that the sender is a member, unlike
`AnswerAsync` for an ask (`RaftHost.cs:1028-1047`).

**Impact**

Integrity of the machine protocol. A forged `Done` can make a `Change` stop moving a machine; a forged
`NotLeader` or `Failed` can make it retry on a follower, or report the wrong result. It does not grant a
permission or execute code, and it needs a peer the daemon already trusts to reach `@raft`.

**Fix**

- In `Asked`, keep the leader's key (or daemon id) with each pending ask and ignore an answer whose
  `link.PeerKey`/`link.Daemon` is not that leader's.
- Better, put the asker's member id and a random nonce in `MachineAsk`, echo both in `MachineAnswer`, and check
  them before completing; the nonce also makes the id unguessable.
- Clear a pending ask when leadership changes, so an old leader's late answer cannot complete it.

**Test to add**

Two members: one asks the leader to move a machine; a third trusted peer connects to the asker's `@raft` and sends
a forged `Done` for the next id. The `Change` must ignore it and still get the leader's answer (or time out).

#### L7. Standby and merge snapshot parts have no item cap

**Where**

- `src/Meep2.Daemon/Standby/StandbyHost.cs:40`: `MaxBytes = 96 * 1024 * 1024`, passed to `MeepLink` for the
  `@standby` and `@merge` inboxes.
- `src/Meep2.Daemon/Standby/StandbyWire.cs:79-94`: `ReadSnapshotPart` reads a CBOR array count and loops that many
  times, adding every `ReadByteString()` to a `List<byte[]>`. Only the list's initial capacity is capped at 4096;
  the loop is not.
- Callers: `src/Meep2.Daemon/Merge/MergePuller.cs:155` and `src/Meep2.Daemon/Standby/StandbyFollower.cs:223`.

**What happens**

A group member can send a snapshot part made of millions of empty or one-byte byte strings. A 96 MiB frame can
carry roughly 96 million empty strings, or 48 million one-byte ones, and the decoder builds a list of that many
`byte[]` objects — hundreds of megabytes to gigabytes of managed memory from one frame, before the snapshot is
rejected or applied. `StandbyWire.ReadFrame` and `ReadPosition` are small, but the snapshot part is the
amplification point.

**Impact**

Memory exhaustion by an authenticated group member (a compromised or malicious member, or a bug that sends a
malformed part). Low, because membership is required, but a single connection can do it, and `@merge`/`@standby`
are reachable from any member.

**Fix**

- Cap `count` (4096 is plenty for a part), cap each container's length, and cap the number of parts and the total
  assembled snapshot bytes.
- Decode with the same `CodecLimits` discipline as `PeerFrame`/`PeerUnpacker`, not an ad-hoc `CborReader`.
- Apply the cap in `StandbyWire` so both standby and merge get it.

**Test to add**

Send a snapshot part with `count` far beyond 4096 and 96 MiB of one-byte strings to `@standby` and `@merge`; the
daemon must refuse it without allocating the list, and stay responsive.

#### L8. State frames are not checked against the pipeline or group they belong to

**Where**

- `src/Meep2.Daemon/Merge/MergePuller.cs:154-178`: `Snapshot` and `Frame` bodies are read and merged into
  `_pipeline` without checking `snapshot.Group == Group` or `snapshot.Pipeline == _pipeline.Name`.
- `src/Meep2.Daemon/Standby/StandbyFollower.cs:222-245`: the same for `folder.Install`/`folder.Follow`; the
  frame's `Group` and `Pipeline` are not compared with the expected ones.
- `src/Meep2.Codec/State/StateFolder.cs:363-377`: `Install` writes `header.Pipeline` and the containers as given,
  without checking that the header belongs to this folder's pipeline.

**What happens**

The servers do check the requester (`MergeHost.cs:195-211` checks the group, the member's key, the pipeline and
the text hash; `StandbyHost.cs:303-329` checks the group, the member and the witness role), so an ordinary peer
cannot ask to be served another pipeline. But the clients do not check the frames they receive, and `Install`
does not check the header. A compromised or buggy member that is serving a request can therefore send another
pipeline's state, or a snapshot with another pipeline's name, and the follower stores it in the folder of the
pipeline it is following. On takeover, that state is what the pipeline starts from.

**Impact**

Integrity and confidentiality of saved pipeline state, across pipelines. State is data, not authority, so this is
not a permission bypass; it needs a member that is already trusted to write the group's log.

**Fix**

- In `MergePuller` and `StandbyFollower`, check `frame.Group == expectedGroup` and
  `frame.Pipeline == expectedPipeline` on every snapshot part and frame, and check the snapshot's
  `header.Pipeline` (and `header.Text` where the pipeline's text is known) before calling `Install`; refuse a
  mismatch.
- Or pass the expected pipeline name into `StateFolder.Install` and have it refuse a header for another pipeline,
  leaving the folder unchanged.
- Log mismatches with the sanitised sink from L4.

**Test to add**

A fake `@merge`/`@standby` server (a member's key, the right group, the wrong pipeline name) sends a snapshot;
the follower must reject it and keep its own state.

### What the merged work did well

- `MergeHost.ServeAsync` (`MergeHost.cs:186-211`) and `StandbyHost.AcceptAsync` (`StandbyHost.cs:303-329`) check
  the group and the member's key before serving, and standby refuses a witness. The merge also checks the
  pipeline's text hash, so different texts do not merge (Q599).
- `MergePuller` and `StandbyFollower` check the peer's daemon id and key against the member they meant to reach
  (`MergePuller.cs:135-138`, `StandbyFollower.cs:151-154`), which is the right defence against a redirected
  connection.
- `NuGetFeeds` (`NuGetFeeds.cs:108-123`) allows `https://` or a loopback `http://` only, refuses a URL with a name
  or password in it, and requires a full path for a folder; `MEEP_NUGET_FEEDS` is parsed by the same rules. That
  is exactly the rule L2 recommends for pipeline loading.
- `PipelineStore.Shared` (`PipelineStore.cs:149-151`) keeps containers of a module with `@state=local` out of
  standby snapshots, so a follower does not receive state the module said should not leave the daemon.
- The new Lua `state` value (`Sandbox.lua:141`, `LuaState.cs:109`) is a plain `MachineNow` record; `Push` exposes
  only its members through the existing view reader, so it does not widen the sandbox.

### Recommendation updates

- Add `@standby`, `@merge` and the `@raft` machine frames to the threat model. Standby and merge authenticate a
  group member by key; machine answers on `@raft` do not (L6).
- Put L7's decoder caps with M4's connection limits: both are "authenticated peer, unauthenticated in effect"
  resource issues.
- Apply the `NuGetFeeds` rule to pipeline loading (L2): `https://`, or `http://` only for loopback, with no
  credentials in the URL.
- L4's sink sanitisation is now more valuable than before: the merge added several places where a peer's close
  reason, address or key reaches `Log` (`MergeHost.cs:161`, `StandbyHost.cs:277,394`, `MergePuller.cs:96`,
  `StandbyFollower.cs:74,87`), and `DaemonApi.cs:196` logs a machine's name from the URL.
- M2's fix should also check `StateHeader.Pipeline` in `Install` (L8), so a folder and its header cannot disagree.

## How the network is meant to be secured

Worth writing down, because it is the yardstick for the findings:

- **Local control socket** (`~/.meep/daemon/meep.sock`): HTTP over a Unix socket, mode 600 in a 700 folder. The daemon
  reads `SO_PEERCRED`/`LOCAL_PEERCRED` and only the user running it may connect without a credential
  (`ControlSocket.cs:96-103`, `PeerCredentials.cs`, `DaemonAccess.IsOwner`).
- **Remote API** (`listen` in the settings): HTTPS. A client presents `Meep-Credential` and signs each request
  (RFC 9421, `meep-request` namespace) with its credential's key. Optional mTLS. The credential must hold
  `meep.daemon.observe`, `.inject` or `.control` for what it asks (`DaemonAccess`, `ClientGate`).
- **Listens** (HTTP, WebSocket, TCP, `meep://`): every message is outside input (`[Untrusted]`), and a pipeline
  gates what it does with `@permission`, `Verify`, `@trust`, `@proof` and scoped `meep.files.*`/`meep.network.*`
  permissions. Redirects in `Fetch` are checked again against the message's permissions (`CheckedAddress.Redirected`).
- **`meep://` between daemons**: a WebSocket over TLS, a challenge each way (an SSH signature over the nonce, the
  address and the server certificate's hash), credentials checked against each side's own trust store, then
  permission checks for the inbox (`meep.peer.send`) and the receiving daemon (`meep.peer.receive`).
- **Plugins and scripts**: plugins are signed or SHA-pinned and are trusted code in-process; Lua is sandboxed with
  its own environment, memory limit and instruction-count timeout; Liquid partials must already be loaded.

The findings below are where that model meets the implementation.

---

## M1. Request bodies are read before authentication or capability checks

**Where**

- `src/Meep2.Modules/HttpListen.cs:210-232`: `ReadBodyAsync` runs at line 213, the `signature=required` check at
  line 224.
- `src/Meep2.Modules/Bodies.cs:22-33`: a declared `Content-Length` is turned straight into `new byte[declaredLength]`,
  and only then read.
- `src/Meep2.Daemon/ControlSocket.cs:149-168`: `Admit` checks the credential's headers, then the body is read at
  line 153, then `GrantOf` at 154, then the route (and its `Capabilities.Control` check) at 170.
- `src/Meep2.Daemon/ControlSocket.cs:30-38, 243-246`: `MaxStartBody` is `6 * MaxPipelineText + 64 KiB` (about
  24 MiB), and `BodyLimit` applies it to **any** `POST /pipelines`, before the caller's capabilities are known.
- `src/Meep2.Modules/HttpServer.cs:40`: Kestrel's own body limit is disabled (`MaxRequestBodySize = null`) for
  Listen servers.

**What happens**

A request to a Listen with `signature=required` is read in full, up to `max-size` (16 MiB by default), before the
daemon notices that `Signature-Input`, `Signature` or `Meep-Credential` is missing and answers 401. An
unauthenticated client can therefore make the daemon allocate and copy a body of its choosing, per connection, as
often as it likes. Because the declared length is allocated before any byte arrives, a client can also reserve
16 MiB and then send nothing, which is cheaper for the attacker than for the daemon.

On the daemon side, a client with *any* valid credential — even one holding none of `meep.daemon.*` — can send
`POST /pipelines` with a ~24 MiB body; the body is read and then the route refuses with 403. (`GET /` with
`Capabilities.None` still requires a credential, so this is authenticated, but it is a permission the client does
not need for any useful route.) The ordinary body limit is 1 MiB; the larger limit is only meant for a client
that may actually start a pipeline.

**Impact**

Availability. With enough concurrent connections this is a memory and bandwidth exhaustion primitive, and it
defeats the point of `signature=required` keeping anonymous requests away from the server.

**Fix**

- In `HttpListen.AcceptAsync`, check `MissingSignature` before `ReadBodyAsync`. It needs only the headers.
- In `ControlSocket.HandleAsync`, decide the route's required capability from `(method, path)` before reading the
  body (a small `RouteNeeds(method, path)` helper shared with `DaemonApi`), and only raise the body limit to
  `MaxStartBody` once the grant is known to hold `Control`. Alternatively, read the body only after
  `access.GrantOf` has succeeded and the route has passed `DaemonAccess.Require`.
- Read bodies with a pooled, incremental buffer (`Bodies.ReadAsync` already has the chunked path) rather than
  allocating `Content-Length` up front; cap the initial allocation and grow as data arrives.
- Set a Kestrel `MaxRequestBodySize` that matches the intended maximum for the route (including the start-pipeline
  case), and consider `Limits.MaxConcurrentConnections`/`MaxConcurrentUpgradedConnections` and a per-IP request
  budget on public listeners.

**Test to add**

An integration test that opens a request with `Content-Length: 16 MiB` and no body to a `Listen
signature=required` handler, then asserts the handler is never entered and the server did not allocate the body.
For the daemon, a credential with no daemon permissions POSTs to `/pipelines` with a 24 MiB body and must be
refused without the body being read.

**Fixed on `fix-m1-preauth-body` (from `3159a2f`).** `HttpListen.AcceptAsync` now checks `MissingSignature`
before `ReadBodyAsync`, so an unsigned request is answered 401 without its body being read. `DaemonAccess.Admit`
now returns whether the client's credential itself says it may start a pipeline (`meep.daemon.control`, or the
daemon's own user), and `ControlSocket.BodyLimit` allows `MaxStartBody` only for such a client's `POST /pipelines`;
everyone else is held to `MaxBody`, and the signature and route are still checked before the body is used.
`Bodies.ReadAsync` reads into a small growing buffer rather than allocating `Content-Length` up front. The tests are
`BodyTests.A_declared_length_does_not_allocate_the_body_up_front`,
`AuthoriseTests.A_signed_Listen_refuses_an_unsigned_request_before_reading_its_body`, and
`DaemonClientTests.Starting_a_pipeline_without_control_is_refused_before_its_oversized_body_is_read`. The Listen case
was also checked from `strawberry.local`: a 16 MiB `Content-Length` with no body got 401 in under a second.

---

## M2. Case-insensitive pipeline names share one state folder

**Where**

- `src/Meep2.Codec/State/StateFolder.cs:193-207`: `For` keeps ASCII letters as they are and percent-encodes only
  characters that are not letters, digits, `-`, `_` or `.`. It does not fold or encode case.
- `src/Meep2.Daemon/MeepDaemon.cs:423`: the folder is `StateFolder.For(home, name)` for the name the client asked
  for.
- `src/Meep2.Daemon/DaemonApi.cs:143-148, 201-248`: `StateAllowedAsync` authorises `meep.state.read:{name}` /
  `meep.state.write:{name}` for the requested name, then `StateAsync`/`ClearStateAsync` read or clear that name's
  folder.

**What happens**

macOS's default APFS is case-insensitive (confirmed on this machine: creating `Notes/state.bin` makes
`notes/state.bin` visible), and so is NTFS. Two pipelines called `Notes` and `notes` therefore map to the same
state folder. The daemon's own pipeline dictionary is ordinal (`StringComparer.Ordinal`), so both may run at once,
and they will overwrite each other's saved state and fail each other's state locks.

The security edge is the name-scoped permission. A client holding `meep.state.read:notes` asks for `notes`; the
folder it gets is the one belonging to `Notes`. The permission check is exact and case-sensitive, so it passes —
for the wrong pipeline. The same applies to `meep.state.write:notes` and `DELETE .../state`, which can clear the
victim's saved state. This needs the two names to differ only in case, but that is exactly the sort of collision
a name-scoped permission should not have.

**Impact**

Confidentiality and integrity of saved pipeline state, and a permission check that can be satisfied for a
pipeline the credential was not issued for. Platform-dependent (macOS and Windows; case-sensitive Linux file
systems are not affected). The merged standby/merge feature widens this: both case-variant pipelines can now
replicate their colliding folder's state to other daemons, and `StateFolder.Install` writes a leader's
`header.Pipeline` without checking it against the folder (L8).

**Fix**

Make the folder name injective, in `StateFolder.For`:

- Percent-encode uppercase ASCII letters too (for example `A` → `%41`), or append a short hash of the exact name
  (`Notes` and `notes` then differ). Encoding is simpler and keeps the folder readable for lowercase names.
- Alternatively, reject pipeline names that differ only in case on a case-insensitive platform, at the point a
  pipeline is reserved (`MeepDaemon.Reserve`) — a simpler product decision, but it still leaves the folder
  mapping ambiguous across machines that share state.
- Write the exact pipeline name into the state header and verify it on read/clear, so even a mistaken folder
  cannot silently serve another pipeline's state.
- Add a test that `StateFolder.For(home, "Notes") != StateFolder.For(home, "notes")` on every platform.

**Test to add**

Start two pipelines, `Notes` and `notes`, write a value in one, and assert the other's `state show` does not see
it. On macOS/APFS this currently fails.

---

## M3. One credential can exhaust the daemon through the API WebSocket

**Where**

- `src/Meep2.Daemon/SocketSession.cs:44-51`: an **unbounded** `Channel<Outgoing>` and unbounded `_streams` /
  `_working` collections.
- `src/Meep2.Daemon/SocketSession.cs:149-159`: every frame with a new id starts a `Task.Run`; nothing caps how many
  run at once.
- `src/Meep2.Daemon/SocketSession.cs:196-200, 317-319`: events wait for the socket, so a slow reader applies
  backpressure to a stream, but answers (`Reply`, `Write`) use `TryWrite` and never wait. A client that sends
  requests and never reads makes the outbound queue grow without bound.
- `src/Meep2.Daemon/DaemonApi.cs:495-570`: `stats` streams every 50 ms at the fastest, and `tap` streams every
  message passing a module; both are available to any `meep.daemon.observe` client.
- `src/Meep2.Daemon/DaemonApi.cs:55-58, 155-169`: the merged `GET /machines` (every machine and model) and the
  wider `GET /raft` (standby and merge status) add more work an observe client can request.

**What happens**

A credential holding `meep.daemon.observe` (the least privileged daemon capability) can open a WebSocket, send
thousands of distinct request ids, and either (a) keep them running — each stats stream holds a timer, a task and
buffers — or (b) never read the answers. `_streams` and `_working` grow with the number of ids, and `_outgoing`
grows with the number of answers. Multiple connections multiply this. There is no per-client or per-connection
budget, and `SocketSession.MaxFrame` limits only an individual frame, not the work it can create. The merged
`/machines` list and the wider `GET /raft` are two more examples: each is cheap once, and unbounded when repeated.

**Impact**

Availability, by a client that is authenticated but not trusted with control. Taps are especially expensive
because each tapped message is serialised to JSON (`DaemonApi.Tapped`).

**Fix**

- Cap in-flight requests and streams per connection (for example 64 requests, 8 subscriptions), and per client
  across connections; refuse extra work with a problem event or a close, rather than starting another task.
- Replace the unbounded outbound channel with a bounded one; when it is full, refuse or drop answers for that
  connection (and close it if the backlog is pathological), so a client that does not read cannot grow daemon
  memory.
- Give stats and tap streams a minimum interval and a maximum lifetime, and count them against the same budget.
- Consider a global cap on `/ws` connections and on connections per credential.

**Test to add**

Open one `/ws` as an observe-only client, send 10,000 distinct `GET /pipelines` requests without reading, and
assert the daemon's memory stays bounded and the connection is closed with a policy violation rather than the
queue growing.

---

## M4. Unauthenticated challenge flooding, and unhandled exhaustion

**Where**

- `src/Meep2.SDK/Security/ConnectionProof.cs:217-253`: `Challenges` keeps up to `Most = 100_000` nonces for one
  minute, **process-wide**, and `Issue()` throws `InvalidOperationException` when the store is full.
- `src/Meep2.Daemon/ControlSocket.cs:309-321`: a `/ws` connection without a credential is challenged; `Challenge()`
  runs at line 312, *before* the `try` at line 316.
- `src/Meep2.Modules/MeepListen.cs:222-227`: an inbox connection gets its challenge before the answer is read, with
  no authentication yet.
- `src/Meep2.Modules/MeepLink.cs:166-170`: the same for a daemon link; the enclosing catch at line 199 lists
  `WebSocketException`, `IOException`, `OperationCanceledException` and `ObjectDisposedException`, not
  `InvalidOperationException`, so an exhausted store escapes and the socket is not disposed.
- `src/Meep2.Modules/TcpListen.cs:167-176` and `src/Meep2.Modules/WebSocketListen.cs:213-216`: the same pattern
  for challenge-enabled TCP and WebSocket Listens.
- `src/Meep2.Daemon/Standby/StandbyHost.cs:276` and `src/Meep2.Daemon/Merge/MergeHost.cs:160`: the merged
  `@standby` and `@merge` inboxes call the same `MeepLink.AcceptAsync`, so they are two more challenge consumers.

**What happens**

Any client that can reach a `/ws`, `/meep/<inbox>`, challenge-enabled Listen or `meep://` listener gets a
challenge **before** it proves anything. Opening 100,000 connections and never answering fills the store. New
connections then fail inside `Challenge()`; because most call sites do not catch `InvalidOperationException`, the
failure becomes a 500, an unobserved task exception, or a leaked socket (in `MeepLink.AcceptAsync`, the socket is
only disposed for the exception types in its catch list). Legitimate clients cannot authenticate until the
entries age out (the store's sweep only runs when `Issue()` finds it full, and expired entries are only removed
then). Each unanswered connection also holds a WebSocket and a 30-second read for as long as the client keeps it.
The merged `@standby` and `@merge` inboxes add two more ways to get a challenge without a credential.

**Impact**

Availability. The attack needs no credential and no protocol knowledge beyond opening a socket.

**Fix**

- Issue a challenge only after a cheap first signal — a `MEEP-HELLO`/first byte, or a small per-address token —
  or rate-limit challenges per remote address and per listener.
- Make the store per listener (or per daemon) with a high-water mark, not one process-wide 100k dictionary shared
  by every daemon in the process (tests run several).
- Sweep expired entries on **every** `Issue()`, not only when full; the O(n) scan at the limit is itself a
  slowdown under attack.
- Catch `InvalidOperationException` at every `Challenge()` call site and refuse the connection cleanly with a
  close reason. In `MeepLink.AcceptAsync`, widen the catch to include it so the socket is disposed.
- Add a cap on concurrent unauthenticated connections per listener, and a short handshake deadline that is
  enforced even if the client sends nothing.

**Test to add**

A test that opens `Most` connections to a challenge-enabled listener without answering, then asserts a new
connection is refused with a clear close code and that the daemon's socket count returns to baseline after the
deadline.

---

## L1. `GET /` needs no capability and discloses topology

**Where**

- `src/Meep2.Daemon/DaemonApi.cs:39`: `("GET", []) => Allowed(request, Capabilities.None, ...)`.
- `src/Meep2.Daemon/DaemonApi.cs:257-270`: `About` returns `Socket`, `Id`, `Names`, `Addresses`, `Listening` and
  `Sending`.
- `src/Meep2.Daemon/DaemonAccess.cs:94-100`: `Require` returns immediately when `need == Capabilities.None`.

**What happens**

Any client with a credential that verifies — including one holding no `meep.daemon.*` permission at all — can
`GET /` and learn the daemon's socket path, PID, version, lasting ID, machine names and addresses, and for every
running pipeline its name, each Listen's bound address, and each Fetch/Send destination (including computed
expressions as written). The endpoint is documented as "the daemon, and what you may do"; the pipeline topology
is more than that.

**Impact**

Information disclosure. The addresses and destinations are useful reconnaissance for a client that has a
credential but not `observe`.

**Fix**

Return only `Version`, `ProcessId`, `Client` and `Permissions` with `Capabilities.None`; move `Listening`,
`Sending`, `Names`, `Addresses` and `Socket` behind `Capabilities.Observe` (or a separate `GET /topology` route
that requires it). Keep the useful "who am I and what may I do" response cheap.

**Test to add**

A credential with no daemon permissions gets `GET /` and asserts `Listening`/`Sending` are absent (or the request
is 403).

---

## L2. Pipeline loading reaches any `https://` host, outside the network permission model

**Where**

- `src/Meep2.Daemon/PipelineSources.cs:53-71`: a pipeline from a URL is fetched with `MeepHttp.Client`.
- `src/Meep2.Daemon/PipelineSources.cs:159-165`: `Fetchable` allows `https://` to **any** host, and `http://` only
  when the URI is loopback.
- `src/Meep2.Daemon/PipelineSources.cs:172-205`: `GetAsync` uses the shared client and follows redirects.
- `src/Meep2.Daemon/PipelineSources.cs:215-234`: includes are fetched the same way.
- `src/Meep2.Plugins/MeepHttp.cs:10-15`: a default `HttpClient` — system proxy, automatic redirects, no address
  filter.

**What happens**

Whoever can supply a pipeline address or an include can make the daemon fetch from any HTTPS host it can reach,
including `https://127.0.0.1:8443/...`, private addresses, link-local addresses and cloud metadata services that
speak TLS. The initial scheme rule is enforced, and on .NET 11 an `https://` → `http://` redirect is not followed
(I verified that on this machine with a local TLS server: the client surfaced the 302 instead of following it),
so the specific downgrade to plain HTTP does not work. What remains is a direct HTTPS request to an internal
host, plus redirects to other HTTPS hosts, with no `meep.network.send` check. The response content must still be
signed (or pinned) before it can become a pipeline, so this is normally a blind SSRF/port scan; error text
(`EnsureSuccessStatusCode`, parse diagnostics) gives reachability and status feedback.

The same "read on behalf of the client" applies to `POST /pipelines {"path": "..."}`: a `Control` client can make
the daemon read any file it can, and (with `Observe`) read it back through `/source`. `Control` is already a
code-execution-grade permission, so this is a note about the trust model rather than a separate finding — but
"start a pipeline from a path" is a file read that the pipeline's own `Starter` permissions do not gate.

**Impact**

Blind SSRF and internal port scanning from the daemon process, available to anyone who can hand the daemon a
pipeline URL/include (a signed pipeline from a third party, a pinned URL, or any Control client). It does not
return arbitrary response bodies without a signature.

**Fix**

- Apply the same `CheckedAddress`/`NetworkReach` policy to loader downloads, or at least refuse loopback,
  link-local and private destinations unless a setting explicitly allows them. A daemon loading pipelines over
  the network is a different trust level from a pipeline's `Fetch`.
- Follow redirects manually in `GetAsync` and re-check the destination on every hop (the loader currently relies
  on the client's defaults; `Fetch` already does this correctly in `Fetch.SendAsync`).
- Set `AllowAutoRedirect = false` on `MeepHttp.Client` and use explicit hops, so the policy is in one place.
- Document that loading a pipeline is a privileged operation that may read files and URLs on the daemon's behalf,
  and that a pipeline's own permissions do not constrain the loader.

---

## L3. Raft's wire: unbounded entries, and an invited daemon follows a peer's address

**Where**

- `src/Meep2.Codec/PeerWire.cs:139-154`: `RaftFrame` carries a `Batch` of up to `RaftPeers.MaxBytes` = 8 MiB.
- `src/Meep2.Daemon/Raft/RaftWire.cs:255-297`: `ReadMessage` reads `entryCount` and appends that many entries with
  no cap; `ReadBatch` caps a batch at 4096 and `ReadConfiguration` caps members at 1024, but entries in one
  message are unbounded (only the 8 MiB frame limits them).
- `src/Meep2.Daemon/Raft/RaftHost.cs:523-524`: when the daemon is invited and `Reply` is non-empty, it calls
  `_peers.Reach(daemon, frame.Reply)` — connecting to an address the peer supplied.
- `src/Meep2.Codec/PeerWire.cs:22-23, 314-379`: the merge adds `MachineFrame` (kind 7) and `StandbyFrame` (kind 8)
  to the same peer connection; their bodies are decoded by L6 and L7.

**What happens**

A Raft member (authenticated, holding `meep.peer.send:@raft`) can send a frame with a very large entries array;
each entry allocates a topic string, a data array and a stamp, an amplification of roughly 10–20× over the wire
size. A member can also steer a just-invited daemon to an arbitrary host and port through `Reply`, which is an
SSRF primitive inside the group's trust boundary. Both require membership, so they are lower severity than the
anonymous issues above, but group membership is exactly the boundary Raft is supposed to make robust. The merge
adds two more peer-controlled decoders on this connection: the machine answers of L6 and the snapshot parts of L7.

**Impact**

Memory/CPU spikes and a connection to an unintended address by a compromised or malicious member.

**Fix**

- Cap `entryCount` in `ReadMessage` (4096 is plenty), and cap each entry's `Topic` and `Data` lengths; reuse the
  `CodecLimits` model rather than ad-hoc numbers.
- Only accept `Reply` for a member the configuration knows, or for the specific pending invitation this daemon
  is expecting, and validate that the address is a `meep://` address with an inbox of `@raft`.

---

## L4. Unauthenticated log injection through peer-controlled strings

**Where**

- `src/Meep2.SDK/Security/ConnectionProof.cs:192-210`: the answer line's address is a token that may contain
  newlines (the split is on `' '`, not all whitespace).
- `src/Meep2.Modules/MeepSend.cs:385-386`: a bad answer throws
  `$"It answered this daemon's challenge for {signedFor}, not {address.Signed}."` with the peer's text.
- `src/Meep2.Modules/MeepSend.cs:319-329`: that message is logged with `context.Notice`.
- `src/Meep2.Modules/MeepListen.cs:335-340`: `RefuseAsync` logs `why`, which comes from
  `PipelinePeerTrust.Check` (`src/Meep2.Runtime/Verifying/PipelinePeerTrust.cs:24-30`) and can include the
  peer's address and credential key ID.
- `src/Meep2.Runtime/Verifying/CredentialCheck.cs:24`: refusal reasons interpolate `credential.KeyId`, which is
  the remote certificate's key ID.
- `src/Meep2.Daemon/MeepDaemon.cs:464-468`: the daemon writes log text as it comes.
- `src/Meep2.Daemon/Merge/MergeHost.cs:161`, `src/Meep2.Daemon/Standby/StandbyHost.cs:277,394`,
  `src/Meep2.Daemon/Merge/MergePuller.cs:96`, `src/Meep2.Daemon/Standby/StandbyFollower.cs:74,87`: the merged
  standby and merge code logs a peer's close reason, address or key through that same sink.
- `src/Meep2.Daemon/DaemonApi.cs:196`: a machine's model and name come from the URL and go into the log.

**What happens**

An endpoint the pipeline sends to, or a client connecting to a `meep://` inbox, can put CR/LF and terminal escape
sequences into its challenge answer (address token, key ID) or close reason before it is authenticated. Those
strings reach `Notice`/`Log`, so they can forge log lines or write escape sequences into an operator's terminal.
The receiving side does not need to trust the peer; the refusal is logged *because* it failed. A `Control` client
can do the same through the pipeline name it chooses, which `MeepDaemon.Log` interpolates (`"[{hosted.Name}] …"`).
The merge added more such paths: a standby leader's `CloseFrame.Why`, a follower's `NotActive` reason and a
member's name all reach `Log` through the new standby and merge hosts.

**Impact**

Log integrity and terminal safety. No code execution, but log forging can hide or fabricate events, and escape
sequences can corrupt a terminal.

**Fix**

Sanitise remote-influenced text before logging: replace `\r`, `\n`, other C0/C1 controls and ESC with a visible
escape (or strip them) in `MeepDaemon.Log`/`Notice`, or at the point each remote string is first used in a
message. Keep the raw text for diagnostics only if it is quoted and escaped.

---

## L5. On Windows, any local user is the daemon's owner

**Where**

- `src/Meep2.Daemon/PeerCredentials.cs:15`: `CurrentUser => OperatingSystem.IsWindows() ? null : GetEffectiveUserId()`.
- `src/Meep2.Daemon/DaemonAccess.cs:73-74`: `IsOwner(local, peer) => local && (PeerCredentials.CurrentUser is not { } owner || peer == owner)`.

**What happens**

With no peer credentials on Windows, `IsOwner` returns true for every local connection. The default socket lives
in the user's profile, whose ACLs keep other users out, so the default is fine. If `MEEP_HOME` points at a shared
folder (a service account's `C:\ProgramData\Meep`, for example) and the socket inherits permissions that other
local users can traverse, any of them can connect without a credential and be treated as the owner. The same
concern applies to `socket-group` sharing on Unix, though there `peer == owner` still has to hold.

**Impact**

Local privilege escalation on Windows in a non-default configuration.

**Fix**

On Windows, use a named pipe with a security descriptor that grants only the daemon's user (and the configured
group), or check the socket file's ACL/owner before accepting a connection, and refuse to start without a
credential if the socket is reachable by anyone else. Document that `MEEP_HOME` must not be shared on Windows.

---

## Informational and design notes

### I1. A Listen accepts any client certificate at TLS; `client-certificate=required` is not authentication

`HttpServer.cs:48-56` sets `ClientCertificateValidation = (_, _, _) => true` for Listen servers, and
`Proving.TlsPeer` marks the certificate as proven by TLS without checking a chain. This is deliberate and
documented ("Listen takes any certificate: whether it's trusted is `Verify`'s question"), but it means a pipeline
that sets `client-certificate=required` and does not call `Verify` has authenticated nobody: any client that can
complete a TLS handshake with any self-signed certificate gets in. The daemon's own remote listener is different
— it validates against the trust store (`RemoteListener.cs:49-52`).

**Suggestion:** keep the design, but make the Listen's docs and `meep lsp` hover say plainly that `required` only
asks for a certificate and that `Verify` must check it. Consider a `client-certificate=trusted` mode for people
who want the TLS handshake itself to do the check, and an error in the loader when a `required` Listen's pipeline
contains no `Verify`/`@permission` that consumes the certificate.

### I2. `meep://` accepts any server certificate, and the binding must stay mandatory

`MeepSend.cs:350-358` and `MeepLink.cs:80-88` accept any server certificate. This is sound because the sender
signs the SHA-256 of the certificate it saw, and the receiver signs the SHA-256 of its own; a man in the middle
showing a different certificate makes the receiver's answer fail. Keep the invariant that a TLS `meep://`
connection always passes a non-null `binding` into `ConnectionProof.From` and `ConnectionCheck`; a null binding
on a TLS connection would silently disable the MITM protection. It would be worth an assertion in
`ConnectionProof.From` that `encrypted == (binding is not null)` (it already derives `encrypted` from that, but a
future caller passing `encrypted: true, binding: null` would be a bug).

### I3. Observe is a content capability

`GET /pipelines/{name}/modules/{module}/tap` streams whole messages as JSON, including an `HttpRequest`'s
headers. A client with `meep.daemon.observe` therefore sees `Authorization` headers, cookies and
`Meep-Credential` values from users' requests to a Listen. That is what a tap is for, but it is more than
"counts and addresses": document it as a content capability, and consider redacting known-sensitive headers by
default (`Authorization`, `Cookie`, `Proxy-Authorization`, `Meep-Credential`) with an opt-in to show them.

---

## What looked solid

Not everything needs a finding. These parts stood up to reading:

- **Request signatures** (`RequestSignature.cs`): `@method`, `@authority`, and `@target-uri` or `@path`+`@query`
  are required; a body must be covered by `content-digest`; `created` is window-checked in both directions;
  `expires` is honoured; the nonce is only consumed after the signature and time checks pass, so nobody can burn
  another client's nonces; the signature key must be the credential's key; the audience must be this machine's or
  `meep-names`. The nonce store is bounded and fails closed when full.
- **Credential checks** (`CredentialCheck.cs`): user certificates only, no unknown critical options, authority in
  the trust store with the right namespace, signature, dates, revocation, grants re-checked when the revocation
  list moves. The certificate check (`CertificateCheck.cs`) uses custom root trust, checks every element's status
  and dates, checks CRL freshness, and cuts the chain at the first trusted anchor.
- **Permission lineage** (`PermissionLines.cs`): every line to the root must carry a genuine verification; grants
  and revocations are re-checked; `@trust` narrowings only take permissions away, and the cache rules
  (`GateAnswers`, `Narrowing` equality) respect that. The `Pipeline` verification is only counted for Meep's own
  permissions, and a pipeline started by a client is capped by `PipelineCredentials.Within`.
- **File scopes** (`PermissionScope.cs`, `Targets`): matching fails closed on `.`/`..` and empty parts, scopes are
  converted to real paths (so `/tmp` on macOS is `/private/tmp`), symlinks are followed for the check, and the
  `Meep` folder is off limits except `trees/`. `Paths.CheckPieces` refuses a message that makes a path absolute,
  starts it with `~` or inserts `..`.
- **Codec limits** (`CodecLimits.cs`, `SegmentReader.cs`, `PeerUnpacker.cs`): depth, item, entry and byte limits;
  index checks for types, modules, parents and fields; a frame must fit `MaxFrameBytes` after decompression; the
  Zstandard window is bounded; a segment can't refer forward.
- **Lua sandbox** (`Sandbox.lua`): only `_G`, `coroutine`, `table`, `string`, `math` and `utf8` are in a script's
  environment; `debug` is opened for the sandbox's own bookkeeping only and is never exposed to scripts; no `os`,
  `io`, `package`, `load`, `dofile`, `require`, `collectgarbage` or `print`; libraries are read-only proxies;
  strings' metatable is hidden; a hook stops runaway code; the allocator enforces the memory limit;
  `meep.read/list/exists/fetch/demand/holds` all go through the module context's permission checks.
- **Liquid** (`LiquidLibrary.cs`): only templates loaded with the pipeline can be rendered; functions are off;
  recursion and steps are capped; output is capped and the render is cancelled by timeout; partials named by a
  value are refused at load.
- **Plugins** (`PluginSignature.cs`): the list of files and the signature are both checked; every listed file's
  hash must match; every file the caller requires to be covered must be listed; the namespace is `meep-plugin`; a
  NuGet plugin needs a trusted signer; GitHub plugins are SHA-pinned. Zip extraction rejects entries that would
  land outside the folder, and the cache path rejects `.`/`..`/separators.
- **Daemon socket**: 700 folder, 600 socket, OS peer credentials on Linux/macOS, and a socket path length check
  before binding.
- **Redirects in `Fetch`** (`CheckedAddress.Redirected`): same host and port is free, http→https on default ports
  is treated as the same target, everything else is checked as a message-chosen destination, and https→http is
  refused. This is the model the loader should follow.

## Suggested order of work

1. **M1** — move authentication/capability checks before body reads, and stop preallocating by `Content-Length`.
   This is small, local, and removes an anonymous DoS. Done on `fix-m1-preauth-body`.
2. **M2** — make state folder names injective, and record the exact name in the state header. One file plus a
   test.
3. **M4** — rate-limit and cap challenges, sweep on every issue, and catch exhaustion at every call site. This is
   the remaining anonymous availability primitive.
4. **M3** — cap API WebSocket work and the outbound queue. This is the remaining authenticated availability
   primitive.
5. **L1, L4** — gate `GET /` topology behind Observe, and sanitise remote strings before logging. Both are cheap,
   and L4 now has more call sites after the merge.
6. **L2, L3, L5, I1–I3** — apply the loader's network policy, cap Raft entries, document the Windows and TLS
   trust-model points, and make Observe's content reach explicit.
7. **L6–L8 (new in `3159a2f`)** — bind machine answers to the leader that was asked, cap standby/merge snapshot
   parts, and validate the group and pipeline on every replicated state frame and in `StateFolder.Install`. These
   are local to the new peer code and do not depend on the earlier fixes.

## Checks run

- `git worktree add ... -b security-audit` from `f6afff1`; all reading was done in that worktree, and this report
  is the only change on the branch.
- Filesystem case sensitivity: created `Notes/state.bin` in a temporary folder on this machine's APFS volume;
  `notes/state.bin` resolved to the same file, confirming M2's platform assumption.
- .NET redirect behaviour: a local HTTPS server redirected to `http://127.0.0.1:47002/`; a .NET 11
  `HttpClient` with certificate validation disabled surfaced the 302 instead of following it, so the
  HTTPS→HTTP downgrade is not available in the loader on this runtime. (The loader still follows HTTPS→HTTPS
  redirects and accepts any HTTPS host as the first address, which is L2.)
- No daemon was run against hostile input, and no exploit was executed.
- `dotnet list package --vulnerable --include-transitive` across the solution reports no known vulnerable NuGet
  packages from nuget.org at the time of the review. That covers published advisories, not the code itself.
- **After the merge:** `git merge --ff-only main` moved `security-audit` from `f6afff1` to `3159a2f` (20 commits,
  126 files, +14,175/−152) with no conflicts. `dotnet build Meep2.slnx` succeeded with 0 warnings and 0 errors
  (6m13s). The dependency check was repeated after the merge; `Directory.Packages.props` did not change, and it is
  still clean. The original findings and the three new ones (L6–L8) were re-read in the merged tree.

## A closing note on scope

This review concentrated on the code that carries bytes between machines and the code that decides who may do
what with them. It did not deeply review the pipeline language's parser for resource limits, the state store's
on-disk recovery, the Git integration, the LSP, or every module's own logic (for example `Classify`, `BayesTree`,
`Zip`, `Render`). The merged standby and merge protocols were reviewed at their network boundary (L6–L8), but the
CRDT merge rules (`SDK/State/Crdt.cs`) and the machine engine were not audited in depth. Those are worth a second
pass with the same method, particularly anything that turns untrusted message text into a regular expression, a
template, a Git operation or a file path.
