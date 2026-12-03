# Untrusted input, tracked by lineage: `@holds` on a module

Written 3 December 2026, on the branch `lineage-holds` from `main` at 6391902. Idea 2 in [ideas.md](ideas.md). Questions are numbered from Q363. As usual, I've built to my recommendations so there's something to try, and will change what you answer differently. Please answer inline.

## The problem

Every message a source emits descends from the pipeline's own verification (Q252). That verification holds Meep's permissions: all of them for a pipeline that's yours or signed by a key you trust, or what `#holds` keeps. So the text of a web request, an email or a model's reply holds the same `meep.files.write` and `meep.network.send` as a timer's tick, and can drive any module that checks them:

```
Listen "http://0.0.0.0:8080/notes/"
    Fetch "https://{msg.Query['host']}/feed"       // the request chooses where the pipeline connects
```

Template holes are already kept inside their folder for files, and `meep.network.send:public` keeps a Fetch off the local network. But a pipeline has no way to say "what comes from here is someone else's text, and it shouldn't hold my permissions". That matters most where text decides what happens next:

- a script that reads the message and fetches or reads files;
- a template hole that names a host;
- and, soon, a model following instructions it found in an email (prompt injection).

## The idea

`@holds` on any module narrows what the messages it emits, and everything descended from them, hold of what was verified before them. It's `#holds` for one module's messages instead of the whole pipeline's:

```
Listen "http://0.0.0.0:8080/notes/" @holds=none
    Fetch "https://{msg.Query['host']}/feed"       // refused: the request holds nothing of the pipeline's
```

**A verification below the narrowing counts in full.** A credential verified after the untrusted text, such as a signed request's, or a person's answer to `Ask` later on, holds what it holds, and a gate below it finds it first. Untrusted text can't grant itself permissions, but a person, or anything else with a credential, can vouch for it again, up to what their own credential holds.

```
Listen "imap://me@example.com/INBOX" @holds=none                 // new inflection
    Prompt "Draft a short reply to: {msg.Text}"                   // new verb
        Ask.Notification "Send to {fam.Listen.From}?"             // new verb: your answer is verified with your credential
            Send "smtp://smtp.example.com" to=fam.Listen.From     // reached only on a line your answer vouches for
```

That uses verbs that don't exist yet. What works today is the same shape with `Verify`:

```
Listen "http://0.0.0.0:8080/notes/" signature=required @holds=none
    Verify from=msg.Headers["Meep-Credential"]
        Fetch "~/notes/{msg.Query['name']}.txt"    // only for a credential that holds meep.files.read on ~/notes
            Send error-status=403 error-reply="{msg.Error}"
```

Without `@holds=none`, every request reaching the `Fetch` would hold the pipeline's `meep.files.read`, whoever signed it. With it, only a credential issued with `meep.files.read:~/notes/**` (`meep trust issue … --permission "meep.files.read:~/notes/**"`) can read the notes.

## How it works

- **Each message knows which module emitted it** (`EmittedBy`, a `ModuleInfo`). `@holds` is recorded there, once for each module, so it costs nothing per message, and a message records the narrowing in force when it was made, even after a live change.
- **A gate walks each line of a message's family** from the message up, until it finds a verification holding the permission (Q257). Now, each time the walk passes a message whose module has `@holds`, every verification further up is narrowed by it: it holds only what that `@holds` lists, with the narrower scope where both name one, as `#holds` narrows the pipeline's. A verification below the narrowing isn't touched.
- **A join, such as a `Batch` or a `Zip`, carries each line's narrowing up its own line.** A line that went through `@holds=none` holds nothing of the pipeline's, so neither does the joined message: a gate needs the permission on every line.
- **Kept answers stay sound.** Gates keep their answers on messages, so the next gate needing the same permission stops early. A narrowing only takes away. So a walk under a narrowing may trust a "no" kept on a message above it, and may keep a "yes" it finds, but neither reads a "yes" nor keeps a "no" there, since those depend on what lies below.
- **A refusal says where the permission was dropped:** "This pipeline's own credential, the owner's (alice), holds meep.network.send, but Listen #1 (@holds=none) keeps the messages made from it from holding it."
- **Scripts, `meep.holds()` in Lua, `Verify.Permission` and every verb's checks in code** all ask the same walk, so they all see the narrowing.
- **The module with `@holds` isn't limited itself.** Its own work is done with what its input holds; only what it emits is narrowed (Q367).

## Questions

**Q363.** What should it be called, and how is it written?

- **`@holds`,** as `#holds` and a script's `holds=` are. It takes `none`, a name (`@holds=meep.files.read`), or names in quotes separated by spaces, each with a scope if it has one (`@holds="meep.files.write:~/inbox/** meep.network.send:api.example.com:443"`), as `holds=` lists them. Written more than once, the lists add up, as `#holds` lines do.
- **`@untrusted`,** with no value, as a shorthand for `@holds=none`. It reads well, but says less, and two ways to write one thing is one more to learn.
- **`@taint`** names what it does in security terms, but nothing else in Meeplang does.

I'd use `@holds`. It's the same idea as `#holds`, narrowed to one module, and `@holds=none` reads plainly. I've left out `@untrusted`.

**Answer:** Use `@holds`.

**Q364.** Should it narrow every permission, or only Meep's own (`meep.…`), as `#holds` and `holds=` do?

Narrowing every permission means a credential verified above the untrusted text doesn't vouch for what comes after it. In `Listen → Verify (Bob, who holds ReadNotes) → Fetch a web page @holds=none → Fetch "~/notes/…" @permission=ReadNotes`, the notes aren't read: the page's text, not Bob, would be choosing what happens next. Narrowing only Meep's own would let Bob's `ReadNotes` through.

I'd narrow every permission. Text you don't trust shouldn't carry anyone's authority, and if Bob should vouch for the page, a `Verify` below it says so. So `@holds` takes any permission's name, `ReadNotes` included, not only Meep's.

**Answer:** Narrow every permission.

**Q365.** Should a verification below the narrowing count in full, as above, or should the narrowing hold for good, so nothing below it can hold more than it lists?

- **Counting in full** is what lets a person, or `Ask`, vouch for a line again. Their credential bounds it: an answer holds no more than the credential that gave it.
- **For good** is simpler to reason about, but then the only way to act on untrusted text is to list in `@holds` what it may do, and no person could approve one case at a time.

I'd count it in full. That's also why `Ask`'s answer, when it's built, should be a line of its own below the question (answer, then the answerer's verification, then the question), not a join of the two. If it were a join, the question's narrowed line would refuse it ([ideas.md](ideas.md), idea 1).

**Answer:** Count it in full.

**Q366.** What should `@holds` do on a module that passes on what it receives as it is, such as `Where`, `Tap`, `WriteLine` or `Save`? A message passed on keeps the emitter it had, so `@holds` there would narrow nothing, apart from the module's own errors.

I'd make it an error at load, as `@proof` on a module that isn't a gate is, saying to put it on the module that brings the text in. A verb that sometimes passes its input on and sometimes makes new messages, such as `Run`, or `Send` with its responses, takes it: the messages it makes are narrowed.

**Answer:** Error at load.

**Q367.** Should the module with `@holds` be limited itself, or only what it emits?

If `Fetch "https://{msg.Query['host']}/" @holds=none` were limited itself, it couldn't fetch at all, since the fetch is checked against what its input holds. That's what `@holds` on the module above it does already.

I'd narrow only what it emits. That way it means one thing everywhere: "what comes from here isn't mine". To limit what a module does, narrow the module above it, or gate it.

**Answer:** Narrow only what it emits.

**Q368.** Should anything narrow by default?

- **(a) Nothing.** Writing `@holds` is up to the pipeline's author, as now. A pipeline you wrote is yours, and its credential vouches for what you wrote in it; `@holds` marks the places you don't vouch for.
- **(b) Verbs that bring in other people's text declare it,** with an attribute such as `[Untrusted]` on `Listen`, `Fetch.HTTP`, and in future `Prompt` and an IMAP `Listen`. Their messages hold nothing unless the line's `@holds` lists what to keep. This is safe by default, but every pipeline that saves what it fetches would need a `@holds`, the examples included.

I'd choose (a) for now, and decide (b) when the first verb whose output is *meant* to be followed as instructions, `Prompt`, is designed. For that verb alone, (b) would be right from the start.

**Answer:** I think I'd rather go with (b) this time. I do think it'll be needed in the future and I'd rather deal with it now.

## What was built

Built on the same branch on 3 December 2026, to the recommendations above.

- **`NodeOptions.Holds`,** recorded by `PipelineBuilder` on every `ModuleInfo` a module has, one for each inflection, so each emitter carries it ([ModuleInfo.cs](../../../src/Meep2.SDK/Modules/ModuleInfo.cs), internal). A live change makes new `ModuleInfo`s, so messages made before it keep the old narrowing.
- **The walk** ([PermissionLines.cs](../../../src/Meep2.Runtime/Verifying/PermissionLines.cs)) carries a `Narrowing`, a short immutable chain of the `@holds` it has passed. Each verification it reaches is narrowed by every link, from the top down; the first that takes the permission away is the one the refusal names. Joins pass the chain to each parent's line.
- **Kept answers.** Under a narrowing, the walk reads only a "no" kept on a message, and keeps only a "yes", as above. Joins reached under a narrowing are remembered for the walk by message and narrowing (two chains are equal if they pass the same modules), so a family that joins many times over isn't walked again for each way up. A test that breaks the rule on purpose fails, so the tests do check it.
- **Meeplang** ([OptionsBuilder.cs](../../../src/Meep2.Meeplang/Loading/OptionsBuilder.cs)): `@holds=none`; a name as written; names in quotes or a constant, separated by spaces; lists adding up. Meep's names are checked for misspellings, as elsewhere. `none` inside a list is an error, since `none` is also a valid permission name and would otherwise be read as one. A module whose every inflection only passes on what it receives, a passthrough or `[EmitsInput]` with no `[Emits]`, is an error (Q366).
- **Tools:** `@holds` in `meep lsp`'s completion, a hover of its own beside `#holds`'s, and `holds` on each module in the daemon's graph (empty for `none`, absent when there's no narrowing).
- **Tests:** [LineageHoldsTests.cs](../../../tests/Meep2.Tests/LineageHoldsTests.cs), with one each in `GraphTests` and `LanguageServerTests`. `GateLab`, the test trust store with a credential for alice, moved from `GateTests` to `Support/` to be shared.
- **Docs:** "Text from outside" under [Meep's own permissions](../../verbs.md#meeps-own-permissions), a line in the Gates section, and two entries in [troubleshooting.md](../../troubleshooting.md).

### Found while building

- **`none` is a valid permission name,** so `@holds="none ReadNotes"` would have been read as two permissions, one called `none`. It's refused, saying to write `none` on its own. `#holds` doesn't have the trap, since it lists only Meep's own names, so `#holds none meep.files.read` is refused as naming something that isn't one of Meep's.
- **Synesthesia** can draw `holds` from the graph: a module whose messages are narrowed might get a mark, such as a funnel, on its outgoing links. Not done here; it's a note for the Synesthesia handover.
- **`Ask`,** when it's built, should emit its answer as a line of its own below the question, not a join (Q365), or it couldn't vouch for a narrowed question.

## Order of work

1. `NodeOptions.Holds`, recorded on each `ModuleInfo` a module has, by `PipelineBuilder`.
2. The narrowing in `PermissionLines`: the walk, held permissions narrowed, the rules for kept answers, and refusals that name the module.
3. `@holds` in Meeplang (`OptionsBuilder`): its forms, its errors, and the error on a module that only passes messages on (Q366).
4. Tools: `meep lsp`'s completion and hover, and the graph's `holds` for each module, so Synesthesia can draw it.
5. Tests, then [verbs.md](../../verbs.md) and [troubleshooting.md](../../troubleshooting.md).

## After your answers

Built on the same branch on 3 December 2026. You chose my recommendation for Q363 to Q367, and (b) for Q368, which is now built.

- **`[Untrusted]`,** a new attribute in the SDK, marks an inflection that brings in text from outside. Unless its line writes `@holds`, what it makes holds nothing of what was verified before it: every permission, as Q364 has it. A credential verified below it counts in full (Q365). It's recorded on each inflection's `ModuleInfo`, as `@holds` is, so Fetch.HTTP narrows by default and Fetch.File doesn't, even in one `Fetch "{msg}"` that may be either.
- **`@holds=all`** turns the default off. It's an error on a module none of whose inflections is `[Untrusted]`, since it would do nothing there (as Q366), and with another `@holds` on the same line. `all` inside a list is refused, as `none` is.
- **Refusals say which it was:** "This pipeline's own credential, the owner's (alice), holds meep.files.write, but Fetch #2 brings in text from outside, so what's made from its messages doesn't hold meep.files.write for /home/alice/feeds/a.xml unless its @holds lists it." A `@holds` the line wrote is named as before.
- **The graph's `holds`** shows the default too, so Synesthesia can mark every Listen and web Fetch without reading the attribute. Where a module's inflections differ, it shows the narrower.
- **`meep lsp`** says "Brings in text from outside" in the hover of each verb that does, and the verb catalogue has `untrusted`.
- **Tests:** two more in [LineageHoldsTests.cs](../../../tests/Meep2.Tests/LineageHoldsTests.cs), one in `GraphTests`, and the load errors. Two existing tests needed a `@holds`: a Listen that streams an upstream Fetch to its client, and the small authorisation system in [verbs.md](../../verbs.md#a-small-authorisation-system), whose notes Listen now keeps `meep.files.read` for its one file. Both are the case Q372 asks about.
- **Docs:** "Text from outside" in verbs.md now starts from the default; [writing-verbs.md](../../writing-verbs.md) tells plugin authors about `[Untrusted]`; and troubleshooting.md has the new refusal.

The examples in `examples/` needed nothing: their Listens only answer, and their Fetches only print.

### Questions

**Q369.** Which verbs bring in text from outside? I've marked:

- every **Listen** (HTTP, WebSocket and TCP), even on 127.0.0.1, since other programs and other users on the machine can reach it;
- **Fetch.HTTP**;
- the replies that **Send.HTTP**, **Send.WebSocket** and **Send.TCP** get. What Send passes on as it is keeps its own narrowing.

And left unmarked:

- **Read and Fetch.File**, since the files are on your machine. A folder others write to, such as Downloads, takes `@holds=none` on its line.
- **A script's results** (Run, scripted parameters), since the script is yours. What it reads is narrowed already.
- **Parse and Extract**, since what they work on is narrowed already.

Later, `Prompt`, an IMAP Listen, an MCP inlet and `Hear` would be marked. I'd keep this set.

**Answer:** Keep that set, but maybe make a note to watch `Enumerate` if we ever add an ability to get its book from a message. I'm also not entirely sure about `Run` either, because a badly written script could return enough of a message to open a security hole.

**Q370.** How should a line turn the default off? `@holds=all`, as built. The alternative is to have no way at all, so a line always lists what it keeps. That's stricter, but listing every permission to get back to where things were is long, and people would copy a long list without reading it. I'd keep `all`.

**Answer:** Use `@trust` instead, as covered in discussion about Q372.

**Q371.** Should an untrusted verb's errors be narrowed too? They are now, because an error can quote what came in: a reason phrase, a server's error text, a line that didn't parse. The cost is that `Fetch → Save "~/fetch-errors.log" @errors` needs a `@holds` on the Fetch, or (under Q372) nothing. The alternative is for errors to hold what the input held, which trusts each verb never to put outside text in its errors. I'd keep them narrowed.

**Answer:** Keep narrowed.

**Q372.** Should a target the pipeline names in full be checked without the narrowing? This is the one I'd most like your view on.

Both tests that broke had the same shape. A request triggers an action, but the author chose the target, and nothing in the request does:

```
Listen "http://127.0.0.1:8080/"
    Fetch "http://upstream.internal/data"        // refused now: the request holds no meep.network.send
Listen "http://0.0.0.0:8080/notes/" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Fetch "~/notes/today.txt" @permission=ReadNotes    // refused now: no meep.files.read
```

Your own notes draw the same line for `Run`. A command line written literally needs no permission. One that uses the message's contents needs `ExecCommand`. Text from outside is dangerous when it chooses what Meep touches: a host, a path, a command, a script's call. When it only triggers what the author wrote, the danger is much smaller.

So I'd narrow:

- **gates** (`@permission`, and a named script's own gates), whose whole question is who vouches for the message;
- **checks on a target the message chose:** a template hole, a parameter worked out per message, and every call a script makes (`meep.fetch(url)`), since the script's arguments can come from the text.

And I wouldn't narrow:

- **a check on a target the pipeline writes in full,** such as `Fetch "~/notes/today.txt"` or `Save "~/fetch-errors.log"`. The pipeline's credential, as `#holds` narrows it, vouches for those as it does now;
- **`meep.scripts.run`.** Your script runs, but what it does with the text is still narrowed.

A message sent in with the daemon's inject holds nothing at all, rather than a narrowed something. So it still couldn't trigger anything that needs a permission (scripts.md), since there's no verification on its line to vouch for even a literal target.

The cost is that `@holds=none` would stop meaning "these messages hold nothing" and would mean "these messages can't choose what Meep touches, or pass a gate". I think the second is what people want from it, but it's a change to what you've just answered, so I haven't built it. It also needs each verb to say whether its target was written in full. Most of them already know: template holes in paths are kept inside their folder for the same reason.

I'd do it.

**Answer:** Okay, do it with `@holds` renamed to `@trust` as discussed in conversation.

### Found while building

- **Idea 9, carrying families between daemons,** has to carry the narrowing too. A message arriving by `meep://` with its family should keep each ancestor's narrowing, or the far end would trust what this end didn't. And a `meep://` Listen whose families arrive with verified credentials shouldn't narrow those credentials away. So it may be the one Listen without `[Untrusted]`, and its own messages would be marked another way.
- **`Hear`,** when built, should be `[Untrusted]`. An answer is text from outside, and the answerer's credential, verified below it, is what vouches for it (Q365).

## After your second answers

Built as you answered: Q369's set of verbs stays, Q371's errors stay narrowed, and Q372 is in, with `@holds` renamed `@trust` (Q370's `all` became `@trust=all`). `#holds` and Run's `holds=` keep their names, since they still mean what the pipeline, or a script, holds.

### What was built

- **`@trust`** replaces `@holds` everywhere: the modifier, its errors, `meep lsp`'s completion and hover, `NodeOptions.Trust` and `TrustAll`, `ModuleInfo.Trust`, and the graph's `trust`.
- **What it narrows (Q372).** A permission check is narrowed by the `@trust` above its message only when it's a gate, or a check on a target the message chose. Each check now says which (`Requirement.Narrowed`):
  - **Gates** are always narrowed, and the refusal says "doesn't hold ReadNotes".
  - **A target the message chose** is narrowed, and the refusal says "can't choose /home/alice/inbox/a.txt for meep.files.write".
  - **A target the pipeline wrote in full** isn't narrowed. The pipeline's credential, as `#holds` narrows it, vouches for it as before. A message sent in with the daemon's inject still holds nothing, so it can't trigger even these.
  - **`meep.scripts.run`** isn't narrowed. Everything the script calls (`meep.read`, `meep.fetch`) is, since Meep can't tell where their arguments came from, and so is everything it returns, which is made from the narrowed message.
- **How a verb says its target was written in full.** `DemandFile` and `DemandEndpoint` take `writtenInFull`, false unless set, so a plugin that doesn't say is narrowed. Two helpers on a parameter's pieces work it out:
  - `WrittenInFull()` for a path: no piece came from the message.
  - `HostWrittenInFull()` for an address: the host and port end before the first piece from the message, at a `/`, `?` or `#` after `://`. `https://api.example.com/search?q={msg.Q}` is written in full; `https://{msg.Host}.example.com/` and `http://example.com:80{msg.Port}` aren't.

  A hole that doesn't use the message, such as `{now:yyyy-MM-dd}`, counts as the pipeline's.
- **Which verbs say so:**
  - Save and Fetch.File, for their paths.
  - Fetch.HTTP and Send.HTTP, WebSocket and TCP, for their addresses.
  - Learn, Classify and Forget's `file=`, and Send's `credential=` and `identity=`. These are written on the line, never worked out per message.
- **Redirects.** A redirect to the same host and port isn't checked again. One elsewhere is checked as the message's own choice, since what came back chose it.
- **Tests.**
  - `LineageHoldsTests` is now `LineageTrustTests`. Its tests use a `{msg…}` hole or a gate wherever they show a refusal, and new ones cover:
    - a written path or host triggered under `@trust=none`;
    - a chosen host;
    - both kinds of redirect;
    - a script running, with its calls and results narrowed;
    - the two helpers.
  - The two tests that needed a `@holds` for Q368 (the streaming proxy and the authorisation example) need nothing now, and neither does the example in verbs.md.
  - Full suite: 1094 of 1095. The one failure was `Listen_takes_https_with_a_certificate`, the known flaky one, which passes alone.
- **Docs:**
  - verbs.md's "Text from outside" starts from what a message may choose, trigger, or pass.
  - writing-verbs.md tells plugin authors to pass `writtenInFull`.
  - troubleshooting.md has the new refusals.

### Questions

**Q373.** Your worry about `Run` in Q369. A script's results are made from its input, so on a narrowed line they stay narrowed, however carelessly the script copies the message. But a script on a line that isn't narrowed, such as under an `Interval`, can fetch a page with `meep.fetch` and return it, and what it returns then carries the pipeline's full trust: a page has steered a `Save "~/{msg}"` below.

I'd count a script that may fetch (its `holds=` lists `meep.network.send`, or a named script's does) as bringing in text from outside, like `[Untrusted]`. Its results would then be trusted with nothing unless the Run's line says `@trust`. This is static, so it costs nothing per message. The alternative, narrowing only the messages whose script actually fetched, needs a mark on each message.

**Answer:** Agreed, the output of a script that fetches should be untrusted unless `@trust` is defined.

**Q374.** A redirect from `http://example.com/` to `https://example.com/` moves from port 80 to 443, so it counts as "elsewhere". Under a Listen, a `Fetch "http://example.com/feed"` whose server upgrades to https is then refused unless `@trust` lists the host.

I'd count an upgrade to https on the same host as the same target, when the first address was written in full. It needs Fetch's redirect loop to know whether the first address was written in full, so I haven't built it. Writing `https://` in the pipeline avoids it.

**Answer:** Yes, an upgrade to https would be the same target.

### Found while building

- **The tutorial on `main` needs Q372.** Its umbrella service (`examples/tutorial/07-umbrella-service.meep`) is a Listen whose requests trigger `Fetch "forecast.json"`. Under Q368 alone that read would be refused. Under Q372 it works unchanged, since the file is named in full. When this branch is merged, the tutorial could say a word about `@trust` where it first saves a file under a request; nothing in it needs one.
- **`Enumerate`,** as you noted, should be watched: if it ever takes its book from a message, the book is a target the message chose.

## After your third answers

Built as you answered Q373 and Q374.

- **A script that may fetch brings in text from outside (Q373).** A module whose script's `holds=` lists `meep.network.send`, written on its line or a named script's own, counts as one that brings in text from outside, as an `[Untrusted]` verb does. What it makes is trusted with nothing verified before it unless its line says `@trust`, and the refusal says "Run #4 brings in text from outside".
  - It's decided when the pipeline loads, from the script's `holds=`, so it costs nothing per message. The loader's `Candidate.Untrusted` now asks both the verb and its scripts; the graph's `trust` and the `@trust=all` check follow it, so `@trust=all` is accepted on a fetching `Run` and still an error on one that can't fetch.
  - A module that only passes on what it receives, such as a plugin's filter that takes a script, isn't marked, since what it passes on keeps the module that made it.
  - `meep lsp`'s hover still describes `Run` as it does any verb, since it can't tell from the verb alone; verbs.md says it under Run and under "Text from outside".
- **An upgrade to https is the same target (Q374).** A redirect from `http://host/` to `https://host/`, from port 80 to 443, keeps the first address's standing: if the pipeline wrote it in full, the new port is checked as written in full too, so under a Listen it's allowed when the pipeline's credential covers it. Another port on either side counts as elsewhere, since a non-standard port may be another service.
  - Fetch and Send.HTTP now carry a checked address (`CheckedAddress` in Meep2.Modules: the address, its reach and whether it was written in full) through `SendAsync`, and `Redirected` holds the rule, so `SendAsync` lost a parameter rather than gaining one.
  - A script's `meep.fetch` is unchanged: its calls are always narrowed, redirects included.
- **Tests.** `LineageTrustTests` has a test of a script that can't fetch, one written on Run's line and a named one that may, and one with `@trust`; eight cases of the upgrade rule; and the `@trust=all` load errors. Full suite: 1102 of 1104; the two failures, `Listen_takes_https_with_a_certificate` and `Under_tls_a_websockets_answer_covers_the_servers_certificate`, are TLS tests that fail under load, and both pass alone.
- **Docs.** verbs.md (Run, "Text from outside" and its redirect bullet), troubleshooting.md and writing-verbs.md.
