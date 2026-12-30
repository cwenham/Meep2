# Writing pipelines: a tutorial

This tutorial teaches you to write Meep pipelines, starting from a single line and ending with a small web service. It's written for someone who's comfortable with a terminal and a text editor and has done a little programming, in any language. You don't need to know C#, .NET or how Meep works inside.

Along the way you'll build an "umbrella checker" that reads a weather forecast, picks out the rainy days, saves them, and answers questions about them over the web.

Every example is in [`examples/tutorial`](../examples/tutorial), ready to run. Open a terminal in that folder before you start:

```bash
cd examples/tutorial
```

## Contents

1. [What a pipeline is](#1-what-a-pipeline-is)
2. [Your first pipeline](#2-your-first-pipeline)
3. [Looking inside a message](#3-looking-inside-a-message)
4. [Branches and filters](#4-branches-and-filters)
5. [Reading data](#5-reading-data)
6. [Saving, names and constants](#6-saving-names-and-constants)
7. [When things go wrong](#7-when-things-go-wrong)
8. [Fetching from the web](#8-fetching-from-the-web)
9. [Several sources at once](#9-several-sources-at-once)
10. [A small web service](#10-a-small-web-service)
11. [Scripts, for the hard bits](#11-scripts-for-the-hard-bits)
12. [Leaving a pipeline running](#12-leaving-a-pipeline-running)
13. [Cheat sheet](#13-cheat-sheet)
14. [Where to go next](#14-where-to-go-next)

## Before you start

You need the `meep` command. Check it's there:

```bash
meep --help
```

If you use VS Code, the extension in [`editors/vscode`](../editors/vscode) colours pipelines and underlines mistakes as you type, which saves a lot of back and forth. Any text editor will do, though.

Pipeline files end in `.meep`. Indent them with spaces; how many doesn't matter, as long as you're consistent within a block.

## 1. What a pipeline is

A pipeline is a set of **modules** that pass **messages** to each other. Some modules make messages (a timer ticking, a file being read, a web request arriving). Others take messages in, do something with them, and pass new messages on: pick a value out of some JSON, keep only the interesting ones, write a line on the screen, save to a file.

You write one module per line. **Indentation says where messages go**: a line indented under another receives everything the line above it sends out.

```
Interval 1s                  ← makes a message every second
    Fetch "https://…"        ← receives each one, fetches a page, sends the page on
        WriteLine "…"        ← receives each page and prints a line
```

If you've used pipes in a shell (`cat file | grep x | sort`), it's the same idea, except a pipeline can branch: one module can feed several below it, and they all get a copy of every message.

The first word on each line is the **verb**: what the module does. Meep has about twenty verbs. You'll meet the common ones here, and [verbs.md](verbs.md) lists them all.

## 2. Your first pipeline

Here is [`01-hello.meep`](../examples/tutorial/01-hello.meep):

```
// Says hello three times, a second apart, then stops.
Interval 1s count=3
    WriteLine "Hello, number {msg.Count}"
```

Run it:

```bash
meep run 01-hello.meep
```

```
Hello, number 1
Hello, number 2
Hello, number 3
```

Line by line:

- `//` starts a comment. Meep ignores everything after it on the line.
- `Interval 1s count=3` is a module. Its verb is `Interval`, which sends out a message called a `Tick` straight away and then once every period. `1s` is its **positional value**, the one value a verb takes without a name; for `Interval` that's the period, or a schedule in quotes, such as `"07:00 on weekdays"`. `count=3` is a **named parameter**: stop after three ticks.
- `WriteLine "…"` is indented under `Interval`, so it receives every `Tick`. It prints a line for each one.
- Inside the text, `{msg.Count}` is a **hole**. `msg` is the message being handled right now, and `.Count` is one of its members: a `Tick` knows which number it is.

`meep run` stops on its own once its sources have finished and every message has been dealt with. For pipelines that never finish, press **Ctrl+C**.

Durations are written as a number and a unit with no space: `250ms`, `5s`, `10m`, `2h`, `1d`, or combined, like `1h30m`.

**Try it:** change the period to `500ms` and the count to `5`. Then take `count=3` away altogether, and stop it with Ctrl+C.

### Formatting values

A hole can say how to format its value, after a colon:

```
WriteLine "Tick {msg.Count:000} at {msg.Created.ToLocalTime():HH:mm:ss}"
```

```
Tick 001 at 14:05:09
```

`000` pads a number to three digits. Every message has a `Created` time, kept in UTC; `.ToLocalTime()` turns it into your local time, and `HH:mm:ss` shows hours, minutes and seconds. Other handy formats are `N2` (thousands separators and two decimal places) and `P0` (a percentage). [expressions.md](expressions.md#holes-and-formats) has more.

## 3. Looking inside a message

How do you know a `Tick` has a `Count`? The quickest way is to print a whole message with `{msg}`:

```
Interval 1s count=1
    WriteLine "{msg}"
```

```
Tick { Id = 01a23c8e-…, EmittedBy = Interval #1, Count = 1, Payload = , Due = 03/12/2026 14:05:09 }
```

Do this whenever you're not sure what a message holds. Every message also has `Id`, `Created` and `EmittedBy`, whether or not they're shown.

Meep checks names before it runs anything. If you misspell one, it says so and suggests what you meant:

```
WriteLine "{msg.Cuont}"
```

```
01-hello.meep(3,17): error: Tick has no 'Cuont'. Did you mean 'Count'?
```

The numbers in brackets are the line and column. Names are case-sensitive: `msg.count` isn't `msg.Count`.

## 4. Branches and filters

A module can feed several modules at once. Put them at the same indentation under it, and each gets its own copy of every message. Here's [`02-branches.meep`](../examples/tutorial/02-branches.meep):

```
Interval 500ms count=6
    WriteLine "Tick {msg.Count}"
    Where msg.Count % 2 == 0
        WriteLine "  {msg.Count} is even"
```

```
Tick 1
Tick 2
  2 is even
Tick 3
…
```

`Interval` has two modules under it: the first `WriteLine` and the `Where`. `Where` is a **filter**. It passes on only the messages its condition is true for, so the second `WriteLine` only sees even ticks. (`%` gives the remainder after dividing, so `msg.Count % 2 == 0` means "divides by two".)

Conditions use:

| Write | Meaning |
|---|---|
| `==`, `!=` | equal, not equal |
| `<`, `<=`, `>`, `>=` | less than, and so on |
| `and`, `or`, `not` | combine conditions |
| `+ - * / %` | arithmetic |
| `( … )` | grouping |

So `Where msg.Count > 2 and msg.Count < 5` passes ticks 3 and 4. Numbers are exact decimals, so `7 / 2` is `3.5` and `0.1 + 0.2` is exactly `0.3`.

> **Branches run side by side.** Modules on different branches work at the same time, so their lines can come out in any order. Within a single branch, messages keep their order.

**Try it:** add a third branch that prints only ticks greater than 4.

## 5. Reading data

Time for the umbrella checker. [`forecast.json`](../examples/tutorial/forecast.json) holds a few days of weather:

```json
{
  "town": "Millbrook",
  "days": [
    { "day": "Monday",    "high": 14, "low": 6, "rain": 10 },
    { "day": "Tuesday",   "high": 12, "low": 7, "rain": 80 },
    …
  ]
}
```

[`03-forecast.meep`](../examples/tutorial/03-forecast.meep) reads it and goes through it a day at a time:

```
Read "forecast.json"
    Extract "$.town"
        WriteLine "Forecast for {msg}"
    Extract "$.days[*]"
        WriteLine "{msg.day}: high of {msg.high}°, {msg.rain}% chance of rain"
        Where msg.rain >= 50
            WriteLine "  Take an umbrella on {msg.day}."
```

```
Forecast for Millbrook
Monday: high of 14°, 10% chance of rain
Tuesday: high of 12°, 80% chance of rain
Wednesday: high of 9°, 65% chance of rain
Thursday: high of 15°, 5% chance of rain
  Take an umbrella on Tuesday.
  Take an umbrella on Wednesday.
```

- `Read` reads a file once and sends its text on as one message. It's a **source**, like `Interval`, so it starts at the left margin.
- `Extract` treats the text as JSON and sends a message for **each** value a JSONPath matches. `$` is the whole document, `.town` a member of it, and `days[*]` every item in the `days` list. So one forecast becomes four messages, one per day.
- Each day is a JSON message, and you read its members by name, as they're spelt in the file: `msg.day`, `msg.rain`.

A file path that doesn't start with `/` or `~` is found from the folder you're running `meep` in, not the folder the pipeline is in. That's why you `cd` into `examples/tutorial` first. Use `~` for your home folder: `Read "~/Documents/forecast.json"`.

Because a JSON message's members are only known once it arrives, Meep can't check `msg.rian` for you before the run. A misspelt member there shows up as an error while the pipeline runs instead.

## 6. Saving, names and constants

[`04-save.meep`](../examples/tutorial/04-save.meep) saves the rainy days to a file:

```
const Rainy = 50

Read "forecast.json" as Forecast
    Extract "$.days[*]" as Day
        Where msg.rain >= Rainy
            Save "umbrella-days.txt" @no-errors
            WriteLine "Saved {msg.day}"
    WriteLine "Couldn't read the forecast: {msg.Error}" @errors
```

```
Saved Tuesday
Saved Wednesday
```

And `umbrella-days.txt` now holds the two days' JSON, one per line. `Save` adds to the end of the file each time; run it again and you'll have four lines. Add `mode=Overwrite` to replace the file instead.

Three new things here:

- **`const Rainy = 50`** declares a constant. Put constants at the top, before the first module, and use them anywhere a value goes. They make a pipeline easier to change later.
- **`as Forecast`** and **`as Day`** give modules names. Without one, a module is called by its verb and position, like `WriteLine #3`, in messages from Meep. Names make those messages clearer, and other parts of a pipeline can refer to a module by its name (you'll see how in the next sections).
- **`@no-errors`** and **`@errors`** are **modifiers**, written with `@` after a module's values. They're about errors, which come next.

`Save` is a **passthrough**: it sends on every message it receives, saved or not, so you can hang more modules under it if you want to.

## 7. When things go wrong

In Meep, a problem doesn't crash the pipeline. It becomes an **error message**, which travels down the branch below the module that had the problem, like any other message, until something deals with it. If nothing does, Meep prints it with the name of the module it came from:

```
error from Forecast: Could not find file '…/missing.json'.
```

You can deal with errors yourself:

- **`@errors`** on a module means it receives *only* errors. In `04-save.meep`, the last `WriteLine` is indented under `Read`, so if the file is missing it says so in your words. An error's text is in `msg.Error`.
- **`@no-errors`** means a module never receives errors: they skip it and carry on to the modules under it.

Why does `Save` need `@no-errors`? Because `Save` saves any message it's given, and an error is a message. Without it, a missing file would put the error's text into `umbrella-days.txt`. The same goes for a `WriteLine` whose text is only `{msg}`, which prints whatever arrives: `03-forecast.meep` would print `Forecast for ErrorMessage { … }` if the file were missing. A `WriteLine` that reads a member an error doesn't have, such as `{msg.day}`, lets errors past on its own, since it can't print them.

Try it: change `"forecast.json"` to `"missing.json"` in `04-save.meep` and run it. You'll see your message three times, because a source that fails is restarted, up to three times in a row, before Meep gives up on it.

### How much failure Meep puts up with

By default, Meep stops a module (and the branch under it) if it fails 5 times within a second, and stops the whole pipeline once 10% of the messages from its sources end in errors nobody handled. Errors you handle with an `@errors` module don't count. For a pipeline meant to run for days, you can change that with a `defaults` block at the top:

```
defaults
    on-error = log, stop-pipeline never
```

[`examples/watchdog.meep`](../examples/watchdog.meep) is a website checker that does this.

## 8. Fetching from the web

`Fetch` gets a web page or API response for each message it receives. [`05-github.meep`](../examples/tutorial/05-github.meep) asks GitHub how popular a project is, once a minute:

```
const Repo = "dotnet/runtime"

Interval 1m as Clock
    Fetch "https://api.github.com/repos/{Repo}" as GitHub
        timeout = 10s
        Extract "$.stargazers_count"
            WriteLine "{fam.Clock.Created.ToLocalTime():HH:mm} {Repo} has {msg} stars" @no-errors
        WriteLine "GitHub didn't answer: {msg.Error}" @errors
```

```
15:44 dotnet/runtime has 18480 stars
```

Press Ctrl+C when you've seen enough.

- **Holes work in addresses too:** `{Repo}` puts the constant into the URL.
- **`timeout = 10s`** on its own line, indented under `Fetch`, is a parameter, just like `timeout=10s` on the `Fetch` line. A line with `=` in it is a parameter; a line without one is a module. Use whichever reads better; long or many parameters are easier to read on lines of their own.
- **`fam.Clock`** reads an earlier message. By the time a message reaches the `WriteLine`, `msg` is the star count, but you might want something from further back: here, when the clock ticked. `fam.Name` is the nearest earlier message that the module called `Name` sent, among the messages this one was made from. ("fam" is short for family: every message knows its parents.)
- If GitHub can't be reached, `Fetch` sends an error instead of a page. It goes to both modules under `Fetch`: `Extract` can't do anything with it, so passes it down to the first `WriteLine`, which is marked `@no-errors`. The second `WriteLine`, marked `@errors`, prints it.

GitHub lets you ask about 60 times an hour without an account, so don't set the interval much shorter than a minute.

## 9. Several sources at once

Indentation lets one module feed many. To have many feed one, mark each source with `+`. [`06-merge.meep`](../examples/tutorial/06-merge.meep):

```
+ Interval 300ms count=3 payload="kitchen"
+ Interval 500ms count=2 payload="garden"
WriteLine "{msg.Payload} sensor, reading {msg.Count}"
```

```
garden sensor, reading 1
kitchen sensor, reading 1
kitchen sensor, reading 2
…
```

Every line starting with `+` feeds the next line at the same indentation that doesn't. `payload=` attaches a bit of text to each tick, so you can tell the two timers apart.

You can also have two separate pipelines in one file: just start a second source at the left margin. They run side by side and don't share messages.

## 10. A small web service

`Listen` waits for messages from the network, and `Send` answers them. [`07-umbrella-service.meep`](../examples/tutorial/07-umbrella-service.meep) answers "do I need an umbrella on…?" over the web:

```
Listen "http://127.0.0.1:8085/umbrella/" as Request
    default-status = 404
    default-reply = "I don't have a forecast for that day.\n"
    Where not msg.Query.ContainsKey('day')
        Send status=400 text="Ask for a day, as in /umbrella/?day=Tuesday\n"
    Where msg.Query.ContainsKey('day')
        Fetch "forecast.json"
            Extract "$.days[*]"
                Where msg.day == fam.Request.Query['day']
                    Where msg.rain >= 50
                        Send text="Yes: {msg.rain}% chance of rain on {msg.day}.\n"
                    Where msg.rain < 50
                        Send text="No, only {msg.rain}% chance of rain on {msg.day}.\n"
```

Run it, and in a second terminal, ask it a few questions:

```bash
curl "http://127.0.0.1:8085/umbrella/?day=Tuesday"
```

```
Yes: 80% chance of rain on Tuesday.
```

```bash
curl "http://127.0.0.1:8085/umbrella/?day=Sunday"
```

```
I don't have a forecast for that day.
```

You can open the same addresses in a web browser. Press Ctrl+C in the first terminal to stop the service.

How it works:

- Each web request becomes a message. `msg.Query` holds what's after the `?` in the address, so `msg.Query['day']` is `Tuesday`. Square brackets look things up by name; the name is in single quotes because it's already inside a double-quoted string.
- `.ContainsKey('day')` asks whether there's a `day` at all. Meep's expressions can call methods like this on a value; see [expressions.md](expressions.md#calls-targetmethodarguments).
- With no `Send` parameters but `text`, the answer goes back with status 200 (OK). `status=400` says the request was wrong.
- Deep in the pipeline, `msg` is a day from the forecast, so `fam.Request` reaches back for the original request.
- Each request gets **one** answer: the first `Send` to reach it. If nothing answers, `Listen` replies with `default-status` and `default-reply`, here a 404. Without those, the answer is a 500, "No module answered this request."
- `127.0.0.1` means only this computer can connect. To let other machines on your network in, listen on `0.0.0.0` instead, and think about who can reach it first.

`Listen` and `Send` also do raw TCP and WebSockets; [`examples/server.meep`](../examples/server.meep) has a chat room.

## 11. Scripts, for the hard bits

Expressions are kept simple on purpose: there's no `if`, no loops and no variables. When you need those, `Run` runs a short script in [Lua](https://www.lua.org/manual/5.4/), a small language that's quick to pick up. [`08-scripts.meep`](../examples/tutorial/08-scripts.meep):

```
script Feel lua
    local average = (msg.high + msg.low) / 2
    if average < 8 then return "cold" end
    if average < 11 then return "cool" end
    return "mild"

Read "forecast.json"
    Extract "$.days[*]" as Day
        Run lua'return math.floor(msg.high * 9 / 5 + 32)'
            WriteLine "{fam.Day.day}: high of {msg}°F"
        Run Feel
            WriteLine "{fam.Day.day} will feel {msg}"
```

```
Monday will feel cool
Monday: high of 57°F
…
Thursday will feel mild
```

- A one-line script goes in single quotes right after `lua`: `lua'…'`.
- A longer one can be named, with `script Name lua` at the left margin and its lines indented under it, and then run with `Run Name`. You can use one named script in several places.
- A script reads the message as `msg`, and whatever it `return`s is sent on as a new message. Returning `nil` sends nothing, so a script can filter too.
- Scripts are sandboxed: they can't write files or send anything themselves, and a script that runs too long (over a second, by default) is stopped.

[verbs.md](verbs.md#run) has the details, including how to write a script over several lines right under `Run`.

## 12. Leaving a pipeline running

While you're working on a pipeline, `--watch` saves you restarting it: Meep changes the running pipeline whenever you save the file.

```bash
meep run --watch 05-github.meep
```

For pipelines that should keep going after you close the terminal, Meep has a **daemon**, a background program that hosts pipelines. Start one in its own terminal:

```bash
meep daemon
```

(Or `meep daemon install`, once, to have it start whenever you log in.) Then, from any terminal:

```bash
meep start 05-github.meep
```

```bash
meep list
```

```
NAME       STATE       SINCE     FILE
05-github  running     15:42:03  …/examples/tutorial/05-github.meep
```

The pipeline is named after its file. Now you can look inside it while it runs:

```bash
meep stats 05-github
```

```
MODULE         RECEIVED    HANDLED    EMITTED     PASSED   QUEUED   DROPPED   EXPIRED   FAILED
Clock                 0          0          3          0        0         0         0        0
GitHub                3          3          3          0        0         0         0        0
…
```

`meep stats` counts what each module has received, sent on and failed at: the first place to look when a pipeline is quieter than you expect. `meep tap` shows every message passing a module, as JSON, until you press Ctrl+C, and `--where` narrows it with a condition, written as in a `Where`:

```bash
meep tap 05-github GitHub --where "msg.StatusCode != 200"
```

What's in a message that's been [marked as sensitive](verbs.md#how-sensitive-a-message-is-sensitivity) stays hidden unless you add `--reveal=compromising`, or whichever level it has.

Two things work differently in the daemon:

- Lines from `WriteLine` go to the daemon's output, not the terminal you started the pipeline from.
- A file path that doesn't start with `/` or `~` is found from the folder the daemon was started in, not yours. Give pipelines you start this way full paths, such as `Read "~/weather/forecast.json"`.

The daemon also remembers. Some modules keep **state**, such as how far an `Interval` has counted or which values a `Changed` has seen, and the daemon saves it, so a pipeline carries on where it was after a restart or an edit. If you comment a module out and put it back within a week, it carries on too.

Give a module that keeps state a name if you think you'll change its parameters later:

```
Interval 5m as Poll
```

The name is how Meep knows it's the same module when its parameters are different. Without one, an `Interval 5m` you take out and put back as `Interval 10m` counts as a new module, and starts from the beginning. [verbs.md](verbs.md#saved-state) says which verbs keep state, and how long it's kept.

When you're done:

```bash
meep stop 05-github
```

## 13. Cheat sheet

| You want to | Write |
|---|---|
| Do something every so often | `Interval 5m` |
| Read a file | `Read "~/notes.txt"` |
| Get a web page or file for each message | `Fetch "https://example.com/{msg.Name}"` |
| Pick values out of JSON | `Extract "$.items[*]"` |
| Take text apart: lines, a regular expression, CSV, XML | `Extract split=lines`, `Extract regex='…'`, `Extract csv=","`, `Extract xpath="/rss/channel/item"` |
| Keep only some messages | `Where msg.price < 20 and msg.inStock` |
| Print a line | `WriteLine "{msg.name} costs {msg.price:N2}"` |
| Add to a file | `Save "~/log.txt"` |
| Answer a web request | `Send text="Thanks!"` |
| Wait for web requests | `Listen "http://127.0.0.1:8080/hook/"` |
| Do some real programming | `Run lua'return msg.text:upper()'` |
| Name a module, above all one that keeps state | `… as Name` |
| Read an earlier message | `fam.Name.Member` |
| Feed one module from several | `+` at the start of each feeding line |
| Handle only errors | `… @errors` |
| Keep errors out | `… @no-errors` |
| Use a fixed value in several places | `const Limit = 20` at the top |
| Give text from a message an order of your own | `choices Stage = draft, review, final` at the top, then `Where msg.stage >= Stage.review` |
| Fall back when a value is missing | `msg?.title ?? 'untitled'` |
| Test what kind of message it is | `Where msg is Tick` |
| Keep other kinds of message away from a module | `Where msg is JsonMessage` above it |

And when something goes wrong:

| Symptom | Likely cause |
|---|---|
| `… has no 'X'. Did you mean 'Y'?` | A misspelt member; names are case-sensitive |
| `This line is indented, but the line above can't have anything under it.` | The line above isn't a module (a `const`, say), so nothing can be indented under it |
| `Could not find file` | The path is found from the folder you're in (or the daemon's), not the pipeline's folder |
| `Tick can reach Extract, but Extract doesn't take it` | Two kinds of message reach the module: put `Where msg is JsonMessage` (or whichever it takes) above it; see [troubleshooting.md](troubleshooting.md#a-pipeline-wont-load-tick-can-reach-extract-but-extract-doesnt-take-it) |
| `ErrorMessage { … }` printed or saved | An error reached a `WriteLine "{msg}"` or a `Save`: give it `@no-errors` and handle errors with an `@errors` module |
| A `WriteLine` prints nothing | Its template reads a member the messages don't have, so they skip it: print `{msg}` to see what's arriving, or use `meep stats` |
| A web request gets a 500, "No module answered" | No `Send` was reached: check the `Where`s on the way, or set `default-reply` |
| `… doesn't hold meep.files.write` | Meep won't let a pipeline someone else could have changed touch your files or the network; see [troubleshooting.md](troubleshooting.md#meeps-own-permissions) |

## 14. Where to go next

- [`examples`](../examples) has more pipelines: a website watchdog, a chat server, and a pipeline that learns to sort text into topics.
- [verbs.md](verbs.md) lists every verb and its parameters, among them `Batch` and `Zip` for grouping and pairing messages, and `Distribute` for sharing work out.
- [expressions.md](expressions.md) covers everything you can write in a value or a `{…}` hole.
- [writing-verbs.md](writing-verbs.md) shows how to add verbs of your own in C#, when the built-in ones don't do what you need.
- [writing-plugins.md](writing-plugins.md) shows how to package those verbs as a plugin, sign it, and share it.
- [troubleshooting.md](troubleshooting.md) explains Meep's error messages, especially about permissions and security.
