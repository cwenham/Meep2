# Troubleshooting

Problems people are likely to meet, what causes them, and how to fix them. Started 24 November 2026, with credentials and verification. For what each verb does, see [verbs.md](verbs.md).

## Loading pipelines

### A pipeline won't load: "Tick can reach Extract, but Extract doesn't take it"

Messages of more than one type reach the module, and it only takes some of them, as when an `Interval`'s `Tick` and a file's JSON both feed an `Extract`. Put a `Where` that tests the type above it, and the loader counts only that type as reaching what's under it:

```
Where msg is JsonMessage
    Extract "$.name"
```

`@bypass` on the module also makes the error go away, by letting the types it doesn't take go past it, but it turns the check off for that module, so it hides real mistakes too. Prefer the `Where`. [What gets past a `Where msg is …`](expressions.md#what-gets-past-a-where-msg-is-) says which conditions narrow the types and which can't.

### A warning: "@bypass does nothing here"

The module takes every type that can reach it, usually because a `Where msg is …` above it keeps the others away. Take `@bypass` off, so that if a type the module doesn't take can reach it later, the loader says so.

### A warning: "Where never lets anything through"

The `Where`'s type tests rule out every type that can reach it, as `Where msg is Number` does under an `Interval`, which only emits `Tick`. Check the type's name, and that the `Where` is under the module you meant.

## Credentials and verification

`Verify` never stops a pipeline when a check fails. It emits a `VerifiedMessage` whose `Failures` give a code and a reason for each thing wrong, and whose `Notes` say what else it found, such as a grant left out. Tap the `Verify` to see them.

### A credential fails with `UnknownCriticalOption`

Meep refuses any credential with a critical option, because a critical option is a restriction, and Meep can't honour one it doesn't act on. That includes OpenSSH's own:

- `source-address`, which limits a certificate to some addresses, such as the home network;
- `force-command`, which limits it to one command;
- `verify-required`, which needs a security key's PIN as well as a touch.

`ssh-keygen -s` adds these when it's given `-O source-address=…`, `-O force-command=…` or `-O verify-required`. Issue the credential again without them. A permission or a grant is the way to limit what a Meep credential can do.

Meep may honour `source-address` one day; ask if you need it.

### The trust store won't load: "can be changed by other users"

Meep, like OpenSSH, won't trust a store that anyone else could change. `~/.meep`, `~/.meep/trust` and everything in it must be writable by you alone.

- Run `meep trust init`. It narrows `~/.meep` and `~/.meep/trust` to 700 if others can reach into them, and says so.
- Or fix the file named in the message with `chmod go-w`.

On Debian, Raspberry Pi OS and their relatives, each user has a group of their own and a umask of 002, so new folders are 775. Meep accepts that, as Debian's OpenSSH does, when the group is yours and has no other members. If you share your group with anyone, it doesn't.

### A signed request fails with `BadSignature` behind a proxy

A proxy that ends TLS passes the request on as `http://…`, but the client signed `https://…`, so `@target-uri` doesn't match. Have the client sign `"@path" "@query"` in place of `"@target-uri"`. Meep accepts either, with `@method` and `@authority`.

### A signed request fails with `WrongAudience`

The request was addressed to a name Meep doesn't know as its own. By default that's this machine's host name and addresses, and `localhost`. A public DNS name, or the name a proxy answers to, needs adding: for every pipeline on the host, to `meep-names` in the daemon's settings, as in `meep-names = "notes.example.com"`; or for one `Verify`, with `audience=`, as in `Verify from=msg.Headers["Meep-Credential"] audience="notes.example.com"`. `audience=` takes the place of this machine's own names, but `meep-names` always count. A connection's answer to a challenge fails the same way, for the address the client says it connected to.

### A signed request fails with `StaleSignature`

It was signed more than `window` (60 s by default) before or after Meep checked it. The clocks of the client and this machine probably differ: check both keep time with NTP. `window=` can be up to an hour, though a longer window gives a replay longer to work.

### A signed request fails with `Replayed`

Its nonce has been seen within the window. A client must make a new nonce for every request, including a retry. Meep remembers nonces in memory only, so a restart forgets them.

### A signed request fails with `BodyMismatch`

The body isn't the one its `Content-Digest` describes, or the request was received with `stream=true`, which hands the body on before it can be checked. Listen without `stream=true` to verify requests.

### A certificate fails with `RevocationUnknown`

A CRL in `~/.meep/trust/revocation-lists` is past its next update, so Meep can't tell whether the certificate has been revoked since. Fetch the issuer's current CRL and add it with `meep trust revoke`.

### A permission is missing from a credential that should have it

Look at the result's `Notes`. A grant that applies to the credential is left out, with a note saying why, if its signer isn't trusted to sign grants (`meep-grant` in `authorities`), its signature is bad, it's out of date or revoked, or the credential that authorised it has been revoked ("falls with the credential that authorised it"). A grant falls with its authoriser's credential even when it wasn't revoked itself; `Authorise` it again with a credential that's still good.

## Gates and refusals

A module with `@permission`, or a verb that requires a permission, refuses a message that doesn't hold it. The message becomes a `PermissionDenied` error from that module, which says which permissions it lacked (`Needed`) and why, one reason for each (`Reasons`). Its parent is the message refused. Tap the module, or give it an `@errors` branch, to see them; one nothing handles is logged as an unhandled error. The module's `denied` count says how many it has refused; they're in its `received` count too.

### A message is refused with `PermissionDenied`

Read the reason for each permission it lacked:

- **"Nothing on one of the lines of this message's family is a verified credential."** The message, or one of the messages it was made from, didn't come through a `Verify` of a credential. Put a `Verify` above the gate. If the message was made by joining others, as `Zip` and `Batch` do, every one of them needs it: one from an anonymous request is enough to refuse the lot.
- **"alice's credential doesn't hold ReadNotes."** The credential passed, but it doesn't carry the permission, and no grant gives it. If `meep lsp` also warns that ReadNotes isn't defined, check its spelling in `@permission` against the credential's. Issue it again with the permission (`meep trust issue … --permission ReadNotes`), or record a grant. Check the verification's `Notes` for a grant left out.
- **"…doesn't hold WriteNotes:~/**."** The credential holds the permission, but for a narrower scope than the gate needs. A credential's scope must be at least as wide as the gate's.
- **"…doesn't hold WriteNotes for ~/secrets/key."** A module checked in code that the message may touch this file, and the credential's scope doesn't reach it.
- **"…holds ReadNotes, conferred by ca, but only granter may confer it."** The permission's definition, or this pipeline's own `#permission` line, allows only some authorities, and another one issued the credential or signed the grant.
- **"ReadNotes requires Other: …"** The definition says holding the permission needs another, and the credential lacks that one.
- **"alice's credential didn't verify: …"** There was a `Verify`, but the credential failed it; the rest of the reason is `Verify`'s. See [Credentials and verification](#credentials-and-verification).
- **"The verification of alice's credential has expired."** The credential, or a grant it relied on, ran out after it was verified. Messages made from it usually expire with it; this one was kept alive by `@expires` or `@accept-expired`.
- **"alice's credential, serial 7, is revoked."** (or its key, or its authority's key) It was revoked after it was verified. A gate looks again whenever the trust store has changed.
- **"ReadNotes isn't well defined here: …"** The pipeline's own `#permission` line for it is wider than the definition (another authority, a wider scope, or a requirement left out), or the definition refers to something that isn't there. A pipeline can only narrow a definition.
- **"alice's credential was verified with none, as a bearer credential, and this needs a signed request, a connection's proof or TLS."** The gate has `@proof=signed` (or another `@proof`), and the credential was only presented: `Verify bearer=true` took it without proof that whoever sent it holds its key. Sign the request with the credential's key, or take `@proof` off if a bearer credential is enough here.
- **"There's no trust store to check against…"** The pipeline wasn't given one, or `~/.meep/trust` can't be read. See [The trust store won't load](#the-trust-store-wont-load-can-be-changed-by-other-users).

### A pipeline won't start: "… can't start: it needs …"

A source with `@permission`, or a source verb that requires a permission, needs the pipeline's own credential to hold the permission before it starts. A pipeline's own credential holds only Meep's permissions (`meep.…`), so a source gated on any other name can't start at all: move the `@permission` to the module below the source, so each message is checked there. A source gated on one of Meep's starts if the pipeline holds it; see [Meep's own permissions](#meeps-own-permissions) for why it might not.

### A request is refused with 401 before it reaches the pipeline

Its `Listen` has `signature=required`, and the request had no `Signature-Input`, `Signature` or `Meep-Credential` header; the reply names the ones missing. Sign the request with the credential's key, as [Verify](verbs.md#verify) describes; `ssh-keygen -Y sign -n meep-request` makes the signature by hand. A request with all three still has to pass `Verify`.

### A pipeline won't load: "@proof … isn't a gate"

`@proof` says how a gate's credentials must have been proven, so it only means something on a module that needs a permission. Give the module `@permission` too, or take `@proof` off.

## Authorising and revoking

`Authorise` and `Revoke` change this machine's trust store, so they need permissions of their own: `AuthorisePermission` to grant a permission, `AuthoriseCertificate` to trust an X.509 CA, `AuthoriseAuthority` to trust an SSH CA's key, and `RevokePermission` to revoke. No authority can be called `pipeline`, which is kept for pipelines' own credentials. A refusal for lack of one is a `PermissionDenied`, as at any gate; see [Gates and refusals](#gates-and-refusals). Other problems are errors from the module, saying why.

### A pipeline won't load: "Certificate can reach Authorise, but Authorise doesn't take it"

`Parse` without `kind=` may emit a credential, a certificate, a permission, a grant or an authority's key, and the module under it takes only some of them: `Authorise permission=…` takes credentials, `Revoke` takes credentials, grants and certificates. Say what you're parsing: `Parse kind=credential`, `Parse kind=certificate`, `Parse kind=grant` or `Parse kind=authority`. Text that turns out to be something else then becomes an error rather than a message nothing takes.

### `Parse` says "This is an SSH public key, not a certificate"

`Parse kind=credential` was given a public key, as a `.pub` file has it. Without `kind=`, `Parse` reads one as an `AuthorityKey`, for `Authorise.Authority` to trust as an SSH CA; that's only right if you meant to trust it to issue credentials. A credential is a key signed by an authority, as `meep trust issue` or `ssh-keygen -s` makes one: the `.credential` or `-cert.pub` file, not the `.pub` beside it. `Parse` names what it found when it can: a public key, JSON (say which part to read with `from=`), or the first word of the text.

### `Authorise` or `Revoke` refuses a credential "verified with none, as a bearer credential"

`Authorise` and `Revoke` change what this machine trusts, so the credential allowing it must have been proven by a signed request, a connection or TLS, as if `@proof=signed` were written on them. A credential read from a file and verified with `bearer=true` was only presented. Send a signed request instead, or, if a bearer credential is enough here, as for a pipeline only you can run, write `@proof=any` on the module.

### `Authorise` says "It took the credential to grant to from the request's X-Subject header, which the request's signature doesn't cover"

The pipeline read what to grant, or to whom, or what to revoke, from a header the client didn't list in its `Signature-Input`. Anyone between the client and Meep could have changed that header without breaking the signature, so `Authorise` and `Revoke` refuse it. Read it from the body instead (`from=fam.Listen.Text`), which `content-digest` covers, or have the client sign that header too.

### `Authorise` refuses with "Only a credential holding AuthoriseAny may grant AuthorisePermission"

`AuthorisePermission`, `AuthoriseAny`, `AuthoriseCertificate`, `AuthoriseAuthority` and `RevokePermission` change what this machine trusts, so only a credential holding `AuthoriseAny` may grant them. Otherwise anyone who could authorise could make more authorisers. Have a credential holding `AuthoriseAny` grant it, or issue the credential with it (`meep trust issue … --permission AuthorisePermission`).

### `Authorise` refuses with "passes on only what the authorising credential holds"

The credential that verified the request can grant only permissions it holds itself, with a scope no wider than its own. Grant something it holds, or a narrower scope of it, or give the authorising credential `AuthoriseAny`, which lets it grant anything.

### `Authorise` says "grants only to credentials this machine trusts"

The credential being granted to didn't pass the checks `Verify` makes, apart from proof of possession: it was issued by an authority this machine doesn't trust, its signature is bad, it's out of date or revoked, or it's a host's certificate. The rest of the message says which. A grant to a credential nothing here would accept would never count, so nothing is recorded. Trust its issuer with `meep trust add-authority`, or issue a new credential.

### `Authorise` says there's no authority key, or "didn't record the grant, since it wouldn't count here"

Grants are signed with this machine's authority key, `~/.meep/trust/authority.key`, which `meep trust init` makes. Run it if there's none. A key that's there but encrypted with a passphrase, or that isn't Ed25519, can't be used unattended; make a new one with `meep trust init` in a fresh store, or ask about signing through ssh-agent.

If the key is there but `authorities` doesn't trust it to sign grants (`meep-grant`), a grant signed with it would be left out whenever it's checked, so `Authorise` doesn't record it. `meep trust init` adds it for both credentials and grants; put it back with `meep trust add-authority <name> ~/.meep/trust/authority.key.pub --grants`.

### `Authorise` says "There's an authority called … already, with another key"

`Authorise.Authority` names the key it trusts in `authorities`, and definitions refer to authorities by that name (`authority=`), so a name can't be given to a second key. Give it another with `name=`. Without `name=`, the key's comment is used if it's one word, or `authority-` and the start of its fingerprint. The same key trusted already is passed on, whatever `name=` says.

### A grant or revocation isn't seen by the daemon

The pipeline that ran `Authorise` or `Revoke` sees the change at once. A daemon or `meep run` elsewhere on this machine sees it when its watcher notices the store's files change, usually within a second; it logs `[trust] reloaded`. If it says the store "can't be read, so it stays as it was", fix what it names.

### `Revoke` says a credential "has no serial"

A credential issued without a serial (serial 0) can't be told apart from others by its authority, so it can only be revoked by its key, which revokes every credential for that key: `Revoke whole-key=true`.

### "The trust store … has been being changed by something else for 10 seconds"

Every change to the trust store, from the daemon, `meep run` or `meep trust`, holds a lock on `~/.meep/trust/.lock` while it writes, and the others wait for it. One waited ten seconds and gave up, so something held the lock that long: look for a stuck `meep` process. The lock goes when the process holding it ends, so a crash can't leave the store locked.

### `grants` and `revoked` keep growing

Neither file is tidied as it's used, so expired grants and old revocations stay, and each is read again on every reload. `meep trust tidy` takes out what's no longer needed and lists each line it took out, with the reason:

- A grant goes once it has expired, been revoked, or its credential has been revoked.
- A revocation goes once what it revokes has expired, as the comment above it says ("needed until …"). For a grant, it can also go once the grant recorded in `grants` has expired. Until then it stays, since a copy of a grant can still be presented.
- A key's revocation stays for ever, as does any revocation written without an end date, such as one written before tidying was added.
- A credential's revocation also stays while a grant in `grants` names that credential as its authoriser, so the grant stays fallen.

`meep trust tidy` holds the store's lock while it works, and a running daemon sees the change as it sees any other.

## Meep's own permissions

Reading and writing files, listening and sending on the network are gated by Meep's own permissions (`meep.files.read`, `meep.files.write`, `meep.network.listen`, `meep.network.send`). A pipeline's own credential holds them unless it came from somewhere nobody vouches for, or starts with less with `#holds`. A refusal is a `PermissionDenied` from the module, as at any gate; a source, such as `Read` or `Listen`, emits one and stops, and the pipeline's log says "… stopped". See [Meep's own permissions](verbs.md#meeps-own-permissions) for which verb needs which.

### "This pipeline has no credential of its own, as …, so it doesn't hold meep.files.write"

Nobody vouches for the pipeline, so it can compute but not touch the machine. The reason says why:

- **"its file is on this machine, but it can be changed by others"**, or "the folder … can be changed by others", or "… belongs to someone else": someone other than you could have written the pipeline, so it doesn't run with your rights. The file must be yours, and it and every folder above it, up to the root, must be yours or root's, with nobody else able to change them. `chmod go-w` what the message names, or move the pipeline somewhere of your own. On Debian and its relatives, a file or folder your private group can write to is fine, as for the trust store, and so is a sticky folder such as `/tmp`, where only a file's owner can replace it.
- **"it includes …, and …"**: the same, for a file the pipeline `#include`s from this machine.
- **"whatever built it didn't say who vouches for it"**: a pipeline built in code, as a test or an embedding host builds one, holds nothing unless its `PipelineOptions.Credential` says, as `PipelineCredential.Owner(…)`.

### "This pipeline's own credential, the owner's (…), doesn't hold meep.files.write for /some/path"

The pipeline starts with less: its `#holds` line doesn't list the permission, or lists it with a scope that doesn't reach this path. Add it to `#holds`, or widen the scope; in a pipeline that's running, the change reaches messages already made too, and taking a permission away does the same. A scope is matched against the path's real form, with links followed, so a link inside an allowed folder that leads outside it is refused; so is a link whose target doesn't exist yet, since writing through it would create the target outside. The scope's own fixed start is read the same way, so `/tmp/**` on a Mac is `/private/tmp/**`, and a scope written in another case than the disk has matches on a Mac's disk, which ignores case. A folder that doesn't exist yet is matched as written, case and all.

### "… holds meep.files.write, but Fetch #2 brings in text from outside, so what's made from its messages can't choose … unless its @trust lists it"

What `Listen`, `Fetch` from the web, `Send`'s replies, and a `Run` whose script may fetch make is text from outside, so it can't choose what Meep touches with the pipeline's permissions: a file named through a `{msg…}` hole, an address worked out from the message, or anything a script reads or fetches. It can still trigger what the pipeline names in full, such as `Save "~/requests.log"`, so first see whether the target needs to come from the message at all. If it does, list on the text's line what it may choose, as narrowly as you can, as in `Listen "http://127.0.0.1:8080/inbox/" @trust="meep.files.write:~/inbox/**"`. `@trust=all` trusts it with everything. Or verify a credential below the module, as the next entry says.

The same refusal with "doesn't hold ReadNotes" in place of "can't choose" comes from a gate: a gate asks who vouches for the message, and text from outside doesn't vouch for itself. Verify a credential below the module, or list the permission in `@trust`.

### "… holds meep.files.write, but Listen #1 has @trust=none, so what's made from its messages can't choose …"

The message descends from a module with `@trust`, which keeps what's made from its messages from choosing targets with, or passing gates on, what was verified before them, the pipeline's own credential included. That's the point of `@trust`: text from outside can't steer your permissions. If the module below should act on it anyway, either list what it may choose, as in `@trust="meep.files.write:~/inbox/**"`, or verify a credential below the module, as with `Verify from=msg.Headers["Meep-Credential"]`, whose own permissions aren't narrowed. When the reason names a credential rather than the pipeline's, such as "alice's credential holds ReadNotes, but …", the credential was verified above the `@trust`, before the text came in, so it doesn't vouch for it; verify it again below.

### The log says "Its text is hidden, as it may quote the message"

The error is about a message that's `delicate` or above, because of `@sensitivity`, `Mark` or the verb that made it, so its text is kept out of the log and traces ([How sensitive a message is](verbs.md#how-sensitive-a-message-is-sensitivity)). To see it, run the pipeline with `meep run --reveal=compromising`, or whichever level the line names, or handle the error in the pipeline with an `@errors` branch, which gets all of it. In a pipeline the daemon hosts, `reveal = compromising` under `defaults` puts it in the daemon's log. Nothing shows the text of an error about a `grave` message.

### "fam.Chat is compromising and this message is benign, so what's made from it here would be marked too low"

A line above has `@lower`, so this message is less sensitive than the one it was made from, and an expression, template or script here reads that one. Read what you need above the `@lower`, and put it in what that line makes. Or, if a member is fit to use here, name it on this line, as in `@expose="fam.Chat.project"` ([Lowering a level](verbs.md#lowering-a-level)). Nothing exposes a `grave` message.

### "What reaches Send is compromising, from Fetch on line 3, and Send isn't cleared for it"

Something above marked these messages, and this line would let them out of the pipeline ([Leaving the pipeline](verbs.md#leaving-the-pipeline-clear)). You have three ways to go on:

- If the place may have them, say so on the line: `@clear=compromising`.
- If the private part can be left out, make something without it above the line, such as with a `Render`, and put `@lower=benign` on that.
- If only the harmless ones should go, put `Where msg.Sensitivity < compromising` above it.

When it says that the place is marked, that mark is the limit, whatever `@clear` says. `meep mark list` shows the marks, and `meep mark database shop classified` raises one, if the place may have such messages. A mark under the pipeline's `defaults` can't raise one made with `meep mark`.

When it says that the connection isn't encrypted, only an encrypted address will do. When it says "nothing lets a grave message out", nothing will: use `classified` if you meant "very private". A `NotCleared` error while the pipeline runs means the same, for a message the loader couldn't be sure of.

### "Insert saves it to database shop, which has no mark, so what's read back from there won't be"

This is only a warning. The line stores `compromising` messages, and a database's rows don't carry a level, so a `Query` that reads them back would make `unmarked` ones. Run the `meep mark` command it gives, and everything any pipeline reads from that database is `compromising` ([Marking databases and files](verbs.md#marking-databases-and-files-meep-mark)). If that's not what you want, `@clear=compromising` on the line ends the warning.

### "Line 4 of ~/.meep/marks isn't a mark: …"

The list that `meep mark` keeps has been damaged or edited by hand. Nothing loads until it's put right, because Meep can't tell what that line was protecting. Pipelines that are running keep the marks they had. Correct the line, such as `database shop compromising`, or delete it and mark the place again.

### "Send #3 can't send a classified message to example.com: …"

The line has `@clear=classified`, but the pipeline doesn't hold `meep.sensitivity.send:classified`. The rest says why: check its `#holds`, and who vouches for it.

### "Expect's state can't be copied to the group's other daemons, as standby = on would"

What reaches this module is `compromising` or above, and it remembers some of it, which standby or merging would copy to the other daemons. If they may have it, write `@clear=compromising` on the line. If not, write `@state=local`, which keeps it on the daemon that runs the pipeline ([Leaving the pipeline](verbs.md#leaving-the-pipeline-clear)).

As a warning, it means that only some of the messages might be. "Expect's state is no longer copied" in the log means that one has come since. The pipeline carries on, but after a failover that module starts afresh.

### `meep tap` shows `"hidden": true` and no content, or nothing at all

The message is marked `delicate` or above. Add `--reveal=compromising`, or whichever level it says. With `--where`, hidden messages aren't shown at all, because the condition can't be tried on them. A client with a credential also needs `meep.sensitivity.reveal:compromising` ([Watching marked messages](verbs.md#watching-marked-messages)).

### The log says "Errors about compromising messages pass WriteLine #4 by"

An `@errors` line would have let out errors that quote sensitive messages, so they went on past it instead. Handle them with something that doesn't leave the pipeline, write only fixed text, as in `WriteLine "The upload failed" @errors`, or put `@clear=compromising` on the line if its output may have them.

### The log says "makes messages that stay compromising, though its line says @lower=benign"

The rest of the message says why. The pipeline may not hold `meep.sensitivity.lower` for that level: check its `#holds`, and who vouches for it. A `grave` message is never lowered, and nor is one that holds others, such as a `Batch`. The messages went on at their own level, so nothing was marked too low.

### A pipeline won't load: "@trust narrows what the messages a module makes are trusted with, but … only passes on the messages it receives"

`@trust` narrows what the messages a module makes are trusted with, and modules such as `Where`, `Tap`, `WriteLine` and `Save` make none: what they pass on keeps the module that made it. Move `@trust` to the module the text comes in by, such as the `Listen` or `Fetch` above.

### "… doesn't hold meep.network.send for localhost:8080"

A network scope is matched against the host as the address writes it, not what it resolves to, so `meep.network.send:127.0.0.1` doesn't cover `http://localhost/`, and the other way round. A scope without a port, such as `meep.network.send:*.example.com`, allows any port. Each redirect Fetch or Send follows to another host or port must be allowed too, so it can be refused even when the first address was fine; under text from outside, it's checked as the message's own choice would be, since what came back chose it. An upgrade from `http://` to `https://` on the same host counts as the same address. A Listen on port 0, which takes any free port, is matched as `host:0`.

### "The server redirected the connection to …, and a WebSocket doesn't follow a redirect"

A `Send` to a `ws://`, `wss://` or `meep://` address asked for a connection, and the server answered with another address. Following it would take the message somewhere nobody checked it may go, so nothing was sent. If you trust where it leads, put that address in the pipeline, and in its `meep.network.send` scope if it has one. "Another path there" often means the address needs a `/` at its end, or lacks one: `curl -i` with the same address, as `http://` or `https://`, shows the whole of where it leads. `meep` says much the same ("… redirected this to …, which isn't followed") if a remote daemon's address answers with a redirect: give it the daemon's own address.

### "… is in the trust store, …, which no pipeline may read or write" or "… is in Meep's own folder, …"

The file is in `~/.meep` (or `MEEP_HOME`), perhaps through a link or a `..`, and not in its `trees` folder. No pipeline may read or write there, whatever it holds and however its permissions are scoped, so that the trust store, plugins, and the daemon's settings and tokens change only through `meep trust`, `Authorise`, `Revoke` and Meep itself. A path written in the pipeline is refused when it loads (`… can't use this path: …`); one a message works out, when it's used. Keep the pipeline's files somewhere else. To trust a root or CA, use `meep trust add-root`; to record a grant, `Authorise`. A tree in `~/.meep/trees` is fine, and needs no permission.

### "… may send only to public addresses there" or "… may listen only on private addresses"

The pipeline, or the message, holds `meep.network.send:public` (or `:private`), not the host by name, and the host resolved only to addresses of the other kind when the connection was made. That's the point of the scope: a request can't steer a Fetch at the home network by naming something that resolves there. Allow the host by name (`meep.network.send:api.example.com`), or use the other keyword if it's meant to reach private addresses. `0.0.0.0` and `::`, every address at once, are in neither.

These requests never go through a proxy, even with `https_proxy` set, because only the proxy would know which address they went on to. So if the host can't be found or doesn't answer, though a browser reaches it through a proxy, allow it by name too.

### "This pipeline's own credential, …'s, no longer counts: its key, …, is revoked."

The pipeline is signed by a key that's been revoked in the trust store, so it holds nothing, from the moment the store reloads, for pipelines already running too. Have it signed again by a key you trust, or take the revocation out if it was a mistake.

### "… stopped, as the pipeline no longer holds …"

A source, such as a Listen, was running when the trust store changed, or the pipeline was changed while it ran, and the pipeline no longer holds what the source needed when it started: a narrower definition in `permissions.meep`, a revoked signer, or a narrower `#holds`. It emits a `PermissionDenied` and stops; it isn't started again on its own. Undo the change, or restart the pipeline once it holds what it needs.

### "#holds lists …, but the pipeline's own credential doesn't hold it"

A note on the pipeline's verification, not a refusal: `#holds` can only keep what the credential has. The pipeline's credential holds nothing if nobody vouches for it, and never a name people define, such as `ReadNotes`; `#holds` refuses those when the pipeline loads.

### "… requires WriteNotes" or "… but only home may confer it, and not pipelines"

`permissions.meep` narrows one of Meep's permissions, as in `#permission meep.files.write requires=WriteNotes` or `authority=home`. The pipeline's own credential holds Meep's permissions as conferred by the reserved authority `pipeline`, and holds no names people define. So with such a line, only a message whose line passes through a verified credential holding all of it, such as a request from someone allowed, can do what it gates. That's the point of the line. To let pipelines too, add `authority=pipeline` beside the other authorities; to drop a requirement for them, take the line out.

### "Meep has no permission called meep.file.read"

Names starting `meep.` are kept for Meep's own permissions, so a name there that isn't one is almost certainly misspelt. Meep has `meep.files.read`, `meep.files.write`, `meep.network.listen`, `meep.network.send`, `meep.scripts.run`, `meep.daemon.observe`, `meep.daemon.inject` and `meep.daemon.control`. `meep lsp` warns about one, `meep trust list` reports one in `permissions.meep`, and a gate needing one refuses everything.

### A message sent in with the daemon's inject is refused: "injector's credential doesn't hold meep.files.write"

A message a client injects holds what the client's credential does, and no more. Give the client's credential the permission (`meep trust issue … --permission meep.files.write`, or a grant), or inject as the daemon's own user, over its socket without a credential, whose messages hold what the pipeline does.

### A pipeline a client started can't read, write, listen or send

A pipeline a client starts holds no more of Meep's permissions than the client's credential does; the log says "[name] was started by …, so it holds no more than …". Give the credential what the pipeline needs, or have the daemon's own user start it, or put it in the daemon's settings.

### Every module that touches the machine refuses: "This machine's trust store can't be read"

There's a trust store, but Meep won't read it, usually because something in it can be changed by others; the log says which. It might narrow Meep's own permissions, so nothing holds them until it can be read. This is deliberate (Q312): a store someone else could change mustn't be able to fail open, so a broken store stops every Read, Save, Fetch, Send and Listen until it's fixed. See [The trust store won't load](#the-trust-store-wont-load-can-be-changed-by-other-users). Without a store at all, as before `meep trust init`, Meep's permissions work as Meep defines them.

## The daemon's clients

### `meep` says "Only the user running the daemon may use it without a credential"

Over the daemon's socket, only the user it runs as may come without a credential. Anyone else sets `MEEP_CREDENTIAL` and `MEEP_IDENTITY` to a credential that holds `meep.daemon.observe`, `.inject` or `.control`, issued by an authority the daemon's trust store trusts, and its private key. `meep daemon client <name> --permission …`, on the daemon's machine, makes both. Tokens (`MEEP_TOKEN`, `meep daemon token`) are gone: see [clients.md](clients.md).

### "The request's credential didn't verify" (401)

The lines under it say why, each with a code, as for `Verify`. The usual ones:
- `UnknownAuthority`: the daemon's trust store doesn't trust whoever issued it. On the daemon's machine, `meep trust add-authority`.
- `StaleSignature`: the request was signed more than a minute before it arrived. Check both clocks, and see [the next section](#a-remote-daemon-takes-a-minute-to-answer-then-says-stalesignature).
- `WrongAudience`: the client reached the daemon by a name it doesn't know as its own, such as a public DNS name or a proxy's. Add it to `meep-names` in the daemon's settings.
- `Revoked`: as it says. What the credential had open was closed when it was revoked.

### A remote daemon takes a minute to answer, then says `StaleSignature`

The name has an address that doesn't answer, usually an IPv6 link-local one that a `.local` name has first, and the client waited for it before trying the next. `meep`, Fetch and Send try all of a name's addresses a quarter of a second apart, IPv4 first, so it doesn't happen there; another client should do the same, or use the address.

### "That needs meep.daemon.control, and your credential holds meep.daemon.observe" (403)

The credential verified, but doesn't hold what the request needs. Issue one that does, or record a grant for it. A definition in `permissions.meep` can narrow these too, as in `authority=home`.

### "… may not edit …: the pipeline holds meep.files.write, which your credential doesn't"

An edit runs with the pipeline's own credential, so a client may edit only a pipeline that holds nothing of Meep's that its own credential doesn't. Edit it as the daemon's own user, or give the client's credential what the pipeline holds.

### "The TLS handshake with … failed" or "closed the connection before answering"

The daemon's `listen` has `client-certificate = "required"`, and the client showed no certificate, or one that doesn't chain to a root in the daemon's trust store (`meep trust add-root`), or that's out of date or not for clients. Or the client doesn't trust the daemon's certificate: set `MEEP_DAEMON_CA` to its authority's certificate, or to the daemon's own.

### A connection is closed: "its first message wasn't an answer to the challenge"

The Listen has `challenge=required`, and the client didn't answer, or answered with something it couldn't read. A Meep `Send` answers when it has `credential=` and `identity=`. A client of your own: see [the connection challenge](clients.md#the-connection-challenge). To take clients that don't answer too, use `challenge=optional`. The refusal is in the log ("… closed the WebSocket from …"), and the Listen's `denied` count, not in the pipeline.

### A connection's answer fails with `BadSignature`

The answer wasn't made for this challenge, this address and, under TLS, this server's certificate. An answer can't be reused on another connection, and if the client saw a different certificate from the one the Listen has, something in the middle presented it.


## Expect

### A pipeline won't load: "Expect takes every= for a key that goes quiet, or after= and within= for a follow-up, not both"

Expect has two forms. `every=` watches for a key that goes quiet; `after=` with `within=` watches for a message that should be followed by another. Give one or the other. "needs within= with after=" and "needs after= with within=" mean half of the follow-up form is missing. "takes keys= only with every=" means `keys=` was given to a follow-up, which has nothing to follow until its first message comes, and "takes keys= only with by" means it was given without `by`, when every message already has the one key, expected from the start. See [Expect](verbs.md#expect).

### A pipeline won't load: "There's no module called … for after"

A bare name in `after=` is a module's, found by its `as` name, or by its verb if it has none. Check the spelling, or give the module a name with `as`. Anything that isn't a bare name, such as `after=msg.Kind == "order"`, is a condition.

### `after=` names a module, but no `Missing` ever comes

A name picks out the messages that module emitted, and those descended from them. A filter such as `Where` passes on the message it was given, unchanged, so messages that went through `Where … as Orders` were still emitted by the module before it, and `after=Orders` never matches them. Use a condition instead: `after=msg.Body.Type == "order"`.

### "Expect is already watching 10,000 keys, its limit, so it isn't watching …"

Expect remembers the last message for each key it watches, so it has a limit. Raise it for this Expect with `limit=`, or for the whole pipeline with `key-limit` under `defaults`. If keys come and go, `forget=` drops a quiet key a while after its last message, and `until=` drops one when a message says it's done with.

### `meep run` ends without a `Missing`

Expect reports a key missing only when its time comes while the pipeline runs. When a pipeline's sources finish, as with a `Read` or an `Interval` with a `count`, it ends, and nothing is reported. Under the daemon, or with a source that keeps running, such as a `Listen`, the clocks keep going.

### A device that was down when the pipeline started is never reported

Expect learns keys from the messages it sees, and saves nothing, so after a restart it can't miss a key until it has seen it again. Name the keys that must always be watched with `keys="bed-1, bed-2"`, or watch for anything at all with no `by`: both start their clocks when the pipeline starts.

## Record and Replay

### `Record sign=true` says "Couldn't sign a recording at …"

Recordings are signed with this machine's authority key, `~/.meep/trust/authority.key`, which `meep trust init` makes. Run it if there's none. A pipeline run without a trust store can't sign.

### A replay says a recording "was signed by a key this machine doesn't trust to sign recordings"

The recording replays as untrusted input, so a challenge or TLS handshake it recorded isn't believed, and `Verify` checks its dates against today. To trust another daemon's recordings, copy its `~/.meep/trust/authority.key.pub` here and run `meep trust add-authority <name> <its authority.key.pub> --recordings`; for a key trusted already, that adds recordings to what it's trusted for. A store set up with `meep trust init` before 5 December 2026 doesn't trust its own key for recordings either: `meep trust add-authority <its name> ~/.meep/trust/authority.key.pub --recordings` puts that right.

### A replay says a segment "doesn't match its signature" or "isn't signed, though its header says the recording is"

The file was changed after it was signed, or a block was put in from another recording. Everything before that point is replayed; nothing after it is.

### A dry run says a module "would have been refused"

What the line says after the target is why: usually a permission the message doesn't hold for it, as the run that isn't dry would find. Messages a replay brings in are untrusted, so a path or address they choose, as `Save "tick-{msg.Count}.txt"` does, needs the module's `@trust` to list the replayed module, or a signed recording from a daemon trusted for recordings. A Save or Record "refused" without a permission named refused the path itself: it's outside `root=`, or the message tried to steer it.

### Loading says a template "reads fam by a value, so it could read any of a message's ancestors"

A template that reads `fam[msg.Kind]`, or loops over `fam`, could read any ancestor, so Record and meep:// keep every ancestor whole, as `family=full` does. Recordings are bigger for it. Name the ancestors in full, as `fam.Weather`, and only those are kept.

### `meep run --replay` says a recorded module "matches no module of …"

The pipeline being replayed into has no module that matches it: it was removed, or changed too much for the match to find it. Its messages are left out, and counted. A recording without the pipeline's text in its header can only be matched by name, so give the module a name (`as Orders`) in both.

### Nothing happens behind a gate in a replay

What a replay emits is untrusted, as a Listen's messages are, so a gate refuses it unless a `Verify` under the replayed module verifies a credential it carries. Record where the messages come in, before `Verify`, so it runs again in the replay: a verification recorded below `Verify` isn't believed. A credential proven by a connection's challenge or by TLS passes only from a recording signed by a daemon this machine trusts to sign recordings. So does one proven by a signed request: otherwise its time is checked against today's, and it's stale.

## meep:// between daemons

### Send says "not connected to meep://…: … isn't trusted to receive"

The other daemon answered, but its peer credential didn't verify here, or doesn't hold `meep.peer.receive` for the host name in the address. Trust its authority on this machine (`meep trust add-authority <name> <its authority.key.pub>`), and check that it made its peer identity with `meep trust peer`. A credential issued with `--permission meep.peer.receive:pi.local` reaches only that name, so a Send to `10.0.0.5` is refused.

### Listen says "refused a connection from … to inbox …"

The reason follows. "doesn't hold meep.peer.send" means the sending daemon's credential verified but can't send to this inbox: issue its peer identity again, or narrow the definition differently. A credential that doesn't verify means this machine doesn't trust the authority that issued it. The sending daemon's log says the same, from its side.

### Send says "This daemon has no peer identity to prove who it is with"

Run `meep peer add <the other host>`, which sets up both machines, or `meep trust peer` on the sending machine, after `meep trust init`. A pipeline run by `meep run`, not the daemon, uses the same identity, from the same trust store.

### Send says "stopped with … messages not acknowledged after waiting 10s"

The pipeline finished, and the other daemon didn't take what Send held within `drain=`. Those messages are gone, since Send holds them only in memory. Start the other daemon first, or give `drain=` longer.

### `meep peer add` stops at a step

The step says why, and the command to do it by hand. Fix what it says and run `meep peer add` again: what's done already is left as it is. "Permission denied" or "Could not resolve hostname" come from SSH: check that `ssh <host>` works on its own, with a key, and give the user as `meep peer add pi@<host>` if it isn't yours. "meep: command not found" means Meep isn't installed there, or isn't in `~/.local/bin` or on the PATH. "There's an authority called … already, with another key" means both machines' authorities have the same name, as two Pis left as `raspberrypi` would: run the step by hand with another name in place of the first word.

### Listen "meep:///Inbox" says "this pipeline isn't run by a daemon with one"

An inbox without a port uses the daemon's `listen` address, so it needs a daemon with `listen` in its settings. Under `meep run`, give the inbox a port of its own: `Listen "meep://:7390/Inbox"`.

## Raft groups

### "[raft] isn't running: … Forget it with: meep raft leave --force"

A block in the Raft log in `~/.meep/raft` didn't read, as after an SD card fault. Raft doesn't start on this daemon, whatever `state-damaged` says, since a member that forgets entries could help elect a leader without them. Run `meep raft leave --force`, then `meep raft add` this daemon again from another member. It gets the log afresh.

### "[raft] can't send to … at meep://…"

This daemon couldn't connect to a member, or lost its connection. It tries again, waiting up to 5 seconds between tries, and says "connected to … again" when it can. Check the other daemon is running, that its `listen` address is reachable from here, and that each daemon trusts the other's authority. The rest of the group carries on while a majority can reach each other.

### "[raft] …'s clock is 4 seconds ahead of this one's"

The two machines' clocks disagree by more than a second. Raft doesn't need them to agree, but pipelines that compare times across machines will see the difference. Check each machine's time synchronisation (`sntp`, `timedatectl`). The figure is measured over the network, so it's right to within half a round trip.

### "[raft] refused an invitation … as raft-join is refuse"

Another daemon's `meep raft add` invited this one, and its settings say `raft-join = "refuse"`. Remove the setting, or set it to `accept`, if it should join.

### `meep raft add` says it hadn't caught up after some minutes

The new member is still a learner, copying the log. It's made a voter or witness when it catches up, whether or not the command waits. Watch it with `meep raft status`. A slow link or a large log can take a while on a Pi Zero.

### "[raft] this daemon was removed from group …"

Someone ran `meep raft remove` for this daemon on another member. Run `meep raft leave` here to forget the group. Until then it doesn't join another.

### Notes sometimes take hundreds of milliseconds

A member on Wi-Fi with power saving on can take 300 ms or more to answer, now and then. If a majority needs that member, its notes wait too. On a Raspberry Pi, `iw dev wlan0 get power_save` says whether it's on, and `sudo iw dev wlan0 set power_save off` turns it off until the next restart. Better still, put the leader on Ethernet, and run `meep raft lead` to move leadership to it.

### "Only the leader can hand leadership on"

`meep raft lead` must run on the daemon that leads. The message names it. Run the command there.

### A group has no leader

A majority of the voters and witnesses must be able to reach each other. With two of three members down, the last one can't elect itself. Start one of the others, or, if they're gone for good, `meep raft leave --force` on the last and `meep raft init` a new group.

## Standby

### A standby pipeline says `standby` and never runs

Only the group's leader runs it. `meep list` gives the reason. "following …" is as it should be: the pipeline runs there, and starts here if this daemon becomes the leader. "this daemon is a witness" won't change: witnesses never run or follow standby pipelines. "the group has no leader yet" means a majority can't reach each other (see "A group has no leader"). "this daemon isn't a member of its group yet" clears once `meep raft add` has finished. To run it here, `meep raft lead` this daemon from the one that leads.

### "can't follow …"

The follower couldn't connect to the leader's `@standby` inbox, at the address the leader has in the group, which is the same as Raft's. If Raft works between the two, the rest of the message says what's wrong. It tries again, waiting up to 5 seconds between tries.

### "… isn't serving it: this daemon doesn't run …"

The leader doesn't have the pipeline loaded, so it runs nowhere. Load it on the leader too: every member should have every standby pipeline.

### "cut … off: it fell more than 4,096 frames or 64 MB behind"

A follower was too slow to keep up, as a Pi Zero on Wi-Fi can be with a pipeline that changes a lot. It connects again and starts from a copy of the whole state. If it keeps happening, a longer `state-flush` sends fewer, larger changes.

### "refused …'s frames: its term, …, is older than …"

A daemon that had been the leader sent changes after the group elected another, as one cut off from the others for a while can. The follower refused them, and that daemon stops the pipeline. Nothing needs doing.

### "… hadn't acknowledged the last frames of … within 5 seconds"

During `meep raft lead`, or as the leading daemon stopped, the member taking over didn't confirm it had the last changes, and leadership moved anyway. Changes since its last confirmation may be lost, as in a failover. Check the connection between the two in `meep raft status`.

### A standby pipeline did something twice after a failover

What changed after the last write before the leader failed is lost, and the new leader does it again (verbs.md, "Standby"). A shorter `state-flush` makes the window smaller. A planned move with `meep raft lead` loses nothing.

## Merging

### "… keeps state that can't merge with other daemons', and this pipeline says merge = on"

`Batch`, `Zip`, `Interval` and `Enumerate` remember things that mean "this one daemon is doing this", which can't be added up or overwritten by another daemon. Give the module `@state=local` to let each member keep its own (each `Interval` then ticks on every member), or `@state=none`.

### "merge = on and standby = on can't go together"

A pipeline either runs on the leader alone, with the others standing by, or on every member at once. Choose one; two pipelines can do both.

### "not merging with …: this daemon runs another text of …"

The two members have different texts of the pipeline, or of a file it `#include`s, so they don't merge until they're the same. Reloading an edited pipeline on one member causes this until the others are reloaded too. Load the same text on both. Nothing is lost meanwhile: each takes the other's whole state when they match again.

### "not merging with …: this daemon doesn't run … merged now"

The other member hasn't loaded the pipeline, or it stopped there. Every member that should merge needs it loaded. Its keys are acted on by the next member in line meanwhile.

### "It starts merging with the group's other members when it's next started"

`merge = on` was added to a pipeline while it ran. The rest of the change is made, but merging starts with the pipeline, so stop it and start it again: `meep stop <pipeline>`, then `meep start <file>`. Its saved state is kept. Taking `merge = on` out says the opposite, that it goes on merging until then.

### Classify gives different answers on two members

Their changes haven't merged yet, or one isn't merging. `meep raft status` on each says whom each merged pipeline merges with and when each was last heard from; `meep state show <pipeline>` says how many daemons wrote to the tree's counters.

### A key was reported missing twice

The key's owner and the member standing in for it couldn't reach each other for at least 5 seconds, so each reported it. That's as designed: at least once rather than never during a partition (verbs.md, "Merging").

### "a member's clock stamp … is more than a day ahead"

A member's clock is wrong by more than a day. Its writes still merge, but don't drag this daemon's clock forward. Fix the clock on that machine; `meep raft status` shows each member's clock offset.

## State machines

### `Change` says "… was changed by …, so this one's model isn't the one in use"

Another pipeline loaded a different model with the same name after this one did, and the last to load is the one in use (change-check.md, Q550). Load this pipeline again with the same machine block, or give one of the models another name. `Check` still works.

### `Change` says "… kept being moved by others before this message's move could be saved"

Other pipelines or daemons moved the machine every time this one tried, 10 times. In a Raft group, a follower whose moves keep losing hands them to the leader after two tries (Q558), so this means the leader couldn't take them: it runs no pipeline with the same model, or the group has no leader. Run the pipeline on the leader too, or move the machine from one place.

### `Change` says "… has no state called …" or "… can't move to …"

A script picked a state the machine doesn't have, or one its state may not move to: a script may pick only the states its own `on` lines move to, and those its `to` line lists. Add the state to `to`, or `to *` for any.

### `Check` with `consistency=leader` says "the group has no leader that can confirm it still leads"

The group has no leader, or this daemon can't reach it, so it can't tell whether its own copy is up to date. `meep raft status` says which. Without `consistency=leader`, `Check` reads this daemon's copy, which may be behind.

### `Change` or `Check` says "the machines in … couldn't be opened"

Another process has them: a daemon on the same Meep folder, and `meep run --state`, keep their machines in the same place, and only one can have them open at a time (Q557). Run the pipeline in the daemon, or without `--state`. `meep machines` with no daemon running opens them too, for as long as it takes to list them.

### Starting a machine afresh

`meep machines forget <model> <name>` forgets one machine, so its next `Change` starts it at its start; with no name, every machine of the model. `meep machines` lists them first.

## A pipeline's saved state

**"State: … is damaged".** A state file in `~/.meep/state/<pipeline>` didn't read whole, as after a disk fault or a file edited by hand. Meep keeps what came before the damage, sets the rest aside beside it as `….damaged-<time>`, and carries on. If a snapshot is damaged, it reads the one before it. Nothing else is needed; the set-aside file can be deleted.

**"The state in … is damaged, and state-damaged = stop".** As above, but the pipeline has `state-damaged = stop` under `defaults`, so the files are left as they were found and the pipeline isn't started. Copy the folder if you want to look at it, then `meep state clear <pipeline>` to start without its state, or set `state-damaged = carry-on` to start with what can be read.

**"… is in use by process …".** Another process has the pipeline's state open: the daemon, or a `meep run --state` of the same pipeline. Only one may run it with its state at a time. Stop the other, or run this one without `--state`.

**"…'s saved state was dropped".** A module's saved state no longer fits it: its parameters changed what it means (Expect's `by`), or no module of the pipeline matches the one it was saved for and `state-keep-removed` is `none`. It starts afresh.

**"…'s saved … is kept for 7d, as the pipeline no longer has it".** A module with saved state was taken out, renamed to another verb or commented out. Put it back as it was, with its name if it had one or the same parameters if it hadn't, and it carries on from there. `state-keep-removed` under `defaults` says how long it's kept, and `meep state clear <pipeline> --removed` forgets it now.

**"The computer's clock isn't synchronised yet".** After a restart, restored timers such as Interval's wait for the clock, for up to 2 minutes, so that one without a real-time clock, such as a Raspberry Pi, doesn't fire them at the wrong time. They go ahead once it's synchronised.

**Starting a pipeline afresh.** `meep state clear <pipeline>` forgets its state, or one module's with `--module <number or verb>`, or what's kept from modules taken out with `--removed`. `meep state show <pipeline>` lists what's saved first, and `--json` gives every entry's value, with each saved message whole.


## Classification trees

**"Couldn't use tree … its words are hashed, with a key in the vault of the Meep that saved it".** A tree's file holds hashes of its words when there's a vault, and only the same vault has the key ([verbs.md](verbs.md#learn)). The message says which it is: this machine has another vault, as when the tree was copied from another machine or `~/.meep/secrets` was made again; there's no vault here now; or it couldn't be opened, and why. Put the old `~/.meep/secrets` back, or use `Forget` with the tree's name to start it afresh. Until then the file is left alone, and the pipeline runs without learning or classifying.

**"Tree … keeps the words it learns as they are, since the vault … couldn't be opened".** Everything works, but the words are in the file. Once the vault opens, the tree's next use hashes them.

**"Couldn't take in tree … a merged tree keeps them as they are".** With `merge = on`, every daemon in the group has to recognise the same words, and each has a key of its own, so a merged tree starts from the files that have words in them, or from nothing. Teach it again, or run the pipeline without `merge = on`.

## Memory

**What the daemon takes.** On a Raspberry Pi Zero 2 W, an idle daemon's RSS is about 60 MB, and about 90–100 MB with a couple of small pipelines that are busy. Much of that is code: .NET 11 can't run precompiled code on the Zero's Cortex-A53, so it compiles every method as it's first used. Assemblies and libraries mapped from disk are a third or more of the RSS, and the system takes those pages back when memory is short. On a Mac, the same daemon takes about 40 MB idle. `docs/Design/Chat/memory.md` has the measurements.

**Settings for a small machine.** On a machine with less than 1 GiB, `meep daemon install` starts the service with `DOTNET_TieredPGO=0`, `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and `MALLOC_ARENA_MAX=2`, and says so. With Meep's other savings, they take a busy daemon on a Zero from about 108 MB to 91. The first makes a pipeline that's as busy as it can be about 10–15% slower. To keep the speed, run `DOTNET_TieredPGO=1 meep daemon install`: a variable already set is kept, so the same works for the others. A daemon started by hand in a terminal doesn't get them, since .NET reads them before Meep runs: set them before `meep daemon` to save the same.

**Text sorts by character code on a small machine.** With `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, .NET doesn't load ICU, the library that sorts and compares text by language. Meeplang never uses it, but a plugin that sorts with the default string comparer gets an ordinal order there, with every capital before every lower-case letter, and a different order from a larger machine. Sort with `StringComparer.Ordinal` or `OrdinalIgnoreCase`, or your own comparer, for the same order everywhere. To load ICU on a small machine, run `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0 meep daemon install`.
