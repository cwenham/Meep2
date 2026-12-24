# Extract: more than JSON

Written 13 December 2026, on the branch `extract-more` from `main` at f59d65e. Questions are numbered from Q654. Written as the syntax, examples and a plan for your answers first; built to those answers the same day (see "Built", after the plan).

## The problem

`Extract` reads a message's text as JSON and emits a `JsonMessage` for each value a JSONPath query matches. That's all it does, so anything else that arrives as one big text has to go through a Lua script to be taken apart:

- JSON lines, as Claude's chat histories and many logs are: one JSON value a line, which `Extract` can't read as a whole.
- Text in pieces: lines, paragraphs, a list separated by commas or tabs.
- Log lines and other text with a shape, best read with a regular expression.
- XML: RSS and Atom feeds, sitemaps, SOAP and config files.
- CSV and TSV: exports from spreadsheets, banks and open-data sites.

## The idea

`Extract` gets an inflection for each way of taking text apart. Each emits one message for each piece it finds, in order, as JSON does now, and each piece descends from the message it came from, so `fam.…` still reaches back to the file or response.

The way is chosen by which parameter the line gives, so the parameter's name says what language its value is in. Nothing new is needed in the parser or the resolver for this: when a verb's inflections have different parameters records, the loader already binds the line to each and keeps only those it fits (`VerbResolver.BindEach`), and each record here has one required parameter that no other has.

| Write | Inflection | Emits, one for each |
|---|---|---|
| `Extract "$.departures[*]"` | `Extract.JSON` | `JsonMessage`: value the JSONPath matches (as now) |
| `Extract split=lines`, `Extract split=","` | `Extract.Split` | `TextPart`: piece between separators |
| `Extract regex='(?<level>\w+): (?<text>.*)'` | `Extract.Regex` | `RegexMatch`: match |
| `Extract xpath="/rss/channel/item"` | `Extract.XPath` | `XmlNode`: node the XPath matches |
| `Extract csv=","`, `Extract csv="\t"` | `Extract.CSV` | `CsvRow`: row (after the header) |

`Extract.Regex regex='…'` and the rest work too, as any inflection can be named, but there's no need. A line that gives two, such as `split=` and `regex=`, is refused: "Extract takes one of a JSONPath, split=, regex=, xpath= or csv=, so it knows how to read the text. Use two Extracts, one under the other, to do both."

Regular expressions go in single quotes, Meeplang's raw text, so `\d` and `\w` mean what they say and `{2}` isn't a hole. Separators go in double quotes, so `"\t"`, `"\n"` and `"\r\n"` are a tab and line ends.

### Examples

JSON lines: split into lines, then read each line as JSON. `"$"` is the whole value.

```
Fetch "https://example.com/events.jsonl"
    Extract split=lines
        Extract "$"
            Where msg.type == "user"
                WriteLine "{msg.timestamp}: {msg.message.content}"
```

Pieces between any separator, including several characters:

```
Extract split=","                 // a,b,c → a, b, c
Extract split="\t"                // fields of a tab-separated line
Extract split="\n\n"              // paragraphs
Extract split=" | "               // a | b | c → a, b, c
```

A log, one line at a time, each read by a regular expression whose named groups become members:

```
Fetch.File "/var/log/auth.log"
    Extract split=lines
        Extract regex='^(?<time>\S+ +\d+ \S+) (?<host>\S+) (?<process>[^\[:]+)(\[(?<pid>\d+)\])?: (?<text>.*)$'
            Where msg.process == "sshd" and msg.text.Contains("Failed password")
                WriteLine "{msg.time} {msg.host}: {msg.text}"
```

A regular expression over a whole text emits each match, so lines aren't needed to find every link in a page:

```
Fetch "https://example.com/"
    Extract regex='href="(?<url>https://[^"]+)"'
        WriteLine "{msg.url}"
```

An RSS feed, each item's child elements as members:

```
Interval 15m
    Fetch "https://example.com/feed.xml"
        Extract xpath="/rss/channel/item"
            WriteLine "{msg.title}: {msg.link}"
```

An Atom feed, whose elements are in a namespace:

```
Fetch "https://example.com/atom.xml"
    Extract xpath="/a:feed/a:entry" namespaces="a=http://www.w3.org/2005/Atom"
        WriteLine "{msg.title}: {msg.Xml}"
```

Attributes by `@` and their name, and a single value from a whole document:

```
Extract xpath="//a[@href]"                      // msg["@href"], msg.Text
Extract xpath="count(//item)"                   // one XmlNode with Value 12
```

CSV with a header row, whose names become members:

```
Fetch "https://example.com/stations.csv"
    Extract csv=","
        Where msg.Zone == "1"
            WriteLine "{msg.Name} ({msg["Station code"]})"
```

A tab-separated file without a header, read by position:

```
Extract csv="\t" header=false
    WriteLine "{msg[0]} is {msg[2]}"
```

Taking text apart more than one way, one `Extract` under another:

```
Extract csv=","                                   // rows of an export
    Extract regex='(?<year>\d{4})-(?<month>\d\d)' from=msg.Date
```

(`from=` is in Q664.)

## The messages

Each is `IHasText`, so they chain into another `Extract`, a `Where msg.Text.Contains(…)` or a `Render`, and each has an `Index` counting from 0, so `Where msg.Index > 0` skips the first.

| Message | Members |
|---|---|
| `TextPart` | `Text`, `Index` |
| `RegexMatch` | `Text` (the whole match), `Index`, `Position` (where it starts in the text), and each group: by name (`msg.level`) for named groups, by number (`msg[1]`) for all of them. A group that didn't take part is null. |
| `XmlNode` | `Text` (the text inside it), `Xml` (the node as XML), `Name` (an element's or attribute's local name), `Index`, `Value` (for an XPath that gives a number, text or true/false rather than nodes), and for an element, its child elements by name (`msg.title`, the text of the first) and attributes by `@` and name (`msg["@href"]`) |
| `CsvRow` | `Text` (the row as written), `Index` (the row's number, from 0, not counting the header), `Count`, and each field by header name (`msg.Zone`, `msg["Station code"]`) and by position (`msg[0]`) |

`RegexMatch`, `XmlNode` and `CsvRow` are `IHasDynamicMembers`, as `JsonMessage` is, so their members are read by name for each message rather than checked at load. A member the message itself has, such as `Text` or `Index`, comes before a group, child or column of the same name; `msg["Text"]` reaches the column (Q659).

## Plan

Each step is a commit with its tests and its part of `docs/verbs.md`, so any of them can be merged on its own. Split first, since it unblocks JSON lines in the cookbook's recipe.

1. **Make Extract a verb with inflections.** `Extract.cs` becomes `Extract/JsonExtract.cs` (`[Verb("Extract", Inflection = "JSON")]`), with the reading of text shared in a small `ExtractedText` class: a message's text as a string from `IHasText`, or an `HttpResponse`'s body decoded by its charset (UTF-8 otherwise, a byte-order mark dropped). It's the one thing every inflection needs, and the only one they share. Check that `Extract "$.a"` still loads, binds only to JSON, and that `Extract` with nothing, or with two kinds, is refused with the message above, with tests for both. The registry, `TypeFlow` and the language server need nothing new; check the language server offers `split=`, `regex=`, `xpath=` and `csv=` after `Extract` and hovers each.
2. **Extract.Split** and `TextPart` (Q655). Scans the text once, without a regular expression. Tests: each separator, `lines` across `\r\n`, `\n` and `\r`, empty pieces, a trailing line end, a text with no separator (one piece), an empty text (none), a 100 MB text's time and memory.
3. **Extract.Regex** and `RegexMatch` (Q657–Q659). The pattern is compiled once, when the pipeline loads, so a mistake in it is reported there, with .NET's message and where in the pattern it is. Tests: named and numbered groups, groups that didn't take part, flags inline (`(?i)`, `(?m)`), the time limit on a pattern that backtracks badly, a group named like a member.
4. **Extract.CSV** and `CsvRow` (Q662, Q663). A reader of its own, to RFC 4180: quoted fields, doubled quotes, separators and line ends inside quotes, `\r\n` or `\n` between rows, a byte-order mark. Tests: each of those, `header=false`, rows shorter and longer than the header, a header with a name twice or empty, a quote that's never closed (an error naming the row), a 100 MB file.
5. **Extract.XPath** and `XmlNode` (Q660, Q661). `System.Xml`'s XPath 1.0, with the query compiled at load. Tests: elements, attributes, text nodes, a number, text and true/false result, `namespaces=`, a feed with a default namespace and a query without a prefix (the hint), a DTD and an external entity (refused), a document that isn't XML.
6. **`from=`** (Q664), for all five.
7. **Docs and examples.** `docs/verbs.md`, the tutorial's table of what to reach for, `docs/codemap.md`'s table of verbs and inflections, an example in `examples/`, and the cookbook's `agent-chats` recipe moved from decoding JSON in Lua to `Extract split=lines` and `Extract "$"`, measuring the 88 MB history that only just fits in a script's 10 s now.

The order is only a suggestion: steps 2 to 5 don't depend on each other, so they could be built in parallel sessions once step 1 is in.

## Built

All seven steps, on 13 December 2026, to the answers below, in one branch rather than one commit each, since the inflections share so much (choosing by parameter, `from=`, waiting for room).

- **Files.** `src/Meep2.Modules/Extract/`: `ExtractJson.cs`, `ExtractSplit.cs` (with `TextSeparator` and `TextSplitter`), `ExtractRegex.cs` (`RegexPattern`, `RegexEngine`), `ExtractCsv.cs` (`CsvReader`), `ExtractXml.cs` (`XPathQuery`, `XmlPrefixes`), and `ExtractText.cs`, the one thing they share: what text to read, from the message or `from=`. The messages are in `Messages/Extracted.cs`. Tests in `tests/Meep2.Tests/ExtractTests.cs` (41).
- **Choosing.** By the parameter given, as planned. Two things the loader needed: a line that fits none of the inflections, or fits two equally badly (`Extract`, or `split=` with `regex=`), now gets the verb's own `Usage` from `[Verb]` rather than one inflection's complaint; and warnings from a parameters record that fitted were being dropped when a verb's inflections had several records, so they're passed on now. `ICheckedParameters` has `Warnings()` for what's allowed but likely a mistake, used for a regular expression's group that the match's own members hide (Q659).
- **Spans (Q665).** A new SDK interface, `IHasTextMemory`, gives a message's text as `ReadOnlyMemory<char>` that may belong to a larger text. `TextPart`, `RegexMatch` and `CsvRow` implement it and refer to their parent's text; `Text` makes a string only when it's read. Every Extract reads `TextMemory` when a message has it, so `Extract split=lines` then `Extract "$"` parses each line as JSON straight from the original text, and a regular expression runs on the original string between the piece's bounds. A CSV field that needs no unquoting is part of the text too. An XML document is copied, since .NET's XML reader needs a string or stream.
- **Waiting for room (Q665).** `ModuleContext.WaitForRoomAsync`, which only a source could use, now works for an inflection too: it waits while any module below has less than a quarter of its buffer free, skipping one that leads back. Every Extract awaits it before each piece. A test splits 3,000 lines into a module with a buffer of 16 that takes 1 ms each, and none are dropped.
- **Positions (`msg[0]`).** Meeplang could index JSON arrays, lists and text by position, but not a message. A second SDK interface, `IHasDynamicElements`, lets `CsvRow` and `RegexMatch` give values by position.
- **Recordings.** `RegexMatch`, `CsvRow` and `XmlNode` write themselves (`IRecordable`), so what's private to them, such as a match's groups, comes back from a recording or across `meep://`. `TextPart` is written as its text and index.

### Found while building

- **.NET numbers a regular expression's unnamed groups before its named ones.** In `(?<year>\d{4})-(\d\d)`, `msg[1]` is the unnamed month and `msg[2]` the year. That's .NET's rule, and the docs say so; I tripped over it twice in the tests.
- **Quotes inside a template's hole are single.** `WriteLine "{msg['Station code']}"`, not `{msg["Station code"]}`, which ends the string. The docs' examples use single quotes for this.
- **`skip-empty` defaults to true (Q655),** so `Extract split=","` on `a,,b` gives `a` and `b`. For splitting fields where an empty one matters, `skip-empty=false`, or `csv=`, which keeps them.

## Questions

**Q654. How the way of reading is chosen.** I'd choose it by the parameter given: `split=`, `regex=`, `xpath=`, `csv=`, or a JSONPath as now. The name says what language the value is in, the loader already chooses inflections this way, and each line reads as what it does. The alternatives: naming the inflection (`Extract.Regex '…'`, `Extract.CSV`), which works anyway but makes the query's language the verb's business rather than the value's; or tagged literals like `lua'…'`, as `Extract regex'…'` and `Extract xpath'…'`, which would let a pattern be a value elsewhere (a `matches` operator in `Where`, say) but needs work in the parser and doesn't suit `split=` or `csv=`, which aren't queries. Recommendation: by parameter, as above.

**Answer:** By parameter.

**Q655. Splitting.** `split=` takes text of one or more characters, and `split=lines` means any line end: `\r\n`, `\n` or `\r`, so a file from Windows or an old Mac splits the same. Several different separators at once are for `regex=`. Empty pieces between two separators are kept, since `a,,b` has an empty middle that matters; a single line end at the very end of the text doesn't make an empty last piece, since files end that way. Each piece keeps its spaces; `msg.Text.Trim()` takes them off. Recommendation: as described. Should `skip-empty=true` be there from the start, for text with blank lines between its lines, or wait until it's wanted (`Where msg.Text != ""` does it meanwhile)?

**Answer:** As described, with `skip-empty=true` as a supported option, default true.

**Q656. One message type for each way, or one for all.** One for each: `TextPart`, `RegexMatch`, `XmlNode`, `CsvRow`. They carry different things (a match's groups and position, a node's XML and name, a row's count), the loader can tell a `Where msg is CsvRow` from the rest, and `Render` and Lua see members that make sense for each. One `Extracted` type with every member would need nulls for most. Recommendation: one each.

**Answer:** One each.

**Q657. A regular expression: every match, and how long it may take.** It emits each match in the text, as JSONPath emits each value, so `^…$` with `(?m)` reads each line of a whole text without `split=lines` first. Text from outside, a page or a log someone else writes, can make a badly written pattern backtrack for minutes, so each message gets `timeout=` (1 s unless set); past it, Extract emits an error for that message and goes on with the next. .NET's other engine, `RegexOptions.NonBacktracking`, can't be made slow at all, but has no lookarounds or back-references. Recommendation: the usual engine with `timeout=1s`, and `engine=linear` for the other, for patterns run on text nobody vouches for. Should it be the other way round, linear unless the pattern needs more?

**Answer:** The usual engine with a default `timeout=1s`.

**Note, 24 December 2026: how `timeout=` works with `engine=linear`.** .NET's linear engine loses matches when it's given a time limit, however long: at each check of the clock, every 100,000 characters, it reads one character twice, and so can miss a match or find one that isn't there, without an error ([dotnet/runtime#134653](https://github.com/dotnet/runtime/issues/134653), in .NET 9 to 11). So Meep no longer gives it one. `RegexSearch` adds up the time the searches of a message take and checks it before each, giving an error when `timeout=` has passed.

Refusing `timeout=` with `engine=linear` would have been simpler, but "can't be made slow at all" above is true only of one match. Finding all of them can take time in proportion to the square of the text's length, when each search has to read to the end: `.*b|a` took 0.6 s on 10,000 `a`s and 7.7 s on 40,000. So a limit is still worth having on text nobody vouches for. It's for the whole message, where the usual engine's is for each match, since no one search is slow. A plain search of a 15 MB log for addresses, 200,000 matches, took 0.4 s; every word in it, 3.6 million matches, took 1.4 s, and needs a longer `timeout=`.

**Q658. A regular expression's flags.** Written inline, as .NET reads them: `(?i)` to ignore case, `(?m)` for `^` and `$` at each line, `(?s)` for `.` to match line ends, `(?x)` to allow spaces and comments. No parameters for them, since the pattern then says all of what it does in one place. Recommendation: inline only.

**Answer:** Inline only.

**Q659. A member and a group, child or column of the same name.** A message's own members (`Text`, `Index`, `Count`, `Xml`, `Name`, `Value`, `Position`) come before a group, child element or column called the same, as `JsonMessage`'s `Text` does, and `msg["Text"]` reaches the other. The loader warns about a named group that a member hides, since the pattern is known at load; a CSV's or XML's names aren't. Members are matched ignoring case for groups and columns, as Meeplang's members are, but XML's names exactly, as JSON's are. Recommendation: as described.

**Answer:** As described.

**Q660. XML namespaces.** XPath 1.0 matches an element in a namespace only through a prefix, so `/rss/channel/item` works but `/feed/entry` finds nothing in an Atom feed, whose elements are in a default namespace. That's the most common surprise with XPath. Choices: `namespaces="a=uri b=uri"` and prefixes in the query, as XPath expects, with a warning, the first time a query finds nothing, that names the document's namespace and shows the query with a prefix; or matching names whatever their namespace unless `namespaces=` is given, which is friendlier but isn't XPath and can match the wrong element in a document that mixes them. Recommendation: `namespaces=` and the warning.

**Answer:** `namespaces=` and the warning.

**Q661. XML that could do harm.** Documents are read with DTDs refused and nothing outside fetched, so an entity can't read a file or a URL or expand to gigabytes, and up to `max-size=` (16 MB unless set) characters. A document with a DTD is an error naming why. HTML isn't XML, and pages don't parse as it; a later `Extract css="…"` with a real HTML parser (AngleSharp, MIT) would be the way to read pages, but not in this step. Recommendation: as described, with HTML to the ToDo list.

**Answer:** As described, and add HTML to the ToDo.

**Q662. CSV.** `csv=` gives the separator: `","`, `";"` (much of Europe), `"\t"`. `header=true` unless set, so the first row names the columns; `header=false` leaves them numbered. Fields stay text, so `msg.Zone == "1"`, and a field used as a number is converted where it's used; guessing types goes wrong on postcodes and IDs with leading zeros. (I didn't find a conversion from text to a number in `expressions.md`; if there isn't one, CSV will make it wanted.) A row shorter than the header has nulls for the rest, and a longer one has its extra fields by position only. A header with a name twice gets `Name`, `Name 2`; an empty one is reached only by position. `quote=` changes the quote character from `"`. Recommendation: as described.

**Answer:** As described.

**Q663. A CSV reader of our own, or a library.** RFC 4180 is small, and a reader of our own is about 150 lines with no new dependency and no licence to check. The best libraries for .NET are Sep (MIT, very fast) and CsvHelper (MS-PL or Apache 2.0, the best known); both do more than Extract needs, such as mapping rows to classes. Recommendation: our own, and Sep if a large file shows ours is slow.

**Answer:** Our own. Please also make a note in ToDo to revisit this when we start handling stream types.

**Q664. Reading a member rather than the whole text: `from=`.** For an Extract under another, as reading the date inside a CSV column, or the JSON inside a `JsonMessage`'s `body` member. Without it, an `Extract regex=` on a `CsvRow` reads the row as written. `from=msg.Date` takes the text of an expression instead, worked out for each message. Recommendation: add it to all five, in its own step, since without it a pipeline needs a `Run` to get at a member.

**Answer:** Add to all, as described.

**Q665. Very large texts.** Each inflection reads its whole message, which is already in memory, and emits its pieces as it finds them, so the pieces of a 100 MB text don't all wait in a list first. A module under it with a small buffer still fills, and its oldest messages are dropped as with any burst, unless it slows the Extract; Split on a 88 MB history makes some 20,000 messages at once. Choices: say so in the docs and leave buffers to the pipeline, with a warning at load as `Enumerate all=true` has (though Extract can't know how many pieces will come); or have the Extract inflections wait for room below them, as Replay's do, so nothing is dropped. Recommendation: wait for room, since nobody splits a file wanting to lose some of its lines, and a pipeline that wants to drop can say so further down.

**Answer:** Wait for room. Ideally, child messages would use spans to reference the original text in the parent where it's possible.
