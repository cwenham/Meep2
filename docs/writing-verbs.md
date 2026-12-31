# Writing verbs and inflections

A guide for developers adding a verb to Meep, either to the core modules or in a plugin. It's written against the SDK as it stands on 14 November 2026. For the verbs that already exist, see [verbs.md](verbs.md).

## The words

- **A verb** is a word in Meeplang, such as `Fetch` or `Where`. It's what a pipeline writer types at the start of a line.
- **An inflection** is one C# class that does a verb's work. Most verbs have one. A verb with several, such as `Fetch` (`HTTP` and `File`), has a class for each, and the runtime picks one for each message.
- **A module** is an instance of an inflection, sitting on a line of a pipeline.
- **A message** is an immutable record that flows between modules. Every message type derives from `Message`.

Everything a module author needs is in `Meep2.SDK`: the base classes and attributes in `Meep2.SDK.Modules`, and the message types in `Meep2.SDK.Messages`.

## A first verb

Here's a complete verb, `Shout`, adapted from the test plugin in `tests/Meep2.TestPlugin/Shout.cs` with the error handling a real verb needs:

```csharp
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

/// <summary>Text, shouted: the plugin's own message type.</summary>
public sealed record Shouted(string Text) : Message, IHasText;

/// <summary>Shouts its value: "tick 1" becomes "TICK 1!".</summary>
[Verb("Shout")]
[Emits(typeof(Shouted))]
public sealed class Shout(ShoutParameters parameters) : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = parameters.Text.Evaluate(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }
        context.Emit(new Shouted(text.ToUpperInvariant() + "!"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="Shout"/>.</summary>
public sealed record ShoutParameters
{
    /// <summary>What to shout.</summary>
    [Positional]
    public required Computed<string> Text { get; init; }
}
```

In Meeplang:

```
Interval 1s count=2
    Shout "tick {msg.Count}"
        WriteLine
```

That's the whole pattern: a class with `[Verb]`, a parameters record, `HandleAsync`, and `[Emits]` for the message types it makes. The rest of this guide fills in the details.

## Choosing a base class

Derive from one of three classes. Don't derive from `AModule` or the non-generic `AInflection` directly; their constructors aren't public.

| Base class | For | Example |
|---|---|---|
| `ASource` | A module with no input, which emits of its own accord: a timer, a listener, a file read once. | `Interval`, `Read`, `Listen` |
| `AInflection<TIn>` | A module that handles messages and emits zero or more for each. | `Fetch`, `Where`, `Batch` |
| `APassthrough<TIn>` | A module whose work doesn't change the message, such as writing it somewhere. | `WriteLine`, `Save`, `Send` |

### AInflection&lt;TIn&gt;

`TIn` is the most general type the module can handle: a message type, or an interface that message types implement, such as `IHasText` or `IHasBody`. The runtime never hands the module anything else. Messages of other types skip it.

`HandleAsync` is called one message at a time, in order, so a module can keep state in its fields without locking. Whatever it emits while handling a message becomes a child of that message. Emitting the message it was given passes it on unchanged, which is how a filter works:

```csharp
[Verb("Where")]
[EmitsInput]
public sealed class Where(WhereParameters parameters) : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (parameters.Condition.Evaluate(message))
                context.Emit(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
        }
        return ValueTask.CompletedTask;
    }
}
```

### APassthrough&lt;TIn&gt;

The runtime passes each message downstream straight away, and the module handles its copy on its own thread, so it never holds up the pipeline. When it falls behind, its buffer drops the oldest messages. Because errors are passed on too, a passthrough module only handles an error when nothing comes after it.

A passthrough module can still emit an error if its own work fails, as `WriteLine` does when its text can't be worked out.

### ASource

Override `RunAsync`. The source finishes when it returns, and a pipeline halts once every source has finished and every message has left it. A source that runs until stopped should return, or throw `OperationCanceledException`, when its cancellation token fires.

```csharp
[Verb("Read")]
[Emits(typeof(FileText))]
public sealed class Read(ReadParameters parameters) : ASource
{
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var path = Paths.Expand(parameters.Path);
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        context.Emit(new FileText(path, text));
    }
}
```

A source can emit at any time and from any thread through its context. What it emits has no parent.

## The Verb attribute and constructors

`[Verb("Name")]` names the verb. `Inflection = "HTTP"` names the inflection; without it, the inflection takes the class's name. A verb with one inflection doesn't need to name it.

`Alias = "Authorize"` gives the verb another name a pipeline may write, as `Authorise` does for American spelling. The registry lists the verb under both, and tools and errors use the one written. Give it on every inflection, or the alias has only those that have it.

The class needs one of these public constructors:

- one that takes its parameters record as its only argument, or
- one with no arguments, if the verb takes no parameters.

The registry looks for these when it registers the class and refuses it otherwise. Other constructors are fine alongside, as `WriteLine` has one that also takes a `TextWriter` for tests.

A new instance is made for each module in a pipeline, and again when the runtime replaces one (see [Errors](#errors)).

## Roles

Every verb has a role: a word for what it does with messages, so tools can show a module without knowing its verb. Synesthesia draws each role as its own shape, and the daemon's graph (`GET /pipelines/{name}/graph`) and `meep lsp`'s hovers give it. How drawings show roles is in [drawing-pipelines.md](drawing-pipelines.md).

| Role | What the verb does | Worked out, or declared | Core verbs |
|---|---|---|---|
| `Source` | Makes messages itself. | Any source that doesn't declare `Inlet`. | `Interval`, `Read` |
| `Inlet` | A source whose messages come in from outside the pipeline. | Declared. | `Listen` |
| `Filter` | Passes on some of what it receives, unchanged, and drops the rest. | Declared. | `Where` |
| `Outlet` | Sends messages out of the pipeline. | Declared. | `Send`, `Save`, `WriteLine` |
| `Tap` | Receives another module's messages without being indented under it, so it can be drawn as a wire from that module. | Declared. | `Tap` |
| `Router` | Spreads messages over copies of the branch beneath it. | Any module that implements `IRouteMessages`. | `Distribute` |
| `Step` | Anything else: fetches, reshapes, combines, classifies. | Any other module that handles messages. | `Fetch`, `Extract`, `Batch`, `Learn`, … |

Most verbs needn't say: the registry works the role out from the class. Declare it with `[Role]` beside `[Verb]` when that isn't enough:

```csharp
[Verb("Listen", Inflection = "TCP")]
[Role(VerbRole.Inlet)]
public sealed class TcpListen(TcpListenParameters parameters) : ASource { … }

[Verb("Where")]
[Role(VerbRole.Filter)]
[EmitsInput]
public sealed class Where(WhereParameters parameters) : AInflection<Message> { … }

[Verb("Save")]
[Role(VerbRole.Outlet)]
public sealed class Save(SaveParameters parameters) : APassthrough<Message> { … }
```

Being a passthrough doesn't make a verb an outlet: one that counts or logs the messages going past is a step, so an outlet says so.

`[EmitsInput]` alone doesn't make a filter: `Tap`, `Learn`, `Forget` and `Distribute` pass on what they receive too, but they pass on all of it.

The registry refuses a role that doesn't fit the class: `Source` and `Inlet` are for sources only, the others for modules that handle messages, a `Filter` needs `[EmitsInput]` (or to be a passthrough), and a `Router` needs `IRouteMessages`. It also refuses inflections of one verb that disagree, so put the same `[Role]` on each.

## Parameters

The parameters record is an ordinary C# record with public `init` properties and a public parameterless constructor (a record without a primary constructor has one). The loader fills it in from the pipeline line.

### Names

Properties are written in kebab case in Meeplang: `MaxSize` is `max-size`, `CountStart` is `count-start`. Matching ignores case and hyphens. A parameter can be given on the module's line or on a line of its own under it:

```
Fetch "https://api.example.com/big.json" timeout=30s
    max-size = 1048576
```

Parameter lines come before any modules under the module; one written after them is refused.

At most one property can be marked `[Positional]`. It's the value written straight after the verb without a name, such as the URL in `Fetch "https://…"`.

Mark properties the verb can't do without as `required`. The loader reports a missing one, saying how to give it. Give the others a default with a property initialiser.

### Types

| Property type | Written as | Notes |
|---|---|---|
| `string` | `"text"` | |
| Whole numbers, `decimal`, `double` and so on | `100`, `2.5` | The loader says when a number doesn't fit the type. |
| `bool` | `true`, `false` | |
| `TimeSpan` | `5s`, `250ms`, `1m` | |
| An enum | a bare name, as in `mode=append` | Matched ignoring case. A wrong name lists the choices. A message's member can be an enum too, and is compared the same way: `Where msg.Event == deleted`. Declare its values in order, from the least, if they have one. |
| Any type implementing `IParsable<T>` | `"text"` | Parsed when the pipeline loads, as `JsonPath` is. |
| `Computed<T>` | any expression | Worked out for each message. See below. |
| `ModuleReference` | a module's name, as in `Tap Schedule` | The loader connects the named module to this one. |
| `ModuleOrCondition` | a module's name, or a condition, as in Expect's `after=Orders` or `after=msg.Kind == "order"` | A bare name is a module's, checked when the pipeline loads but not connected; anything else is a condition. `Matches(message)` says whether a message came from the module (or descends from one that did), or the condition is true for it. |
| `Book` | a book's name, as in `"Countries"` | Looked up in the library when the pipeline loads. |
| `TableName` | a bare name, as in `into Orders`, or text for one with spaces | A table's name, the same for every message. |
| `TextWithValues` | text with holes, as in `"SELECT * FROM Orders WHERE Id = {msg.Id}"`, or an expression that reads the message | The written text and its holes kept apart (`Parts`, `Holes`), so the verb can pass the holes' values as it likes, as Query passes them as SQL parameters, never pasted into the text. `For(message, placeholder)` gives the text with a placeholder for each hole, and the values. `WrittenInFull` is false when a message chooses the whole text (`Chosen`), which a permission check should be given (Q765). |
| `NamedValues` | any `name=value`s the verb has no parameter for, as `Insert`'s `sensor=msg.Name` | Each a `NamedValue` with a `Computed<object?>`. Only one property of a record can have this type. A name given twice is a load error, and one a letter or two from one of the verb's own parameters gets a warning. |

Make the type nullable (`int?`, `TimeSpan?`, `Computed<string>?`) for an optional parameter with no default.

Every type except `Computed<T>` must be the same for every message: the loader reports a value that uses `msg` or `fam`, saying the parameter can't.

### Computed&lt;T&gt;: values worked out for each message

Use `Computed<T>` for anything a pipeline writer might want to take from the message: a URL template, a condition, a key. Call `Evaluate(message)` to get the value.

- A value that doesn't use the message is worked out once when the pipeline loads, and `IsConstant` is true.
- `Evaluate` throws `EvaluationException` when it can't work out a value, for instance when a member it reads isn't there. Catch it and emit an error, as the examples above do. Don't let it escape.
- A message whose type the expression doesn't fit skips the module, as with `@bypass`. So `Fetch "https://example.com/{msg.Name}"` lets messages without `Name` past untouched. A filter's condition is the exception; see `[FilterCondition]` below.
- In C# code and tests, make one with `Computed<T>.Constant(value)` or `Computed<T>.From(message => …)`.
- For text the message shouldn't steer, such as a path, call `Pieces(message)` on a `Computed<string>` instead. It gives the value in `TextPiece`s, marking each that came from a `{msg…}` hole (`FromMessage`), so a module can check those pieces alone, as Save and Fetch.File do with paths. A value made with `From` is one piece, from the message; one made with `Constant` is one piece, not.

`[ForErrors]` marks a `Computed<T>` that's only worked out for errors, as `error-reply` is on a `Send` that replies. When a record has one, its other `Computed<T>` parameters are only for messages that aren't errors, so an expression written for one kind doesn't keep the other kind out of the module.

`[WhenGiven]` marks a `Computed<T>` that a message needn't have a value for, as `add` is on a `Watch` that takes messages. Members it reads that aren't there give null, and a message it doesn't fit still goes into the module, so check `AppliesTo` before `Evaluate`.

`[FilterCondition]` marks a filter's condition, as `Where`'s is. Messages whose type it doesn't fit then go into the module instead of skipping it, so the filter can drop them as it drops those the condition is false for, and the loader warns which types it will drop. Drop them by checking `AppliesTo` before `Evaluate`:

```csharp
if (parameters.Condition.AppliesTo(message.GetType()) && parameters.Condition.Evaluate(message))
    context.Emit(message);
```

Errors the condition doesn't fit still skip the module, as they do any other.

When the module emits its input (`[EmitsInput]`), the loader narrows the types it passes on by the condition's type tests, so the modules under `Where msg is JsonMessage` only count `JsonMessage` as reaching them. That's only right if the module passes on nothing the condition is false for, so don't mark a parameter `[FilterCondition]` unless it does. A passthrough module (`APassthrough<T>`) passes messages on before it sees them, so the loader never narrows what it passes on.

### Checking values

Check a value in the property's `init` accessor and throw `ArgumentOutOfRangeException`, `ArgumentException`, `FormatException` or `InvalidOperationException`. The loader reports the exception's message on the pipeline line, as a load error:

```csharp
/// <summary>How long between ticks.</summary>
[Positional]
public required TimeSpan Period
{
    get;
    init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Period), "The period must be longer than zero.");
}
```

Write the message for the person writing the pipeline. The loader strips .NET's ` (Parameter 'name')` suffix.

Checks that need several parameters together belong in `ICheckedParameters`, on the parameters record: the loader calls its `WhyNot()` once every parameter is set, and reports what it returns after the verb's name, as Expect says "Expect takes every= for a key that goes quiet, or after= and within= for a follow-up, not both". `IChosenByParameters` (below) is for choosing between inflections, and only checks when the pipeline loads if no parameter reads the message. `ICheckedParameters.Warnings()` can also say what's allowed but likely a mistake, each a sentence of its own, reported as warnings when the pipeline loads, as Extract warns about a regular expression's group that its own `Text` hides.

`IDescribedParameters` lets a parameters record say what it means in plain words: `Summary` is a short form for the pipeline drawing's box, and `Notes(context)` are sentences for the editor's hover and `meep check`, worked out against the clock and the pipeline's settings in a `DescriptionContext`, as Interval's schedule gives its next three times. A parameter type of your own that reads itself from text (`IParsable<T>`) can throw `TextFormatException` with where in the text it went wrong, and the loader underlines that word rather than the whole value. One that also takes a duration, as Interval's `Schedule` takes `5m`, implements `IReadsDuration<T>`, and is told how the duration was written, so it can refuse `07:00` where a time of day was meant.

### The keywords: `by`, `into`, `from`, `where` and `per`

A parameter called `By` can be written as a keyword without `=`, as in `Zip by msg.OrderId`. `Zip` and `Distribute` both use it, as a `Computed<object?>?`. `Into`, `From` and `Where` can too, as SQL writes them: `Insert into Orders`, `Delete from Orders where "Total = 0"`. `Per` can too, as in `Changed msg.Revoked by msg.Thumbprint per fam.Tick`. Followed by `=`, each is an ordinary parameter, as `Verify from=` is. The parser's list is `s_keywordArguments` in `LineParser.cs`.

Use a phrase for what the verb works on, where it reads clearly and can mean only one thing: `Changed msg.Size by msg.Path` rather than `Changed value=msg.Size key=msg.Path`. Use `key=value` for optional parameters that change how it behaves, such as `forget=2h` and `limit=500`.

## Messages

### Making a message type

A message type is a record deriving from `Message`. Make it `sealed` unless other types should derive from it:

```csharp
/// <summary>What Interval emits each time it fires.</summary>
public sealed record Tick(long Count) : Message
{
    /// <summary>The text given with Interval's payload parameter, if any.</summary>
    public string? Payload { get; init; }
}
```

Its public properties are what Meeplang expressions read, as in `msg.Count`. Give them XML doc comments; they're the only documentation many pipeline writers will see.

Implement the content interfaces where they fit, so other verbs can take your messages without knowing your type:

| Interface | Means | Used by |
|---|---|---|
| `IHasText` | The content reads as text. `ToText()` and `{msg}` use it. | `Extract`, `WriteLine`, `Save`, `Classify` |
| `IHasBody` | It has a body of bytes, possibly streamed. | `Send` |
| `IHttpRequest` | It's an HTTP request: its method, address and headers, as well as its body. | `Verify`, to check a signature over the request |
| `IHasPath` | It's about a file. | |
| `IHasDynamicMembers` | Its members are only known when it arrives, as JSON's are. Expressions read them by name for each message instead of checking them at load. | `JsonMessage`, `CsvRow`, `RegexMatch`, `XmlNode` |
| `IHasDynamicElements` | Its values can be read by position too, as `msg[0]`, for each message. | `CsvRow`, `RegexMatch` |
| `[DynamicMembersFirst]` (an attribute, with `IHasDynamicMembers`) | Its members by name come before its typed members of the same name, so `msg.Id` on a row with an `Id` column, or JSON with an `"Id"`, is that value, not the message's own (sql.md, Q768). | `Row`, `JsonMessage`, `CsvRow` |
| `IHasTextMemory` | Its text is part of a larger text, readable as `ReadOnlyMemory<char>` without making a string of it. Implement it explicitly, so it isn't a member pipelines see or the codec writes. A verb that works on characters should read `TextMemory` when a message has it. | `TextPart`, `RegexMatch`, `CsvRow` |

Messages don't change once made. To change one, copy it with `with`: the copy is a new message, with its own `Id`, whose parent is the original. Two messages are equal only when they have the same `Id`.

### Storing messages in tables

Query, Insert, Update and Delete store a message as a row by a convention (sql.md): a column for each of its type's data properties, its `Id` and `Created`, in the table named after its type. Attributes in `Meep2.SDK.Tables` change that for a plugin's own types:

| Attribute | On | Says |
|---|---|---|
| `[Table("Orders")]` | the type | The table's name. Meep's own types use plurals: `Ticks`, `HttpRequests`, `Errors`. |
| `[Column("order_id")]` | a property | The column's name. |
| `[Key]`, `[Key(Order = 1)]` | properties | The key, in place of `Id`, which is stored as well. |
| `[Indexed]`, `[Indexed(Unique = true)]` | a property | An index, when Meep makes the table. |
| `[NotStored]` | a property | Leave it out, as for bytes kept as text already, or anything large. |

`TableLayout.Of(type)` gives what the convention makes of a type. How values become a column's, and come back, is `ColumnTypes`: `SqliteColumnTypes.Default` is what Meep's verbs use. A plugin for another database engine derives its own map from `ColumnTypes` or `SqliteColumnTypes`, overriding `DeclareOwn`, `StoreOwn`, `ReadOwn` and `WhyNotOwn` as its engine differs, and adds types of its own with `With(columnType)`, each a `ColumnType` that says what it declares, which .NET types it stores and how, and what it reads back (Q767).

A plugin's own kind of value, such as a place on a map, is stored as JSON unless its type says otherwise with `[StoredBy(typeof(PlaceColumn))]`, naming a `ColumnType` with a parameterless constructor (Q782). Every engine's map uses it, Meep's SQLite verbs included, after any mapping added with `With`. Give one for each engine whose types differ, and override `Suits(map)` in each to say which maps it's for, as `map is SqliteColumnTypes`. Meep learns the attributes as it loads the plugin, so `Query` reads a column declared as the `ColumnType` says back as the plugin's type. A column made for the value takes what its `ColumnType` stores, whatever the engine's rules would say of it, so a `POINT` column holding text is fine in SQLite.

### Declaring what a module emits

The loader checks expressions against the types a module can emit, so declare them:

- `[Emits(typeof(Tick))]` for each message type the module makes. Use it more than once for several.
- `[Emits(typeof(TcpConnected), When = "Connections")]` for a type that a `bool` parameter turns on.
- `[EmitsInput]` for a module that passes on what it receives, as a filter does. Its output then has the same types as its input.

Errors never need declaring: any module can emit them.

Message types a module declares, and public message types in its assembly, become names that `is` can test, as in `Where msg is Tick`.

### Parents and family

A message emitted while handling another becomes its child. A message that combines several, such as a batch, names them itself:

```csharp
context.Emit(new Batched { Parents = new Parents(_items) });
```

`msg.Fam` (written `fam` in Meeplang) finds a message's ancestors by the name of the module that emitted them, so later modules can reach back to, say, the request a response came from.

Since every message keeps its parents, whatever holds a message holds all its ancestors too, and Meep never cuts them off. So a module that keeps state between messages:

- **Keeps values, not messages.** A cache of the last record split from a file should hold the record's text, not the record: the record holds the file it came from, all of it. Measured, keeping one record of a 5 MB file split into 10,000 kept the whole file in memory, about 10 MB as .NET text; keeping one record's text would keep 500 bytes.
- **Starts each message afresh** rather than making it from the one before with `with { … }`. A message made with `with` is a child of the one it's made from, so each new one holds the last, and that one the one before: a running total made that way grows a chain that's never let go, about 88 bytes a message, or 72 MB a day at ten a second. Make a new message from the values instead: `new Count(total)`.

### Expiry

A message's `Expires` is set to the earliest of its own and its parents' when it's emitted. A module can bring a deadline forward by setting `Expires` but can't put it back.

`expires` under `defaults` gives a source's messages a lifetime, unless they have or inherit one, and `@expires` replaces what a module's messages would have. Either is counted from when the message is emitted. A parent that's new with it gets one too, so a source shouldn't make one new message and descend many later ones from it: with a default lifetime, they'd all expire with the first. What proved a connection is the exception, since every message from the connection descends from it: a `ConnectionProof` or a certificate marked `ProvenByTls` gets no lifetime of its own.

## Errors

There are two ways for a module to fail:

- **Expected failures**, such as a server that doesn't answer, a file that's missing, or an `EvaluationException`: call `context.EmitError("…", exception)`. This emits an `ErrorMessage` in place of a result, and the module carries on.
- **Unexpected failures**: just let the exception escape. The runtime emits an `ErrorMessage` with the message being handled as its parent, then disposes the module and makes a fresh one for the next message. Any state in its fields is lost.

So catch what you can foresee and report it in words a pipeline writer understands, such as `"https://example.com didn't answer within 10s"`.

To report an HTTP-style failure with more detail, derive a record from `ErrorMessage`, as `HttpErrorMessage` does, and emit it with `context.Emit`.

### Receiving errors

`ErrorMessage` derives from `Message`, so a module with `TIn` of `Message` takes errors too, unless the pipeline says otherwise with `@no-errors`. Errors skip modules whose input type they don't fit.

An error counts as handled once a module takes it and doesn't pass that same error on. So the last module in a branch handles any error it takes, and a filter that emits its input passes errors along. Two calls change that:

- `context.Answered(error)` says the module has answered the error for whoever was waiting, as `Send` does when it replies to a request with an error. The error policy then logs it but doesn't count it towards stopping the pipeline.
- `context.LeftAlone(error)` says the module took the error but did nothing with it, so it still reaches the error policy.

If your module has nothing sensible to do with errors, take a narrower `TIn` than `Message`, or check `message is ErrorMessage` and decide.

## Permissions

A pipeline gates a module with `@permission=Name` (see [Gates](verbs.md#gates-permission)). A verb can need permissions of its own, in two ways.

**Always:** put `[RequiresPermission("Name")]` on the inflection's class, once for each permission. No pipeline can remove it; `@permission` adds to it, and both are needed. Every message must hold it to reach the inflection, and a source's pipeline must hold it for the source to start. It's on the class, not the verb, so each inflection can need something different, as long as they take different message types: a message that more than one inflection takes by its type needs what each of them needs. Inflections chosen for each message (`[ChosenForEachMessage]`) are chosen after the gate, so they must all require the same permissions; the registry refuses a verb whose don't. A name that isn't a permission's is an error when the verb is registered too.

```csharp
[Verb("Authorise", Inflection = "Permission", Alias = "Authorize")]
[RequiresPermission("AuthorisePermission")]
public sealed class AuthorisePermission(AuthorisePermissionParameters parameters) : AInflection<Credential> { … }
```

A verb that acts on credentials, certificates, permissions or grants should take them typed, as `Authorise` and `Revoke` do, so each inflection is chosen by type before its gate. Pipelines turn text into them with `Parse`. If your verb reads text itself, read it with `SecurityText.Read` (or `Read<T>`, or `KindOf` to tell what it is without reading it), the one reader `Verify` and `Parse` share, rather than parsing it yourself.

**For some messages:** call `context.Demand("meep.files.read", message, target)` in `HandleAsync` before doing the gated thing, such as `Fetch.File` reading a file outside its `root`. `target` is what you're about to touch, such as a file's full path, which a scoped permission the message holds must match; leave it out to need the permission as named. If the message doesn't hold it, `Demand` throws `PermissionDeniedException`. Let it escape: the runtime emits a `PermissionDenied` error in place of the message and counts it as denied, without restarting the module or counting it towards stopping the branch. `context.Holds(…)` asks the same question without refusing. Both honour the module's `@proof`, as its gate does.

**Proof by default:** `[DefaultProof(Proof.RequestSignature, Proof.Connection, Proof.Tls)]` on an inflection's class says its gate needs credentials proven in one of those ways, not only presented, unless the line says otherwise with `@proof` (`@proof=any` accepts a bearer credential). `Authorise` and `Revoke` have it. Use it for a verb that changes something lasting, such as the trust store.

**Where its input came from:** a verb that acts on what a request named, such as which credential to grant to, should make sure the request's signature covers it. `Authorise` and `Revoke` refuse what was read from a header the signature doesn't list, since it could have been changed on the way.

**Files and the network:** a verb that touches the machine checks Meep's own permissions (`MeepPermissions.FilesRead`, `FilesWrite`, `NetworkListen`, `NetworkSend`; see [Meep's own permissions](verbs.md#meeps-own-permissions)) with the target's kind, so a scope is matched the way people expect:

- `context.DemandFile(MeepPermissions.FilesWrite, message, path)` matches a scoped permission against the path's real form, with links and `..` followed and the case on disk (Q269), and reads the scope's fixed start the same way. Pass the path you're about to open, and `writtenInFull: true` when the pipeline wrote it in full, so no message chose it: work the parameter out with `Pieces(message)` and pass `pieces.WrittenInFull()`. Then text from outside can trigger the write without being trusted with the permission ([verbs.md](verbs.md#meeps-own-permissions), lineage-holds.md Q372). Leave it out when you can't tell, and the check is narrowed as for a path the message chose.
- `context.DemandEndpoint(MeepPermissions.NetworkSend, message, uri.IdnHost, uri.Port)` matches `host:port`, the host in lower case as written. Pass `writtenInFull: pieces.HostWrittenInFull()` for an address whose host and port the pipeline wrote in full, even if a `{msg…}` hole comes later, in its path or query. Check again before following a redirect to another host or port, or connecting anywhere the far end chose, without `writtenInFull`; an upgrade from http to https on the same host, from port 80 to 443, may keep the first address's. It returns a `NetworkReach`: `Any` when the host was allowed by name, or `Public` or `Private` when only `meep.network.send:public` or `:private` allowed it (Q313). Then connect only to an address of that kind, resolving the name as you connect: Meep's own verbs do it with a connection callback (`Reaching` in `Meep2.Shared`), and keep such connections apart from others. For `Any`, leave the handler's `Proxy` unset, so it has the usual one, which `meep` keeps from this machine's addresses (Q993). For `Public` and `Private`, set `UseProxy = false`: with a proxy, the callback is given the proxy's address to check, not the host's (Q994).
- A source passes `null` for the message: the pipeline's own credential counts, which every message a source emits descends from. Call it before binding or opening, as `Listen` and `Read` do. The runtime turns a refusal there into a `PermissionDenied` from the source, counts it as denied, and stops the source rather than restarting it.
- Without a scope to match, these cost what a kept gate answer costs: the real path is only worked out when a scope needs it.
- A pipeline you build in code, in a test or a host of your own, holds nothing unless you say who vouches for it: `new PipelineOptions { Credential = PipelineCredential.Owner("a test built it") }`. The test helpers do this for you.

A verb in Meep's own modules that reads, writes, listens or sends must make these checks; a plugin's should too, though nothing makes it. A plugin is trusted code (below), so its checks are a courtesy to whoever runs it, saying what it touches; leaving them out isn't a way round anything the process couldn't already do.

**Saying what you check:** put `[ChecksPermission(MeepPermissions.FilesWrite, "each file it writes")]` on the inflection's class for each permission it checks in code. It changes nothing when the pipeline runs; `meep lsp`'s hover and the verb catalogue (`checks`) show it, so people can see what a verb needs (Q315).

**Text from outside:** put `[Untrusted]` on an inflection that brings in text written by people the pipeline's author doesn't vouch for: requests, pages, replies from a server, messages from a chat, a model's output. What it makes, its errors included, is then trusted with nothing verified before it unless the line's `@trust` lists what to trust it with, so the text can't choose a target with the pipeline's permissions, or pass a gate, though it can trigger what the pipeline names in full ([verbs.md](verbs.md#meeps-own-permissions), lineage-holds.md Q368 and Q372). A credential verified below it still counts. Put it on each inflection that brings text in, not on the verb: Meep's `Fetch.HTTP` has it and `Fetch.File` doesn't. Messages it passes on as they are keep their own narrowing.

**Text that gives orders:** put `[FollowsInstructions]` on an inflection that does as its text says, as one that asks a language model does. Whoever wrote the text has a say in what it makes then, whatever you or the pipeline's author told the model. It changes nothing when the pipeline runs. It has the loader warn where text from outside and something sensitive both reach the module, and a line below it can send off the machine ([verbs.md](verbs.md#leaving-the-pipeline-clear), sensitivity.md Q856). It's usually `[Untrusted]` as well, for what it answers.

**How sensitive it is:** put `[Sensitivity(Sensitivity.Compromising)]` on an inflection whose messages are sensitive by their nature, such as one that reads a mailbox. Put `[Sensitivity(Sensitivity.Benign)]` on one that brings in nothing of its own, only what its input has, as `Extract` and `Render` do: what it makes is then exactly as sensitive as its input. Leave it off one that brings in something nobody has spoken for, such as a file or a page. What's made from a message is always at least as sensitive as it is, so there's nothing to pass on yourself ([verbs.md](verbs.md#how-sensitive-a-message-is-sensitivity), sensitivity.md Q840).

Only the pipeline's author can say that what you make is less sensitive than its input, with `@lower`. Your code can still read any ancestor with `message.Fam` or `message.Parents`, though expressions, templates and scripts can't read a more sensitive one. If you make something of an ancestor's content, name it in `Parents` too, so the result is as sensitive as it is. A message with another message in a property of its own, as `Zipped` has two, can't be lowered.

**Reading a marked file:** people can say how sensitive a file is with `meep mark` ([verbs.md](verbs.md#marking-databases-and-files-meep-mark)). `context.DemandFile` with `MeepPermissions.FilesRead` looks up the file's mark, and what you make for that message is at least that sensitive. What you make later, such as when you're flushed, is as sensitive as the most sensitive file read so far. There are three things to know:

- **Say which files at load,** so the loader can tell before anything runs. Implement `IReadsFiles<TParameters>`, whose `FilesWith` returns a `FilePlace`: `FilePlace.Of(path)`, or `FilePlace.Unknown` if the parameters don't say.
- **Pass `carryMark: false`** if nothing in the file reaches your messages, as when it's a key or a certificate. Do the same if each message is about a different file, and give each its own level, as `Watch` does: `Sensitivity = context.SensitivityOf(path)`.
- **If you read it some other way,** without `DemandFile`, call `context.Taken(level)`.

For what you write, `Exit.Disk(FilePlace.Of(path), path, writtenInFull)` has the mark looked up as the limit.

**What an error can say:** an error's text is left out of the log and traces when the message is `delicate` or above, as it may quote it. If part of it is safe to show, give that as `SafeText`: `context.Emit(new ErrorMessage { Error = $"Can't write {path}: the disk is full.", SafeText = "The disk is full.", Exception = exception })`. It must never quote the message, or anything worked out from it, such as a path. Without it, only the exception's type is shown. `context.Notice` works the same way: pass `quotesMessages: false` if the text can't quote a message, and it's always shown.

**Where messages leave:** a verb that writes, sends or keeps what's in a message says where it goes, so the loader can check it before anything runs, and asks before it lets each message out:

```csharp
[Verb("Post")]
[Role(VerbRole.Outlet)]
[ChecksPermission(MeepPermissions.NetworkSend, "where it sends")]
public sealed class Post(PostParameters parameters) : AInflection<Message>, IHasExit<PostParameters>
{
    public static Exit ExitWith(PostParameters parameters, bool forErrors) => Exit.To(new Uri(parameters.Server));

    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.DemandClear(message, Exit.To(new Uri(parameters.Server)));
        // … then send it.
    }
}
```

- `Exit.To(uri)` is an address, `Exit.ToClient(address, encrypted, header)` the client of [a request you serve](#leases), `Exit.Disk(path, writtenInFull)` a file, `Exit.Output` the pipeline's output, `Exit.Learned` a model that keeps what it's taught, `Exit.State` a store of what the module did, and `Exit.Somewhere(encrypted)` a place that isn't known until a message comes. `Exit.None` is for when nothing of the message leaves with these parameters. If a parameter is a `Computed<T>`, its `ReadsMessage` says whether it was worked out from a message.
- `DemandClear` throws `NotClearedException` if the message is too sensitive for there, or for the line's `@clear`. Let it escape: the runtime emits a `NotCleared` error about the message, without counting it as a failure. Call it before anything leaves, and again for a redirect or anywhere else the far end chose. .NET's `HttpClient` and `ClientWebSocket` follow redirects without asking you, so give them a handler with `AllowAutoRedirect = false`. `IsClear` asks without refusing.
- If you leave `IHasExit` out, the runtime checks each message before your verb gets it, by what the class declares, and takes the worst case. One with `[ChecksPermission]` for `meep.network.send` is held to send unencrypted, so it's never given anything `compromising`; another outlet is held to send anywhere, and one that checks `meep.files.write` or `meep.data.write` to write to the disk ([verbs.md](verbs.md#leaving-the-pipeline-clear), sensitivity.md Q848).
- Put `[KeepsState]` on an inflection that keeps something in `context.State`, so the loader can warn when a `grave` message means it won't be saved.

**What a connection proved (a Listen of your own):** a verb whose role is `Inlet` (`[Role(VerbRole.Inlet)]`), and only such a source, may mark what its connections prove, through these calls on the context (Q266 C). Make every message from the connection descend from what they return, by giving it `Parents = new Parents(proof)`, and `Verify` without `from=` will check it:

- `context.ProvenByTls(peer)`: the client certificate a TLS handshake received (`HttpContext.Connection.ClientCertificate`), as a `Certificate` marked `ProvenByTls`. Only pass the certificate the handshake proved; anything else would let a pipeline vouch for whoever it liked.
- `context.Challenge()`: a nonce for `ConnectionChallenge.ChallengeLine`, which the client must answer within a minute.
- `context.ProveConnection(nonce, answer, binding, tls)`: the `ConnectionProof` the client's answer makes, using up the nonce. `binding` is `ConnectionChallenge.BindingOf(yourCertificate)` under TLS, and null otherwise; `tls` the certificate from `ProvenByTls`, if there's one too. It throws `FormatException` for an answer it can't read or a nonce it didn't issue; whether the signature is good is `Verify`'s question. `context.ForgetChallenge(nonce)` lets go of one that won't be answered.
- `context.UnderPipeline(proof)`, or `UnderPipeline(certificate)` where there's only a client certificate: the same proof, descending from the pipeline's own credential as it is now. Call it for each message, or batch of them, if a connection can bring more than one, and keep what it returns for the next. A live change can give the pipeline another credential while the connection stays open, and each message should descend from the one the pipeline had when it came (Q797). Gates go by what the pipeline holds now either way (Q811), so a module that keeps messages and makes something from them later needs nothing like this.

`ConnectionChallenge` in `Meep2.SDK.Security` has both sides of the protocol, so a client verb can answer as `Send` does: `TryReadChallenge`, `SignedData`, `AnswerLine` and `BindingOf`, with an SSH signature in the `meep-connection` namespace (`SshSigner` in `Meep2.Security` makes one from a key file). See [clients.md](clients.md#the-connection-challenge).

**Meep's own folder:** no file check passes for a path in `~/.meep` (or the pipeline's `PipelineOptions.MeepFolder`) outside its `trees` folder, whatever the message holds (Q321, Q753). A verb that keeps its own data there should do it as Meep's own code, not through `DemandFile`. Put `[FilePath]` on each parameter that names a file or folder the verb reads or writes, with `RelativeTo = nameof(Root)` when relative paths start from another parameter's folder: then a path written in full in Meep's folder, or whose fixed start is, stops the pipeline loading, rather than being refused message by message. A verb that opens files without `DemandFile` isn't stopped by any of this, so always call it.

**Scripts:** a verb takes a script embedded in the pipeline through a parameter of type `EmbeddedScript`: written under the parameter (`value = lua:`), on one line (`lua'…'`), or named, as in `value = Fahrenheit` or `value = Conversions.Fahrenheit`. The loader compiles it, sandboxed, and gates the module on `meep.scripts.run` for the script's language (`meep.scripts.run:lua`) and on any `@permission` and `@proof` a named script carries, so a message that doesn't hold them is refused before the module sees it, and the module can't start if the pipeline's own credential doesn't hold `meep.scripts.run` for the language. The verb checks none of this itself; it calls `Run(message, context)` with the message it's handling and its own context, so the script's own messages descend from it and hold no more than it did, and what the script does on the machine (`meep.read`) is checked through the context against both the message and the script's `holds=`. A refusal the script doesn't catch comes out of `Run` as a `PermissionDeniedException`; let it go, and the runtime makes a `PermissionDenied` of it, as for `Demand`. `Run` throws when the script fails, runs out of time or memory, or returns something that can't go in a message; let it, and the runtime makes an error of it that follows the error policy. A script may read `Credential`, `Certificate`, `Permission`, `Grant`, `AuthorityKey`, `PipelineCredential` and `VerifiedMessage`, but never construct a `VerifiedMessage` or a `ConnectionProof`, or mark a certificate as proven by TLS: a script returns data, and only verbs make messages. Meep runs only languages it can hold to its gates (Lua for now); a language that could reach .NET's reflection would run as trusted code, as a plugin does, and isn't offered.

`Demand`, `Holds` and `DemandFile` take an `Attenuation` as well, for a part of a module that may use less than its message holds, as a script with `holds=` does: then both must allow it. It narrows only Meep's own permissions.

A `PermissionDenied` is an `ErrorMessage` with `Gate` (the module), `Needed` and `Reasons`. Only the runtime makes one. In a passthrough module, `Demand` can't stop the message going on, since it already has; use `[RequiresPermission]` or `@permission` there. `Save` still uses `DemandFile`, since what it refuses is the write, not the message.

## Several inflections

To give a verb several inflections, write a class for each with the same verb name and different inflection names:

```csharp
[Verb("Fetch", Inflection = "HTTP")]
[Emits(typeof(HttpResponse))]
public sealed class HttpFetch(FetchParameters parameters) : AInflection<Message>, IChosenByParameters<FetchParameters> { … }

[Verb("Fetch", Inflection = "File")]
[Emits(typeof(FileText))]
public sealed class FileFetch(FetchParameters parameters) : AInflection<Message>, IChosenByParameters<FetchParameters> { … }
```

Rules:

- A verb can have a source for the start of a line and an inflection that takes messages, as `Watch` does. The loader chooses by where the line is. Both can use one parameters record's settings, and `[KeepsStateAs("Watch")]` on one keeps its state under the other's name, so an edit that turns one into the other loses nothing.
- A verb's other inflections must agree on whether they're sources, on whether they're passthrough modules, and on their [role](#roles). The registry refuses one that doesn't.
- Two classes can't give the same verb the same inflection name.
- They can share a parameters record, as `HttpFetch` and `FileFetch` share `FetchParameters`, or have their own. With records of their own, a line is bound to each and only the inflections whose record it fits are kept, so a required parameter that only one record has chooses that inflection: Extract's `split=`, `regex=`, `xpath=` and `csv=` do this. Give `Usage` on one inflection's `[Verb]` to say how the verb is written when a line fits none of them, or two equally badly, rather than one inflection's complaints: "Extract takes one of a JSONPath, split=, regex=, xpath= or csv=, …".

### How the runtime chooses

1. **By message type.** Each message goes to the inflection with the most specific `TIn` that accepts it.
2. **By parameters.** An inflection that implements `IChosenByParameters<TParameters>` can refuse parameters it can't serve:

```csharp
/// <summary>Takes http and https addresses.</summary>
public static string? WhyNot(FetchParameters parameters, Message message)
{
    ArgumentNullException.ThrowIfNull(parameters);
    var url = parameters.Url.Evaluate(message);
    return Addresses.IsWeb(url, out _) ? null : $"needs an http or https address, not {url}";
}
```

Return null to accept, or a short reason to refuse. When the parameters are the same for every message, `WhyNot` is asked once at load: refusing inflections are left out, and if none are left the pipeline fails to load with each reason. When a parameter is worked out for each message, it's asked for each message, and the message goes to the first inflection that takes it. Look at the parameters, not the message itself: at load time the message is a stand-in.

A verb with one inflection can use `WhyNot` too, just to check its parameters together.

An inflection whose choice depends on the message itself, not only on its parameters, marks its class `[ChosenForEachMessage]`. Its `WhyNot` is then asked for every message, never once at load, so it can look at the message. `Verify` does this: whether it's given a credential, a certificate or a permission depends on what the message is, or on what `from=` reads from it, so each of its inflections takes `Message`, and their `WhyNot`s divide every message between them, so one always takes it.

3. **By name.** A pipeline can name one directly as `Fetch.HTTP`, or as `HTTP` alone if no other verb has an inflection of that name.

## More the context offers

`ModuleContext` is how a module talks to its pipeline. Beyond `Emit` and `EmitError`:

| Member | What it's for |
|---|---|
| `Emit(message, lease)` | Emits a message carrying a live resource, such as a request waiting for its reply. See [Leases](#leases). |
| `EmitTracked(message)` | Emits and returns a task that completes with a `MessageOutcome` once the message and everything made from it has left the pipeline. For sources that acknowledge or commit what they read. Don't await it inside `HandleAsync` if messages can loop back to the same module. |
| `EmitLater(message)` | Emits a message made from messages that have already finished, as Expect's `Missing` is made from the last message seen for a key. It descends from them, so its family and what it's trusted with are theirs, but it doesn't inherit their leases or deadlines. It works while handling a message or flushing. |
| `Keep(message)` / `LetGo(message)` | Keeps a message in flight, leases and all, after `HandleAsync` returns, as `Batch` and `Zip` do while they wait for the messages that go with it. |
| `KeepUntilDone(message, origin, done)` | Keeps a message as `Keep` does, for a module that gathers back what came from `origin`, as `Batch by fam.X` does, and calls `done` once nothing else made from `origin` is in the pipeline. It works when a parameter of type `OriginReference` names `origin`'s module, which makes each message that module emits count what's made from it; otherwise it keeps nothing and returns false. `done` may come on another thread: ask for a flush from it. |
| `FlushAfter(delay)` | Asks for `FlushAsync` to be called after a while, between messages. A later request replaces an earlier one. |
| `WaitForRoomAsync()` | Waits until the modules below have room for a few more messages. For a source that can emit faster than they take them, as `Replay speed=max` can, or an inflection that emits many messages for one, as `Extract` does: await it before each, so a burst doesn't make a slow module drop the oldest. |
| `Finishing` | During `FlushAsync`, true when this is the last chance to emit what the module keeps now. If more comes, it's flushed again: see [Keeping messages and flushing](#keeping-messages-and-flushing). |
| `Time` | The pipeline's clock, a `TimeProvider`. Read the time, and make timers and delays, with it rather than with `DateTime.UtcNow` or `Stopwatch`, so tests can run the module under a fake clock. `FlushAfter` follows it. |
| `KeyLimit` | How many keys a module that remembers something for each key may hold: `key-limit` under `defaults`, 10,000 unless it's set. |
| `Database` | The database in Meep's folder that `database` under `defaults` names, or null, for a verb that keeps data in one (sql.md, Q777). |
| `TakesOnlyErrors` | Whether the module's line has `@errors`, so only errors reach it: for a verb that does something with errors only when asked, as Insert stores them only then (Q778). |
| `WeekStart` | The day weeks start on, for anything counted in weeks: `week-start` under `defaults`, Monday unless it's set. Pass it to `Schedule.In`. To put days in order, compare `Week.PlaceOf(day, context.WeekStart)`, since .NET numbers them from Sunday. |
| `State` | Containers that are saved with the pipeline's state and restored after a restart. See [Saved state](#saved-state). |
| `ReadSecretAsync` | Reads a secret from the vault for a message: `meep.secrets.read` first, then the secret's allow-list. Returns a `SecretLease` to dispose. See [Secrets](#secrets). |
| `MeepFolder` | Meep's folder, `~/.meep` or `MEEP_HOME`, for a plugin's own settings. See [Secrets](#secrets) for the file rule. |
| `BufferSize` | How many messages the module's buffer holds, for a module that needs a limit on what it keeps. |
| `Input` | Which line fed the message, counting from 1, for a module with several inputs (`Zip`). |
| `Outlet` | Emits at any time from any thread, for a module that handles messages but also receives things of its own accord, such as on a connection it opened. Take it while handling a message. |
| `Shared` | A dictionary the modules of one pipeline share by name, as `Send` finds a `Listen`'s connections. A plugin should start its keys with its own name. |
| `Notice(text)` | Tells whoever runs the pipeline something that isn't a message: the daemon logs it. `quotesMessages: false` if it can't quote one, so it's shown however sensitive the messages are. |
| `Stopping` | Cancelled when the pipeline is asked to stop. Most modules can ignore it. |
| `PipelineName` | The pipeline's file name without its extension, for modules that keep things per pipeline. |
| `Module` | The module's `ModuleInfo`: its number, verb, inflection and name. |
| `Demand(permission, message, target)` / `Holds(…)` | Refuses a message that doesn't hold a permission, or asks whether it does, for a check finer than `@permission`. See [Permissions](#permissions). |
| `DemandFile(permission, message, path)` / `DemandEndpoint(permission, message, host, port)` | The same for a file or a network endpoint, matching scopes by a path's real form or by `host:port`. A source passes `null` for the pipeline's own credential. `writtenInFull: true` says the pipeline wrote the target in full, so `@trust` doesn't narrow the check. See [Permissions](#permissions). |
| `DemandClear(message, exit)` / `IsClear(…)` | Refuses a message that's too sensitive to leave the pipeline there, or asks whether it is. See [Permissions](#permissions). |
| `ProvenByTls(peer)`, `Challenge()`, `ProveConnection(…)`, `UnderPipeline(proof)` | For a Listen: mark a TLS client certificate as proven, and challenge a connection to prove who opened it. See [Permissions](#permissions). |
| `CountDenied()` | Counts something refused before it became a message, as a Listen counts the requests it answers with 401 for lack of proof, in the module's `denied` count. |
| `Listening(address)` / `Listening(address, new ListeningService("mcp", token))` | Says where the module is bound, and what it serves there: a protocol and the vault secret a client must present. The daemon reports it, and `meep-mcp pipelines` can discover `Serve.MCP` endpoints without a config list. |

### Keeping messages and flushing

A module that gathers messages calls `Keep` for each, and later emits one made from them (with them among its `Parents`) or lets them go. Override `FlushAsync` to emit what's left when asked:

```csharp
protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
{
    context.Keep(message);
    _items.Add(message);
    if (_items.Count == 1 && parameters.Within is { } within)
        context.FlushAfter(within);
    if (_items.Count >= parameters.Size)
        Send(context);
    return ValueTask.CompletedTask;
}

protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
{
    if (_items.Count > 0)
        Send(context);
    return ValueTask.CompletedTask;
}
```

The runtime also calls `FlushAsync`, with `context.Finishing` true, when nothing else is left for the pipeline to do. Anything still kept after that is let go as the pipeline halts. When the pipeline is asked to stop, that flush comes before the sources have finished if a module keeps a message with a lease, since a source may be waiting for it: `Listen` finishes only once its requests are answered. A lease a module still keeps after the flush is let go, so a module can't hold up a stop by keeping one.

That can happen more than once. What one module lets out in its last flush, such as a part-filled batch, goes on to the modules below, and one that keeps it, as `Send` does until the other daemon has it, is flushed again so it isn't lost. So don't treat a finishing flush as the end: leave the module able to take more messages after it, and flush those the same way.

- A module below another that needs flushing waits until that one has been, so it has everything the other lets out before its own flush. In a loop, where each is below the other, all are flushed at once.
- A module is flushed again only if it has kept something new since its last finishing flush. What it keeps while it's being flushed isn't new, and nor is what it let out in a finishing flush, or anything made from it, that comes back round a loop. So finishing always ends, even with a module that never lets go.

A module whose clock should start with the pipeline, before any message comes, overrides `StartAsync` and asks for its first flush there, as Expect does for keys it expects from the start. The runtime calls it once for each instance, between messages, as it starts: when the pipeline starts, or when the instance replaces another. It can't emit, since nothing is being handled.

### Leases

A `Lease` is a live resource that travels with messages: an HTTP request waiting for its reply, an open response body, a connection. Derive from `Lease`, override `OnClosedAsync` to release the resource, and emit it with `context.Emit(message, lease)`. Messages made from that message inherit the lease. The runtime closes it once the last message carrying it has left the pipeline and nothing `Hold`s it. Override `OnFinishedAsync` to do something first, such as send a default reply.

A plugin that serves a protocol of its own, such as MCP or a chat webhook, can let a pipeline answer each request with the ordinary `Send` by implementing `IReplyLease` too:

```csharp
public sealed class CallLease(HttpListenerRequest request) : Lease, IReplyLease
{
    public Exit Exit { get; } = Exit.ToClient(request.RemoteEndPoint?.Address, request.IsSecureConnection, name => request.Headers[name]);
    public Task ReplyAsync(Message message, string? text, int status, string? contentType, CancellationToken cancellationToken) => ...;
    protected override ValueTask OnClosedAsync() => ...;
}
```

`Send` without an address calls it with the text, status and content type it worked out, or with null text when it should send the message itself. The lease writes its protocol's envelope, maps the status to its error shape, and decides whether a second reply is allowed. That is how a plugin makes a pipeline a server without adding a reply verb of its own. See `Meep2.SDK.Messages.IReplyLease`.

Its `Exit` says where a reply goes, which decides how sensitive one may be. `Exit.ToClient` works it out as `Listen` does, from the address the connection comes from, whether the connection is encrypted, and the request's headers. A client at a loopback address is on this machine, unless a header such as `X-Forwarded-For` or `Via` says that a proxy passed its request on; then it's on another. Behind any proxy that says so, the connection counts as encrypted only if the proxy says `https` ([verbs.md](verbs.md#leaving-the-pipeline-clear) lists the headers). The lookup must give null for a header the request doesn't have, and all the values, with commas between them, for one sent several times. A lease that replies some other way, as to a queue, gives `Exit.To` with the place. Leave `Exit` out and the client is taken to be on another machine with nothing encrypted, so every reply from `compromising` up is refused, whatever `@clear` says.

A source whose messages must be acknowledged, as a queue's are, gives each message a lease that implements `IAckLease` too: `AckAsync` and `RejectAsync(requeue, reason)`, each returning whether it settled the message, so the first wins. The core `Ack` and `Reject` verbs find the lease on the message, or on anything made from it, and settle it where the pipeline puts them. Decide, and document, what the lease does in `OnFinishedAsync` with a message nothing settled. See `Meep2.SDK.Messages.IAckLease` and [acknowledgements.md](Design/Chat/acknowledgements.md).

### Receipts: telling Confirm a send has worked

A passthrough module's messages go on before it handles them, so a `Confirm` below waits for a receipt: the runtime gives each message one as it passes a passthrough module above a `Confirm`, and settles it when the module has handled the message, failed if it threw or emitted an error. A module that learns only later whether its work succeeded, as a publisher does from a broker's confirms, takes the receipt while handling the message and settles it itself:

```csharp
if (context.DeferReceipt() is { } receipt)
    _pending[sequenceNumber] = receipt; // later: receipt.Confirm(), or receipt.Fail("the broker refused it")
```

`DeferReceipt` returns null when no `Confirm` waits for the module, so it needn't keep track. A module that waits for receipts as `Confirm` does is marked `[WaitsForSends]` and reads them with `context.ReceiptsFor(message)`.

### Secrets

A module asks for a secret by name, for the message it's handling, where the request that needs it is made:

```csharp
using var lease = await context.ReadSecretAsync(new SecretName("deepseek"), message, writtenInFull: true, cancellationToken);
var key = lease.Text;
```

It checks `meep.secrets.read` first, scoped by the secret's name, as `DemandFile` checks a file: the message's lines must hold it, or the pipeline's own credential for a source, which passes `null`. Say `writtenInFull: true` when the pipeline or a settings file named the secret, so no message chose it; then text from outside, or a module's `@trust` above the message, doesn't narrow the check, and a verb can use the key its connection names on a message from the web (Q372). Leave it false for a name a message chose. Then the host opens `~/.meep/secrets`: before the pipeline starts, if a verb in it declares `meep.secrets.read`, and otherwise on the first read. A pipeline with such a verb isn't started at all if there's a vault that can't be opened (Q676). The host then checks the secret's allow-list against the pipeline, who vouches for it, and the plugin and who signed it (Q674). In `meep run` at a terminal, a read the allow-list refuses is put to the person, who can allow it for the run or always (Q675).

A refusal by either is a `PermissionDeniedException`, which the runtime turns into a `PermissionDenied` error, as any other check. A pipeline with no vault, a secret that isn't there, or a vault that's locked or damaged is a `SecretUnavailableException`, whose message says what to run; the runtime emits it as an error in place of the message without restarting the module. Neither needs catching. Declare `[ChecksPermission(MeepPermissions.SecretsRead, "…")]` on the verb so the catalogue says what it reads, and the host opens the vault before the pipeline starts, but not `[RequiresPermission]`, which would refuse every message from outside.

Dispose the lease as soon as the request is made. Never put the value in a message, a parameter, a log or an error: taps and recordings capture messages, and a copied string can't be zeroed.

**A key of your own:** a module that keeps something people wouldn't want read from its file can hash or encrypt it with a key Meep makes for it:

```csharp
var key = await context.OwnKeyAsync("tree words", cancellationToken);
if (!key.IsNone)
    _hash = HMACSHA256.HashData(key.Bytes, bytes);
```

It's 32 bytes, the same each time for the same purpose, and each plugin gets a different one. It's worked out from a random value in the vault, which `meep secrets list` leaves out, and `meep secrets rotate` keeps. Nobody has to allow it, and it needs no permission. Where there's no vault it's `OwnKey.None`, so the module does without; where there's one that can't be opened, it's a `SecretUnavailableException`, to catch if the module can carry on. Put `[UsesOwnKey]` on the class, so a passphrase is asked for before the pipeline starts. What's hashed or encrypted needs the same vault to be read again, so keep a mark of which key it was with it, and say so when it's another: `Learn` does both.

## Saved state

A module that remembers something across messages, such as a count, a place or what it has seen for each key, keeps it in `context.State`, so a restart carries it over. Open each container when the module starts, in `StartAsync` or at the start of `RunAsync`, so what was saved is found:

```csharp
private StateValue<long>? _count;

protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
{
    _count = context.State.Value<long>("count");
    return ValueTask.CompletedTask;
}

protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
{
    _count!.Value++;
    ...
}
```

- `context.State.Value<T>(name)` holds one value; `context.State.Map<TKey, TValue>(name)` holds one for each key, with keys of text, whole numbers or GUIDs. Setting a value counts as a change, and the store writes what changed, about once a second (every 5 seconds on an SD card). If you change a value in place, call `Changed(key)`, or `Changed()` on a value, so it's written again.
- Values can be numbers, text, booleans, bytes, `DateTime` (saved in UTC), `TimeSpan`, `Guid`, a `Message` or a `StateMessage`, lists of these, or a type that implements `IStateEntry<T>`, which writes its fields in order with a `StateWriter` and reads them back with a `StateReader`. Add fields only at the end: a reader past the end of what was written gets defaults, and fields it doesn't read are skipped, so an older or newer module reads what the other wrote.
- `new StateOptions { Shape = … }` says what the state means, as text made from the parameters that decide it. Saved state with another shape is dropped, with a notice, so a module never misreads what it saved for other parameters. `Ttl` forgets an entry that long after it was last set, and `Expired` on a map says which.
- Times saved before a restart are only as good as the computer's clock. A module that restores timers awaits `context.State.ClockReady` before using them; it waits while the clock isn't synchronised, for up to 2 minutes.
- `context.State.Bytes` is what the module's state took to write, and `context.State.Limit` the most it may take (`state-memory` under `defaults`). A module that saves a key for each message should refuse new keys past it, as Expect does.
- Without a store, as under `meep run` without `--state`, or `@state=none`, the same containers work in memory only. A module needn't know which.
- Each message is saved in its own codec segment inside its entry. A `StateMessage` holds one that's made again only when its `Value` is first read, so a map of 100,000 keys with a message each opens in a fraction of the time, and one never read is written back as it was saved. `new StateMessage(message)` wraps one you have. Use it where the message may never be needed, as for Expect's last message per key.
- A module whose state changes with every message can write it once a flush rather than at each: set `context.State.Writing` to a method that puts its changes into its containers, and call `context.State.Pending()` when there are some. The store calls `Writing` on the module's own turn, just before it writes. Expect, Batch and Zip do this.
- Keep in state what you'd want back after a restart. A message that carries a lease (`message.Leases`), as from a queue or an HTTP request, is in flight: whoever gave the lease sends it again, so don't save it. One without a lease, as from an Interval, is lost for good if it isn't saved, as Batch and Zip save theirs. Restored messages you hold should be kept with `context.Keep`, as a message just come would be, so a pipeline that finishes still flushes them. In a flush where `context.Finishing` is true, `context.Stopping.IsCancellationRequested` tells a pipeline being stopped from one whose sources ran out: with state saved, Batch and Zip keep what they hold for the restart then, rather than sending it.

**Remembering only what was dealt with.** A module that skips what it has seen before should remember a message once its work is done, not when it arrives, or a failure is never tried again. `RememberedOnFinish<TKey, TValue>` (`Meep2.SDK.State`) wraps a `StateMap` to do this, as `Changed` and `Watch` do:

```csharp
var outcome = context.EmitTracked(message with { });
_known.Passing(key, value, outcome);   // remembered once outcome completes without an error
```

`TryGetLatest` also sees values still in flight, so two messages with the same value close together don't both go through. `Removing(key, outcome)` forgets a key in the same way.

- `context.EmitLaterTracked(message)` is `EmitTracked` for a message made in a flush.
- `context.WhenDone(message, origin, done)` calls back once everything made from `origin` has finished. The callback comes on another thread, so queue what it brings and ask for a flush.
- `context.HoldOpen()` keeps the pipeline running until what it returns is disposed. Hold it from such a callback until the flush, or in `StartAsync` for a module that works without messages coming.

**State that can't merge.** `[StateMerges(false)]` on a class refuses it in a merged pipeline. When that depends on the parameters, implement `IStateMergesByParameters` on their record, as `Watch` does for `existing=changed`.

## Optional contracts

Implement these interfaces when they fit. The registry finds them by reflection.

| Interface | For |
|---|---|
| `IChosenByParameters<TParameters>` | Refusing parameters the inflection can't serve. See above. |
| `IReconfigurable<TParameters>` | Taking new parameters while the pipeline runs, keeping state such as a count, a cache or an open connection. Return true from `ParametersChanged(old, next)` to carry on, or false to be replaced by a new instance. A handler is asked between messages. A source is asked while it runs, so it should only change what its loop reads afresh each time round, as `Interval` does with its period. Without this interface, a module whose line is edited is replaced. |
| `IEmitsAtOnce<TParameters>` | Saying how many messages the module can emit for one, from `static long? MostAtOnce(parameters)`. The loader warns when the next module's buffer is too small, since emitting never waits and a full buffer drops the oldest. `Enumerate` with `all=true` uses it. |
| `IRouteMessages` | Sending each message down one of several copies of the branch below, as `Distribute` does. `LaneOf` is called on the delivering thread, so it mustn't touch unsafe state. It should give a message the same copy in every process: use `StableHash` (`Meep2.SDK.Hashing`), not `GetHashCode`, which .NET changes from one process to the next. |
| `IAsyncDisposable` / `IDisposable` | Releasing resources. The module is disposed when its pipeline finishes, and when the runtime replaces it after it throws. |

## Library books

A verb can add books to the library that `Enumerate` reads from. Put `[LibraryBook("Name")]` on a public static property or field whose type is a list of strings:

```csharp
public static class Shouts
{
    [LibraryBook("Shouts")]
    public static readonly IReadOnlyList<string> Book = ["hey", "oi", "yo"];
}
```

The list is read when a pipeline names the book, not when the plugin loads, so a large book can load itself lazily. A plugin's books can also be named with the plugin's name, as in `"Transit.Stops"`.

A verb can take a book as a parameter by giving it a property of type `Book`.

## Where the code goes

### In the core modules

Put the class in `src/Meep2.Modules`, in the namespace `Meep2.Modules`. Every public class there with a `[Verb]` attribute is registered automatically, since the CLI, daemon and language server all call `AddAssembly(CoreModules.Assembly)`. Put message types in a file in `Messages/` or beside the verb, as `Messages/Combined.cs` does with `Batched` and `Zipped`.

The project treats warnings as errors. It writes its XML documentation beside the assembly, so a public member without a doc comment fails the build, and `meep lsp`'s verb catalogue (`meep/verbs`) shows each class's and parameter's summary from it.

### In a plugin

[writing-plugins.md](writing-plugins.md) covers plugins in full: the project, developing with `--dev`, signing, and sharing on GitHub or NuGet. In short:

A plugin is a class library that references `Meep2.SDK`, and nothing else from Meep unless it needs the core message types. The host provides the SDK, so don't copy it beside the plugin:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Meep2\src\Meep2.SDK\Meep2.SDK.csproj" Private="false" />
  </ItemGroup>
</Project>
```

Every public, non-abstract class with `[Verb]` in the plugin's assembly becomes a verb, and every public message type a name `is` can test. Each plugin loads into a context of its own, so it can use its own versions of other libraries.

A pipeline names the plugin with a `#plugin` line, after `defaults` and `const` and before the modules:

```
#plugin "../MyPlugin/bin/Debug/net11.0/MyPlugin.dll" as Mine

Interval 1m
    Mine.Shout "tick"
```

For tools that show your verbs, such as `meep lsp`'s verb catalogue (`meep/verbs`), ship the plugin's XML documentation and symbols beside it: add `<GenerateDocumentationFile>true</GenerateDocumentationFile>` for the descriptions, and keep the `.pdb` that `dotnet publish` writes (or set `<DebugType>embedded</DebugType>`) for the file and line of each class. SourceLink, which the .NET SDK adds for a repository on GitHub, puts an address for each file in the symbols, so the catalogue can point to it from any machine.

Its verbs can be used by name alone, or by the plugin's name (`Mine.Shout`) when two plugins share one. Where a plugin uses a name a core verb has, the core verb keeps it. A plugin's name can't be one of its own verbs' names.

While developing, run with `meep run --dev`, which loads unsigned plugins from this machine. To share one:

```bash
dotnet publish -c Release -o publish
```

```bash
meep sign publish --key ~/.ssh/id_ed25519
```

This writes `meep-files.txt` and its signature into the folder. Share it as a GitHub release (users pin it with `#plugin github.com/owner/repo 1.2.0 sha256:…`), a NuGet package (`#plugin nuget:Package.Id 1.2.0`), or a folder. See `docs/Design/Chat/initial-implementation/step-6.md` for how trust works.

A plugin runs in Meep's own process, so it's trusted code: that's why it has to be signed or pinned by its SHA. The types in `Meep2.SDK.Security` keep pipelines and the outside world from forging a verification (only the runtime can make a `VerifiedMessage` or a genuine `ConnectionProof`, or mark a `Certificate` as proven by TLS, and only a Listen may ask it to), but a plugin could get round that with reflection. Don't; a plugin may read credentials, certificates and verifications, and make `Credential`s, `Certificate`s, `Grant`s, `Permission`s and `AuthorityKey`s for `Verify` and `Authorise` to check, but its own verbs can't vouch for anything. A `PipelineCredential` it makes describes a credential and gives nothing: only the host that builds a pipeline, through its options, decides what the pipeline holds. See `docs/Design/Chat/permissions.md`.

## Testing

The tests use TUnit. `TestRun.Start` in `tests/Meep2.Tests/Support/MeeplangSupport.cs` loads Meeplang text with the core modules and some test modules, runs it until it halts, and records what reached each `Sink`:

```csharp
[Test]
public async Task Without_an_index_it_steps_through_the_book_in_order_and_wraps_around()
{
    var run = await TestRun.Start("""
        Interval 1ms count=3
            Enumerate "Reindeer"
                Sink
        """);

    var items = run.At("Sink").Cast<BookItem>().ToList();
    await Assert.That(items.Select(i => i.Text)).IsEquivalentTo(["Dasher", "Dancer", "Prancer"]);
}
```

Pass `run: false` to check only what the loader says, as for a parameter's error message:

```csharp
var run = await TestRun.Start("""
    Interval 10ms count=1
        Enumerate "Countrys"
    """, run: false);

await Assert.That(run.Diagnostics).Contains("There's no book called Countrys in the library.");
```

`TestRun.Begin` starts a pipeline that doesn't halt on its own, such as one that listens; dispose the result to stop it. `run.Output` holds what `WriteLine` wrote, and `run.Unhandled` the errors that reached the error policy.

To test a module outside the core, register it on a `ModuleRegistry` with `Add(typeof(MyVerb))`, or `Add("Name", () => new MyModule())` for one made by hand. The plugin tests in `PluginTests.cs` show how a built plugin is signed and loaded.

Worth testing for most verbs:

- what it emits for a typical message, and its parents;
- each parameter's check, as a load error on the right line;
- a `Computed<T>` that can't be worked out, which should become an error, not a replaced module;
- errors arriving from upstream;
- for several inflections, that each message reaches the right one, and the load error when none fits;
- for `IReconfigurable`, that state survives an edit (see `TestRun.BeginLive`).

## Checklist

Before calling a verb done:

- [ ] `[Verb]`, with `Inflection` if the verb has more than one.
- [ ] A public constructor taking the parameters record, or none.
- [ ] Parameters with XML doc comments, defaults, and checks in `init` with messages written for pipeline writers.
- [ ] `[Emits]` for every message type it makes, or `[EmitsInput]`.
- [ ] `[Role]` if the worked-out [role](#roles) isn't right: `Inlet` for a source fed from outside, `Filter` for a filter, `Outlet` for a module that sends messages out, passthrough or not.
- [ ] `[Untrusted]` if what it makes is text from outside, such as requests or a server's replies.
- [ ] `[FollowsInstructions]` if it does what its text says, as a language model does.
- [ ] `IReadsFiles` if it makes messages from files, so marks on them count as the pipeline loads.
- [ ] `[Sensitivity]` if what it makes is sensitive by its nature, or if it brings in nothing of its own (`Benign`).
- [ ] `IHasExit` and `DemandClear` if anything in a message leaves the pipeline by it, and `[KeepsState]` if it keeps saved state.
- [ ] `writtenInFull:` on each file or endpoint check whose target the pipeline wrote in full (`WrittenInFull()`, `HostWrittenInFull()` on the parameter's pieces).
- [ ] Expected failures emitted as errors; `EvaluationException` caught.
- [ ] Resources released in `Dispose` or `DisposeAsync`.
- [ ] State kept as values, not messages, and each message made afresh rather than `with` the last ([why](#parents-and-family)).
- [ ] Tests, including the load errors.
- [ ] For a core verb, an entry in [verbs.md](verbs.md), and its summary table and counts updated.
- [ ] An example in `examples/` if it opens up something new.
