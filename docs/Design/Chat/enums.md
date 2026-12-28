# Enums: naming one of a set of choices

Written 28 December 2026, on the branch `enums` from `main` at abf398d. You asked for enums to go in `ToDo.md` when `Watch` was designed (Q469 in [watch.md](watch.md)), and `sensitivity.md`'s levels (Q835, on the branch `sensitivity`) now need them: `Where msg.Sensitivity < compromising`. Questions are numbered from Q920. As usual, I've built to my recommendations so there's something to try, and will change what you answer differently. Please answer inline.

## The problem

Parameters could already take one of a set of choices by name, as in `mode=append`. Expressions couldn't:

- **A choice had to be text,** so `Where msg.Event == "Delted"` loaded and was never true.
- **A C# enumeration's value could hardly be compared at all.** `msg.Created.DayOfWeek == 'Monday'` was refused, and `msg.Created.DayOfWeek < 'Friday'` loaded, then failed for every message.
- **Text has no order of its own.** Severities or levels kept as text could only be compared alphabetically.

## What it looks like

```
Watch "~/notes"
    Where msg.Event != deleted
        Fetch

Interval 1d
    Enumerate "Root Certificates" all=true
        Audit
            Where msg.Severity >= weak
                WriteLine "{msg.Severity} {msg.Check}: {msg.Subject}"
```

A name that isn't a choice stops the pipeline loading:

```
notes.meep(2,24): error: delted isn't one of FileEventKind's choices: found, created, changed, deleted. Did you mean 'deleted'?
```

An enumeration is written in C#, by whoever writes the message type, or [in the pipeline itself](#a-pipelines-own-choices-q927). Meeplang finds out what a C# one is from the member it's compared with.

## Questions

**Q920. Where a bare name works.** Beside a value that's an enumeration's, on either side of `==`, `!=`, `<`, `<=`, `>` or `>=`, and after `??`, as in `msg.Before ?? unknown`. The other side is what says which enumeration it is, so there's no need to write `FileEventKind.Deleted`. Anywhere else a bare name is still an error, now with a hint: "There's no constant called open. If it's text, put it in quotes."

**Answer:** Agreed.

**Q921. Case, and quotes.** Any case works, as with parameters, and so does text in quotes, so pipelines with `msg.Event != "Deleted"` still work. The docs and the editor write choices bare and in lower case. Quoted text is checked at load too, as is a constant that holds text. After `??`, though, quoted text stays text, since `msg.Before ?? 'nothing yet'` is something to show.

**Answer:** Agreed.

**Q922. A constant with the same name.** The constant wins: with `const weak = "broken"`, `msg.Severity >= weak` means broken. Then a choice added to a later version of Meep or a plugin can't change what a pipeline already says. `'weak'` in quotes is always the choice.

**Answer:** Agreed.

**Q923. Order.** `<` and its relations go by the order of the numbers behind the choices, which is the order they're declared in unless their author gives them numbers. Days of the week are the one exception (Q929). Every enumeration has an order, sensible or not, so `msg.Event < deleted` is allowed though it means little. An attribute could say which ones are meant to be ordered, but it would be one more thing for a plugin's author to forget. The numbers themselves never show: comparing a choice with one is an error.

**Answer:** Agreed.

**Q924. The editor.** Completion offers the choices after a comparison. While a line is being written, the editor may not know which type `msg` is, so it offers those of every message type with a member of that name, and says whose they are.

**Answer:** Agreed.

**Q925. Text that arrives with a message.** Comparing a choice with text from JSON or a request, as in `msg.Created.DayOfWeek == msg.Query['day']`, reads the text as a choice when each message arrives. Text that names none isn't equal to any. Ordering against it is an error for that message, as with text and a number.

**Answer:** Agreed.

**Q926. Which of Meep's own members changed.** Two were text and are now enumerations:

- **`FileEvent.Event`:** `Found`, `Created`, `Changed`, `Deleted`.
- **`AuditFinding.Severity`:** `Notice`, `Weak`, `Broken`, from the least. It was lower-case text, so `{msg.Severity}` now shows `Broken` and not `broken`, as every other choice shows with its C# name.

Scripts, templates, JSON, recordings and SQL tables still have a choice as its name, as text. There, the case matters: a Lua script compares with `"Deleted"`. Recordings made by 2.0.74 replay in this version, and a `FileEvent` the other way too.

**Answer:** Agreed.

**Q927. Declaring one in a pipeline.** Something like `choices Stage = draft, review, final` would give order to text from JSON. I haven't built it. `Where msg.stage == 'draft'` does for equality, a state machine covers things that move through stages, and nothing has needed the order yet. I'd wait for a pipeline that does.

**Answer:** I think it should be built now. The syntax you've proposed is good.

**Q928. A choice this version doesn't know.** Not changed, but worth settling before the sensitivity levels. When a recording or a daemon with a newer version sends a choice that this one's enumeration doesn't have, the message is read with the choice whose number is 0, and nothing says so: a new kind of `FileEvent` would arrive as `Found`. For a severity or a sensitivity level, that could quietly make something serious look harmless. I'd have the message come back as one that couldn't be read, with the reason, as already happens when a message's type can't be made.

**Answer:** Agreed. The message should return as unreadable.

**Q929. Days of the week.** You asked, on 28 December 2026, whether comparing days would do what the author expects, whichever day their week starts on. It didn't. .NET numbers the days from Sunday, so `msg.Created.DayOfWeek < friday` was true on a Sunday, and `>= saturday` wasn't, even though a pipeline's weeks start on Monday unless `week-start` says otherwise (Q789). As built now, days are ordered from `week-start`:

| | Weeks from Monday (the default) | `week-start = sunday` |
|---|---|---|
| `< friday` | Monday to Thursday | Sunday to Thursday |
| `>= saturday` | Saturday, Sunday | Saturday |
| `>= monday and … <= friday` | Monday to Friday | Monday to Friday |
| `== sunday` | Sunday | Sunday |

- It's the same for a day that may be null, one compared with text that arrives with a message, a condition on a book's items, and `meep tap`'s `--where`, which takes the pipeline's own week.
- Changing `week-start` while a pipeline runs now reaches its modules. That includes an `Interval` that counts in weeks, which kept the old day before. As when a constant changes, every module is offered its parameters again, and one that can't take them is made again.
- A day is still UTC's, since `msg.Created` is. For the day where the daemon is, write `msg.Created.ToLocalTime().DayOfWeek`.

**Answer:** Agreed.

## Built after your answers

Your answers to Q927 and Q928 asked for two things, and both are built. They raised three more questions.

### A pipeline's own choices (Q927)

```
choices Stage = draft, 'in review', final

Read "articles.json"
    Extract "$.articles[*]"
        Where msg.stage >= Stage['in review']
            WriteLine "{msg.title} is at {msg.stage}"
```

The line goes where `const` goes, and in files brought in with `#include`. A name that isn't one word, or that Meeplang already uses, goes in quotes. [expressions.md](../../expressions.md#declaring-your-own) has the rest.

**Q930. Are you happy with how a declared choice is written in an expression?** You agreed the declaration, but not this part. As built, there are three ways, since JSON's text can't say which set it belongs to:

| Write | For |
|---|---|
| `msg.stage == draft` | The usual case. If two sets have a `draft`, the pipeline doesn't load, and the error asks for `Stage.draft` or the other |
| `Stage.draft`, `Stage['in review']` | Saying which set, or a name that needs quotes. It works in a `const` and a template's argument too |
| `Stage[msg.stage] > Stage[msg.was]` | Two texts from messages. Without `Stage[…]` round at least one, they'd be compared by the alphabet, as text always is |

I recommend keeping all three.

**Answer:** Okay, keep all three.

**Q931. Should `msg.stage >= 'final'`, with the choice in quotes, be an error?** With a C# enumeration, quotes make no difference (Q921). Here they do: both sides are text, so it would go by the alphabet, and quietly give the wrong answer. As built, it's an error at load that says to write `Stage['final']`, whenever the text is one of a declared set's choices. `==` and `!=` with quotes still compare text, case and all, since that text might have nothing to do with the set. I recommend keeping the error.

**Answer:** Keep the error.

### A choice this version doesn't know (Q928)

A message with one is now unreadable: it comes back as a stub with its ID, time and family but no content, as one whose type can't be made always has. The reason goes with it: "FileEvent couldn't be read: it has a FileEventKind of renamed, which this version doesn't know". `Replay` already said so in the pipeline's log, and a `meep://` Listen now does too. Before, it passed stubs on and said nothing.

**Q932. Is a stub and a line in the log enough, or should an unreadable message be an error as well?** As built, the stub goes on down the pipeline, where most modules can do nothing with it: a `Where` that reads one of its members fails, and that's an error `@errors` can catch. An `ErrorMessage` from the Replay or Listen itself would reach `@errors` however the pipeline is written, but one old daemon among new ones could produce a great many. I recommend leaving it as it is until the sensitivity levels, where an unreadable level may need to stop a message rather than let it by.

**Answer:** Okay, leave it until later.

## As built

- **`Choices`** ([Choices.cs](../../../src/Meep2.Meeplang/Compilation/Choices.cs)) reads and lists an enumeration's choices, for expressions, parameters, `week-start` and `meep verbs` alike. It holds types weakly, so a plugin can still be unloaded.
- **The binder** (`ExpressionBinder.Comparison`) binds the side that isn't only a name or text first, then reads the other as a choice of its type. Two choices compare as whole numbers, with no boxing.
- **Templates:** a name beside an operator inside a `template` is no longer taken for a module of that name, so `Where msg.Event == deleted as deleted` works in one.
- **`DeclaredChoices`** ([DeclaredChoices.cs](../../../src/Meep2.Meeplang/Compilation/DeclaredChoices.cs)) makes each `choices` line into a real .NET enumeration, so everything above works on it unchanged. The same line gives the same type each time a pipeline is loaded or changed, and one no pipeline uses any more can be unloaded. Changing a `choices` line in a running pipeline offers every module its parameters again, as changing a constant does.
- **The editor** colours the line, offers a set's names after `Stage.`, and offers all the declared choices beside a member it knows nothing about.
- **`meep tap --where`** can't use declared choices, as it can't use constants.
- **The warnings `Where` gives** work as before: if a choice is misspelt for only one of the types that reach a `Where`, it warns that it drops them all, and why.
