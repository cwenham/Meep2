# Permissions, phase 7: the daemon's clients, mutual TLS and connection challenges

Written 27 November 2026. Phase 7, the last of the plan in `permissions.md`: the daemon's clients present credentials and sign their requests, in place of tokens; what they inject and start holds no more than their credentials do (Q311); the daemon takes clients from other machines over TLS, with client certificates if asked (Q63's later step); Listens ask for client certificates and challenge connections to prove who opened them (Q253, Q266 C); `meep-names` (Q282); and the protocol Synesthesia will follow. The work is on the branch `permissions-phase-7`, made from `main` at 0ad1df1, not committed, merged or pushed. This covers what was built, what changes for existing clients and pipelines, the decisions I made while building, what I found in passing, and questions numbered from Q322, for you to answer inline. It ends with what's left over after the whole plan.

## Results

- The build has no warnings, with warnings as errors, benchmarks included.
- The whole suite passes: 972 of 972 (961 before, on `main`; 16 new tests, and 5 taken out with tokens). No known flaky test failed, `Listen_takes_https_with_a_certificate` included.
- No test touches the real `~/.meep`: each uses a temporary home folder.
- **Between two machines**, the Mac as client and strawberry.local as server, from a published linux-arm64 copy in `~/meep-phase7` on its own ports (17380–17383), with a test CA, server and client certificates, and an SSH authority:
  - `meep list`, `meep start -` and `meep inject` from the Mac reached the Pi's daemon at `https://strawberry.local:17380` with a credential and mutual TLS. A credential holding only `meep.daemon.observe` was refused the inject (403). Without a client certificate, with one from another CA, and without a credential, each was refused, saying why.
  - The pipeline the Mac's credential started logged "was started by mac, so it holds no more than nothing", since the credential held none of Meep's file or network permissions.
  - Revoking the observer's credential on the Pi (`meep trust revoke`) ended the Mac's open `meep stats --watch` within 2 seconds, and its next request was refused with `Revoked`.
  - A Mac pipeline's `Send` with `credential=` answered the Pi's `challenge=required` Listens over WebSocket and TCP, and the Pi's `Verify` passed them with `Proof` `Connection`. A TCP client that didn't answer was closed.
  - `curl` with a client certificate reached the Pi's `Listen "https://…" client-certificate=required`, whose `Verify` answered `True Tls Certificate`; without one, the handshake was refused.
  - The first try took over a minute a request and failed with `StaleSignature`: see "Found in passing". `meep` now races a name's addresses.
- **The Pi's whole suite**, from a published copy: 927 of 972. The 45 that fail are the same 45 as phase 6's (they need repository files a published copy hasn't, such as `examples/` and plugin builds). All 16 new tests pass there. The copies, and the test daemon, are gone; the installed daemon wasn't touched and is still running.
- **Performance**, on this Mac (`dotnet run -c Release -- requests`, 8 clients on the local socket, two 5 s rounds, the clients in the same process as the daemon): with a signed credential, 5,900–6,850 requests a second, 850–940 µs of CPU and 67 KB allocated each, clients' signing included; as the daemon's own user, without one, 68,700–69,800, 168–172 µs and 8 KB. (Phase 5 of the refactoring measured about 21,000 a second with a token, on a busier run; I didn't build `main` to repeat it.) `AccessBenchmarks`: signing a request takes 60 µs and 18 KB; signing and then verifying it, with working out its three `meep.daemon.*` permissions, 354 µs and 55 KB, so verifying is about 290 µs, five times signing: two Ed25519 checks (the certificate's and the request's) and three gate walks. I haven't profiled it; see "Found in passing". The daemon's own user pays nothing new.

## What changes for existing clients and pipelines

- **Tokens are gone.** `meep daemon token`, `meep daemon revoke`, `MEEP_TOKEN`, `Authorization: Bearer`, `POST /tokens/reload` and `~/.meep/daemon/tokens` no longer exist; an old tokens file is ignored. A client that isn't the daemon's own user on its socket presents a credential (`MEEP_CREDENTIAL` and `MEEP_IDENTITY` for `meep`). `meep trust issue … --permission meep.daemon.observe` makes one.
- **The daemon's own user, on its socket, is unchanged**: no credential, everything allowed. That's how Synesthesia and `meep` connect today, SSH tunnels included.
- **`GET /`** answers `permissions` (`meep.daemon.observe`, …) in place of `capabilities` (`observe`, …), and a new `client`. A 403 names the permission: "That needs meep.daemon.inject, and your credential holds meep.daemon.observe."
- **A message the daemon's own user injects holds what the pipeline does**, so a Save, Fetch or Send it reaches works. In phase 6 it held nothing (Q311).
- **`Verify` without `from=`**, on a message from a connection that answered a challenge or showed a TLS client certificate, now verifies that, where before it read the message's text. Only Listens with the new `challenge=` or `client-certificate=` make such messages, so no existing pipeline is affected.
- **`audience=` no longer stands alone**: the daemon's `meep-names` count beside it.
- **The daemon's settings file** takes five more settings, and a mistake in one is an error, as before.
- **`DaemonClient`** takes a `DaemonConnection` in place of a token; `DaemonClient(socketPath)` still connects as the daemon's own user.

## What was built

### The daemon's clients

- **`ClientGate`** (Runtime, public) verifies a client as `Verify` verifies a message: the credential in `Meep-Credential` against the trust store (authority, dates, critical options, revocation, grants), and the request's HTTP Message Signature with its key, reusing phase 3's `CredentialCheck` and `RequestSignature`. Its result is a genuine `VerifiedMessage` emitted by a module info of its own, `Client` number 0. `WhyNot(client, permission)` asks a gate's question through a `Gatekeeper` with the daemon's trust store, so `permissions.meep` definitions (authorities, requirements) bind `meep.daemon.*` too, with any proof but bearer.
- **`DaemonAccess`** (rewritten): a request with `Meep-Credential` is verified, and its `meep.daemon.*` permissions become its capabilities; a failure is a 401 with a line for each failure. Without one, the local socket's peer check lets the daemon's own user do everything, as before; anyone else gets a 403, and a request from another machine a 401.
- **Revocation ends what was opened.** Each open stream and WebSocket is watched: when the trust store changes, every open grant's capabilities are worked out again, and one that lost any is cancelled; one also ends when its credential expires. The log says "what dashboard had open was closed, as its credential no longer holds what it was given".
- **The body is read before the grant**, since the signature covers its digest. Starting a pipeline still allows its larger body, and anything over the usual 1 MiB from a client without `meep.daemon.control` is refused once it's known who it is (Q329).
- **`/ws`** is opened with a signed upgrade, and its requests carry the grant.
- **`AccessGrant`** now carries who the client is (`Who`) and its verification (`Client`), and `ApiRequest` carries the grant.

### What clients inject and start (Q311)

- **`Pipeline.Inject(module, message, sender)`**: the message descends from `sender`, which must be this pipeline's own verification (`Pipeline.OwnCredential`, public now) or a client's from `ClientGate`; anything else is refused. It expires no later than the sender. The daemon passes the client's verification, or for its own user, the pipeline's. `Inject(module, message)` still sends a message that holds nothing.
- **`PipelineOptions.Starter`** (`PipelineStarter`: key ID, fingerprint, and Meep's permissions the client's credential holds, as `ClientGate.StarterOf` finds them): a pipeline a client starts holds what its credential would and the starter's too, narrower scope winning (`PipelineCredentials.Within`), noted on its verification. `PipelineCredential` gains `StartedBy` and `StarterFingerprint`; the starter's key revoked in the store takes the pipeline's credential away, at load and at every gate, as a signer's does (Q318).
- **Edits**: a client may edit a running pipeline only if its credential holds every Meep permission the pipeline does (`ClientGate.WhyNotAll`), since an edit runs with the pipeline's credential (Q328). Reloads re-read the owner's file and need only `meep.daemon.control`.

### Other machines

- **Settings**: `listen` (an https:// address with an IP to bind to), `certificate`, `key`, `client-certificate` (`none`, `optional`, `required`) and `meep-names`. `DaemonConfigReader.CheckTogether` says when `listen` lacks a certificate, or one is set without `listen`.
- **`RemoteListener`**: a second Kestrel listener on the control socket's host, with the daemon's certificate. A client certificate is checked in the handshake by `ClientGate.VerifyCertificate`, which is `Verify.Certificate`'s check (a chain to `roots/`, dates, client usage, CRLs). It's a door, not a key: every request still needs a credential (Q323).
- **The client**: `DaemonConnection` (address, credential, identity, client certificate and key, server authority), read from `MEEP_DAEMON`, `MEEP_CREDENTIAL`, `MEEP_IDENTITY`, `MEEP_CLIENT_CERTIFICATE`, `MEEP_CLIENT_KEY` and `MEEP_DAEMON_CA`. A `SigningHandler` signs every request and upgrade. To a remote daemon, `Racing` tries a name's addresses a quarter of a second apart, IPv4 first, and keeps the first to connect. A failed handshake says what's likely wrong.
- **`SshSigner`** (Security, public) signs with an unencrypted Ed25519 key in the process, and any other key through `ssh-keygen -Y sign`, so keys in ssh-agent or with a passphrase work too. **`RequestSigning`** makes the headers.

### Listens: mutual TLS and the connection challenge

- **`ModuleContext`'s narrow calls (Q266 C)**: `ProvenByTls(peer)`, `Challenge()`, `ProveConnection(nonce, answer, binding, tls)` and `ForgetChallenge(nonce)`, each refused ("Only a Listen may …") unless the module's verb has the `Inlet` role.
- **`client-certificate=`** on `Listen.HTTP` and `Listen.WebSocket` (https:// and wss:// only): Kestrel asks for, or requires, a client certificate and accepts any; each request, or each WebSocket message, descends from it, marked proven by TLS. Listens sharing a server must agree on it.
- **`challenge=`** on `Listen.TCP` and `Listen.WebSocket`, and **`credential=`** with **`identity=`** on `Send.TCP` and `Send.WebSocket` to answer. The protocol is below.
- **`ConnectionProof`** (SDK): the nonce, the address the client says it connected to, the binding, the credential, the signature, and whether the connection is encrypted. Only the runtime makes a genuine one, from a challenge it issued and that's outstanding (each answerable once, within a minute, at most 100,000 outstanding), and a copy isn't genuine. `RuntimeOnly` refuses to let one be injected.
- **`Verify`**: without `from=`, a message that isn't a security type is checked for the nearest genuine proof or TLS certificate among its ancestors (`Proven.Of`), and verifies that. `Verify.Credential` checks a connection's proof made with the credential's key (`ConnectionCheck`): the signature, once for each proof and kept, then the address against the audience. `Proof` is `Connection`, with a note when the connection isn't encrypted. `Verify.Certificate` already took `ProvenByTls`.

### The connection challenge

```
server: MEEP-CHALLENGE 1 <nonce>
client: MEEP-PROOF 1 <address> <credential base64> <signature base64>
```

The signature is an SSHSIG in the `meep-connection` namespace of `meep-connection 1\nnonce: …\naddress: …\nbinding: …\n`, where the binding is the SHA-256 of the server's certificate under TLS, in lower-case hex, and `none` otherwise. On a WebSocket each line is a text message; on TCP, a line before anything else. Q253 proposed RFC 9266's TLS exporter for the binding; .NET 11 has no API for it (I checked the reference assemblies), so it's the server certificate's hash, much as RFC 5929's `tls-server-end-point` is, though not the same: that picks its hash from the certificate's signature algorithm, and Meep always takes SHA-256 of the whole certificate, as DER (Q325). `docs/clients.md` has it all.

### `meep-names` (Q282)

`PipelineOptions.MeepNames`, from the daemon's settings, given to every pipeline it hosts. `Audience.WhyNot` takes them: a signed request's `@authority`, or a connection's address, passes if it's one of them, whatever `audience=` says; otherwise as before. The daemon's own `ClientGate` uses them too. The refusal names them: "…, or the daemon's meep-names (meep.example.com)".

### Documentation

- **`docs/clients.md`** (new): the protocol for a client of the daemon, as Synesthesia will need it: who needs a credential, signing a request (with the SSHSIG layout, so a Swift client needn't run `ssh-keygen`), the WebSocket, other machines, the connection challenge, and mutual TLS for a Listen.
- `docs/verbs.md`: Listen's `client-certificate=` and `challenge=`, Send's `credential=` and `identity=`, Verify's choice by what a connection proved and `meep-names`, injected and client-started pipelines, and a section, "The daemon's clients".
- `docs/writing-verbs.md`: the three context calls for a Listen of your own, and `ConnectionChallenge` for a client verb.
- `docs/troubleshooting.md`: injected messages and client-started pipelines refused, and a section, "The daemon's clients", with each refusal and the TLS failures.
- `docs/Design/synesthesia-handover.md`: a section for phase 7, which is the one that changes how Synesthesia connects.
- `docs/Design/ToDo.md`: Q276 points here (Q324), and the Synesthesia item mentions phase 7.
- The daemon's own: `MeepDaemon`'s remarks, `meep --help` (the environment variables; the token commands gone), and the settings file's example in `DaemonConfig`.

### The tests

`DaemonClientTests` (8): a credential gives only the daemon permissions it holds; a credential from an unknown authority and an unsigned request are refused; an injected message holds only what its sender's credential does (the owner's, a writer's, and an injector's, refused); a pipeline a client starts holds no more than its credential, and a client can't edit a pipeline holding more; revoking a credential ends its stream and WebSocket at once, and another client's socket carries on; a WebSocket has the permissions of whoever signed its upgrade; a remote client over mutual TLS, and refused without a credential, with a stranger's certificate, and with none; the settings file.

`ConnectionProofTests` (8): `Send` answers a WebSocket challenge, `Verify` passes it with `Proof` `Connection` and a note, and two messages share one proof; the same over TCP; a required challenge not answered closes the connection, an optional one lets it in; an answer for another challenge, another address or another server fails, and `meep-names` admits a name; a signed request for one of `meep-names` verifies, and `audience=` adds to them; `Listen.HTTP` with `client-certificate=required` and `Verify` with `Proof` `Tls`, and a client without one refused; under TLS, an answer that covers another certificate fails; only a Listen may issue a challenge.

Taken out with tokens: four in `DaemonTests` and one in `HostingTests`, each replaced by one above. `PrivacyTests`' test of saved trees no longer checks a tokens file. `DaemonLab` can be made without starting (`Create`), for a test to make the trust store first; `TestPki` issues certificates with their keys; `TestRun.Begin` takes `meepNames`. The benchmarks `AccessBenchmarks` and `requests` now sign.

## Decisions I made while building

- **Tokens removed, not wrapped.** "Tokens become credentials (or carry one)": a token carrying a credential would still be a bearer secret. With breaking changes allowed, the secure choice is that every client proves it holds a key, and the daemon's own user on its socket needs nothing. Q322 asks about a command to make a client's key and credential in one step.
- **The daemon's own user isn't bound by `permissions.meep`** for `meep.daemon.*`: they own the daemon, and could edit the store anyway (Q327).
- **A client's capabilities are worked out when it connects**, and checked again whenever the trust store changes, ending anything that lost a permission rather than narrowing it in place.
- **A signed upgrade, not a challenge, for the daemon's `/ws`.** One signing scheme for every daemon request, which Synesthesia implements once. Browsers can't sign an upgrade (Q326).
- **Listens don't check answers; `Verify` does.** A Listen with `challenge=required` closes a connection whose first message isn't an answer it can read, and takes any it can, as `signature=required` checks only that headers are there. The proof is checked once and kept on the proof, so each message costs a lookup.
- **A proof is made from a challenge the runtime issued, once.** That's what stops replay, rather than a nonce store like requests'. A forged or copied proof isn't genuine and `Verify` passes it by.
- **The binding is the server certificate's hash**, not RFC 9266's exporter, which .NET can't read (Q325). Under ws:// and tcp:// there's no binding, and `Verify` notes the risk rather than failing, as Q253 said.
- **A client certificate gives no permissions.** X.509 certificates carry no Meep permissions; on a Listen, `Verify` says who the peer is; on the daemon, it's admission only (Q323).
- **Only Inlet verbs may mark proofs**, checked by the role attribute of the running source. Plugins are trusted code and could get round it with reflection, as before; the check stops a mistake, not malice.
- **A client may edit only a pipeline holding nothing it lacks**, rather than narrowing the pipeline's credential to the client's on the first edit, which would silently take permissions from a running pipeline (Q328).
- **`audience=` adds to `meep-names`**, as Q282 proposed, and still takes the place of this machine's own names, so it can still narrow to one name when `meep-names` is empty.
- **`listen` needs an IP address.** Binding to a name would mean resolving it; the names go in `meep-names`.
- **Racing a name's addresses**, in `meep` only (Q331 asks about Fetch and Send).

## Found in passing

- **.NET waits a minute on an IPv6 link-local address.** `strawberry.local` resolves on this Mac to `fe80::…` first; .NET's `SocketsHttpHandler` tries it alone and waits until it times out, where `curl` races both. A signed request held up that long arrives stale (`StaleSignature`), which is how it showed. `meep` races them now; Fetch and Send to `.local` names have the same wait (Q331).
- **A Listen's refusal goes into the pipeline.** When `challenge=required` closes a connection, the error it emits flows downstream as other Listen errors do, so a `Verify` under it emits a failed verification of an error message. It's consistent with Listen's other refusals (413s, origins), but noisy (Q330).
- **A refused handshake crashed `meep`** with an unhandled `AuthenticationException`; it now says what's likely wrong.
- **Kestrel refusing a client without a certificate** looks to `curl` like an HTTP/2 framing error, not a TLS alert. Nothing to do in Meep, but worth knowing when reading a client's error.
- **A list in a WriteLine template prints its .NET type name**, as in `{msg.Notes}` printing `<>z__ReadOnlyArray`1[System.String]`. Not this phase's, but templates could join lists.
- **The daemon reads up to 24 MiB from anyone at `POST /pipelines`** before knowing who they are, since the signature covers the body (Q329).
- **Verifying a client costs about 290 µs**, against 60 µs to sign, which caps a single client's signed requests at a few thousand a second. Two Ed25519 verifications through BouncyCastle should be well under 100 µs; the rest is likely the trust store's lookups, parsing the certificate and signature again for each request, and three separate gate walks. Not profiled; a cache of verified credentials by their bytes, for the length of a store version, would take most of it away. A WebSocket pays it once.
- **A pipeline started by a client keeps its credential when the client's credential is revoked by serial** or expires; only the key revoked takes it away (Q332).

## Questions

**Q322.** Making a client's key and credential takes `ssh-keygen` and `meep trust issue`. Add `meep daemon client <name> --permission meep.daemon.observe …`, which makes a key pair in `~/.meep/clients/<name>` (or a folder given), issues its credential with this machine's authority, and prints the environment variables to use? I'd add it: tokens were one command.

**Answer:** Add it.

**Q323.** A client certificate (mutual TLS) gives no permissions: on the daemon it only admits, and a client still needs a credential. Should a certificate be able to hold permissions?
- A: No: certificates say who, credentials say what.
- B: Grants to a certificate, by its key's hash, recorded as for credentials, so `Authorise` can give one `meep.daemon.observe`.
- C: Require the TLS certificate and the credential to be for the same key, binding the two.

I'd do A now, keeping C in mind if someone wants one key for both.

**Answer:** A.

**Q324.** (Q276, from phase 2.) Grants from other machines are now possible in practice: a remote client can present a credential whose grants another Meep signed. A recorded grant counts if any authority trusted for `meep-grant` signed it. Which?
- A: Keep it: `add-authority --grants` is the explicit decision to trust another Meep's grants.
- B: Count a recorded grant only if this machine signed it; others count only where carried as messages.
- C: A, but an authority trusted for grants may grant only permissions a line in `permissions.meep` lets it confer (`authority=`), as definitions already allow.

I'd keep A: C is what `authority=` on a definition already does, and B makes recording someone else's grant pointless.

**Answer:** A.

**Q325.** A connection's answer to a challenge is tied to its TLS session by the SHA-256 of the server's certificate, not by RFC 9266's TLS exporter as Q253 proposed, since .NET 11 has no API to read the exporter. Is that good enough?

*What the binding is for.* Without one, an answer can be relayed. A client is fooled into connecting to an attacker instead of the real server; the attacker opens its own connection to the real server, passes the challenge to the client and the client's answer back, and the real server takes the attacker's connection as the client's.

*What each binding stops.* The exporter is a value each TLS session derives from its own key exchange. The client and the attacker share one session, the attacker and the server another, so the values differ and a relayed answer fails, even if the attacker has the server's private key. The certificate's hash stops the relay whenever the attacker shows a different certificate from the real server's: a self-signed one the client was wrongly set to accept, one wrongly issued for the same name, or one for another name. It doesn't when the attacker shows the same certificate, which needs the server's private key:
- *A stolen server key.* The exporter still fails a relayed answer; the hash lets it through, and the attacker gets a proven connection as the client. Though an attacker with the key can already pass itself off as the server, so the gap is what the exporter adds on top: it couldn't turn the client's proof into access to the real server.
- *One certificate on several servers*, as behind a load balancer or across a fleet. The signed address still limits an answer to the host and path the client named, so this matters only among servers answering to the same name.

Over ws:// and tcp:// there's no binding at all, and `Verify` notes that.

*The options:*
- A: Accept it, and switch to the exporter if .NET adds an API. The challenge's version (`MEEP-CHALLENGE 1`) lets the binding change without old clients failing unnoticed.
- B: Read the exporter through native code. On Linux, .NET's TLS is OpenSSL, which has `SSL_export_keying_material`, but reaching it means reflecting into .NET's private TLS handle, which breaks easily between releases; on macOS I know of no way.
- C: Let mutual TLS be the binding: require the client's TLS certificate to be for its credential's key (Q323 C). An attacker relaying can't complete the client's side of the server's handshake without the client's private key, so this would stop relaying even with a stolen server key. It isn't built: nothing yet checks that the TLS certificate's key is the credential's (mutual TLS alone doesn't help, since an attacker may hold any client certificate from a trusted root), and Send can't show a client certificate. It would need a check such as `Verify tls=same-key`, `client-certificate=` on Send, and a way to get an X.509 certificate for the credential's key.
- D: Sign every message instead of challenging once. Without a binding a signed message can be relayed too, and each costs about 60 µs to sign, so it doesn't help.

I'd do A, and build C later if someone needs protection against a stolen server key.

**Answer:** A.

**Q326.** The daemon's `/ws` is opened with a signed upgrade, which browsers can't send. Should `/ws` also take the connection challenge as its first frame, so a browser page with WebCrypto could connect? I'd wait until there's a browser client.

**Answer:** `/ws` should also take the connection challenge.

**Q327.** The daemon's own user, on its socket, isn't bound by `permissions.meep`'s definitions of `meep.daemon.*`. Right? The alternative is to treat them as a credential that holds all three, conferred by `pipeline`-like reserved authority, so `authority=home` would lock the owner out too.

**Answer:** Right.

**Q328.** A client may edit a running pipeline only if its credential holds every Meep permission the pipeline does. The alternative lets the edit happen and narrows the pipeline's credential to the client's. Keep the refusal?

**Answer:** Yes.

**Q329.** The daemon reads a request's body before verifying it, since the signature covers its digest: up to 24 MiB for `POST /pipelines`, from anyone. Should it first check the credential itself (its authority and dates, which need no body), and only then read a large body? I'd do it, for the remote listener at least.

**Answer:** Yes.

**Q330.** When a Listen closes a connection for an unanswered challenge, its error goes into the pipeline, so a `Verify` under it emits a failed verification of the error. Should challenge refusals only be logged and counted as `denied`, not emitted? I'd do that.

**Answer:** Yes.

**Q331.** Fetch and Send connect to a name's addresses one after another, so a `.local` name whose IPv6 link-local address doesn't answer holds them up for a minute. Make them race addresses as `meep` now does? I'd do it in `Reaching`'s connection callback, which they all share.

**Answer:** Yes.

**Q332.** A pipeline a client started loses its credential when the client's key is revoked, but not when only the client's credential is revoked by serial, or expires. Should revoking the credential count too? I'd add revocation by serial, not expiry: pipelines are meant to outlive the session that started them.

**Answer:** Revoke by serial, not expiry.

## After your answers

Added 28 November 2026. What each answer changed. Still on `permissions-phase-7`, not committed.

- The build has no warnings. The whole suite has 977 tests (972 before, and 5 new). Five full runs of the finished work: four passed 977 of 977. One had two failures: the known flaky `A_trace_that_isnt_sampled_gets_no_spans_after_its_source`, and one of my new tests, which read how many verifications there were after sending an answer, so a quick one was counted already and it waited for one more. It now reads the count before connecting, and passed in the three runs since.
- On strawberry.local: a Mac pipeline's Send reached the Pi's `challenge=required` Listen at `ws://strawberry.local:17381/` by name in a second, where before it waited for the IPv6 link-local address (Q331), and the Pi verified it. The test copy is deleted; the installed daemon wasn't touched.
- **Q322 (add it).** `meep daemon client <name> --permission … [--folder …] [--valid …]` makes an Ed25519 key with `ssh-keygen` in `~/.meep/clients/<name>`, unless `--folder` says, issues its credential with this machine's authority as `meep trust issue` does (`--id` and `--principals` the name), and prints `MEEP_CREDENTIAL` and `MEEP_IDENTITY` and how to revoke it. At least one `--permission` is needed. It won't overwrite a key that's there, and takes the key away again if issuing fails. A test makes one, and a daemon takes it.
- **Q323, Q324, Q325 (A), Q327, Q328.** As built. Q325's text now explains the binding at length, says option C isn't built, and corrects how it compares with RFC 5929; `docs/clients.md` states the binding exactly.
- **Q326 (`/ws` takes the challenge).** A WebSocket opened without a credential, by anyone but the daemon's own user on its socket, is challenged once it's open: the daemon sends `MEEP-CHALLENGE 1 <nonce>`, and the client's first message must answer it as for a Listen's challenge, with the `/ws` address it connected to and, from another machine, the daemon's certificate as the binding, within 30 seconds. `ClientGate.Challenge` and `VerifyAnswer` check it as `Verify` would; `DaemonAccess.GrantOfAnswer` grants and watches it as for a signed upgrade. A bad answer, or none, closes the socket with a policy-violation close and the reason. `DaemonConnection.AnswerChallenge` makes `DaemonClient` answer rather than sign the upgrade, and it notes the daemon's certificate as TLS checks it, for the binding. A test opens one to a remote listener, and one with an untrusted credential is closed. The daemon's own user still gets no challenge, so a local test can't exercise the socket path; the remote one does.
- **Q329 (check the credential before the body).** `DaemonAccess.Admit` runs on the headers before any body is read: a request with a `Meep-Credential` that wouldn't verify whatever it proves (`ClientGate.WhyNotAdmitted`: its authority, signature, dates, critical options and revocation) is a 401 at once, as is one from another machine without a credential, and one without a credential over the socket from anyone but the daemon's own user. The signature, which covers the body, is checked after, as before. On both listeners. A test promises a 20 MB body, sends none, and gets the 401 straight away.
- **Q330 (log, don't emit).** `ModuleContext.Notice(text)` is new: it goes to the pipeline's notices (the daemon's log, `meep run`'s standard error), prefixed with the module, and not into the pipeline. Listen.TCP and Listen.WebSocket use it for a connection closed over its challenge, and still count it as `denied`. The test checks the Sink saw nothing and nothing was left unhandled.
- **Q331 (race addresses).** `Racing` moved to `Meep2.Modules`, public, and is now how Fetch, Send.HTTP, Send.TCP and Send.WebSocket connect, through `Reaching`'s handlers and invoker for every reach, `Any` included, as well as `DaemonClient`. A Send.WebSocket that answers challenges has a handler of its own, for the certificate. A test races a documentation address that never answers against loopback, and connects in well under a second.
- **Q332 (revoke by serial, not expiry).** `PipelineStarter` now carries the starter's `Credential`, and `PipelineCredential` its `StarterCredential`. The pipeline's credential falls when `Revocations.WhyRevoked` finds the starter's credential revoked by serial, its key, its authority's key or a KRL, at load and at every gate: "…, as started by writer, no longer counts: writer, who started it, has been revoked. writer's credential, serial 1, is revoked." Its expiry doesn't. A test revokes a writer's credential by serial and its pipeline's Save is refused.
- **Docs.** `docs/clients.md` (`meep daemon client`, answering `/ws`'s challenge), `docs/verbs.md` (the same, and that challenge refusals are logged), `docs/troubleshooting.md` (`meep daemon client`, Fetch and Send racing, where a refusal shows), the Synesthesia hand-over (`/ws`'s challenge, `meep daemon client`), and `meep --help`.

## After the whole plan

What's left over once phases 1 to 7 are done:

- **The questions above** are answered, and what they asked for is built ("After your answers").
- **From `ToDo.md`:**
  - Consent to a grant (Q300): `consent=required` on `Authorise`, so rights aren't pushed onto someone's credential unasked.
  - Signing grants without a key file (Q304): ssh-agent, or a key the daemon unlocks once.
  - Updating Synesthesia (Q294), with `docs/Design/synesthesia-handover.md` and `docs/clients.md`.
- **Not built yet, though defined:** `meep.scripts.run` waits for embedded scripting; `source-address` on credentials (troubleshooting says "ask if you need it").
- **Ideas from `permissions.md`:**
  - Attenuation, as macaroons do: a holder narrowing their own credential with signed caveats (only `meep.files.read`, only under `~/notes`, only until 5 pm), so a script or a client could be handed less than its holder has, without an authority. The connection challenge and request signatures would carry the caveats.
  - Verification as audit: each `Verify` and refusal is already a span; a pipeline or a `meep trust audit` that collects them would give an audit trail.
- **Performance:** verifying a daemon client's request costs about 290 µs, unprofiled (see "Found in passing").
- **Option C of Q325**, tying a client's TLS certificate to its credential's key, if someone needs protection against a stolen server key.
- **Smaller things found along the way:** the WriteLine template's list formatting, and `meep lsp` showing `client-certificate=` and `challenge=` only as the verb catalogue's parameters, with no hover of their own on what they mean for `Verify`.
