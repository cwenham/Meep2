# Talking to the daemon with a credential

How a client, such as `meep` itself or Synesthesia, proves who it is to `meep daemon`, and how a client of a pipeline proves who it is to a Listen. 

Written for permissions phase 7, 27 November 2026. For what each permission allows, see [verbs.md](verbs.md#the-daemons-clients).

## A client library

`Meep2.Client` is the public way to talk to a daemon without being one. It holds `DaemonClient`, the connection that presents and signs a credential, the API's contract records and the WebSocket client. It references `Meep2.SDK`, `Meep2.Shared` and `Meep2.Security`, and not `Meep2.Daemon`, `Meep2.Runtime`, `Meep2.Raft` or `Meep2.Git`, so a tool such as `meep-mcp` can list and control pipelines without carrying the daemon's server stack. The gateway adds ASP.NET Core only for its optional HTTP mode.

```csharp
using var client = new DaemonClient(DaemonConnection.FromEnvironment(home));
var pipelines = await client.ListAsync(cancellationToken);
```

`DaemonConnection.FromEnvironment` reads `MEEP_DAEMON`, `MEEP_CREDENTIAL`, `MEEP_IDENTITY`, `MEEP_CLIENT_CERTIFICATE`, `MEEP_CLIENT_KEY` and `MEEP_DAEMON_CA`, as `meep` does. A local client uses the socket in `daemon/meep.sock` in Meep's folder.

`meep-mcp` is the control-plane MCP server built on this client; see [meep-mcp.md](meep-mcp.md) for its tools, permissions and stdio setup.

`DaemonClient.McpAsync` reads the daemon's `GET /mcp` list: the running pipelines that announced an MCP service with `context.Listening(address, new ListeningService("mcp", token))`. Each entry carries the pipeline name, the loopback address and the vault secret's name, never its value. The `meep-mcp pipelines` gateway uses it when no `--servers` file is given.

## Who needs a credential

| Where the client is | Without a credential | With one |
|---|---|---|
| The daemon's own user, on its local socket (`~/.meep/daemon/meep.sock`, also through an SSH tunnel) | everything | what the credential holds |
| Another user on the same machine, in the daemon's `socket-group` (otherwise they can't open the socket at all) | refused (403) | what the credential holds |
| Another machine, at the settings' `listen` address | refused (401) | what the credential holds |

A credential is an OpenSSH user certificate, issued by an authority the daemon's trust store trusts (`meep trust add-authority`), whose `name@meep` extensions are its permissions. The daemon looks for `meep.daemon.observe`, `meep.daemon.inject` and `meep.daemon.control`, and grants recorded in the store count too.

The quickest way, on the daemon's machine, makes a key and its credential together, in `~/.meep/clients/<name>` unless `--folder` says, and prints the environment variables a client sets:

```bash
meep daemon client dashboard --permission meep.daemon.observe
```

For a key the client holds already, such as one in the Secure Enclave:

```bash
meep trust issue ~/.ssh/synesthesia.pub --permission meep.daemon.observe --permission meep.daemon.control
```

or with any authority's key and `ssh-keygen -s ca -I synesthesia -n synesthesia -V +52w -O extension:meep.daemon.observe@meep synesthesia.pub`.

## Signing a request

Every request carries the credential and an HTTP Message Signature (RFC 9421) made with its key:

```
GET /pipelines HTTP/1.1
Host: localhost
Meep-Credential: ssh-ed25519-cert-v01@openssh.com AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAx…
Signature-Input: meep=("@method" "@authority" "@path" "@query");created=1764280000;nonce="9b1c2e";keyid="SHA256:…"
Signature: meep=:U1NIU0lH…:
```

- `Meep-Credential`: the certificate as its `-cert.pub` file has it, type and base64, or the base64 alone.
- `Signature-Input`, labelled `meep`: what's covered, which must include `@method`, `@authority`, and `@path` and `@query` (or `@target-uri`); `content-digest` too when there's a body. Then `created` (Unix seconds), a `nonce` used once, and `keyid`, the SHA-256 fingerprint of the credential's key, as `ssh-keygen -l` prints it.
- A body needs `Content-Digest: sha-256=:<base64 of its SHA-256>:` (RFC 9530), covered by the signature.
- The signature base is RFC 9421's: one line for each covered component, `"<name>": <value>`, then `"@signature-params": ` and the `Signature-Input` value after `meep=`. `@authority` is the `Host` in lower case, with its port unless it's the scheme's default; `@query` is `?` when there's none.
- `Signature` is an SSH signature (SSHSIG) of the signature base's UTF-8 bytes, in the `meep-request` namespace, in its binary form, base64 between colons. `ssh-keygen -Y sign -n meep-request -f key` makes one (it writes it armored: take the base64 between the lines).

The daemon checks the certificate (its authority, dates, revocation), the signature, that `created` is within 60 seconds of its clock either way, that the nonce hasn't been seen within that time, and that `@authority` is one of its machine's names or addresses, or one of its `meep-names`. Over the local socket, send `Host: localhost`.

An SSHSIG is, in SSH wire form: the six bytes `SSHSIG`, the number 1, the public key (the credential's key, not the certificate), the namespace, an empty string, the hash algorithm (`sha512`), and the signature over `SSHSIG`, the namespace, an empty string, `sha512` and the SHA-512 of the message. A client that holds its key in the Secure Enclave or a security key can make one itself: an `ecdsa-sha2-nistp256` key in the Secure Enclave works, as does an `sk-ssh-ed25519@openssh.com` key on a YubiKey.

### What comes back

- `GET /` answers with `permissions`, the `meep.daemon.*` permissions the client holds, and `client`, its credential's key ID, or "… the daemon's own user". It also says which build the daemon is: `version`, such as `2.0.68`; `commit`, the commit it was built from, in full, which tells apart two builds that share a version; and `uncommitted`, true if it was built with changes that weren't in that commit. A build made without git has neither `commit` nor `uncommitted`.
- `GET /verbs` lists the verbs the daemon's own build has, or with `?pipeline=<name>`, those a running pipeline can use, its plugins' included: each inflection's parameters, the message types it takes and emits, its role, and where its class is written (`source.path` in its repository, `line`, `handler` and `url`).
- 401 when the credential or signature doesn't verify, with `details`, one line for each failure: `NoProofOfPossession`, `BadSignature`, `StaleSignature`, `Replayed`, `WrongAudience`, `Expired`, `Revoked`, `UnknownAuthority` and so on, each with a sentence for people.
- 403 when it verifies but doesn't hold what the route needs: "That needs meep.daemon.inject, and your credential holds meep.daemon.observe."

### What a client sees of marked messages

A message marked [`delicate` or above](verbs.md#how-sensitive-a-message-is-sensitivity) comes without its content unless the client asks for it with `reveal=<level>`, which needs `meep.sensitivity.reveal` for that level unless it's the daemon's own user. Without the permission it's a 403, and `reveal=grave` is a 400, since nothing shows those.

| Request | Without `reveal`, or below the message's level |
|---|---|
| `GET /pipelines/{name}/modules/{module}/tap` | The message has its `type`, `id`, `created` and so on, with `"sensitivity": "compromising"` and `"hidden": true`, and no `content`. An error may have `safeText`, which says what went wrong without quoting anything. |
| `GET /pipelines/{name}/state?entries=true` | The container has its counts, `sensitivity` and `"hidden": true`, and no `entries`. |
| `GET /machines` | The machine has `sensitivity`, `"hidden": true`, its model, its state and when it last moved, and no name. Hidden ones are last in the list, by when they moved. |

- **`sensitivity` is there whenever a message has a level,** shown or not. Without it, the message is `unmarked`.
- **`where` isn't tried on a hidden message.** The first time that holds one back, the tap sends a `withheld` event with its `sensitivity` and a `reason`, and each message after it has the `withheld` count so far beside `dropped`.
- **A tap ends** when the credential that opened it no longer holds what it asked for.
- `DaemonClient` takes the level as `reveal`, or `TapRequest.Reveal`. Its `TapAsync` gives a `TappedMessage` for each message and a `TapNotice` for each thing the daemon says about the tap.

## A WebSocket

`GET /ws` with an `Upgrade: websocket` is signed as any other request, with no body. Every request over the socket is then the signer's, without signing each frame: the daemon proved who opened the connection, and TLS, or the local socket, keeps anyone else out of it. When the signer's credential stops counting (it's revoked, it expires, or a grant or definition no longer gives it what it was given) the daemon closes the socket, saying "Its credential was revoked, expired, or no longer holds what it was given."

A client signs the upgrade itself. .NET's `ClientWebSocket` does it when connected through an `HttpMessageInvoker` whose handler signs requests, as `DaemonClient.OpenSocketAsync` does.

A client that can't sign an upgrade, such as a browser's page, opens `/ws` without a credential and answers a challenge instead (Q326). Unless it's the daemon's own user on the local socket, the daemon's first message is `MEEP-CHALLENGE 1 <nonce>`, and the client's first must be the answer, exactly as for [a Listen's challenge](#the-connection-challenge): `<address>` is the `/ws` address it connected to, such as `wss://studio.example.net:7380/ws`, and from another machine the binding is the daemon's certificate. Within 30 seconds; a bad answer, or none, closes the socket with a policy-violation close and the reason. After that the socket is the answerer's, as if it had signed its upgrade. `DaemonConnection.AnswerChallenge` makes `DaemonClient` do this.

## A daemon that starts with the machine

A daemon installed for you starts when you log in. To have one start with the machine, before anyone logs in, root installs it as a system service that runs as a user of its own, such as `meep`, keeping its Meep folder in that user's home:

```bash
sudo meep daemon install --system --user meep --socket-group meep
```

On macOS that's a launchd daemon, `/Library/LaunchDaemons/io.github.cwenham.meep.plist`, logging to `daemon/daemon.log` in its Meep folder, each line with its time, and why it stopped when it does; on Linux, a systemd system service, `/etc/systemd/system/meep.service`, logging to `journalctl -u meep.service`. `sudo meep daemon uninstall --system` removes it. Install meep where its user can reach it, such as `/usr/local/lib/meep`, since a program in your own home may be closed to it; the installer warns if it seems to be. Its pipelines run as that user, so they read and write only what it may.

On Linux, if the daemon's vault (`meep secrets init --passphrase`) needs a passphrase, `meep daemon install` asks for it, checks that it opens the vault, and seals it with `systemd-creds encrypt` into `daemon/vault-passphrase.cred` in the daemon's Meep folder, so it's never in the unit file or the daemon's environment (Q677). A system service loads it with `LoadCredentialEncrypted=`: systemd decrypts it, with the TPM or the machine's key, only while the daemon runs. A user's own service manager can't load an encrypted credential, so a user service's file is sealed with `systemd-creds --user`, which only that user on that machine can open, and the unit names it in `MEEP_VAULT_PASSPHRASE_CREDENTIAL` for the daemon to open itself; that needs systemd 256 or later. Without `systemd-creds`, the daemon can read the passphrase from a file named by `MEEP_VAULT_PASSPHRASE_FILE`, which must be its user's alone, or from `MEEP_VAULT_PASSPHRASE`.

Only the daemon's own user, now `meep`, can open its socket unless it's shared. There are two ways for others to connect, both with credentials:

- **Share the socket with a group** (`socket-group = "meep"` in the settings file, or `--socket-group meep`). The socket becomes readable and writable by the group (660), and the folders from its Meep folder down to it passable by the group but not listable (710). The daemon's user must be in the group, and the group must be able to pass through its home folder. Members connect with `MEEP_DAEMON` set to the socket's path, such as `/Users/meep/.meep/daemon/meep.sock`, and `MEEP_CREDENTIAL` and `MEEP_IDENTITY`. This keeps the daemon off the network.
- **Listen over TLS** on localhost or further, as for [another machine](#another-machine). Choose this where clients can't share a group with the daemon's user, or need to reach it from elsewhere too.

Credentials come from the daemon's user's authority, issued as that user, into its own `clients/` folder, then copied to the client's user:

```bash
sudo -u meep -H meep daemon client alice --permission meep.daemon.observe --permission meep.daemon.inject
sudo cp -R /Users/meep/.meep/clients/alice ~alice/.meep/clients/meep
sudo chown -R alice ~alice/.meep/clients/meep
```

### Time to stop, and installing again

When the service is restarted or removed, or the machine shuts down, the daemon lets its pipelines finish the messages already in them, for up to 30 seconds, and then saves their state. The service file gives it 60 seconds in all before it's killed: `ExitTimeOut` for launchd, `TimeoutStopSec` for systemd. That leaves time to hand standby pipelines to another daemon first. With nothing left in its pipelines, it stops at once.

A daemon installed before January 2027 has neither in its file, so on macOS launchd kills it after 5 seconds, and what its pipelines were still working on may be lost. Its log then says `meep daemon is stopping`, but never `meep daemon has stopped`. To have the file written again, install the daemon again with the newer meep, giving the same options and pipeline files as before, since the file holds them. For the system service above, that's:

```bash
sudo meep daemon install --system --user meep --socket-group meep
```

For a daemon of your own:

```bash
meep daemon install
```

That stops the daemon that's running, waits for it, and starts the new one. The one that's running still has its old limit that once. To see the options it was installed with first, on macOS, run `plutil -p` on its file, which is in `/Library/LaunchDaemons` for a system service and `~/Library/LaunchAgents` for your own. On Linux, run `systemctl cat meep`, or `systemctl --user cat meep`. Restarting a service, as with `launchctl kickstart -k`, doesn't read its file again.

## Another machine

The daemon's settings file:

```
defaults
    listen = "https://0.0.0.0:7380"
    certificate = "server.pem"
    key = "server.key"
    client-certificate = "required"
    meep-names = "studio.example.net"
```

- `listen` takes https:// only, at an address to bind to. Put names the machine is reached by, such as a public one, in `meep-names`, so signatures for them verify.
- With `client-certificate = "required"`, the TLS handshake refuses a client without a certificate that chains to a root in the trust store's `roots/` (`meep trust add-root`), in date and allowed for client authentication. It's a door, not a key: the client still needs a credential for each request. `optional` checks one that's shown.
- `meep` reaches such a daemon with `MEEP_DAEMON=https://studio.example.net:7380`, `MEEP_CREDENTIAL` and `MEEP_IDENTITY` (the credential and its private key), `MEEP_CLIENT_CERTIFICATE` and `MEEP_CLIENT_KEY`, and `MEEP_DAEMON_CA`, a certificate to trust the daemon's by (its authority's, or its own).
- The certificate file may have the rest of its chain after the daemon's own certificate, as a public authority's full chain does. The daemon sends them all, so a client that trusts only the root can check it.
- `meep daemon listener --json`, on the daemon's machine, says what a client needs: `listen`; the `addresses` it may be reached by; `names`, its `meep-names`; `clientCertificate`, `none`, `optional` or `required`; and the `certificate` it serves as PEM, with its `chain`, SHA-256 `fingerprint` and when it `expires`. So a client set up over SSH can check the certificate it's shown, rather than trust the first one it meets. `from` is `daemon` if the running daemon said it, or `settings` if it's what the settings file says now. The daemon's own answer is `GET /listener`, which needs `meep.daemon.observe`.
- A client should try all of a name's addresses at once, or IPv4 first: a `.local` name often has an IPv6 link-local address first that doesn't answer, and a signed request held up for a minute arrives stale.

## The connection challenge

A pipeline's `Listen` with `challenge=required` or `optional` (TCP and WebSocket) asks each connection to prove who opened it, once, rather than signing every message.

```
server: MEEP-CHALLENGE 1 <nonce>
client: MEEP-PROOF 1 <address> <credential base64> <signature base64>
```

- On a WebSocket each is a text message; on TCP, a line ending in a line feed, before anything else.
- `<address>` is what the client connected to, as it wrote it: `ws://host:port/path/`, `wss://…` or `tcp://host:port`, with no spaces. Its host must be one of the server's names or addresses, or one of its `meep-names`, or in `audience=` on its `Verify`.
- The signature is an SSHSIG in the `meep-connection` namespace, binary, base64, of the UTF-8 text:

  ```
  meep-connection 1
  nonce: <nonce>
  address: <address>
  binding: <under TLS, the SHA-256 of the server's certificate, in lower-case hex; otherwise none>
  ```

  each line ending in a line feed. The binding is SHA-256 over the whole certificate as DER, whatever algorithm signed it: like RFC 5929's `tls-server-end-point`, but not the same, since that picks its hash from the certificate's signature algorithm, so don't use a library's `tls-server-end-point` for it. Under TLS the binding is the certificate the client received; if something in the middle presented its own, the signature won't match the server's and `Verify` fails it. (RFC 9266's TLS exporter would be better, and .NET has no way to read it; see `permissions-phase-7.md`.)
- A nonce can be answered once, within a minute. A Listen with `challenge=required` closes a connection whose first message isn't an answer; `Verify` decides whether a good-looking answer is good.
- Messages from the connection descend from its `ConnectionProof`, which `Verify` without `from=` checks: the credential against the trust store, then the signature, once for the connection. The result has `Proof` `Connection`, and over ws:// or tcp:// a note that someone in the middle could have taken the connection over after the challenge.
- A Meep pipeline answers with `Send "wss://…" credential="me-cert.pub" identity="~/.ssh/me"`.

## Mutual TLS for a Listen

`Listen "https://…" client-certificate=required` (or `wss://`) asks clients for a certificate in the handshake and takes any; each request or WebSocket message descends from it, marked proven by TLS, and `Verify` without `from=` checks it against `roots/`, with `Proof` `Tls`. A certificate says who someone is, not what they may do: X.509 certificates carry no Meep permissions, so a gate needs a credential as well, or a `Verify.Permission` that a pipeline's own logic grants on the strength of the certificate.

## A group of daemons (Raft)

Daemons can form a Raft group, which agrees on one log of entries and one leader. The log holds notes, there to try it with, and state machines. The leader also runs the group's standby pipelines, whose state the other voters follow, so another daemon takes over a pipeline when one fails (verbs.md, "Standby"). Merged pipelines run on every member at once, and their counters and latest values merge (verbs.md, "Merging").

```
meep raft init [--address <meep://host:port>] [--heartbeat <200ms>] [--election <2s>]
meep raft add <host> [--witness]
meep raft remove <member>
meep raft lead <member>
meep raft status [--json]
meep raft members
meep raft note <text>
meep raft notes [--json]
meep raft leave [--force]
```

- `init` makes a group of one: this daemon. Other members reach it at `--address`, which defaults to this machine's name with `.local` and the port of `listen`. So the daemon needs `listen` in its settings, and a peer identity (`meep trust peer`).
- `add` sets the other daemon up as a learner, copies the log to it, and makes it a voter once it has caught up, or a witness with `--witness`. Run it on any member. Each daemon must trust the other's authority, as `meep peer add` sets up.
- A witness votes and keeps the log, but leads only long enough to hand over to a voter. A small machine, such as a Pi Zero, makes a good one.
- `lead` hands leadership to another voter in about 50 ms, where an election after a leader fails takes 2 to 4 seconds. Run it on the leader before taking its machine down. Its standby pipelines stop first, and move with leadership once the new leader has their last changes, which can take up to 5 seconds more.
- `status` shows the term, the leader, how far the log has come, and each member's role, progress, clock offset and round trip, and how many moves of state machines this daemon has asked the leader to make, or made for others, the standby pipelines: where each runs, and how far behind its followers are; and the merged pipelines: whom each merges with, and when each was last heard from. A member that's gone quiet for longer than usual is marked "suspect".
- `note` writes a note to the log; `notes` reads them back, after checking with the leader that nothing newer has been committed.
- `leave` asks the group to remove this daemon. `--force` forgets the group without asking, for a daemon whose group is gone or whose log is damaged.
- The daemon's setting `raft-join = "refuse"` stops it from joining when another daemon's `meep raft add` invites it. It's `accept` unless set.
- A group of three keeps working with one member down; five, with two down. Two voters and a witness is the cheapest three.
- Each note waits for a majority to save it, so it's as fast as the slowest member of the fastest majority. More members give more to lose before the group stops, not more speed: on Raspberry Pis, three members wrote about 970 notes a second and nine about 480 (`Chat/raft.md`, "Group sizes"). Put the leader on the fastest machine, on a wire if it can be.
- Over the daemon's API, `GET /raft` and `GET /raft/notes` need `meep.daemon.observe`. `POST /raft/init`, `POST /raft/members`, `DELETE /raft/members/{id}`, `POST /raft/leader`, `POST /raft/notes` and `POST /raft/leave` need `meep.daemon.control`.
- Raft's files are in `~/.meep/raft`. Every change is synced to the disk before it's acknowledged, SD card or not. `meep state clear` doesn't touch them.
- `GET /marks/effects` needs `meep.daemon.observe`. It has the daemon read the marks on databases and files again (`meep mark`, [verbs.md](verbs.md#marking-databases-and-files-meep-mark)), and lists each running pipeline that has `problems` because of them, as `file(line,column): error: …`: lines that would be refused if it were loaded now, and warnings. The pipelines run on, with each message checked as it comes.
- A group keeps its state machines in its log (verbs.md, "State machines"). `meep machines` lists them on any member, and `meep machines forget` forgets them on all. Over the API, `GET /machines` needs `meep.state.read:machines` (and `reveal=` for [those that marked messages moved](#what-a-client-sees-of-marked-messages)), and `DELETE /machines/{model}` and `DELETE /machines/{model}/{name}` need `meep.state.write:machines`.
