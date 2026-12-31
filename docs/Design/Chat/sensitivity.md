# Sensitivity: how bad it would be if a message leaked

Written 24 December 2026, on the branch `sensitivity` from `main` at 2497ba4. Questions are numbered from Q835. Every question up to Q937 was answered by 29 December. All eight steps of the [order of work](#order-of-work) are built. What I decided while building them is in [Q944 to Q951](#as-built-steps-1-to-3), [Q952 to Q958](#as-built-step-4), [Q959 to Q967](#as-built-step-5), [Q968 to Q973](#as-built-step-6), [Q974 to Q981](#as-built-step-7) and [Q982 to Q991](#as-built-step-8), all answered. [Q992 to Q995](#proxies), about HTTP proxies, were answered on 30 December. [Q1001 to Q1003](#replies-from-plugins), about where a plugin's replies go, were answered on 31 December. [Q1004 to Q1009](#clients-of-the-mcp-gateway), about clients of the MCP gateway, were answered on 31 December.

## The problem

Meep knows where a message's text came from, and `@trust` limits what it may choose. It doesn't know what the text would do if it got out. So it treats a chat log with a password in it as it treats a timer's tick: the text can go into an error, the daemon's log, a trace, a file in a public repository or a request to another machine, and nothing says a word.

You suggested marking messages with a level, and letting the level set the defaults:

| Level | Name | For | Examples |
|---|---|---|---|
| 0 | Benign | Nothing sensitive at all | A bus timetable, a tick |
| 1 | Delicate | Low-threat details | Names, email addresses |
| 2 | Compromising | High-threat details | API keys, passwords, phone numbers, personal photos, chat logs |
| 3 | Classified | "Your eyes only", catastrophic if leaked | Medical histories, unpublished vulnerabilities, root key passwords, trade secrets |
| 4 | Grave | Could endanger a life | The whereabouts of dissidents |

Levels 1 and 4 have the names you chose in Q836. You first called them Sensitive and Dangerous.

## The idea

A message carries its level, and what's made from it is at least as sensitive. It's `@trust` turned the other way up: down a pipeline, trust can only fall and sensitivity can only rise, unless a line says otherwise.

```
Fetch "{msg.Path}" @sensitivity=compromising             // known where it comes in
    Render "chat.md.liquid"                              // compromising too: it's made from the above
        Edit rules="~/.config/meep/private.edits" @lower=benign      // says the result is clean
            Save "chats/today.md"                        // benign, so there's nothing to ask

Listen "http://localhost:8080/notes"
    Mark compromising where msg.Text.Contains("PRIVATE KEY")
        Send "https://backup.example.com/" @clear=compromising       // this destination may have it
```

- **`@sensitivity=`** gives the level of what a module makes.
- **`Mark`** raises a message's level part-way down, perhaps only when a condition holds.
- **`@lower=`** says that what a module makes is less sensitive than what it was made from.
- **`@clear=`** says how sensitive a message this destination may have.

## What I found

- **The place to do it exists.** `Stamper` in the runtime already works out a new message's expiry from all its parents. The highest level can be worked out in the same loop.
- **It should cost no memory.** A class I laid out like `Message` takes 104 bytes with or without one more byte, which fits in space that's now padding. I haven't timed the extra work.
- **Errors do leak content today.** I ran these against a file holding an email address:

  ```
  error from Save #2: Couldn't save to /nonexistent/alice@example.com … .txt: Read-only file system
  error from Fetch #2: Couldn't fetch http://127.0.0.1:1/?who=alice@example.com …: Connection refused
  ```

  The same text goes into the daemon's log and the `meep.error` tag of a trace, and an exception a module throws goes into a trace whole.
- **Replies are already careful.** `Send` answers a failed request with a fixed text unless its line has `details=true`.
- **Taps show everything,** which the security review noted as I3.
- **Recordings can protect themselves.** A segment's reader skips parts of an entry it doesn't know, so a level added there would be dropped silently by an older Meep. But it refuses a segment with another layout version, so raising the version makes an older Meep stop rather than forget the level.
- **Some syntax is missing.** `as` names a module, so `Mark as sensitive` would be a `Mark` called "sensitive". Meeplang has no `if` or `a ? b : c`, so one expression can't choose between two levels. And `==` or `<` between most named choices and a word is an error now ("Can't compare a DateTimeKind with text").

## Questions

### The levels

**Q835. Unmarked isn't benign.** Most messages will never be marked. If they counted as benign, forgetting a mark would look the same as promising the message is safe.

I'd make "unmarked" a level of its own, between benign and delicate:

```
benign < unmarked < delicate < compromising < classified < grave
```

- **What it means:** nobody has said. Mixing a benign message with an unmarked one gives unmarked.
- **How it's treated:** as messages are today, except where a new verb can choose better. `Edit` would hide text in its errors unless the message is benign.
- **It's never `null`.** Every message has a level, in Meeplang and in C#. *(Changed 28 December, after you brought up Hoare's "billion dollar mistake". I had `msg.Sensitivity` as `null` for an unmarked message.)*
- **In a condition,** it compares like any other level. `Where msg.Sensitivity < compromising` lets an unmarked message through, as the defaults in Q848 do. `Where msg.Sensitivity == benign` is the strict test, and `== unmarked` finds what still needs a mark.
- **On a line,** `@sensitivity=unmarked`, `Mark unmarked` and `@lower=unmarked` are errors, since each has to say something. `@clear=unmarked` is allowed, for a destination that takes nothing marked delicate or above.
- **In C#,** it's an ordinary enumeration with `Unmarked = 0` and `Benign = -1`, so a level nobody set is unmarked and never benign. Your 1 to 4 stay as they are. Pipelines never see the numbers.

With `null`, a test and its opposite could both miss the same message. In Meeplang today, a missing value fails both `level < 2` and `level >= 2`, and passes both `not (level < 2)` and `not (level >= 2)`. So `Where msg.Sensitivity >= compromising` leading to a quarantine would have skipped unmarked messages without a word, and `not (…)` round the same test would have caught them. *Recommendation: a level called `unmarked`, and no `null`.*

**Answer:** Agreed, thank you for thinking about it more. This brought up the issue of enums again, which is now worked out and committed to main.

**Q836. The names.** Two of them could mislead:

- **"Sensitive"** is a level and also the name of the scale, so "is it sensitive?" has two meanings. `personal` would say what level 1 is for.
- **"Dangerous"** could be read as unsafe to open, as a virus is. `grave` is about the harm done.

The others are clear. Lines would take the names and not the numbers, as `@sensitivity=2` says nothing to a reader. *Recommendation: `benign`, `personal`, `compromising`, `classified`, `grave`.*

**Answer:** I'd like to keep the wording a little bit more general, because it's not always personal data that someone wants to protect, it could be business, government, research, etc.

So let's use "delicate" instead of "sensitive". I do agree with changing "dangerous" to "grave", so let's do that.

**Q837. What a new message inherits.** The highest level among all its parents, whatever it was made for: replies, errors, batches, scripts' results, counts. A `Batch` of a thousand benign messages and one classified is classified.

That includes messages made later from ones that have finished, such as `Expect`'s `Missing`, which don't inherit deadlines or leases. They still say something about the original, so they'd inherit its level. *Recommendation: as described.*

**Answer:** As described.

### Marking

**Q838. Marking what a module makes: `@sensitivity=`.** It takes one level, and applies to what the module makes and its errors. It only raises. If the message was made from something higher, the higher level stays, and `meep check` points out a line where that would always happen.

On a module that only passes messages on, such as `Where` or `Save`, it's an error at load, as `@trust` is there (Q366). *Recommendation: as described.*

**Answer:** As described.

**Q839. Marking part-way: `Mark`.**

```
Mark compromising
Mark classified where msg.Text.Contains("BEGIN OPENSSH PRIVATE KEY")
```

- It emits a copy of the message at that level, with the original as its parent, since a message can't change once it's made.
- With `where`, a message that doesn't match goes on as it was. It isn't a filter.
- You asked for an expression. Several `Mark` lines, each with a level and a condition, do the same job. As each level is written out, the loader knows the highest a message could reach, which it couldn't with one worked out as messages arrive.
- `Mark` never lowers a level, so text from outside can only ever make a message more protected.

`Mark as sensitive` would need `as` to mean something different after one verb. *Recommendation: `Mark <level> [where <condition>]`, without `as`.*

**Answer:** Agreed, as recommended.

**Q840. Verbs that know the level themselves.** An attribute on an inflection, `[Sensitivity(…)]`, would be the default for what it makes, as `[Untrusted]` is for trust. A line's `@sensitivity=` could only raise it. A plugin for a mailbox, health data or a camera would declare one.

I wouldn't put it on any of Meep's own verbs yet. `Fetch` and `Read` can't know, and marking every HTTP request that has a cookie would mark nearly all of them. *Recommendation: the attribute, used by plugins only for now.*

**Answer:** As recommended.

**Q841. Folders that are always sensitive.** Text saved to a file loses its mark, and it's easy to forget the mark on the line that reads it back. The daemon's and your own settings could name folders:

```
sensitive-files = "compromising ~/.claude/projects/**, classified ~/Medical/**"
```

`Read`, `Fetch` and `Watch` would then mark what they make from those files in every pipeline. *Recommendation: yes, but after the rest is working.*

**Answer:** As recommended.

*(Q937 suggests keeping these marks in the same list as databases', set with `meep mark files`.)*

### Lowering

**Q842. Saying the result is clean: `@lower=`.** `Edit` can take every private detail out, and its result would still be compromising, because it was made from something that was. A line has to be able to say so:

```
Edit rules="~/.config/meep/private.edits" @lower=benign
```

- It's kept apart from `@sensitivity`, so that lowering is easy to find in a pipeline and never happens by accident.
- It takes a fixed level, never an expression, so nothing in a message can choose it.
- It works on any module that makes messages, as a count or a classification can be harmless too.
- It doesn't cover the module's errors, which may quote the original.

`Edit` wouldn't lower anything by itself. Its rules hide what they describe, and only you know whether that's enough. *Recommendation: as described.*

**Answer:** As described.

**Q843. The original, through `fam`.** Below a lowered message, `fam.Render.Text` is still the original. What's made from it there would carry the lowered level, which would be wrong.

I'd refuse it: working out `fam.X` fails if X is more sensitive than the message it's asked of. `fam?.X` fails too, since `null` would hide the mistake. `Record` with `family=full` and `Send` to `meep://` would keep such ancestors as stubs, without content. This replaces most of Edit's Q828.

It gets in the way of one real case. The cookbook's recipe saves to a path made from `fam.Transcript.project` and `fam.Transcript.file`, and `Transcript` holds the whole chat. So a line could name the members it needs:

```
Save "{fam.Transcript.project}/docs/AgentChats/{fam.Transcript.file}" @expose="fam.Transcript.project fam.Transcript.file"
```

`@expose` is a promise that those members are fit for the message's level, so it needs the same permission as `@lower`. *Recommendation: refuse, with `@expose` for named members.*

**Answer:** As recommended.

**Q844. Who may lower.** Raising needs no permission. Lowering would need a new one, `meep.sensitivity.lower`, scoped by the highest level it may lower from, as in `meep.sensitivity.lower:compromising`. Your own pipelines hold it up to classified, as they hold Meep's other permissions. One that someone else wrote holds what its credential and `#holds` say.

`@trust` wouldn't narrow it, since the line chooses the level and the message doesn't. *Recommendation: as described.*

**Answer:** As described.

### Errors, logs and taps

**Q845. What's hidden.** From level 1 up, an error's text is left out wherever it leaves the pipeline by itself: the log, `meep run`'s output, traces and the daemon's list of problems. It would say this:

```
error from Save #2, on a compromising message (01a2a974-…): IOException. Its text is hidden, as it may quote the message.
```

The `ErrorMessage` itself keeps its full text. It's a message like any other, with the level it inherited, so an `@errors` branch can still handle it under the same rules.

Hiding all the text loses the useful part too: "Read-only file system" quotes nothing. So a module could give a second text that's safe to show, and I'd write those for the core verbs over time. A plugin that knows nothing of this is hidden whole, which is the safe way round. *Recommendation: as described.*

**Answer:** As described.

**Q846. Showing it while debugging.**

- **`meep run --reveal=compromising`** shows errors up to that level, for that run.
- **`reveal = delicate`** under `defaults` does it for a pipeline whenever it runs.
- **Level 4 is never shown,** whatever is written.

A daemon's log can be read by more people than your terminal, so in a hosted pipeline `reveal` needs `meep.sensitivity.reveal`, scoped by level. *Recommendation: as described.*

**Answer:** As described.

**Q847. Taps, Synesthesia and MCP.** A tap would show a marked message's type, ID, time and level, with its content hidden. A client that holds `meep.sensitivity.reveal` for the level sees the content, except at level 4. You, on your own machine, hold it up to classified, and would ask for it with `meep tap --reveal=…`, so that it isn't shown by surprise while sharing a screen.

This changes what a client with only `meep.daemon.observe` can see, and goes part of the way to closing I3. *Recommendation: as described.*

**Answer:** As described.

### Leaving the pipeline

**Q848. The defaults.** Where a level isn't allowed, the message is refused with an error, and nothing is written or sent.

| Level | `WriteLine` in a hosted pipeline | `Save`, `Record`, `Insert`, `Update` | Off the machine |
|---|---|---|---|
| Unmarked, benign | as today | as today | as today |
| 1 | allowed | allowed | allowed, with a warning at load |
| 2 | needs `@clear` | allowed; new files readable only by you | needs `@clear` |
| 3 | needs `@clear` | needs `@clear`; new files readable only by you | needs `@clear` and a permission (Q850) |
| 4 | never | see Q851 | see Q851 |

- **`WriteLine` under `meep run`** writes to your own terminal, so it's allowed up to level 3.
- **Off the machine** means any address but loopback. From level 2, the connection has to be encrypted, with no override.
- **The warning at level 1** goes away once the line has `@clear=delicate`.
- **A file already there** keeps the permissions it has. If others can read it, the pipeline gets a warning.

*Recommendation: as in the table.*

**Answer:** As in the table.

**Q849. `@clear=`, and when it's needed.** It's written on the module that writes or sends, and says the most sensitive message that destination may have. It sets the limit exactly, below the default as well as above it (Q859). It doesn't change the message.

What matters is what the module would let out, not only what triggered it. `Fetch "https://example.com/feed"` under a compromising message tells the other end nothing about it. `Fetch "https://example.com/?who={msg.Name}"` does. So a parameter counts only if it was worked out from `msg` or `fam`, as with `@trust` and a target written in full (Q372).

A script that can use the network could send anything it's given, so a `Run` whose `holds=` lists `meep.network.send` needs `@clear` whenever its message does. *Recommendation: as described.*

**Answer:** As described.

**Q850. The permission for level 3.** `@clear` is written by the pipeline's author. For level 3 going off the machine, I'd also want whoever vouches for the pipeline to agree, with `meep.sensitivity.send:classified`. Your own pipelines hold it. Someone else's wouldn't, unless its `#holds` asks and its credential grants it. *Recommendation: as described.*

**Answer:** As described.

**Q851. Level 4.** You said an author can't override its safeguards. Nothing in the pipeline's text can enforce that by itself, since the author can change the text, including the line that marks the message. What Meep can do is make sure that nothing written in a pipeline, `defaults` or a command's options clears or lowers a message once it's marked.

- **First version:** a level 4 message can be filtered, counted, transformed and dropped. It can't be saved, sent, shown or lowered at all.
- **Later:** a credential that names `meep.sensitivity.send:grave` for one destination, issued by an authority you trust, could clear it. It would have to be granted by name, so your own pipelines wouldn't hold it automatically. Two people's approval would be a natural next step.

The first version makes level 4 of little use except as a stop. That seems the right way to start, as loosening it later breaks nothing. *Recommendation: as described.*

**Answer:** As described. I put level 4 in there for when the author really wants the contents of the message to be treated like plutonium. Can you say in the documentation that its purpose is only there for extreme cases and is not meant to be used casually because it _will_ make Meep lock everything down and post guards at every exit. Those guards must be the coldest judges, accepting only the strictest and cryptologically verified authorisation to allow passage. The majority of pipelines won't need to use it.

**Q852. Checking at load.** The loader already works out which types reach each module, and could work out the highest level the same way. Then `meep check` can say before anything runs:

```
chats.meep(9,5): error: What reaches Send is compromising, from Fetch on line 3, and Send isn't cleared for it. Take the details out with Edit and @lower, or write @clear=compromising if example.com may have them.
```

It's an error when the message is always at that level, and a warning when a `Mark … where` only might make it so. The runtime checks each message either way, as levels also come from plugins, other daemons and recordings. *Recommendation: as described.*

**Answer:** As described.

### Keeping and moving messages

**Q853. Recordings and other daemons.** Each message would be written with its level, and each ancestor with its own. The layout's version goes up, so an older Meep refuses the file instead of losing the level. Recordings made before then would be read as unmarked.

Over `meep://`, the level travels with the message, and the receiving pipeline applies the same rules. Its `Listen` can raise it with `@sensitivity`. A daemon that doesn't know about levels can't be sent to, which costs nothing while there are no installs to break. *Recommendation: as described, before the first release.*

**Answer:** As described.

**Q854. Saved state.** Messages waiting in a `Batch` or `Zip` are written to state files so they survive a restart. Those files are Meep's own and private to you.

- **Up to level 3:** saved as now, with the level.
- **Level 4:** kept only in memory, so a restart loses it, and the pipeline warns when it loads.
- **Standby and merging** copy state to other machines. A module that could hold level 2 or above would need `@clear` for that, or `@state=local` to stay at home.

Some modules also save a value worked out from a message, such as the key in `Changed by msg.email` or `Expect`. It would be saved with that message's level, and treated the same. `Learn` has a rule of its own (Q933). *Recommendation: as described.*

*(Changed 28 December. I had said that what isn't a message has no level, and that the docs would warn about `Learn`. You pointed out that this lets its contents leak.)*

**Answer:** As described.

**Q933. What `Learn` saves.** You said, on 28 December, that a message of level 2 or above should need `@clear` here too, because its contents end up in the saved tree. They do. I taught a tree one made-up message with `save-every=1`, and its file had the password and the API key in it, whole but in lower case:

```
"password": 1, "tr0ub4dor": 1, "key": 1, "sk": 1, "test": 1, "4ec39hqlyjwdarjtt1zdp7dc": 1
```

Nothing can take one message's words out again: `Forget` drops a whole class. So:

| Level | `Learn` |
|---|---|
| Unmarked, benign, delicate | as today |
| Compromising | needs `@clear=compromising` |
| Classified | needs `@clear=classified` |
| Grave | never |

- **It's stricter than `Save`,** which Q848 allows at level 2. A `Save` line says that it writes the message, and where. Nothing in a `Learn` line says that it keeps the text for good.
- **It goes by what the tree is taught,** which is `text=` and `class=`, or the message's whole text without `text=`. A class such as `class=msg.sender` is saved as it's written.
- **`save-every=0` doesn't avoid it.** That tree stays in memory, but another `Learn` or a `Forget` that names the same tree saves all of it.
- **With `merge = on`,** the tree is copied to other machines, so the rules for leaving the machine apply as well (Q848, Q850).

*Recommendation: your rule, with these details.*

**Answer:** As recommended.

**Q934. Should `Classify` pass on a tree's level?** There's a second way out of a tree. With `Learn "mail" class=msg.sender`, a private address becomes the name of a class, and `Classify` can then give it as the answer for a harmless message. With a `shared:` tree, that could be in another pipeline.

I'd have the tree remember a level for each class whose name came from a message. What `Classify` makes would be at least as sensitive as the highest of the names it lists. A class written out in the pipeline, such as `class="Spam"`, has no level to pass on.

The words themselves wouldn't count. If they did, every verdict of a spam filter taught on private mail would be compromising, and `@lower` would become a habit. What's left is small but real: someone who can send many messages and see the scores could test whether a word they've guessed is in the tree. *Recommendation: class names count, words don't, and the docs mention the guessing.*

**Answer:** As recommended.

**Q935. Could a tree do without the words?** A naive Bayes tree only asks whether two words are the same, and never shows one. So the file could hold a keyed hash (HMAC) of each word instead, with the key in Meep's vault. `Classify` would give the same answers, and the file alone would show only counts.

- **What it costs:** you couldn't open a tree to see what it had learned, and a tree copied to another machine, or merged with one, would need the same key. I haven't measured the time for each word.
- **What it doesn't change:** `Learn` would still need `@clear`. Anyone with the key can test guesses, and class names stay readable.
- **Who it helps most:** pipelines whose messages nobody marked, since they get it without asking.

*Recommendation: yes, for every tree on a machine that has a vault, as a step of its own after the rest is working.*

**Answer:** As recommended. I'd also like to see benchmarks to see what it costs.

**Measured, 28 December.** I copied the tree's code into a small program and compared words with keyed hashes, on text from these documents. SipHash is a keyed hash made for short text. The answers were the same every time.

| For each message of 200 words | Words, as now | SipHash | HMAC-SHA256 |
|---|---|---|---|
| `Learn`, on the Mac | 0.027 ms | 0.035 ms | 0.135 ms |
| `Learn`, on a Pi 4 | 0.10 ms | 0.14 ms | 1.04 ms |
| `Classify` with 4 classes, on the Mac | 0.052 ms | 0.060 ms | 0.160 ms |
| `Classify` with 4 classes, on a Pi 4 | 0.20 ms | 0.25 ms | 1.17 ms |
| A tree of 3,161 words, as a file | 103 KB | 151 KB | 185 KB |

HMAC-SHA256 makes `Learn` ten times slower on the Pi 4, and SipHash makes it about 40% slower. So I'd build this with SipHash rather than the HMAC I suggested. .NET doesn't offer SipHash, so Meep would carry its own, about 30 lines, tested against its authors' published results. Finding a word from its hash still needs the key. I haven't measured merged trees or a Pi Zero.

**Q936. Encrypting trees and state files.** You suggested considering this for the future. I'd give it a design of its own that covers everything Meep keeps: trees, state files, the group's logs (Raft) and recordings, which you've already said you'd want encrypted (Q431).

- **The key** would come from the vault, which already gets its own from the Keychain, the TPM or a passphrase.
- **It would protect** a stolen disk, a backup and a folder that syncs to a cloud. It wouldn't stop a program running as you that can open the vault.
- **It wouldn't replace `@clear`.** Encrypted text is still kept, and Meep itself can still read it.
- **To settle there:** daemons that start before anyone logs in, what happens when the key is lost, and how members of a group share one.

*Recommendation: a separate design, after step 5 and before level 3 is relied on for anything real. It's noted in `ToDo.md`.*

**Answer:** As recommended.

**Q855. SQLite.** A row comes back from `Query` unmarked, like a file. `Insert` could store the level in a column of its own, and `Query` could read it back. But a query that joins or sums rows has no single level to give, and a hidden column in your own table would be a surprise. *Recommendation: no column. Write `@sensitivity=` on the `Query`, and say so in the docs.*

**Answer:** Okay, I agree with that and of declaring a database with a `sensitive-databases` declaration. In every case I've seen where a database can store sensitive data, the entire database with all its tables is treated as sensitive for the level it was intended for. You never try to play games with having some rows be sensitive and others okay for anyone to query. I'm not sure if there are database vendors who claim to have a special feature for that case, but as a systems architect I would not rely on that: if any of the data is nuclear, then all of the data is nuclear. You put the whole DB behind firewalls and security policies and permanent vigilance.

**Q937. Marking a database once, for every pipeline.** You asked for a command that marks everything coming from a database, in every pipeline this machine runs. Your syntax matches the `Mark compromising` line in Q839, so I'd keep it:

```
meep mark database shop compromising
meep mark database ~/data/clinic.db classified
meep mark files "~/Medical/**" classified
meep mark list
meep mark remove database shop
```

- **What it marks:** every row that `Query` reads from the database, joins and sums included. Like `@sensitivity`, it only raises a level. A whole database has one level, as you said, and the docs won't suggest a level for each row.
- **Where marks are kept:** one list in `~/.meep`, which no pipeline can read or write. The daemon, `meep run`, `meep check` and the editor all read it. The daemon's settings file wouldn't do, because `meep run` and the editor don't read it. So `meep mark files` replaces the setting in Q841.
- **Which database it means:** a name is one in Meep's folder, and anything with a `/` is a file. The mark is on the file itself, however a pipeline names it, and it covers a `Read` or `Fetch` of that file too. A database that isn't there yet can be marked, and the command says that it isn't there, in case the name was mistyped.
- **Running pipelines** follow a change without a restart, as they do when the trust store changes. If a line would now be refused, the command names it.
- **Lowering a mark** needs `--lower`, so a typo can't quietly take protection away.
- **If the list can't be read,** pipelines don't load, and the error names the line. One that's running keeps the marks it had.
- **`sensitive-databases = "compromising shop"`** under a pipeline's `defaults` does the same for that pipeline alone, and goes with its file to another machine. The higher of the two wins. `sensitive-files` does the same for files.

Two rules go with it:

1. **The mark also limits what goes in.** `Insert` and `Update` refuse a classified message for a compromising database, because it would come back out as only compromising. A database marked `classified` takes one without `@clear` on the line, since you've said what it's for. If the line has `@clear` as well, the lower of the two is the limit. Marked files work the same way for `Save`. Nothing grave goes in, whatever the mark (Q851).
2. **Meep warns about databases nobody marked.** When a message of level 2 or above would go into an unmarked one, the warning at load gives the `meep mark` command to run. Marking the database, or writing `@clear` on the line, ends the warning.

A mark isn't part of the database's file, so it's lost if the file is moved or copied to another machine. It also relies on `Query` reading only the database it names. `ATTACH` gets round that today, and the fix is on a branch of its own. *Recommendation: as described, straight after step 5.*

**Answer:** As recommended.

### Beyond this

**Q856. Agents.** The riskiest pipeline an agent can be in has three things together: text from outside, sensitive data, and a way to send. Text from outside can then talk the model into sending the data. Meep would know all three when a pipeline loads: `[Untrusted]`, the level, and the outlets below. `@clear` already stops the data at the outlet. A warning could also say that the three meet, and where. *Recommendation: yes, after Q852, for modules that declare they follow instructions, as `Prompt` would.*

**Answer:** Okay, as recommended.

**Q857. Who may see it.** A level says how bad a leak would be, not who a message is for. Your doctor and your business partner might each be cleared for level 3, but not for the same things. Labels such as `classified/medical` would cover that, with more to learn and to get wrong. `@clear` on each destination does most of the job, since the author decides line by line. *Recommendation: leave it out, but refuse `/` in a level's name so there's room for it.*

**Answer:** Yes, leave it out and disallow `/` in names just in case. I don't think it's wise to try supporting those scenarios this way. It's something to revisit later with a fresh mind, preferably with a different approach.

**Q858. Showing levels.** The editor's hover and `meep check --verbose` would give the highest level at each module. In the graph preview and Synesthesia, a line's label could carry a small mark from level 2 up, and a refused route would be drawn in red. *Recommendation: hover and `meep check` first, then the drawings.*

**Answer:** As recommended.

## What it means for Edit

- **Q826 (errors):** `Edit` would hide the pattern, the match and the text unless the message is benign, by Q835 and Q845.
- **Q828 (the original in the family):** replaced by Q843.
- **The recipe:** `@sensitivity=compromising` on its `Fetch`, `@lower=benign` on `Edit`, `@expose` on `Save` and on the `WriteLine` below it, and `@clear=benign` on `Save`. Without that last one, the chats would still be saved if `Edit` were taken out by mistake, as level 2 is allowed on disk and Meep can't tell that a folder is in a public repository (Q859).

**Q859. Limiting a destination.** `@clear` only loosens. The recipe needs the opposite: a `Save` that takes nothing above benign, so that the chats can't be written if `Edit` is missing. `@clear=benign` could mean that, if `@clear` sets the limit both ways, below the default as well as above it. Unmarked messages would be refused there too. *Recommendation: yes, `@clear` sets the limit exactly.*

**Answer:** As recommended.

## Order of work

Each step has its own tests, and the documentation for what it adds.

1. **The level on a message.** `Sensitivity` in the SDK, what's inherited in `Stamper`, the new layout for recordings, state and `meep://`, and comparing `msg.Sensitivity` with a level's name, using the choices now on `main`. `/` is refused in a level's name (Q857). A benchmark before and after, on the message path. Tests: every way of making a message, `EmitLater` included.
2. **Marking.** `@sensitivity`, `Mark` and `[Sensitivity]`.
3. **Errors, logs and traces** (Q845, Q846). Tests: a marked text is searched for in the log, the traces and the API's replies, and isn't there.
4. **Lowering.** `@lower`, its permission, `fam` and `@expose`. `Edit` can be built from here.
5. **Leaving the pipeline.** `@clear` as an exact limit (Q859), the defaults in Q848, `Learn` and `Classify` (Q933, Q934), level 4, the checks at load, and the highest level at each module in the editor's hover and `meep check --verbose` (Q858). The docs say that level 4 is for extreme cases, and what it locks down (Q851).
6. **Marking databases and files** (Q855, Q937, Q841), once the `ATTACH` fix is on `main`.
7. **Taps and clients** (Q847), then state on other machines (Q854).
8. **Later:** the warning about agents (Q856), the drawings (Q858), and trees without their words (Q935). Encryption has a design of its own (Q936).

Steps 1 to 3 should come before the first release, because they change file formats and the wire. I'd aim to have step 5 in as well, since it makes pipelines stricter than they were.

## As built: steps 1 to 3

Built 29 December 2026. These are choices the design didn't settle, numbered from Q944 because Q940 to Q943 are the serial ports'.

**Q944. When is something made from a benign message benign?** `unmarked` is above `benign`, so a `Fetch` that a benign tick triggers makes an unmarked message, which is right: nobody has said what's in the file. But then nothing made from a benign message could be benign, not even a `Render` of it. So there are two rules:

- **What's said of one thing** by its verb, its line and its code is the highest of those that say anything. `Fetch … @sensitivity=benign` says benign.
- **What it inherits** is the highest of its parents and that, with `unmarked` above `benign`.

So `Interval … → Fetch … @sensitivity=benign` makes benign messages, and without the modifier they're unmarked. *Recommendation: as built.*

**Answer:** As built.

**Q945. Should Meep's own verbs say that they add nothing?** Q840 kept `[Sensitivity]` for plugins for now. But by Q944, `Extract` below a benign `Fetch` would make unmarked messages unless it says it brings in nothing of its own. `[Sensitivity(Sensitivity.Benign)]` says that, so I put it on `Interval`, `Enumerate`, `Extract`, `Render`, `Batch`, `Zip`, `Expect`, `Confirm`, `Run`, `Audit`, `Changed` and `Mark`. A fetched book, or a `Run` whose script may fetch, is unmarked all the same. No core verb says it's above benign. *Recommendation: as built.*

**Answer:** As built.

**Q946. What level has a message that doesn't say what it was made from?** A module can emit something as it's flushed, or from a connection it opened, without naming a parent. It could be made from anything the module has taken. So it gets the highest level the module has taken since it started, and so does an error about the module itself. One classified message therefore makes all of that module's later messages of this kind classified. A module avoids it by naming the parents. *Recommendation: as built.*

**Answer:** As built.

**Q947. How should `Mark` treat a message its condition doesn't fit?** `Where` drops one. `Mark` passes it on as it was, since it isn't a filter, and passes errors on too. If the condition can't be worked out for a message, such as one whose JSON lacks the member, an error goes on in its place, because the message might have needed marking. *Recommendation: as built.*

**Answer:** As built.

**Q948. Should notices and dry runs hide text too?** Q845 names errors. Two other things reach the log or your terminal by themselves and can quote a message, so I hid them by the same rule:

- **A module's notices,** once it has taken a sensitive message, unless the module says the notice can't quote one. The core verbs' notices about connections, schedules and counts say so, and are always shown.
- **The target in a dry run,** such as a file named after the message. It says "Save #2 would have acted on TextMessage …" instead.

*Recommendation: as built.*

**Answer:** As built.

**Q949. Who may use `reveal`?** `meep.sensitivity.reveal:compromising` covers the levels below it. Your own pipelines hold it up to classified, as Q844 says of lowering, and `#holds` narrows it. I check it for every pipeline, not only hosted ones, so that one you run from someone else's URL can't show what you've marked. `meep run --reveal` needs no permission, since you asked. If a pipeline doesn't hold it, it still runs: the text stays hidden, and the log says why. *Recommendation: as built.*

**Answer:** As built.

**Q950. What should core verbs say in place of hidden text?** A hidden error shows its exception's type, such as `IOException`, and traces also keep where it was thrown. `ErrorMessage.SafeText` is the second text from Q845, for what a module knows is safe. So far only `PermissionDenied` sets it, to say which permission was needed. "The disk is full", "the server answered 503" and "timed out" would be the most useful next, from `Save`, `Fetch` and `Send`. *Recommendation: write those three with step 5, when marked messages reach more places.*

**Answer:** Okay, write those in step 5.

**Q951. Should the level a module has seen be saved with its state?** The level in Q946 starts again when the pipeline does. So after a restart, an error or notice that quotes something a module remembered, rather than a message it saved, could be shown. A saved message keeps its level, and so does a module that a live change replaces. Q854 already covers remembered values in step 7. *Recommendation: save the highest level with each module's state, as part of step 7. Until then it's a known gap.*

**Answer:** As recommended.

**The cost.** `ChainBenchmarks`, run twice each, turn and turn about with `main` on the same Mac, showed no difference beyond the noise. Time and memory for each message:

| Chain | `main` | With levels |
|---|---|---|
| 1 step, passing messages on | 1.34 and 1.68 µs, 133 B | 1.59 and 1.57 µs, 133 B |
| 1 step, making new ones | 1.82 and 1.78 µs, 266 B | 1.81 and 1.60 µs, 266 B |
| 4 steps, passing messages on | 1.84 and 1.81 µs, 138–150 B | 1.79 and 1.70 µs, 148 B |
| 4 steps, making new ones | 2.86 and 2.85 µs, 591–599 B | 2.89 and 2.66 µs, 594 B |

## As built: step 4

Built 29 December 2026: `@lower`, `meep.sensitivity.lower`, what `fam` may read, and `@expose`. `Edit` can be built from here.

**Q952. What should happen when a pipeline may not lower a message?** It may lack the permission for that level, or the message may be grave. I let the message go on at the level it had, and the log says so once for each module and level: "Render #4 makes messages that stay compromising, though its line says @lower=benign: …". An error in its place would stop the pipeline's work, and the message is safe as it is: from step 5, whatever it reaches refuses it if it's too sensitive. *Recommendation: as built.*

**Answer:** As built.

**Q953. Should `@lower` set the level, or only limit it?** I made it a limit: with `@lower=delicate`, an unmarked message stays unmarked. Setting it would raise some messages, which is `@sensitivity`'s job. So the two can't go on one line. `@lower=classified` is an error too, since only a grave message is above that and nothing lowers one. *Recommendation: as built.*

**Answer:** As built.

**Q954. Can a `Batch` or a `Zip` be lowered?** I refuse it as the pipeline loads. A `Batch` holds its messages whole, so its level would say that they're harmless when each of them says it isn't. `@lower` goes on what's made from the batch, such as a `Render`. A plugin's message that holds others is found as it's emitted, and stays as it was, as in Q952. *Recommendation: as built.*

**Answer:** As built.

**Q955. Which ways of reading a more sensitive message should be refused?** Q843 names `fam.X`. The same message can be reached in other ways, so I refuse them all: `msg.Parent`, `msg.Parents[0]`, `msg.Fam["X"]`, and the same in Liquid and Lua. Three things are still allowed:

- **Asking whether there is one,** as `{% if fam.Chat %}` does. In an expression, `fam.Chat` alone is refused.
- **A verb's own code,** which may read any ancestor. A plugin is trusted code, and [writing-verbs.md](../../writing-verbs.md) says to name the ancestor as a parent if it makes something of it.
- **The library.** A book's items are messages, but they aren't ancestors.

*Recommendation: as built.*

**Answer:** As built.

**Q956. How much should `@expose` cover?** It covers the member named and everything inside it, on that line only. It works in expressions and Liquid. Lua has no `fam`, so a script takes what it needs from above the `@lower`. `@expose="fam.Chat"` is an error, since it would expose the whole chat, and so is a member that the message's type doesn't have. If the pipeline doesn't hold the permission, reading the member fails, rather than the pipeline failing to load, because its credential can change while it runs. *Recommendation: as built.*

**Answer:** As built.

**Q957. What should Liquid's `json` filter write of a message?** While testing I found that `{{ msg | json }}` wrote the message's whole family, so it got round Q843. It also wrote the pipeline's own credential, which every message descends from, with the name of the account that runs it. It does that on `main` too, whatever a message's level. I made it write what's in the message, and not its parents, the module that made it, or its leases. A template that wants those can still name them. *Recommendation: as built.*

**Answer:** As built.

**Q958. Who should keep the content of more sensitive ancestors?** By Q843, `Record` and `meep://` write them as stubs, whatever `family=` says. There are two exceptions:

- **The pipeline's own saved state** keeps them, by the rules it had. Otherwise `@expose` would stop working after a restart. The files are private to your account, and Q936 covers encrypting them.
- **Credentials and what verified them** are always written, as they were, because permissions further down depend on them.

*Recommendation: as built, with Q854 deciding in step 7 what goes to other machines with the state.*

**Answer:** As recommended and built.

**The cost.** Reading a member with `fam.X` takes 19 to 21 ns, where it took 18 to 19 ns, with nothing more allocated. `ChainBenchmarks` and the other expression benchmarks, run twice each, turn and turn about with steps 1 to 3 on the same Mac, showed no difference beyond the noise.

## As built: step 5

Built 30 December 2026: `@clear`, the limits in Q848, `meep.sensitivity.send:classified`, `Learn` and `Classify`, level 4, the checks at load, levels in the hover and `meep check --verbose`, and `SafeText` for `Save`, `Fetch` and `Send` (Q950), and for the database verbs. What level 4 is for, and what it locks down, is in [verbs.md](../../verbs.md#grave-is-for-extreme-cases).

**Q959. Is another program on this machine as close as a file?** The table in Q848 has no row for `http://localhost`. I gave it the file's row: `compromising` may go there without `@clear` and unencrypted, and `classified` needs `@clear`. Only the loopback addresses and names ending in `localhost` count. Any other name is another machine, even one that leads back here, since what a name leads to can change. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q960. What should happen to an error that's too sensitive for an `@errors` line?** An error about a compromising message is compromising, so `WriteLine @errors` in the daemon may not write it. Refusing it with another error would make errors about errors. So the error goes past that line to the next one, as if the line weren't there, and the log says so once. If nothing else handles it, it's counted and logged without its text, as in step 1. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q961. Is `meep run` still your own terminal when its output goes somewhere else?** With `meep run chats.meep > out.txt`, `| tee`, or `--detach`, `WriteLine` writes to a file or another program. I treat that as the daemon's log, so `compromising` needs `@clear`. The cost is that a pipeline can run in a terminal and then not load with `> out.txt`; the error says why. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q962. What should happen with a plugin that doesn't say where messages go?** Nothing makes a plugin's author say. So Meep takes the worst case from what the class does declare, and checks before the plugin gets the message:

- **It checks `meep.network.send`:** it's held to send unencrypted, so nothing from `compromising` up reaches it, even with `@clear`.
- **It's any other outlet:** it's held to send anywhere, so `compromising` needs `@clear`.
- **It checks `meep.files.write` or `meep.data.write`:** it has the file's row.
- **It declares none of these:** nothing is checked. A plugin is trusted code, so this helps an honest author and doesn't stop a hostile one.

An author who implements `IHasExit` gets the exact rules, as Meep's own verbs do. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q963. How much of a grave message may Meep remember?** Q854 says that state with one in it is kept only in memory. I did that here rather than in step 7, since the rest of level 4 was being built. Once a module has taken a grave message, none of its state is saved until the pipeline next starts, because Meep can't tell which part came from which message. The pipeline warns of it as it loads. `Change` is different: its state machines are in a store that other pipelines and daemons read, so it refuses a grave message instead. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q964. What counts as letting a message out?** By Q849, only what was worked out from the message. These are the cases that weren't obvious:

- **`Insert` and `Update`** count by the values they store. A key or a `where` that reads the message isn't stored, so it doesn't count. `Delete` stores nothing.
- **`Ack` and `Reject`** tell a queue why. If the reason comes from an error that's too sensitive, the queue gets the error's `SafeText`, or only that it failed. Refusing would leave the queue waiting.
- **That something happened** doesn't count, so `WriteLine "one came"` works even below a grave message. It does say when one came.

*Recommendation: as built.*

**Answer:** As recommended and built.

**Q965. What should "new files readable only by you" cover?** I included the folders made for the file, and a database that's made for a compromising message. If the file was there already and others can read it, the log says so once and suggests `chmod go-r`. It says nothing if a folder above keeps them out. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q966. When should the loader refuse, and when only warn?** It's an error if every message would be refused, whatever happens. It's a warning if some might go through:

- only some are marked, as below `Mark … where`;
- the address is worked out from a message, so it might be this machine;
- the line handles errors;
- `meep check` or the editor can't know whether `meep run` or the daemon will run it.

`Where msg.Sensitivity < compromising` counts as keeping the rest out, with `and`, `or` and `not`. Whether the pipeline holds `meep.sensitivity.send` is only checked as it runs. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q967. Where does a reply go when there's a proxy in front of `Listen`?** With nginx or Caddy on the same machine, every request comes from `127.0.0.1`, so replies would look local. If the request has an `X-Forwarded-For` or `Forwarded` header, I treat the client as another machine, and the connection as encrypted only if the proxy says `https`. A proxy that adds neither header can't be told from a local client. *Recommendation: as built, with a note for people who set up proxies.*

**Answer:** As recommended and built.

**The cost.** `ChainBenchmarks` and the expression benchmarks, run three times each, turn and turn about with step 4 on the same Mac, showed no difference beyond the noise, which was large that day. They use unmarked messages, and none of them writes or sends, so they don't measure the check itself.

## As built: step 6

Built 30 December 2026: `meep mark`, its list, `sensitive-databases` and `sensitive-files`, marks as limits on what's written, and the warning about databases nobody marked. All of it is as in Q937, apart from Q968. How to use it is in [verbs.md](../../verbs.md#marking-databases-and-files-meep-mark).

The list isn't watched. Meep looks at the file when a message needs it, at most once a second, so an idle pipeline costs nothing.

**Q968. Can a pipeline's own mark raise the limit on what's written?** Q937 says that the higher of the two marks wins. That's right for reading, and it's built. For writing it would leave a hole. Say that `meep mark` has `shop` as compromising, and one pipeline has `sensitive-databases = "classified shop"`. It could then store classified rows that every other pipeline reads back as only compromising. `@clear` can't do that, so this shouldn't either. So where `meep mark` marks a place, that's the limit, and the pipeline's own mark sets one only where `meep mark` says nothing. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q969. What counts as reading a marked file?** Q937 names `Query`, `Read`, `Fetch` and `Watch`. I included these too, because each would let marked content out unmarked:

- **`Replay`:** each message has its recorded level or the recording's mark, whichever is higher.
- **`Classify` and `Learn` with `file=`:** a marked tree's verdicts are as sensitive as the mark, and `Learn` may teach it messages up to that level without `@clear`.
- **`meep.read`, `exists`, `list` and `stat` in Lua.** I also found that a script which read an unmarked file made a `benign` message from it, where `Read` and `Fetch` make an `unmarked` one. Now a script whose `holds=` lists `meep.files.read` does the same as they do.
- **Names alone.** What `Watch` makes says only that a file is there and when it changed, but a name such as `diagnosis.pdf` says enough.

These don't count: keys, credentials and certificates, since nothing in them reaches a message, and Liquid templates. A program started by `Run` can open files that Meep can't see, so the docs say to put `@sensitivity` on its line. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q970. How long does a module stay marked by what it has read?** An inflection's output for a message counts only the files it read for that message, so one `Fetch` can read a marked file and then an unmarked one. What it makes later, from messages it kept, counts everything it has read, because Meep can't tell which part came from which. The same goes for a source, such as a plugin's, that reads several files. `Watch` gives each file its own level. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q971. Should a place be markable as `benign`?** I refuse it now, since a mark says that something is sensitive. But it could be useful for a place that's public, such as a folder in a public repository:

```
meep mark files "~/Projects/*/docs/AgentChats/**" benign
```

By the same rule, nothing above `benign` could be written there, by any pipeline. It would do what `@clear=benign` does on one line (Q859), but for every pipeline, including one written next year by somebody who has forgotten that the folder is public. It wouldn't make what's read from there `benign`, since other programs write there too. Unmarked messages would be refused there as well, so every pipeline that writes to such a folder would need `@lower=benign` or `@sensitivity=benign`. *Recommendation: yes, since it guards against the leak that started this design. It's a small change, and I'd make it before step 7.*

**Answer:** As recommended.

**Q972. Which lines does `meep mark` name?** Those in pipelines that this folder's daemon is running, and only the ones the change affects: new errors, and new warnings. It can't see pipelines under `meep run`, which follow the change all the same. A daemon from before this version doesn't know of marks, so the command says to restart it. Clients can ask for the same with `GET /marks/effects`. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q973. Should `meep mark remove` need `--lower`?** It takes away more protection than lowering does. But you have to type `remove` and the name, so it isn't a slip as `compromising` for `classified` would be, and it says what the level was. *Recommendation: as built, without it.*

**Answer:** As recommended and built.

**The cost.** `ChainBenchmarks` and the expression benchmarks, run twice each, turn and turn about with step 5 on the same Mac, showed no difference beyond the noise. They run with nothing marked, and read no files.

## As built: step 7

Built 30 December 2026: what taps, saved state and lists of machines show, and what standby and merging copy (Q847, Q854, Q951). I built Q971 first, so `meep mark files … benign` works. How to use it all is in verbs.md, under [Watching from outside the pipeline](../../verbs.md#watching-marked-messages), [State that goes to other daemons](../../verbs.md#leaving-the-pipeline-clear) and [A public place](../../verbs.md#a-public-place), and what clients have to do is in [clients.md](../../clients.md#what-a-client-sees-of-marked-messages).

**Q974. If a file has both a `benign` mark and a sensitive one, which counts?** The highest mark counts otherwise. But a file in a public folder is public, whatever else has been said of it. If `classified` won, classified text could be written there. So `benign` wins for writing. What's read from there is still as sensitive as the other mark says. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q975. Should you have to ask for content even as the daemon's own user?** Q847 says that you'd ask with `--reveal`, so nothing shows by surprise. That's built for every client. So `meep tap` on a marked message now shows less than it did, and says once which option to add. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q976. What happens to `--where` on messages you can't see?** If a tap tested its condition on a hidden message, then whether the message appeared would say if the guess was right, and enough guesses would spell out a password. So the condition isn't tried on them, they aren't shown, and the tap says once that some were held back. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q977. Should `meep-mcp` be able to reveal anything?** What it returns goes to whoever runs the model, which is another machine unless the model is local. So `meep_tap` and `meep_state` never ask, and there's no option for it. A person can still use `meep tap --reveal`. *Recommendation: as built, unless you find that you need it.*

**Answer:** As recommended.

**Q978. How long does a module's saved state stay sensitive?** The level is saved with the state, as you agreed in Q951, and it only rises, because Meep can't tell which part came from which message. It goes back to `unmarked` when the pipeline starts again with nothing left in that module, or when you run `meep state clear`. A state machine keeps the highest level of any message that has moved it, until it's forgotten. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q979. What should happen when state becomes too sensitive for the other daemons?** Q854 says it needs `@clear` or `@state=local`. If everything reaching the module is that sensitive, it's an error as the pipeline loads. If only some might be, stopping the pipeline when one came would be worse than losing its standby. So copying that module's state stops, the followers drop what they had of it, and the log says so once. After a failover that module starts afresh, and the rest carry on. In a merged pipeline, counts that others had already merged stay with them. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q980. Should copying `delicate` state give a warning?** Sending a `delicate` message to another machine does (Q848). I left it out here, because the other daemons are in a group you set up yourself, each proves who it is, and the connection is always encrypted. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q981. What do lists say of a state machine that marked messages have moved?** Its name often comes from a message, such as a patient's or a customer's. So the list has its model, its state, its level and when it last moved, but no name. Hidden ones come last, in order of time, since their place in an alphabetical list would hint at the name. The daemon's log leaves the name out too when you forget one. In a Raft group, `Change` keeps its machines in the group's log, which every member has, so it needs `@clear` from `compromising` up. *Recommendation: as built.*

**Answer:** As recommended and built.

**The cost.** `ChainBenchmarks`, and `Enumerate` and `Expect` with and without saved state, run twice each, turn and turn about with step 6 on the same Mac, showed no difference beyond the noise, which was large that day. They use unmarked messages, and don't measure copying to another daemon.

## As built: step 8

Built 30 December 2026: trees without their words (Q935), the warning about agents (Q856) and the drawings (Q858). How to use them is in verbs.md, under [Learn](../../verbs.md#learn) and [Leaving the pipeline](../../verbs.md#leaving-the-pipeline-clear), and in [drawing-pipelines.md](../../drawing-pipelines.md).

### Trees

**Q982. Which trees keep hashes in place of words?** Every tree, wherever there's a vault, with nothing to write on the line. Without a vault, a tree keeps words as before. One from before the vault is changed over the next time it's used and saved, and Meep says so once, adding that older copies of the file still have the words. It's one way, since nothing can turn a hash back into its word. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q983. What if the key isn't there?** A tree with hashed words needs the vault it was made with. If it's on another machine, or the vault is gone, `Learn` and `Classify` give an error that says which, and leave the file alone; `Forget` can start it afresh. If the vault is there but can't be opened, a tree that has words carries on with words and says so, rather than stopping a filter that worked yesterday. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q984. Should there be a way to keep the words?** It would be for a tree you mean to move or share. None yet: taking `~/.meep/secrets` along works for a machine of your own. Sharing one with somebody else would show them the words, which is what this is meant to stop. *Recommendation: none until somebody asks.*

**Answer:** As recommended and built.

**Q985. What about merged trees?** With `merge = on`, the daemons add up counts for the same words, so all of them need the same key, and each vault has its own. Merged trees keep their words, and won't take in a file whose words are hashed. Q936's design for encrypted files has to settle how a group shares a key, and this could use the same one. *Recommendation: leave it for Q936.*

**Answer:** As recommended and built.

**Q986. Who may have such a key?** Any plugin can ask for a key for a purpose it names, with `context.OwnKeyAsync("tree words")`. It's worked out from a random value in the vault and the plugin's name, so no plugin can have another's. It needs no permission and no allow-list, since it opens nothing that anybody put in the vault. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q987. When is the passphrase asked for?** If the vault is locked with one, a pipeline with `Learn`, `Classify` or `Forget` now asks for it as it starts. The other choice was in the middle of a run, when nobody may be there. Unlike a pipeline that reads secrets, it starts all the same if there's no answer. *Recommendation: as built.*

**Answer:** As recommended and built.

**The cost.** 2,000 texts of 200 words each, the median of 7 rounds, with the same answers both ways:

| | Learn, words | Learn, hashed | Classify, words | Classify, hashed | The file |
|---|---|---|---|---|---|
| Mac | 41 µs | 52 µs | 66 µs | 78 µs | 598 KB, then 715 KB |
| Raspberry Pi 4 | 149 µs | 194 µs | 281 µs | 333 µs | the same |

So a Pi 4 still classifies about 3,000 such messages a second. `Meep2.Benchmarks trees` measures it.

### Agents

**Q988. When is there a warning?** As the pipeline loads, at a verb that declares `[FollowsInstructions]`, when text from outside reaches it, something `delicate` or above reaches it, and a line below it could send that to another machine. A line that would refuse it is an error already, so that isn't said twice. The provider of the model isn't counted as a way out, as that's what the verb's own `@clear` is for. Meep can't tell whether the verb remembers one message when it's given the next, so it warns even if the two never come together. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q989. How is it silenced?** By taking one of the three away: not sending from there, trusting the text with `@trust=all` where it comes in, or lowering what the verb makes on another line. `@lower` on the verb's own line doesn't count, since the text could ask for the details to be left in, and the warning says so. There's no modifier that only silences it. *Recommendation: none until a real pipeline needs one.*

**Answer:** As recommended and built.

MeepAgent's `Prompt` needs two small changes for this: `[FollowsInstructions]`, and to say where it sends (`IHasExit`). Until it has the second, it's taken to send unencrypted, so nothing `compromising` can go through it at all.

### Drawings

**Q990. What's drawn when the pipeline is refused?** The preview used to keep the last text that loaded, so a refused route could never be seen. A text that's refused only for how sensitive its messages are now has a graph of its own, which `meep lsp` gives with `current: false` and `builtFrom` as this version. The whole way is red, from what makes the messages sensitive to the line that would refuse them, and the reason is on hover. Edits from a drawing work on such a text too, so it can be put right from there. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q991. What marks a line?** `●` for compromising, `●●` for classified and `●●●` for grave, in the line's label, with the ones in use in the legend. A `delicate` line says so only on hover, as you agreed in Q858. Colour isn't used, since it already tells Taps, errors and refused ways apart. *Recommendation: as built.*

**Answer:** As recommended and built.

Synesthesia can draw both from the same two fields of a link, `level` and `refused`. It's a change of its own, for after this is merged.

## Proxies

Built 30 December 2026, on the branch `proxy-this-machine`. By Q848, a `compromising` message may go to a program on this machine without `@clear`, and unencrypted. But .NET asks a proxy for `localhost` as it does for anywhere else, and the proxy can be on another machine. With `http_proxy` set, `Send "http://127.0.0.1:9/x"` gave the whole message to the proxy, and nothing said so.

The same happened wherever Meep makes an HTTP request:

| What | What the proxy got |
|---|---|
| `Send`, `Fetch`, and a redirect to this machine | the message, or the address made from it |
| `Send "ws://…"` | a request to connect, then everything sent |
| `meep.fetch` in a script | the address |
| `meep-mcp`, reaching a pipeline's `Serve.MCP` | its bearer token, and each call |
| A pipeline or plugin from an `http://localhost` address | the request. It could also answer with a pipeline of its own, which `--dev` runs unsigned because it's "on this machine" |
| A NuGet feed on this machine | the request. It could answer with other packages, though one that isn't signed by a key you trust is refused without `--dev` |
| Telemetry to a collector on this machine | the spans and metrics |
| `meep` itself, over the daemon's socket | nothing, but its WebSockets failed with "No meep daemon is running" |

`meep://` was never sent through a proxy.

**Q992. What's kept from the proxy?** Every address that counts as this machine for `@clear`: `localhost`, names ending in `.localhost`, and the loopback addresses. `ProxyToOthers` asks `Exit.To` itself, so the two can't differ. It's asked for each request and each redirect, and otherwise leaves it to the usual proxy, so `no_proxy`, the system's settings and a proxy's password work as they did. It can't be turned off. Two limits:

- On Windows, if the system's settings give several proxies for an address, only the first is tried. .NET goes on to the next only for its own kind of proxy.
- A Git repository at `https://localhost` is read by libgit2, which has its own settings, so it may still go through a proxy. It's encrypted, and nothing of a message goes there.

*Recommendation: as built.*

**Answer:** As recommended and built.

**Q993. What about HTTP clients Meep doesn't make?** A plugin makes its own, and so does the telemetry exporter when it uses gRPC. So `meep` makes `ProxyToOthers` the process's usual proxy as it starts. A client that names a proxy itself still gets the one it named. A program that hosts pipelines with Meep's libraries isn't changed, as its usual proxy is its own business; there, only Meep's own clients are covered. It costs `meep run` nothing I could measure, and an idle daemon with no pipelines about 0.5 MB. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q994. Should a request held to public or private addresses use a proxy at all?** It did when I asked. With only `meep.network.send:public` or `:private`, the address is checked as the connection is made (Q313), and with a proxy that's the proxy's address, not the host's. I tried it with a proxy on this machine:

- With `:private`, `Fetch "http://example.com/feed"` was allowed, since the proxy is at a private address. So was `https://`, and a WebSocket. It got out to the internet, which `:private` is there to prevent.
- With `:public`, everything was refused, with a confusing reason: "127.0.0.1 is at 127.0.0.1, and the message may send only to public addresses there".
- With a proxy at a public address it should be the other way about: `:public` would allow a name that leads to a private address, if the proxy can reach it. I couldn't try that here.

*Recommendation: connect directly whenever a request is held to one kind of address, as `Send "meep://…"` does already. It's one line in `Reaching.Handler`. On a network where only the proxy can reach the internet, such requests would then fail, and the pipeline needs the host by name, as in `meep.network.send:example.com`. Looking the name up here before asking the proxy wouldn't do: the proxy looks it up again, and may get another answer.*

**Answer:** As recommended, and now built. `Reaching.Handler` uses no proxy when it's given a limit, so it holds for `Fetch`, `Send`, WebSockets and `meep.fetch`. [verbs.md](../../verbs.md#meeps-own-permissions) and [troubleshooting.md](../../troubleshooting.md) say what to do where only a proxy reaches the internet, and [writing-verbs.md](../../writing-verbs.md) tells plugins to do the same.

**Q995. Should plain `http://` to another machine still go through a proxy?** Yes, I think. The proxy can read it, but so can anyone on the way, which is why it already counts as unencrypted: from `compromising` up it's refused, whatever `@clear` says. I tried that too, and the proxy wasn't asked. An `https://` request, cleared or not, shows the proxy only the host and the port. *Recommendation: leave it, as [verbs.md](../../verbs.md#fetch) now says what a proxy can read.*

**Answer:** As recommended.

## Replies from plugins

Built 31 December 2026, on the branch `client-exit`. The rules for where a reply goes (Q967) were in `Served.To`, which is internal and takes ASP.NET's `HttpContext`. MeepAgent's `Serve.MCP` serves with .NET's `HttpListener`, so it had to copy them, and the copy already differed a little: it doesn't take a proxy's `wss` as encrypted. Now they're in the SDK, as `Exit.ToClient`, and `Served.To` calls it.

The rules are the same, but for the answers to Q1002, Q1003 and Q1008 and one mistake I found and fixed. .NET calls `127.0.0.2` a loopback address, but not `::ffff:127.0.0.2`, which is how it looks to a server listening on IPv6 and IPv4 at once. So a proxy that connected from there was taken for a client on this machine, whatever its headers said. The address is now turned back to IPv4 before it's checked.

**Q1001. Is `Exit.ToClient(address, encrypted, header)` the right shape?** It takes the client's `IPAddress`, whether the connection is encrypted, and a function that looks up a header, so it depends on no web server. A lease gives its `Exit` in one line:

```csharp
public Exit Exit { get; } = Exit.ToClient(request.RemoteEndPoint?.Address, request.IsSecureConnection, name => request.Headers[name]);
```

You prefer a named value to `null`, but here the address may be null, and so may what the lookup returns. That's what `HttpListener` and ASP.NET give, so a named value would only make each caller translate. A null address means another machine. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q1002. Should other headers count as a proxy's?** Only `Forwarded` and `X-Forwarded-For` did when I asked. A request from a loopback address with just `X-Forwarded-Proto`, `X-Forwarded-Host`, `X-Real-IP` or `Via` was taken for a client on this machine, so a `compromising` reply went out without `@clear`, perhaps to the internet and unencrypted. It isn't far-fetched:

- [Envoy](https://envoyproxy.io/docs/envoy/latest/configuration/http/http_conn_man/headers) sends `X-Forwarded-Proto` to an HTTP/1.1 server, but adds to `X-Forwarded-For` only if `use_remote_address` is on.
- `Via` is the one header that [HTTP's standard](https://www.rfc-editor.org/rfc/rfc9110.html#section-7.6.3) says a reverse proxy must add.

Only a proxy has a reason to send any of these. If one on this machine passes on a request from this machine too, the cost is that the reply needs `@clear`, as it does with `X-Forwarded-For` now. Whether the connection is encrypted would still go by `Forwarded` or `X-Forwarded-Proto`, so behind a proxy that sends only `Via`, nothing `compromising` could be sent. A proxy that adds none of them, as nginx does unless it's told to, still can't be told from a client here. *Recommendation: count all four. It's one line in `ProxyHeaders`, and the tests and docs that go with it. `meep-mcp`'s gateway passes a proxy's headers on by name, so its list would have to match.*

**Answer:** As recommended, and now built. The MCP gateway [copies the same six](#clients-of-the-mcp-gateway).

**Q1003. What if a proxy on another machine says its client came by plain `http`?** Its headers weren't looked at when I asked, since the client is on another machine either way. But if the proxy reached Meep by `https`, the reply counted as encrypted, though the proxy had just said that the last part of the way wasn't. With `@clear=compromising`, it went out. *Recommendation: count the reply as encrypted only if the connection is, and the proxy's headers, if there are any, say `https` too. Someone whose proxy adds `X-Forwarded-For` without `X-Forwarded-Proto` would then have to add that, as they do for a proxy on this machine.*

**Answer:** As recommended, and now built. It goes for a client whose address isn't known, too.

## Clients of the MCP gateway

Built 31 December 2026, on the branch `mcp-client-place`. `meep-mcp pipelines` calls each pipeline's `Serve.MCP` from this machine, over one connection that all its clients share. With `--http` and a reverse proxy in front, those clients can be on other machines, but the gateway dropped the headers in which the proxy says so. So `Serve.MCP`, which has the same rules as `Listen` (Q967), took them all to be on this machine. A `compromising` answer could go to another machine without `@clear`, or over a connection that isn't encrypted.

**Q1004. How does a pipeline learn where a client of the gateway is?** The gateway copies the proxy's headers onto that client's calls, word for word, and adds nothing for a client on this machine or over stdio. So the rules stay in one place, the pipeline: it judges a client as if the proxy had called it directly.

- **It's done for each call,** though the connection is shared. `CallerPlace` keeps the place in an `AsyncLocal`, set as each request comes in, and an HTTP handler reads it as each call goes out. That relies on the MCP library sending a call from the flow that asked for it. It does, in version 2.4.1: a test has 48 calls from 24 clients waiting at once, and each says where its own client is.
- **If the place is ever lost,** as it might be if the library changed, the call says `Forwarded: for=unknown`. A pipeline takes that as another machine with no encryption, so what goes wrong is that an answer is refused.
- **The headers it copies have to match those that show a proxy to the pipeline.** Those are `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, `X-Real-IP` and `Via`, by your answer to Q1002. A test checks that each one is passed on, and shows a proxy to the pipeline.

I also tried it with the real `Serve.MCP`, from MeepAgent's branch `serve-mcp-sensitivity`. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q1005. Where is the client when the gateway asks for the list of tools?** It asks each pipeline once, as it starts, and shows every client what it got. With `--http` some of those clients may be elsewhere, so it asks as for a client that could be anywhere. That matters if `meep mark` has the tools file as `compromising`: `Serve.MCP` then lists it only for clients on this machine, so it refuses, and the gateway stops, saying which pipeline it was. That happens even if all the gateway's clients turn out to be here. Asking as this machine would show the file to clients elsewhere. The gateway could ask again for each client, and show each only what it may see, but that's a lot of work for something rare. *Recommendation: as built.*

**Answer:** As recommended and built.

**Q1006. What about clients that nothing shows to be elsewhere?** An SSH tunnel to the HTTP address adds no headers, `ssh pi meep-mcp pipelines` is stdio like any other, and a proxy may add none. `Listen` has the same limit (Q967). The gateway could have an option, such as `--clients=elsewhere`, to have every client counted as on another machine. *Recommendation: not yet. [meep-mcp.md](../../meep-mcp.md#where-a-client-is) says what to do instead: `@clear=delicate` on the `Send`. The option would be a few lines if someone needs it.*

**Answer:** As recommended.

**Q1007. And a pipeline on another machine, with a proxy of its own?** That proxy may replace these headers with its own, as nginx does with the usual settings. The pipeline still knows that the client is elsewhere, but `https` then speaks only for the connection from the gateway. If the client reached the gateway by plain `http`, a `compromising` answer with `@clear` would cross that part unencrypted. The gateway could refuse such a client's calls to pipelines on other machines, but it doesn't know how sensitive an answer is, so it would have to refuse them all. *Recommendation: leave it, and have the docs say to let clients in only by `https`, as they now do.*

**Answer:** As recommended.

**Q1008. Should a client be believed when it says its own connection is encrypted?** `Forwarded` is read before `X-Forwarded-Proto` (Q967), and nginx passes on a `Forwarded` header that a client sent. So a client that connects by plain `http` can send `Forwarded: for=me;proto=https`, and its connection counts as encrypted, though nginx says `http` in `X-Forwarded-Proto`. It can't pass for a client on this machine that way. This was true of `Listen` too, and I hadn't changed it when I asked. The docs for the gateway now say to have the proxy remove `Forwarded`. *Recommendation: count the connection as encrypted only if each of the two headers that's there says `https`. The gateway needs no change, as it passes both on.*

**Answer:** As recommended, and now built, in `Exit.ToClient`, which `Served.To` goes by (Q1001). MeepAgent's `McpExit`, a copy of the rules as they were, needs it too, until `Serve.MCP` uses the SDK's.

**Q1009. At which levels isn't a proxy's word good enough?** You asked whether `grave` still stops when Meep takes a proxy's word that the client's connection is encrypted, since at that level neither its word nor its being there at all is tolerable. It does. `Clearance` refuses a `grave` message before it looks at where it would go, so no header matters, and it isn't sent to a program on this machine either. I checked that through the gateway, with the real `Serve.MCP`. Meep can't help with what comes in: a tool's argument has been through the proxy and the gateway before a pipeline can mark it.

A `classified` reply does take the proxy's word, given `@clear=classified` on its line and `meep.sensitivity.send:classified`. It could be refused whenever there's a proxy instead. *Recommendation: leave it, since someone has to write `@clear=classified` on that line.*

**Answer:** Only `grave` should have that requirement. So nothing changes.

## What it won't do

- **Notice what's sensitive.** Nothing is marked unless a line, a verb, a setting or `meep mark` marks it.
- **Follow text out of Meep.** A file, a table or another program's copy has no level, unless you've marked where it is.
- **Stop someone who means harm.** A plugin is trusted code and can ignore the level. An author can leave the mark off. It's there to prevent slips.
- **Hide that a message exists.** Counts, types, times and IDs are still shown.
- **Make text from outside trustworthy.** That's `@trust`, and the two don't affect each other.
