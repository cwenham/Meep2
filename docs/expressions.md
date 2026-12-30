# Parameter expressions

Every value written in a pipeline is an expression: a module's positional value, its `name=value` parameters, the `name = value` lines under it, and `const` declarations. Most are plain values (`500ms`, `"examples/science.txt"`), but they can also read the message, do sums, compare things and fill in text.

```
const Limit = 30

Listen "http://127.0.0.1:8080/departures/"
    Where msg.minutesAway < Limit and not msg.cancelled
        Send text="The {msg.route.name} is {msg.minutesAway} min away, due {msg.due:HH:mm}"
```

This reference is written from the parser and compiler in `src/Meep2.Meeplang` (`Parsing/ExpressionParser.cs`, `Parsing/TemplateParser.cs`, `Compilation/ExpressionBinder.cs`, `Compilation/Dynamic.cs`, `Compilation/Numbers.cs`), as of 1 December 2026. For the verbs and their parameters, see [Verbs and inflections](verbs.md); for how a verb takes an expression, see [`Computed<T>`](writing-verbs.md#computedt-values-worked-out-for-each-message).

## Contents

- [At a glance](#at-a-glance)
- [Values](#values)
- [Names](#names)
- [Members, indexes and calls](#members-indexes-and-calls)
- [Operators](#operators)
- [Numbers](#numbers)
- [Text and templates](#text-and-templates)
- [Conditions](#conditions)
- [When an expression is worked out](#when-an-expression-is-worked-out)
- [Types: checked at load, or when a message arrives](#types-checked-at-load-or-when-a-message-arrives)
- [How a value becomes a parameter](#how-a-value-becomes-a-parameter)
- [Scripts](#scripts)
- [Conditions outside a pipeline](#conditions-outside-a-pipeline)
- [Not in the language](#not-in-the-language)

## At a glance

| Write | Meaning |
|---|---|
| `42`, `3.75`, `-1` | Numbers, exact decimals |
| `250ms`, `5s`, `1h30m`, `00:00:05` | Durations |
| `512KB`, `1MB`, `1.5GB` | Sizes, as whole numbers of bytes |
| `"Tick {msg.Count}"` | Text, with `{…}` holes filled in |
| `'C:\temp\{raw}'` | Raw text: no escapes, no holes |
| `true`, `false`, `null` | Yes, no, nothing |
| `msg` | The message being handled |
| `fam.Fetch` | The nearest earlier message emitted by the module called Fetch |
| `Repo` | A constant declared with `const Repo = …` |
| `msg.route.name` | A member |
| `msg.stops[0]`, `msg["user-agent"]` | An element by position, or a member by name |
| `msg.Error.Contains("timeout")` | A method call |
| `msg.route?.name` | A member, or null if what's before it is null or, on JSON, the member isn't there |
| `msg?.minutesAway ?? 99` | The left, or the right when the left is null |
| `+ - * / %` | Arithmetic; `+` also joins text |
| `== != < <= > >=` | Comparisons |
| `and`, `or`, `not` | Logic |
| `msg.Event == deleted` | A comparison with [one of a set of choices](#choices), by name |
| `Stage.final`, `Stage[msg.stage]` | One of a set [the pipeline declares](#declaring-your-own) with `choices Stage = …` |
| `msg is Tick`, `msg is not Tick` | A test of the message's type |
| `( … )` | Grouping |
| `lua'return msg.size / 1024'` | A script, for verbs that run one |

## Values

### Numbers

Digits with an optional fractional part: `0`, `42`, `3.75`. A leading minus makes a negative number: `-1`, `-0.5`. There's no exponent form (`1e6`), no hex, and no leading dot (`.5` is an error; write `0.5`). Every number is an exact decimal; see [Numbers](#numbers).

### Durations

A number followed by a unit, straight after it with no space:

| Unit | Meaning |
|---|---|
| `ms` | milliseconds |
| `s` | seconds |
| `m` | minutes |
| `h` | hours |
| `d` | days |

Units can be combined, largest first by convention: `1h30m`, `2m15s`. Each part can have a fraction: `1.5s`. A .NET `TimeSpan` in `[d.]hh:mm:ss[.fff]` form also works: `00:00:05`, `1.00:00:00`. `-5s` is a negative duration.

A number with a unit Meeplang doesn't know (`5sec`, `3w`) is an error that names the units it does know.

A number with a size's unit is a whole number of bytes: `B`, `KB`, `MB`, `GB` and `TB`, each 1,024 times the one before, so `1MB` is 1,048,576. `KiB`, `MiB`, `GiB` and `TiB` mean the same. A size is a plain number, so it works wherever a number of bytes does: `Record "…" max=1GB`, or `Fetch "…" max-size=64MB`.

In a template's hole, `00:00:05` and `1.00:00:00` are read as durations too, not as a number and a [format](#holes-and-formats). It takes two colons: `{msg.Count + 1:00}` is a number formatted with `00`, so write a one-colon duration such as `1:30` as `1h30m` or `01:30:00`.

### Text

Two kinds of quotes, for two jobs.

**Double quotes** make text that can have holes in it: `"Tick {msg.Count}"`. Backslash escapes work inside them. Text without holes is a plain value, worked out once. See [Text and templates](#text-and-templates).

**Single quotes** make raw text: everything between the quotes is taken as it is. There are no escapes and no holes, so `'C:\data\{name}'` is exactly those characters. Write `''` for a single quote: `'it''s'`. Raw text is handy for paths, regular expressions, JSON paths and text inside a template's hole (see [Quotes inside a hole](#quotes-inside-a-hole)).

### true, false and null

`true` and `false` are the two truth values. `null` is nothing: a missing value, or an optional parameter left unset.

### Choices

Some members can only be one of a few named values: a `FileEvent`'s `Event` is `Found`, `Created`, `Changed` or `Deleted`. Write the one you mean as a bare name, in any case:

```
Watch "~/notes"
    Where msg.Event != deleted
        WriteLine "{msg.Event}: {msg.Name}"
```

- A bare name works beside such a member, on either side of a comparison, and after `??`. The member says which choices there are, so a misspelt one is an error at load that lists them. Quotes work too: `msg.Event != "Deleted"`.
- Choices have an order, the one they're declared in, so `Where msg.Severity >= weak` lets `Weak` and `Broken` through from an `Audit`.
- Days of the week go in the order of the pipeline's weeks, which start on Monday unless [`week-start`](verbs.md#interval) under `defaults` says otherwise. So `msg.Created.ToLocalTime().DayOfWeek >= saturday` is the weekend, but with `week-start = sunday` it's only Saturday. Without `ToLocalTime()`, it's the day in UTC.
- A constant of the same name comes first. Put the choice in quotes to mean the choice.
- Compared with text that arrives with a message, a choice equals the text that names it, in any case. Text that names none equals no choice, and can't be ordered against one.
- A choice becomes text as its author wrote it (`Deleted`), and that's how scripts, templates and JSON have it. A Lua script compares it with `"Deleted"`, case and all.

Nothing says what a member of JSON could be, so it's text: write `msg.status == 'open'`. To put such text in an order, or have a misspelt choice caught, declare the choices yourself.

#### Declaring your own

`choices Name = first, second, third` declares a set of choices, lowest first, at the left margin and before the pipeline's first module:

```
choices Stage = draft, 'in review', final
const Ready = Stage.final

Read "articles.json"
    Extract "$.articles[*]"
        Where msg.stage == draft
            WriteLine "{msg.title} has only just started"
        Where msg.stage >= Stage['in review']
            WriteLine "{msg.title} is at {msg.stage}"
        Where msg.stage == Ready
            WriteLine "{msg.title} is ready"
        Where Stage[msg.stage] > Stage[msg.was]
            WriteLine "{msg.title} has moved on"
```

| Write | For |
|---|---|
| `draft` | The choice, beside text or a member of JSON. If two sets have a `draft`, it's an error that asks which |
| `Stage.draft` | The choice, anywhere a value goes, including in a constant |
| `Stage['in review']` | A choice that isn't a plain word, or is one Meeplang uses, such as `not`. It's checked at load |
| `Stage[msg.stage]` | Text from a message, read as a choice. Null stays null, and text that names none of them is an error for that message |

- Text is matched in any case. Text that names none of the choices equals none of them, and ordering it is an error for that message, which lists them.
- Two texts beside each other are compared as text, so put at least one in `Stage[…]` to go by the set's order. `msg.stage >= 'draft'`, with the choice in quotes, is an error that says so.
- Choices that differ only in case can't be in one set, and a set can't share its name with a constant.
- Files included with `#include` can declare them too.

## Names

Names are ASCII letters, digits and `_`, starting with a letter or `_`. They're case-sensitive: `msg.Count` and `msg.count` are different members.

These words are reserved and can't be constants: `and`, `or`, `not`, `is`, `as`, `by`, `true`, `false`, `null`, `msg`, `fam`, `library`.

### msg

The message the module is handling. Its members are whatever its type has: `msg.Count` on a `Tick`, `msg.StatusCode` on an `HttpResponse`, `msg.route.name` on JSON. Every message also has:

| Member | Meaning |
|---|---|
| `msg.Id` | Its ID, a UUID that sorts by when it was made |
| `msg.Created` | When it was made, in UTC (`msg.Created.ToLocalTime()` for local time) |
| `msg.Expires` | When it expires, or null if it never does |
| `msg.Parent` | The message it was made from, or null for a source's messages |
| `msg.EmittedBy` | The module that emitted it: `msg.EmittedBy.Verb`, and `msg.EmittedBy.Name` for its `as` name (null if it has none) |

`msg` is only there when a message arrives, so a `const`, and any parameter that has to be the same for every message, can't use it (see [When an expression is worked out](#when-an-expression-is-worked-out)).

### fam

`fam.Name` is the nearest ancestor of the message emitted by the module called `Name`: the module's `as` name if it has one, otherwise its verb. The message itself isn't one of its ancestors, so a module directly under `Clock` reads `msg`, not `fam.Clock`.

```
Interval 30s as Clock
    Fetch "https://example.com" as Check
        WriteLine "Tick {fam.Clock.Count}: {msg.StatusCode}"
```

- The search goes back one generation at a time, so the nearest match wins. When two are equally far back, as after a `Batch` or `Zip`, the one through the earlier parent wins.
- The loader knows what type each module emits, so `fam.Check.StatusCode` is checked when the pipeline loads, just as `msg` is. A name that isn't a module in the pipeline is an error at load, with a suggestion if one is close.
- If no ancestor came from that module, working the expression out fails for that message: "No message from Check comes before this one." `fam?.Check` is null instead, so `fam?.Check?.StatusCode ?? 0` works either way.
- An ancestor more sensitive than the message, above an [`@lower`](verbs.md#lowering-a-level), can't be read, unless the line's `@expose` names the member. That's an error with `fam?.` too, and by `msg.Parent`.
- `fam` on its own, without a module's name, is an error.

### library

`library['Book']` is a book from the library, the same books `Enumerate` reads (see [Verbs](verbs.md#enumerate)). The book's name is text written in the pipeline, so the book is found when the pipeline loads, and what follows is checked against its items' fields then:

```
library['ISO 3166']['GB'].Name             // United Kingdom of Great Britain and Northern Ireland
library['Countries'][3]                    // the fourth country, wrapping round as Enumerate's index= does
library['Primes'].Contains(msg.Count)      // whether a number is prime
library['Fibonacci'][100].Value
library['Moon Phases'][msg.Created].Phase  // the Moon when the message was made: Waxing Gibbous, say
library['Tarot'].Find('The Tower')?.Number // null if there's no such card
```

- `[whole number]` is the item at that place, from 0; `[text]` is the first item with that key (each book says what it's looked up by: a code, an abbreviation, a name), ignoring case. A key that isn't there makes working the expression out fail for that message.
- `.Find(key)` gives null instead, for `?.` and `??`; `.Contains(key)` says whether it's there; `.FindAll(key)` gives every item with that key; `.Count` is how many items there are, or null for a book without end.
- A book's blocks are kept in memory a couple of minutes after they were last read, so looking things up in a loop doesn't decompress the book each time.
- `where=` on `Enumerate` is about each `item` of the book instead of `msg`: `Enumerate "Tarot" where=item.Suit == 'Cups'`.

### Constants

`const Name = value` declares a constant, at the left margin and before the pipeline's first module. Its value is any expression that doesn't use `msg` or `fam`, worked out once when the pipeline loads, and it can use constants declared before it:

```
const Host = "https://api.github.com"
const Repo = "dotnet/runtime"
const Url = "{Host}/repos/{Repo}"
const Week = 7d
```

Files included with `#include` can declare constants too; theirs come first, and a name can only be declared once across them all. A name that isn't a constant is an error with a suggestion: "There's no constant called Repp. Did you mean 'Repo'?"

## Members, indexes and calls

These bind tighter than any operator, and chain left to right: `msg.stops[0].ToUpperInvariant()`.

### Members: `target.Name`

Reads a property or field. On a message type, or any .NET type, the member must exist and be public; the loader checks it and suggests a close name if you mistype one. On JSON (or any message whose members are only known when it arrives), the member is read by name for each message.

### Null-conditional members: `target?.Name`

`?.` reads a member as `.` does, but gives `null` instead of failing:

- when the value before it is `null`, as in `msg.Exception?.Message` on an error without an exception;
- on JSON, or any message whose members are only known when it arrives, when the member isn't there: `msg?.minutesAway`.

Once a `?.` finds `null`, the rest of the chain isn't worked out, as in C#: `msg.Exception?.Message.ToUpperInvariant()` is `null` for an error without an exception, not a failure. A call can follow `?.` too: `msg.Text?.Trim()`. Give a default with [`??`](#defaults-with-), or test it in a condition, where [ordering against `null` is false](#comparisons).

On a known type, the member must still exist: `msg?.Valeu` on a `Tick` is a mistake reported at load, as `msg.Valeu` is. `?.` is for a value that may be missing or `null` from one message to the next, not a member that can't be there.

There's no null-conditional index (`?[`).

### Indexes: `target[index]`

| Target | Index | Gives |
|---|---|---|
| A JSON array | a whole number | that element; negative numbers count from the end (`[-1]` is the last) |
| A list or array | a whole number, from 0 | that element |
| Text | a whole number, from 0 | that character, as text |
| A JSON object, or a message with dynamic members | text | the member with that name, which is how to reach names that aren't valid Meeplang names: `msg["user-agent"]`, `msg['first name']` |
| A dictionary | its key's type | the value for that key: `msg.Query['name']` |
| A .NET type with an indexer | the indexer's type | what the indexer gives |

A position outside the list, text or array, or a key that isn't there, makes working the expression out fail for that message.

### Calls: `target.Method(arguments)`

Calls a public instance method of the value's .NET type, such as `msg.Error.Contains("reset")`, `msg.Text.Trim()`, `msg.Created.ToLocalTime()` or `msg.Created.AddHours(1)`. Arguments are expressions, separated by commas.

- A method is chosen by name and number of arguments, preferring one whose parameter types match exactly, then one the arguments convert to.
- On a known type the method is found when the pipeline loads. On JSON or another dynamic value, it's found by name when each message arrives.
- Only methods can be called. There are no free-standing functions: `upper(msg.Text)` is an error, "There's no function called upper." Static methods and generic methods can't be called either.

## Operators

From loosest to tightest:

| Precedence | Operators | Notes |
|---|---|---|
| 1 | `or` | Short-circuits: the right side isn't worked out when the left is true |
| 2 | `and` | Short-circuits: the right side isn't worked out when the left is false |
| 3 | `not` | So `not msg.a == 1` means `not (msg.a == 1)` |
| 4 | `==` `!=` `<` `<=` `>` `>=` `is` `is not` | |
| 5 | `??` | Above the comparisons, as in Swift, so `a ?? 0 < 30` means `(a ?? 0) < 30` |
| 6 | `+` `-` | |
| 7 | `*` `/` `%` | `%` is the remainder |
| 8 | unary `-` | `-msg.Value` |
| 9 | `.member`, `?.member`, `(…)` calls, `[…]` indexes | |

Operators of the same precedence group left to right: `a - b - c` is `(a - b) - c`. Brackets group anything: `(msg.a + msg.b) * 2`.

A hyphen between names is always a minus in an expression: `max-size` reads as `max - size`. Hyphenated names are only parameter names, before `=`, and modifier names, after `@`.

### Arithmetic

| Left | Op | Right | Gives |
|---|---|---|---|
| number | `+ - * / %` | number | a number; see [Numbers](#numbers) |
| text | `+` | anything | text, the right side formatted as in a template |
| anything | `+` | text | text |
| duration | `+ -` | duration | a duration |
| date and time | `+ -` | duration | a date and time |
| date and time | `-` | date and time | a duration |

Anything else, such as text minus text or a duration times a number, is an error.

### Defaults with `??`

`a ?? b` is `a`, or `b` when `a` is `null`. `b` is only worked out when it's needed, and `??` chains: `msg?.name ?? msg?.title ?? 'untitled'`.

```
WriteLine "{msg.route?.name ?? 'unknown'} in {msg?.minutesAway ?? '?'} min"
Where (msg?.minutesAway ?? 999) < 30
```

When `a` is a value that can't be `null`, such as a `Tick`'s `Count`, `a ?? b` is just `a`. When the two sides are of different kinds, such as text and a number, the result is whichever comes, and what's done with it next is checked when each message arrives.

### Comparisons

| Values | `==` `!=` | `<` `<=` `>` `>=` |
|---|---|---|
| Numbers of any kind | by value, so `1 == 1.0` | by value |
| Text | exactly, case and all | by character code (ordinal), so `"B" < "a"` |
| Durations, dates and times | by value | by value |
| [Choices](#choices) of the same kind, or their names | by value | in the order they're declared; days from the week's start |
| `null` | equal only to `null` | always false, as with NaN, so `msg?.minutesAway < 30` is false without `minutesAway` |
| Text with a number | an error at load when both types are known; otherwise just not equal | an error |
| Other values of the same type | the type's own equality | if the type can be ordered |

Comparisons don't chain: `1 < msg.x < 5` compares `true` or `false` with 5, which is an error. Write `1 < msg.x and msg.x < 5`.

## Numbers

Meeplang works with exact decimals, not floating point:

- `7 / 2` is `3.5`, not 3. There's no integer division; write `(7 - 7 % 2) / 2` if you need it.
- `0.1 + 0.2` is exactly `0.3`.
- Numbers read from JSON are kept exactly, too.
- A number too big for a decimal, or with more than 28 significant digits, carries on as a big number, of up to 1,000 digits, and goes back to being a decimal when it fits again. A constant can be big (`const Huge = 79228162514264337593543950335`), and a sum that outgrows a decimal while the pipeline runs switches to big numbers for that message type from then on.
- `float` and `double` members of .NET types are approximate already, so a sum or comparison with one of them is done as a `double`.
- Dividing by zero, with `/` or `%`, makes working the expression out fail.

```
Interval 100ms count=3
    WriteLine "{msg.Count} / 4 = {msg.Count / 4}, 0.1 + 0.2 = {0.1 + 0.2}"
```

## Text and templates

A double-quoted string with `{…}` in it is a template: each hole holds an expression, and its value is put into the text.

```
WriteLine "Tick {msg.Count} at {msg.Created.ToLocalTime():HH:mm:ss.fff}"
Fetch "https://api.github.com/repos/{Repo}"
```

### Holes and formats

`{expression}` puts in the expression's value. `{expression:format}` formats it first with a .NET format string, in the invariant culture. The format is everything after the first colon that isn't inside brackets or quotes.

| Hole | Shows |
|---|---|
| `{msg.Score:P0}` | `87 %` |
| `{msg.Total:N2}` | `12,345.68` |
| `{msg.Count:000}` | `007` |
| `{msg.Created:yyyy-MM-dd}` | `2026-12-01` |
| `{msg.Created.ToLocalTime():HH:mm}` | `14:05` |
| `{msg.Elapsed:hh\:mm\:ss}` | `00:01:30` |

How values become text:

| Value | Text |
|---|---|
| `null` | nothing (an empty string) |
| A duration | as Meeplang writes one: `1h30m`, `1s500ms`, `-5s`, `0s`. With a format, .NET's: `{msg.Elapsed:hh\:mm\:ss}` |
| A message | its text form, as `WriteLine "{msg}"` shows it |
| A JSON string, number or boolean | its value |
| A JSON object or array | its JSON |
| Anything else | .NET's `ToString`, in the invariant culture |

`+` with text on either side formats the other side the same way: `"n=" + msg.Value`.

### Escapes

| Write | Get |
|---|---|
| `{{` and `}}` | a literal `{` and `}` |
| `\"` | `"` |
| `\\` | `\` |
| `\n`, `\r`, `\t` | newline, carriage return, tab |
| `\0` | the null character |
| `\u0003` | the character with that hex code (four digits) |

A backslash before anything else stays a backslash, so `"C:\data\notes.txt"` means what it says. A `{` that isn't closed, a `}` on its own, and an empty `{}` are errors at load.

### Quotes inside a hole

A hole is inside a double-quoted string, so a `"` there is written `\"`, as anywhere in the string. Single-quoted raw text needs no escaping, so it's usually the easier choice:

```
Send text="Hello, {msg.Query['name']}!"
WriteLine "{msg.Error.Replace('timeout', 'time-out')}"
WriteLine "{msg.Error.Replace(\"timeout\", \"time-out\")}"
WriteLine "{msg.Text.Replace('\"', '')}"
```

In a hole, `\"…\"` is a string with the escapes and holes any double-quoted string has, and `\"` inside `'…'` is a `"`. A `"` without its backslash ends the template's own string, so the line won't load.

### Text that the message fills in

Some verbs treat the pieces of a template differently by where they came from: `Save` and `Fetch.File` check the pieces a `{msg…}` hole filled in, so a message can't steer a path out of the folder you wrote. Write the folder in the text and the message's part in a hole: `Save "~/notes/{msg.Name}.txt"`.

## Conditions

Conditions are expressions whose value is true or false, as `Where` takes.

- `and`, `or` and `not` take true or false. Using a number or text as a condition is an error: write `msg.Count != 0`, not `msg.Count`.
- A value that's only known when a message arrives, such as a JSON member, counts as false when it's `null`, so `Where msg.late` passes JSON with `"late": true` and not JSON with `"late": null`. Any other value that isn't true or false makes working it out fail.
- A nullable `bool?` member counts as false when it's null.

### Type tests: `is` and `is not`

`msg is TcpMessage` is true when the message is of that type, or of a type made from it. `msg is not TcpMessage` is the opposite. A plugin's message types are named with the plugin's name: `msg is Transit.Departure`. A type name that doesn't exist is an error at load.

After `and`, the right side is compiled knowing the type the left side tested, so it can read that type's members:

```
Where msg is Tick and msg.Count > 2
Where msg is not Tick or msg.Count > 2
```

The second works because the right of `or` is only reached when the left is false, when `msg` is a `Tick`. The narrowing follows `and`, `or`, `not` and brackets, so `not (msg is not Tick) and msg.Count > 2` works too.

When the type tests on the left settle an `and` or an `or` for a message type, the right isn't needed for it, so it needn't fit that type: `Where msg is Number or msg.Count > 1` passes every `Number`, though a `Number` has no `Count`, and `msg is Tick and msg.Count > 1` is false for every other type. The right is still checked against the type it's narrowed to, so a mistake in it is reported at load.

#### What gets past a `Where msg is …`

The loader works out which message types can reach each module, and refuses a pipeline where one reaches a module that doesn't take it ("Tick can reach Extract, but Extract doesn't take it"). A `Where`'s type tests narrow what it counts as reaching the modules under it, so a `Where msg is …` above a module keeps the other types away from it:

```
+ Interval 1m
+ Read "people.json"
      Extract "$.people[*]"
Where msg is JsonMessage
    Extract "$.name"
```

Only `JsonMessage` reaches the second `Extract`, so the `Tick` isn't a problem. The narrowing goes as far as the loader can be sure of, and no further:

- `msg is T` keeps the types that are a `T`, drops the ones that can't be, and turns a type `T` is made from into `T`: `Where msg is Square` lets only `Square` through from a module that emits `Shape`s, and only `Tick` from one that doesn't say what it emits. Two classes that aren't made from one another can't both be, nor can a sealed type and an interface it doesn't have. But a `Shape` might have an interface that `Shape` itself doesn't, so `msg is IHasCorners` leaves it a `Shape`.
- `msg is not T` drops `T` and the types made from it. It can't turn a type into a narrower one, so `msg is not Circle` leaves a `Shape` a `Shape`.
- `and`, `or`, `not` and brackets combine them: `msg is Square or msg is Circle` lets both through, and `msg is Shape and msg is not Circle` lets through shapes other than circles.
- Anything else, such as `msg.Count > 2`, can't rule a type out on its own, so the type still counts as reaching what's under it: `msg is Shape or msg.Count > 0` still lets a `Tick` through.

A type test applies to errors too: `Where msg is JsonMessage` drops an error, and `Where msg is ErrorMessage` lets only errors through. An error still goes past a condition that doesn't fit it, such as `msg.Count > 2`. When a `Where`'s type tests rule out every type that can reach it, the loader warns that it never lets anything through. Once a `Where` makes [`@bypass`](#types-checked-at-load-or-when-a-message-arrives) on a module under it unneeded, the loader warns about that too, since it would hide a type that reaches the module by mistake later.

## When an expression is worked out

An expression that doesn't read `msg` or `fam` is worked out once, when the pipeline loads: `"https://api.github.com/repos/{Repo}"`, `1h + 30m`, `Limit + 1`. A mistake in it, such as dividing by zero or a number that doesn't fit the parameter, is reported at load.

An expression that reads `msg` or `fam` is worked out for each message, but only if the parameter takes values worked out for each message (a `Computed<T>` in the verb's code). [Verbs and inflections](verbs.md) shows which do; `Where`'s condition, `WriteLine`'s text and `Send`'s `text` are examples. A parameter that has to be the same for every message, such as `Interval`'s period, can't use them: "period has to be the same for every message, so it can't use msg or fam."

## Types: checked at load, or when a message arrives

Each per-message expression is compiled separately for each type of message that reaches it, the first time one does, and the compiled form is kept.

**When the types are known**, from a module's declared output, a message type's properties, or `fam`'s module, members, methods and operators are checked as they're compiled. If the expression doesn't fit a message type, because the member isn't there or the types can't be compared, **messages of that type skip the module**, as with `@bypass`: they go on to what's under it untouched. So

```
Fetch "https://example.com/{msg.Name}"
```

passes every message that has no `Name` straight to the modules under the `Fetch`.

`@bypass` on a module does the same for message types the module doesn't take at all: they go past it instead of being refused at load. It turns that check off for the module, so it hides mistakes too; a [`Where msg is …`](#what-gets-past-a-where-msg-is-) above the module is usually better, since it keeps the other types away and leaves the check on.

**A filter's condition is the exception**: `Where` drops the messages its condition doesn't fit, as it drops those the condition is false for, so it only lets through what passes it. `Where msg.minutesAway < 30` drops a `Tick`, which has no `minutesAway`, and the loader warns that it will ("Where drops every Tick, since Tick has no 'minutesAway'."), saying how to choose: start the condition with `msg is Tick or …` to let them through, or `msg is Departure and …` to drop them without the warning. Errors are the one thing a filter doesn't drop: like any message, an error goes past a module that doesn't fit it, to whatever handles it.

The loader also checks each expression against the types it knows can reach the module: if it fits none of them, the mistake (`msg.Valeu`, `msg.Value == "30"` on a number) is an error at load, with a suggestion where one is close. When a module before it doesn't say what it emits, the loader warns that it can't check the expression until the pipeline runs.

**When the types are only known as each message arrives**, as for JSON's members, the expression is worked out by name for each message. A member that isn't there, or a value of the wrong kind, then **makes working it out fail**, and the module reports an error for that message ("Couldn't work out msg.minutesAway < 30: There's no 'minutesAway' in this JsonMessage."), which goes where its errors go: `@errors` taps and `on-error`. Unlike a known type, JSON without the member doesn't skip the module, so a misspelt name is reported on the first message. When a member may not be there, say so with [`?.`](#null-conditional-members-targetname), and give a default with [`??`](#defaults-with-): `Where msg?.minutesAway < 30` drops JSON without `minutesAway`, since ordering against `null` is false. [Missing members on JSON messages](Design/Chat/json-members.md) has the reasons.

Other failures that only show when a message arrives (dividing by zero, an index out of range, `fam` finding no ancestor, a method that throws) are reported the same way.

## How a value becomes a parameter

When an expression's value isn't already the type the parameter needs:

| Parameter needs | Takes |
|---|---|
| Text | any value, formatted as in a template |
| A whole number | a whole number that fits: `count=3` but not `count=3.5`. A constant is checked at load; a value from a message when it arrives. |
| A decimal or `double` | any number that fits |
| True or false | only `true` or `false` (or a condition) |
| A duration | a duration (or, from a message, text a `TimeSpan` reads) |
| One of a set of choices | a bare name from the set, any case: `on-error = log`. The sets are the verb's own, not ones declared with `choices` |
| A module | a bare module name, as in `Tap GitHub` |
| A book from the library | its name as text: `"Countries"`, or `"Plugin.Countries"` |
| A type that reads itself from text | text it can read, such as a JSON path `"$.stargazers_count"` |
| A script | see [Scripts](#scripts) |

A parameter that's optional can be given `null`. A required value type can't: "Expected a whole number, not null."

## Scripts

A verb that runs a script, such as `Run`, takes one as its value. A script on one line is written as raw text with the language's name right against the opening quote:

```
Run lua'return msg.size / 1024'
```

A longer one goes under the module, and a named one is written by name. See `Run` in [Verbs and inflections](verbs.md). Anywhere else a script is an error: "Only a verb that runs scripts takes a lua script, and this one doesn't."

## Conditions outside a pipeline

`meep tap <pipeline> <module> --where <condition>` shows only the messages a condition is true for. It's the same language, with differences:

- It can't use the pipeline's constants, or the sets of choices it declares.
- `fam.Name` is looked up when each message arrives, not checked against the pipeline's modules.
- A message type the condition doesn't fit, and a message it fails on, just aren't shown.
- It isn't tried on a message [marked `delicate` or above](verbs.md#watching-marked-messages) unless you add `--reveal=<level>`.

```bash
meep tap departures Board --where "msg is Transit.Departure and msg.minutesAway < 10"
```

## Not in the language

These aren't there yet, so write around them:

- **Free-standing functions.** Call a method on the value instead: `msg.Text.ToUpperInvariant()`, not `upper(msg.Text)`. `secret()` is reserved for the secret store, and is an error until it arrives.
- **Conditional values** (`a ? b : c`, `if`). Split the work with `Where` lines, or use a script.
- **List and object literals** (`[1, 2]`, `{a: 1}`).
- **Every ancestor at once** (`fam.all.Name`, in the design). `fam.Name` gives the nearest only.
- **A null-conditional index** (`msg.stops?[0]`), and a test for a member (`msg has minutesAway`). For the test, write `msg?.minutesAway != null`.
- **Exponent numbers** (`1e6`) and hex numbers.
- **Expressions over several lines.** Each expression is on one line; build a long value from constants.
- **Comments inside an expression** work as anywhere else: `//` outside a string ends the line.
