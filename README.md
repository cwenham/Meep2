# Meep2

Meep runs **pipelines**: small text files that say what to listen for, what to do about it, and who to tell. This one is a web server.

```
Listen "http://127.0.0.1:8080/hello/"
    Send text="Hello, {msg.Query['name']}!"
```

```bash
curl "http://127.0.0.1:8080/hello/?name=Ann"
```

```
Hello, Ann!
```

Each line is a **module**, starting with a **verb**. Modules pass each other **messages**, and indentation says where the messages go: a line indented under another receives everything the line above it sends out. The language is called Meeplang, and there's [a tutorial](docs/tutorial.md) that starts from one line and doesn't expect you to know C# or .NET.

![A pipeline in VS Code with its graph beside it: a web greeting, a TCP echo and a chat room, drawn as three trees of coloured boxes](docs/images/graph-preview.png)

*[examples/server.meep](examples/server.meep) in VS Code, with its graph drawn beside it as you type.*

## Two ideas behind it

Messages never change once they're made, and each one knows which messages it was made from: its **family**. Two things follow, and most of Meep is built on them.

- **[The Message is the user.](#the-message-is-the-user)** Meep has no accounts, logins or sessions. What a message may do depends on the credentials verified in its own family.
- **[The Family is the state.](#the-family-is-the-state)** A pipeline decides and acts on what a message came from, so there's no session store, context object or correlation ID to keep in step.

## Features

- [**Web servers in two lines**](#web-servers-in-two-lines): `Listen` and `Send`, for HTTP, WebSockets and TCP.
- [**A security model without users**](#the-message-is-the-user): signed credentials, gates on any line, and text from outside that can't steer your permissions.
- [**Decisions from a message's family**](#the-family-is-the-state): any line can read any earlier step, and [the verbs that do remember things](#verbs-that-remember) save them for you.
- [**An editor that understands pipelines**](#an-editor-that-understands-pipelines): a live graph, mistakes as you type, and help on hover in VS Code.
- [**Fault-tolerant clusters**](#fault-tolerant-clusters): daemons that agree through Raft, take over each other's pipelines and merge what they learn.
- [**Work spread across many hosts**](#work-spread-across-many-hosts): `Distribute` within a machine, and `meep://` between them.
- [**SQL**](#sql): `Query`, `Insert`, `Update` and `Delete`, with SQLite built in and no way to inject.
- [**Plugins**](#plugins): new verbs, message types and library books in C#, signed or pinned.
- [**Changes while it runs**](#change-it-while-it-runs): edit a running pipeline and it keeps its state, its connections and its place.
- [**Time, and things that didn't happen**](#time-and-things-that-didnt-happen): schedules in plain English, and `Expect` for the message that never came.
- [**State machines**](#state-machines): one for each device, order or door, shared across a cluster.
- [**Learning to classify**](#learning-to-classify): a spam filter in nine lines.
- [**Record, replay and dry runs**](#record-replay-and-dry-runs): try a change on yesterday's messages before it touches anything.
- [**And more**](#and-more): Lua, templates, message queues, AI assistants, OpenTelemetry, and a library with the Tarot in it.

## Getting started

Meep2 hasn't had its first release, so for now you build it. You need the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).

```bash
git clone https://github.com/cwenham/Meep2.git
```

```bash
cd Meep2 && dotnet publish src/Meep2.Cli -c Release -o ~/meep
```

Put `~/meep` on your `PATH`, then run an example:

```bash
meep run examples/hello.meep
```

`meep run` runs a pipeline in your terminal. `meep daemon` hosts them in the background, and `meep daemon install` has it start when you log in, on macOS and Linux. Then `meep start`, `meep list`, `meep stats` and `meep tap` start pipelines and look inside them.

## The Message is the user

Most systems ask "who is logged in?" Meep asks "what is this message made from?" `Verify` checks a credential and puts the result in the message's family. A **gate**, written `@permission` on any line, lets a message through only if its family holds that permission.

```
Listen "https://0.0.0.0:8443/notes/" certificate="server.pem" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Fetch "~/notes/today.txt" @permission=ReadNotes
            Send error-status=403 error-reply="{msg.Error}"
```

| Request from | Answer |
|---|---|
| nobody in particular | 401: This server needs requests signed with a Meep credential… |
| Alice, whose credential holds `ReadNotes` | 200: Buy milk. |
| Bob, whose credential doesn't | 403: …bob's credential doesn't hold ReadNotes. |
| Alice, after `meep trust revoke` | 403: …alice's credential, serial 1, is revoked. |

Because permission comes from the family and not from a session:

- **It goes wherever the message goes,** through any number of steps and branches. A message joined from several others by `Batch` or `Zip` needs the permission on every line it came from.
- **Revoking works at the next gate,** even for a message already on its way.
- **Text from outside can't borrow your permissions.** A request, a web page or a model's reply can trigger what you wrote in full, but it can't choose a file or a host unless you say so with `@trust`:

  ```
  Listen "http://0.0.0.0:8080/feeds/"
      Fetch "https://{msg.Query['host']}/feed"    // refused: the request chose the host
      Save "~/requests.log"                       // saved: you chose the file
  ```

  That's also a defence against prompt injection, since what a model says is text from outside too.
- **Private text can be marked.** `Fetch "~/chats/today.md" @sensitivity=compromising` marks what it reads and everything made from it, and errors about those messages leave their text out of logs and traces. They don't leave for another machine or the daemon's log unless the line says `@clear=compromising`, and the pipeline won't load if one would. `meep mark database shop compromising` does it for everything any pipeline reads from there. `meep tap` hides what's in them until you ask. See [How sensitive a message is](docs/verbs.md#how-sensitive-a-message-is-sensitivity).
- **A pipeline can start with less than you have.** `#holds "meep.files.write:~/notes/**"` at the top leaves it able to write there and do nothing else.

Credentials are OpenSSH certificates, issued by your own authority with `meep trust`, and requests are signed with HTTP Message Signatures. Mutual TLS, connection challenges, and granting and revoking from within a pipeline are built in. See [Security in verbs.md](docs/verbs.md#security) and [clients.md](docs/clients.md).

## The Family is the state

By the time a request has been fetched for, taken apart and filtered, the message in hand is a scrap of JSON. But it still descends from the request, so any line can look back with `fam` and the name of an earlier module:

```
Listen "http://127.0.0.1:8085/umbrella/" as Request
    Fetch "forecast.json"
        Extract "$.days[*]"
            Where msg.day == fam.Request.Query['day']
                Send text="{msg.rain}% chance of rain on {msg.day}.\n"
```

`Where` makes its **decision** by comparing a day in the forecast with the question asked three steps earlier. `Send` takes its **action**, answering the right caller, because the open connection is in the family as well. A thousand requests can be in flight without anything to mix up.

The same goes for bringing pieces back together. This waits until everything made from one file has been dealt with, however many lines that was:

```
Watch "~/orders/*.csv" as Orders
    Fetch
        Extract csv=","
            Where msg.Status == "shipped"
                Batch by fam.Orders
                    WriteLine "{msg.Count} orders in {fam.Orders.Name} have shipped"
```

Errors are messages with families too. They travel down the branch until something handles them, and can say what they came from.

### Verbs that remember

Most verbs keep nothing between messages. These have state of their own, implied by what they do, without you declaring it or giving it anywhere to live:

| Verb | What it remembers |
|---|---|
| `Batch` | the messages gathered so far |
| `Zip` | messages waiting for their partner |
| `Classify`, `Learn`, `Forget` | a named tree of what's been learned, which they share |
| `Changed` | the last value for each key, as a hash |
| `Expect` | when each key was last heard from, and its last message |
| `Interval` | how far it has counted, and when it last ticked |
| `Enumerate` | its place in the book |
| `Watch` with `existing=changed` | the size and time of each file it has dealt with |
| `Change`, `Check` | where each [state machine](#state-machines) is |
| `Audit` with `across=true` | the RSA keys it has seen, for as long as the pipeline runs |

The daemon saves it (as does `meep run --state`), so apart from `Audit`'s keys, it outlasts a restart. Give a module a name, as in `Interval 5m as Poll`, and its state follows it when you change its parameters. `meep state show` lists what's kept, and `@state=none` on a line keeps it in memory only. [Saved state](docs/verbs.md#saved-state) has the details, such as why `Batch` leaves a queue's messages for the queue to send again.

## Web servers in two lines

`Listen` takes its protocol from the address, and `Send` with no address answers whoever asked. A chat room is two lines as well:

```
Listen "ws://127.0.0.1:8080/chat/" as Room
    Send "Room" text="{msg.Connection}: {msg.Text}"
```

| Address | What you get |
|---|---|
| `http://`, `https://` | A web server, with client certificates if you want them |
| `ws://`, `wss://` | WebSockets, to answer one client or broadcast to all |
| `tcp://` | Raw TCP, split into messages by line, by ending or by length |
| `meep://` | Messages from [another Meep](#work-spread-across-many-hosts), families and all |

Web servers can share a port, each with a path of its own, even from different pipelines in the daemon. A request nothing answers gets a 500, or the `default-status` and `default-reply` you choose, so callers aren't left hanging.

## An editor that understands pipelines

The [VS Code extension](editors/vscode/README.md) runs Meep's own parser and loader as you type, so it knows what `meep run` knows. Hover over a verb for what it does and what each parameter means. On a schedule, that includes the next three times it will tick:

![Hovering over Interval "every other Thursday at 7pm from Jan 1st, 2027" shows its next three dates and describes its parameters](docs/images/syntax-hover.png)

Mistakes are underlined before you run anything, with a guess at what you meant, and verbs, parameters and message types are offered as you type:

| | |
|---|---|
| ![msg.Cuont is underlined, with the message: Tick has no 'Cuont'. Did you mean 'Count'?](docs/images/syntax-mistake.png) | ![Typing Re offers Read, Record, Reject, Render, Replay and Revoke](docs/images/syntax-completion.png) |

**Show Pipeline Graph** draws the pipeline beside its text and follows every edit. Boxes are coloured by what they do, arrows in and out are labelled with the types of message they carry, and clicking a box goes to its line.

The drawing is also an opinion. A well-shaped pipeline looks pleasant, and a tangle looks like one: tap the same module too many times and its lines fade from pastel to brown, with a note on how to tidy it.

![A graph where one module has five error taps, drawn as dull brown dashed lines, with a note saying they could all sit under one Tap](docs/images/graph-too-many-taps.png)

Other editors can use the same language server: it's `meep lsp`. Without an editor, `meep check` prints the same problems.

## Fault-tolerant clusters

Daemons can form a group that agrees through [Raft](https://raft.github.io), with nothing else to install:

```bash
meep peer add strawberry.local
```

```bash
meep raft init
```

```bash
meep raft add strawberry.local
```

`meep peer add` introduces two daemons, setting up trust both ways over SSH. Each needs an address for the others to reach, [`listen` in its settings](docs/clients.md#a-group-of-daemons-raft). A group of three carries on with one member down, and five with two. The third can be a `--witness`: a small machine, such as a Raspberry Pi Zero, that votes but doesn't run the group's standby pipelines.

A pipeline then says how it wants to use the group, in one line under `defaults`:

- **`standby = on`: one runs it, the others are ready.** The leader runs the pipeline and the others follow its state. If the leader dies, the group elects another in 2 to 4 seconds, and it carries on from the state it followed, losing at most what changed since the last write (`state-flush`, a second unless set, or 5 on an SD card). A planned handover with `meep raft lead` loses nothing.
- **`merge = on`: everyone runs it.** Each member works on what reaches it, and their state merges. What `Learn` learns on one, `Classify` knows on all, and `Expect` counts a key as seen if any member saw it.

```
defaults
    standby = on

Interval "07:00 on weekdays" as Morning
    Fetch "https://api.example.com/forecast"
        Send "https://hooks.example.com/kitchen" text="{msg.Text}"
```

[State machines](#state-machines) are kept in the group's log, so every member agrees where each one is. See [A group of daemons](docs/clients.md#a-group-of-daemons-raft), [Standby](docs/verbs.md#standby) and [Merging](docs/verbs.md#merging).

## Work spread across many hosts

Within one pipeline, `Distribute` makes copies of the branch below it and shares the messages out. Messages with the same key always take the same copy, so they stay in order.

Between machines, `Send` to a `meep://` address. This shares a file's rows among four workers:

```
Read "frames.csv"
    Extract csv=","
        Send "meep://worker-{msg.Index % 4}.local/Frames"
```

Each worker looks up its frames, eight at a time, and sends on what it finds:

```
Listen "meep:///Frames" as Frame
    Distribute 8 by msg.camera
        Fetch "http://cameras.local/{msg.camera}/{msg.id}.json"
            Send "meep://office.local/Results"
```

And the office collects the results:

```
Listen "meep:///Results"
    Insert into Results camera=fam.Frame.camera result=msg.Text
```

`fam.Frame` is a line in the worker's pipeline, on another machine. A message brings its family with it, with the content of whichever ancestors the receiving pipeline names.

Connections are encrypted, and each daemon proves itself to the other before anything is sent. While both daemons run, messages are held until they're acknowledged, sent again after a dropped connection, and taken only once. For work that must outlast the sender, or for workers that come and go, use a queue: the [MeepQ](https://github.com/cwenham/MeepQ) plugin adds RabbitMQ, with `Ack`, `Reject` and `Confirm` to say exactly when a message is finished with.

## SQL

`Insert` makes the database and the table if they aren't there, so storing something is one line:

```
Listen "http://127.0.0.1:8080/readings/"
    Insert into Readings sensor=msg.Query['sensor'] value=msg.Query['value']
        Send text="Saved.\n"

Listen "http://127.0.0.1:8080/latest/"
    Query "SELECT sensor, value FROM Readings WHERE sensor = {msg.Query['sensor']} ORDER BY Id DESC LIMIT 1"
        Send text="{msg.sensor}: {msg.value}\n"
```

- **Holes are values, never SQL.** Each `{…}` in a query is passed as a parameter, so asking for `x' OR '1'='1` looks for a sensor with that odd name, and finds none.
- **Plain `Insert` stores the whole message,** in a table named after its type, with a column for each property.
- **Your own SQLite databases work too,** with `file="~/data/shop.db"`. Messages are matched to columns by name.
- **A `Batch` above an `Insert` is one transaction,** which is all stored or none of it.

See [Databases](docs/verbs.md#databases).

## Plugins

A verb is a C# class with an attribute, and a record for its parameters. Meep works out the rest: the syntax, the checking, the editor's help and the box on the graph.

```csharp
[Verb("Shout")]
[Emits(typeof(Shouted))]
public sealed class Shout(ShoutParameters parameters) : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Shouted(parameters.Text.Evaluate(message).ToUpperInvariant() + "!"));
        return ValueTask.CompletedTask;
    }
}

public sealed record Shouted(string Text) : Message, IHasText;

public sealed record ShoutParameters
{
    [Positional]
    public required Computed<string> Text { get; init; }
}
```

A pipeline names the plugins it needs, from this machine, a GitHub release or a NuGet feed:

```
#plugin "Meep.Loud/bin/Debug/net11.0/Meep.Loud.dll"

Interval 1s count=3
    Shout "tick {msg.Count}"
        WriteLine
```

Meep loads a plugin only if it's signed by someone you trust or pinned to an exact SHA-256, unless you're developing one and say `--dev`. Start with [writing-plugins.md](docs/writing-plugins.md) and [writing-verbs.md](docs/writing-verbs.md), or look at two that exist: [MeepQ](https://github.com/cwenham/MeepQ) for RabbitMQ and [MeepAgent](https://github.com/cwenham/MeepAgent) for AI models.

## Change it while it runs

`meep run --watch` and the daemon change a running pipeline to match its file. Modules you didn't touch carry on, with their state, their queued messages and their open connections. Take a line out to try something, put it back within a week, and it picks up where it left off.

It works in the other direction too. `meep edit` changes a running pipeline and writes the change back to its file, comments kept. If you've changed the file yourself since it was loaded, it's left as you saved it, and you're told. If the file is in Git, that's a signed commit on a `pending` branch, for you to merge or drop, and it keeps whatever anyone else has committed to the file:

```bash
meep edit greenhouse Poll set 10m --message "Poll less often at night"
```

Pipelines can also run straight from a URL or a Git repository, if they're signed by a key you trust or pinned to an exact version.

## Time, and things that didn't happen

`Interval` takes a period, or a schedule as you'd say it:

```
Interval "07:00 on weekdays"
    WriteLine "Up you get."

Interval "every other Thursday at 7pm from Jan 1st, 2027"
    WriteLine "Bins out."

Interval "every 15m between 09:00 and 17:00 on weekdays" zone="Europe/London"
    WriteLine "Stretch."
```

`Expect` speaks up when a message doesn't come. It suits heartbeats, late shipments and backups that quietly stopped:

```
Listen "http://0.0.0.0:8080/heartbeat/"
    Expect by msg.Query['device'] every=15m
        Where msg is Missing
            WriteLine "{msg.Key} has gone quiet since {msg.LastSeen:HH:mm}"
    Send text="Thanks.\n"
```

## State machines

When the family isn't enough, because something in the world has a state of its own, write it down as a machine. `Change` moves it and emits its actions, and `Check` says where it is. There's one for each name, so this looks after any number of microwaves:

```
machine Microwave
    start closed
    closed
        on msg.Door == "open" -> open
        on msg.Button == "start" -> cooking
    open
        on msg.Door == "closed" -> closed
    cooking
        entry Heat power=800
        exit Stop
        on msg.Door == "open" -> open
        on msg.Timer == "done" -> closed

Listen "http://0.0.0.0:8080/microwave/"
    Extract "$"
        Change Microwave name=msg.oven
            Where msg is Action
                WriteLine "{msg.Machine}: {msg.Name}"
```

States can be nested, and a script can choose the move. See [State machines](docs/verbs.md#state-machines).

## Learning to classify

`Learn` and `Classify` share a naive Bayes tree by name, so a spam filter that learns from two folders is short:

```
Watch "~/mail/junk/*.txt" existing=changed
    Fetch
        Learn "mail" class="Junk"
Watch "~/mail/kept/*.txt" existing=changed
    Fetch
        Learn "mail" class="Ham"
Listen "http://127.0.0.1:8080/is-it-junk/"
    Classify "mail"
        Send text="{msg.Class} ({msg.Score:P0})\n"
```

Drop a file into either folder and it has learned from it. It starts giving answers once it has seen 10 of each class. It trains and runs on your own machine, without a model to download. If you have a vault, the tree keeps only a keyed hash of each word, so its file doesn't show what was in your mail.

## Record, replay and dry runs

`Record` keeps messages with their families. `--replay` runs a pipeline on them again, on the recording's clock, and `--dry` has everything that would act on the world say what it would have done instead:

```bash
meep run --replay orders-2026-12-24.meeprec --dry orders.meep
```

So you can try tomorrow's version of a pipeline on yesterday's messages, and see any permission it lacks, before it sends anything.

## And more

- **Scripts and templates.** `Run` runs sandboxed [Lua](docs/verbs.md#run) where an expression won't do, and `Render` fills in [Liquid](docs/verbs.md#render) templates, escaping values for HTML, JSON or Markdown.
- **Taking text apart.** `Extract` reads JSON, CSV and XML, or splits text by lines, separators or a regular expression, and emits a message for each piece.
- **AI assistants.** [`meep-mcp`](docs/meep-mcp.md) lets an assistant see what's running and, only if you allow it, change it. The [MeepAgent](https://github.com/cwenham/MeepAgent) plugin adds `Prompt`, to ask a model, and `Serve.MCP`, to make a pipeline into tools for one.
- **Exact numbers.** `0.1 + 0.2` is `0.3`, and `7 / 2` is `3.5`.
- **Deadlines.** A message can expire, and what's made from it expires with it, so nothing works on an answer no one is waiting for.
- **Secrets.** A vault in the Mac's Keychain or behind a passphrase, with a list of which pipelines and plugins may use each one.
- **Watching it work.** `meep stats` counts what each module has done, `meep tap` shows the messages passing it, and `--otlp` sends traces and metrics to an OpenTelemetry collector. [Synesthesia](https://github.com/cwenham/Synesthesia) shows it all as a live canvas.
- **Certificate audits.** `Audit` finds weak keys and certificates, and [an example](examples/roots-changed.meep) tells you when the roots your machine trusts change.
- **A library.** `Enumerate` and `library['…']` know countries, cities, rivers, primes and phases of the Moon, and can deal you a hand of Tarot.
- **Small machines.** It's tested on Raspberry Pis down to the Zero 2 W.

## Where to go next

| To | Read |
|---|---|
| Learn to write pipelines, step by step | [Tutorial](docs/tutorial.md) |
| Look up a verb | [Verbs and inflections](docs/verbs.md) |
| Look up what can go in a value or a `{…}` hole | [Expressions](docs/expressions.md) |
| Work out what an error means | [Troubleshooting](docs/troubleshooting.md) |
| Write verbs of your own and share them | [Writing verbs](docs/writing-verbs.md), [Writing plugins](docs/writing-plugins.md) |
| Talk to the daemon from a program | [Clients](docs/clients.md) |
| Find your way around the source | [Code map](docs/codemap.md) |
| See why it's the way it is | [Design notes](docs/Design/Chat) |

## Status

Meep2 is a rewrite of [Meep](https://github.com/cwenham/Meep), before its first release. Everything above works today, but the language and file formats can still change without a way to upgrade, until there's a tagged version.

## Licence

[MIT](LICENSE). It includes work by others, listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
