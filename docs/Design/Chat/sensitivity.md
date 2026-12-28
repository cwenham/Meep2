# Sensitivity: how bad it would be if a message leaked

Written 24 December 2026, on the branch `sensitivity` from `main` at 2497ba4. Questions are numbered from Q835. Nothing is built yet: I'll build to your answers. Please answer inline.

## The problem

Meep knows where a message's text came from, and `@trust` limits what it may choose. It doesn't know what the text would do if it got out. So it treats a chat log with a password in it as it treats a timer's tick: the text can go into an error, the daemon's log, a trace, a file in a public repository or a request to another machine, and nothing says a word.

You suggested marking messages with a level, and letting the level set the defaults:

| Level | Name | For | Examples |
|---|---|---|---|
| 0 | Benign | Nothing sensitive at all | A bus timetable, a tick |
| 1 | Sensitive | Low-threat personal details | Names, email addresses |
| 2 | Compromising | High-threat details | API keys, passwords, phone numbers, personal photos, chat logs |
| 3 | Classified | "Your eyes only", catastrophic if leaked | Medical histories, unpublished vulnerabilities, root key passwords, trade secrets |
| 4 | Dangerous | Could endanger a life | The whereabouts of dissidents |

This document uses your names until you've answered Q836.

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

I'd make "unmarked" a level of its own, between benign and sensitive:

```
benign < unmarked < sensitive < compromising < classified < dangerous
```

- **What it means:** nobody has said. Mixing a benign message with an unmarked one gives unmarked.
- **How it's treated:** as messages are today, except where a new verb can choose better. `Edit` would hide text in its errors unless the message is benign.
- **It's never `null`.** Every message has a level, in Meeplang and in C#. *(Changed 28 December, after you brought up Hoare's "billion dollar mistake". I had `msg.Sensitivity` as `null` for an unmarked message.)*
- **In a condition,** it compares like any other level. `Where msg.Sensitivity < compromising` lets an unmarked message through, as the defaults in Q848 do. `Where msg.Sensitivity == benign` is the strict test, and `== unmarked` finds what still needs a mark.
- **On a line,** `@sensitivity=unmarked`, `Mark unmarked` and `@lower=unmarked` are errors, since each has to say something. `@clear=unmarked` is allowed, for a destination that takes nothing marked sensitive or above.
- **In C#,** it's an ordinary enumeration with `Unmarked = 0` and `Benign = -1`, so a level nobody set is unmarked and never benign. Your 1 to 4 stay as they are. Pipelines never see the numbers.

With `null`, a test and its opposite could both miss the same message. In Meeplang today, a missing value fails both `level < 2` and `level >= 2`, and passes both `not (level < 2)` and `not (level >= 2)`. So `Where msg.Sensitivity >= compromising` leading to a quarantine would have skipped unmarked messages without a word, and `not (…)` round the same test would have caught them. *Recommendation: a level called `unmarked`, and no `null`.*

**Answer:**

**Q836. The names.** Two of them could mislead:

- **"Sensitive"** is a level and also the name of the scale, so "is it sensitive?" has two meanings. `personal` would say what level 1 is for.
- **"Dangerous"** could be read as unsafe to open, as a virus is. `grave` is about the harm done.

The others are clear. Lines would take the names and not the numbers, as `@sensitivity=2` says nothing to a reader. *Recommendation: `benign`, `personal`, `compromising`, `classified`, `grave`.*

**Answer:**

**Q837. What a new message inherits.** The highest level among all its parents, whatever it was made for: replies, errors, batches, scripts' results, counts. A `Batch` of a thousand benign messages and one classified is classified.

That includes messages made later from ones that have finished, such as `Expect`'s `Missing`, which don't inherit deadlines or leases. They still say something about the original, so they'd inherit its level. *Recommendation: as described.*

**Answer:**

### Marking

**Q838. Marking what a module makes: `@sensitivity=`.** It takes one level, and applies to what the module makes and its errors. It only raises. If the message was made from something higher, the higher level stays, and `meep check` points out a line where that would always happen.

On a module that only passes messages on, such as `Where` or `Save`, it's an error at load, as `@trust` is there (Q366). *Recommendation: as described.*

**Answer:**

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

**Answer:**

**Q840. Verbs that know the level themselves.** An attribute on an inflection, `[Sensitivity(…)]`, would be the default for what it makes, as `[Untrusted]` is for trust. A line's `@sensitivity=` could only raise it. A plugin for a mailbox, health data or a camera would declare one.

I wouldn't put it on any of Meep's own verbs yet. `Fetch` and `Read` can't know, and marking every HTTP request that has a cookie would mark nearly all of them. *Recommendation: the attribute, used by plugins only for now.*

**Answer:**

**Q841. Folders that are always sensitive.** Text saved to a file loses its mark, and it's easy to forget the mark on the line that reads it back. The daemon's and your own settings could name folders:

```
sensitive-files = "compromising ~/.claude/projects/**, classified ~/Medical/**"
```

`Read`, `Fetch` and `Watch` would then mark what they make from those files in every pipeline. *Recommendation: yes, but after the rest is working.*

**Answer:**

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

**Answer:**

**Q843. The original, through `fam`.** Below a lowered message, `fam.Render.Text` is still the original. What's made from it there would carry the lowered level, which would be wrong.

I'd refuse it: working out `fam.X` fails if X is more sensitive than the message it's asked of. `fam?.X` fails too, since `null` would hide the mistake. `Record` with `family=full` and `Send` to `meep://` would keep such ancestors as stubs, without content. This replaces most of Edit's Q828.

It gets in the way of one real case. The cookbook's recipe saves to a path made from `fam.Transcript.project` and `fam.Transcript.file`, and `Transcript` holds the whole chat. So a line could name the members it needs:

```
Save "{fam.Transcript.project}/docs/AgentChats/{fam.Transcript.file}" @expose="fam.Transcript.project fam.Transcript.file"
```

`@expose` is a promise that those members are fit for the message's level, so it needs the same permission as `@lower`. *Recommendation: refuse, with `@expose` for named members.*

**Answer:**

**Q844. Who may lower.** Raising needs no permission. Lowering would need a new one, `meep.sensitivity.lower`, scoped by the highest level it may lower from, as in `meep.sensitivity.lower:compromising`. Your own pipelines hold it up to classified, as they hold Meep's other permissions. One that someone else wrote holds what its credential and `#holds` say.

`@trust` wouldn't narrow it, since the line chooses the level and the message doesn't. *Recommendation: as described.*

**Answer:**

### Errors, logs and taps

**Q845. What's hidden.** From level 1 up, an error's text is left out wherever it leaves the pipeline by itself: the log, `meep run`'s output, traces and the daemon's list of problems. It would say this:

```
error from Save #2, on a compromising message (01a2a974-…): IOException. Its text is hidden, as it may quote the message.
```

The `ErrorMessage` itself keeps its full text. It's a message like any other, with the level it inherited, so an `@errors` branch can still handle it under the same rules.

Hiding all the text loses the useful part too: "Read-only file system" quotes nothing. So a module could give a second text that's safe to show, and I'd write those for the core verbs over time. A plugin that knows nothing of this is hidden whole, which is the safe way round. *Recommendation: as described.*

**Answer:**

**Q846. Showing it while debugging.**

- **`meep run --reveal=compromising`** shows errors up to that level, for that run.
- **`reveal = sensitive`** under `defaults` does it for a pipeline whenever it runs.
- **Level 4 is never shown,** whatever is written.

A daemon's log can be read by more people than your terminal, so in a hosted pipeline `reveal` needs `meep.sensitivity.reveal`, scoped by level. *Recommendation: as described.*

**Answer:**

**Q847. Taps, Synesthesia and MCP.** A tap would show a marked message's type, ID, time and level, with its content hidden. A client that holds `meep.sensitivity.reveal` for the level sees the content, except at level 4. You, on your own machine, hold it up to classified, and would ask for it with `meep tap --reveal=…`, so that it isn't shown by surprise while sharing a screen.

This changes what a client with only `meep.daemon.observe` can see, and goes part of the way to closing I3. *Recommendation: as described.*

**Answer:**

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
- **The warning at level 1** goes away once the line has `@clear=sensitive`.
- **A file already there** keeps the permissions it has. If others can read it, the pipeline gets a warning.

*Recommendation: as in the table.*

**Answer:**

**Q849. `@clear=`, and when it's needed.** It's written on the module that writes or sends, and says the most sensitive message that destination may have. It doesn't change the message.

What matters is what the module would let out, not only what triggered it. `Fetch "https://example.com/feed"` under a compromising message tells the other end nothing about it. `Fetch "https://example.com/?who={msg.Name}"` does. So a parameter counts only if it was worked out from `msg` or `fam`, as with `@trust` and a target written in full (Q372).

A script that can use the network could send anything it's given, so a `Run` whose `holds=` lists `meep.network.send` needs `@clear` whenever its message does. *Recommendation: as described.*

**Answer:**

**Q850. The permission for level 3.** `@clear` is written by the pipeline's author. For level 3 going off the machine, I'd also want whoever vouches for the pipeline to agree, with `meep.sensitivity.send:classified`. Your own pipelines hold it. Someone else's wouldn't, unless its `#holds` asks and its credential grants it. *Recommendation: as described.*

**Answer:**

**Q851. Level 4.** You said an author can't override its safeguards. Nothing in the pipeline's text can enforce that by itself, since the author can change the text, including the line that marks the message. What Meep can do is make sure that nothing written in a pipeline, `defaults` or a command's options clears or lowers a message once it's marked.

- **First version:** a level 4 message can be filtered, counted, transformed and dropped. It can't be saved, sent, shown or lowered at all.
- **Later:** a credential that names `meep.sensitivity.send:dangerous` for one destination, issued by an authority you trust, could clear it. It would have to be granted by name, so your own pipelines wouldn't hold it automatically. Two people's approval would be a natural next step.

The first version makes level 4 of little use except as a stop. That seems the right way to start, as loosening it later breaks nothing. *Recommendation: as described.*

**Answer:**

**Q852. Checking at load.** The loader already works out which types reach each module, and could work out the highest level the same way. Then `meep check` can say before anything runs:

```
chats.meep(9,5): error: What reaches Send is compromising, from Fetch on line 3, and Send isn't cleared for it. Take the details out with Edit and @lower, or write @clear=compromising if example.com may have them.
```

It's an error when the message is always at that level, and a warning when a `Mark … where` only might make it so. The runtime checks each message either way, as levels also come from plugins, other daemons and recordings. *Recommendation: as described.*

**Answer:**

### Keeping and moving messages

**Q853. Recordings and other daemons.** Each message would be written with its level, and each ancestor with its own. The layout's version goes up, so an older Meep refuses the file instead of losing the level. Recordings made before then would be read as unmarked.

Over `meep://`, the level travels with the message, and the receiving pipeline applies the same rules. Its `Listen` can raise it with `@sensitivity`. A daemon that doesn't know about levels can't be sent to, which costs nothing while there are no installs to break. *Recommendation: as described, before the first release.*

**Answer:**

**Q854. Saved state.** Messages waiting in a `Batch` or `Zip` are written to state files so they survive a restart. Those files are Meep's own and private to you.

- **Up to level 3:** saved as now, with the level.
- **Level 4:** kept only in memory, so a restart loses it, and the pipeline warns when it loads.
- **Standby and merging** copy state to other machines. A module that could hold level 2 or above would need `@clear` for that, or `@state=local` to stay at home.

What a module keeps that isn't a message has no level. `Learn`'s trees hold words from what they were taught, for one. The docs would say so. *Recommendation: as described. Encrypting state is worth its own design later.*

**Answer:**

**Q855. SQLite.** A row comes back from `Query` unmarked, like a file. `Insert` could store the level in a column of its own, and `Query` could read it back. But a query that joins or sums rows has no single level to give, and a hidden column in your own table would be a surprise. *Recommendation: no column. Write `@sensitivity=` on the `Query`, and say so in the docs.*

**Answer:**

### Beyond this

**Q856. Agents.** The riskiest pipeline an agent can be in has three things together: text from outside, sensitive data, and a way to send. Text from outside can then talk the model into sending the data. Meep would know all three when a pipeline loads: `[Untrusted]`, the level, and the outlets below. `@clear` already stops the data at the outlet. A warning could also say that the three meet, and where. *Recommendation: yes, after Q852, for modules that declare they follow instructions, as `Prompt` would.*

**Answer:**

**Q857. Who may see it.** A level says how bad a leak would be, not who a message is for. Your doctor and your business partner might each be cleared for level 3, but not for the same things. Labels such as `classified/medical` would cover that, with more to learn and to get wrong. `@clear` on each destination does most of the job, since the author decides line by line. *Recommendation: leave it out, but refuse `/` in a level's name so there's room for it.*

**Answer:**

**Q858. Showing levels.** The editor's hover and `meep check --verbose` would give the highest level at each module. In the graph preview and Synesthesia, a line's label could carry a small mark from level 2 up, and a refused route would be drawn in red. *Recommendation: hover and `meep check` first, then the drawings.*

**Answer:**

## What it means for Edit

- **Q826 (errors):** `Edit` would hide the pattern, the match and the text unless the message is benign, by Q835 and Q845.
- **Q828 (the original in the family):** replaced by Q843.
- **The recipe:** `@sensitivity=compromising` on its `Fetch`, `@lower=benign` on `Edit`, and `@expose` on `Save` and on the `WriteLine` below it. If `Edit` were taken out by mistake, though, the chats would still be saved, as level 2 is allowed on disk and Meep can't tell that a folder is in a public repository. Q859 is about that.

**Q859. Limiting a destination.** `@clear` only loosens. The recipe needs the opposite: a `Save` that takes nothing above benign, so that the chats can't be written if `Edit` is missing. `@clear=benign` could mean that, if `@clear` sets the limit both ways, below the default as well as above it. Unmarked messages would be refused there too. *Recommendation: yes, `@clear` sets the limit exactly.*

**Answer:**

## Order of work

Each step has its own tests, and the documentation for what it adds.

1. **The level on a message.** `Sensitivity` in the SDK, what's inherited in `Stamper`, the new layout for recordings, state and `meep://`, and comparing `msg.Sensitivity` with a level's name. A benchmark before and after, on the message path. Tests: every way of making a message, `EmitLater` included.
2. **Marking.** `@sensitivity`, `Mark` and `[Sensitivity]`.
3. **Errors, logs and traces** (Q845, Q846). Tests: a marked text is searched for in the log, the traces and the API's replies, and isn't there.
4. **Lowering.** `@lower`, its permission, `fam` and `@expose`. `Edit` can be built from here.
5. **Leaving the pipeline.** `@clear`, the defaults in Q848, level 4, and the checks at load.
6. **Taps and clients** (Q847), then state on other machines (Q854).
7. **Later:** folders in settings, agents, and the drawings.

Steps 1 to 3 should come before the first release, because they change file formats and the wire. I'd aim to have step 5 in as well, since it makes pipelines stricter than they were.

## What it won't do

- **Notice what's sensitive.** Nothing is marked unless a line, a verb or a setting marks it.
- **Follow text out of Meep.** A file, a table or another program's copy has no level.
- **Stop someone who means harm.** A plugin is trusted code and can ignore the level. An author can leave the mark off. It's there to prevent slips.
- **Hide that a message exists.** Counts, types, times and IDs are still shown.
- **Make text from outside trustworthy.** That's `@trust`, and the two don't affect each other.
