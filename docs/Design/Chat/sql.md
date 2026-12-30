# SQL: Query, Insert, Update and Delete

Written 19 December 2026, on the branch `claude/dotnet-sqlite-support-3b6947`. You asked for a SQL database in a basic install, without plugins: SQLite through Microsoft.Data.Sqlite, with four verbs. `Query` runs a `SELECT`, and `Insert`, `Update` and `Delete` do what their names say. The first priority is a lazy way to stash records and get them back or change them, with defaults that follow a convention people can read about. A schema more complex than that is the author's to make, with whatever tool they like. The original design put SQL in a bundled plugin (design-round-2.md); this brings it into the core modules.

The questions start at Q760. Q749 to Q756 are left for library-expansion.md to renumber into, and Q757 to Q759 are spare. Each question says what I recommended and built; the answers are yours to change.

## What it looks like

```
Interval 1m
    Insert                                   # each Tick in the table Ticks, in this pipeline's own database

Listen "http://localhost:8080/ticks"
    Query "SELECT * FROM Ticks WHERE Count > {msg.Query['since']}"
        Send

Fetch "https://example.com/orders.json"
    Extract "$.orders[*]"
        Insert into Orders existing=update   # a row for each order, keyed by its own "id" (Q780)

Listen "http://localhost:8080/ship"
    Query "SELECT * FROM Orders WHERE Id = {msg.Query['id']}"
        Update status="shipped"              # the table the row came from, by its key

Interval 1h
    Delete from Readings where "Taken < datetime('now', '-7 days')"
```

- **`Query "SQL"`** runs a `SELECT` and emits a `Row` for each row, in order. Each `{…}` hole in the SQL is worked out for the message and passed to SQLite as a parameter, never pasted into the text, so nothing a message holds can change what the SQL says. Put `Batch` under it to take the rows as one message.
- **`Insert [into Table] [column=value …]`** adds a row for each message. Without a table, it takes the message's: the name its type's `[Table]` attribute gives, or the type's name. Without columns, it stores the message's properties by name.
- **`Update [Table] [where "SQL"] [column=value …]`** changes rows: the one whose key the message has, or every row `where` picks.
- **`Delete [from Table] [where "SQL"]`** deletes rows, picked the same way.
- **`database="shop"`** names a database in Meep's folder, and **`file="~/data/shop.db"`** names one anywhere else. Without either, each pipeline has its own.

A database or table that isn't there is made when something is inserted into it.

## The convention

This is what a table Meep makes looks like, and what Insert, Update and Delete do when they aren't told otherwise.

- **Tables.** A message is stored in the table its type's `[Table("…")]` names, as `Ticks` for `Tick` and `Json` for `JsonMessage`, or one named after its type. A `Row` remembers the table it was read from, when every column came from one table, so a row read from `Orders` goes back to `Orders`.
- **Columns.** One for each of the type's own public properties that the codec records: its constructor's parameters and the properties with a `set` or `init`, not properties worked out from others (`JsonMessage.Text`), and not live things such as streams and leases. `[Column("…")]` renames one, and `[NotStored]` leaves it out. Every message's `Created` is stored too. A message whose members are only known when it arrives, such as JSON or a CSV row, is stored by those members.
- **The key.** The properties marked `[Key]`, in the order given; or, without any, the message's `Id`, in a column of that name. `Id` is stored either way (Q766). A table made from `column=value`s is keyed by `Id` too: the message's, or the one a `column=value` gives, as `Id=msg.Isbn` (Q774).
- **Indexes.** `[Indexed]` on a property makes an index on its column when Meep makes the table, and `[Indexed(Unique = true)]` a unique one.
- **Types.** As in the table under Q767. Anything else, such as a list or a record of its own, is stored as JSON text, which SQLite's `json_extract` can read.

The attributes are in the SDK (`Meep2.SDK.Tables`), so a plugin's message types can say how they're stored. Meep's own message types now carry them, as listed under [What was built](#what-was-built).

## Your question about `into`

`into Orders` works without trouble. The parser already reads `by` as a keyword after a module's value (Zip, Distribute, Batch), so `into`, `from` and `where` join it: each is written without `=`, takes one value, and becomes the parameter of that name. Three things to know:

- `where` is a verb at the start of a line, and a keyword only after a module's value, so `Where msg.Count > 3` is unchanged. Under a module, on a line of its own, write it with `=` (`where = "…"`), or the parser reads it as a `Where` module.
- `Verify` already has a parameter called `from=`. A keyword followed by `=` is read as an ordinary parameter, so `Verify from=…` is unchanged.
- A module can no longer take a bare value called `into`, `from` or `where`, as in `Tap where` for a module named `where`. Such a name could still be used quoted, or the module renamed.

## Questions

**Q760.** Where do named databases live, and who can reach them?

- **a. One folder, names shared by every pipeline, guarded by permissions** (recommended, built). `database="shop"` is `~/.meep/databases/shop.sqlite`, the same file for every pipeline on the machine, or in the daemon. A pipeline without `database=` uses the one named after it, so another pipeline can read it as `database="collector"`. Two new Meep permissions guard them, scoped by name: `meep.data.read:shop` for `Query`, and `meep.data.write:shop` for `Insert`, `Update` and `Delete`. A pipeline's own credential holds both unless it starts with less, as it holds `meep.files.*`. `file=` is checked with `meep.files.read` and `meep.files.write`, as `Save` is.
- **b. As trees are (Q143).** A database belongs to its pipeline unless its name starts with `shared:`, and no permission is needed for either. Trees were decided before pipelines had permissions, and you said then that permissions were the other way to do it. A database is more often shared than a tree: one pipeline collects, another answers questions about what was collected.
- **c. Files only.** Every database is `file=`, checked as files are. Simple, but nothing would be "lazy", and a pipeline's own database would need a path.

**Answer:** a.

**Q761.** How is the table written?

- **a. As SQL writes it** (recommended, built): `Insert into Orders`, `Update Orders`, `Delete from Orders`. A pipeline's author who knows SQL reads it at once. A bare name or quoted text, the same for every message: `into "Order Lines"` for a name with a space.
- **b. Straight after the verb for all three**: `Insert Orders`, `Delete Orders`. One rule, no new keywords, but `Delete Orders` reads as deleting all of them.
- **c. Either**, so `Insert Orders` means `Insert into Orders`. Forgiving, but two ways to write one thing, and the editor's completions would offer both.

**Answer:** a.

**Q762.** What does `where` take?

- **a. A SQL condition, with holes for values** (recommended, built): `where "Customer = {msg.Customer} AND Status <> 'closed'"`. Whatever SQLite can test (`IN`, `LIKE`, `BETWEEN`, functions), and the same rules as `Query`'s SQL.
- **b. A Meeplang condition, turned into SQL**: `where Customer == msg.Customer and Status != "closed"`, with bare names as columns. It reads like the rest of a pipeline, but only what Meeplang can say would work, and a bare name could be a column or a constant.

  b could come later beside a, if conditions in quotes feel foreign.

**Answer:** a. 

**Q763.** A hole inside quotes in SQL, as in `WHERE Name = '{msg.Name}'`, would compare `Name` with the text `@meep_1`, since the hole becomes a parameter and a parameter in quotes is just text. So the loader refuses a hole inside `'…'` or `"…"` (`"…"` is a column's or table's name in SQL, which a parameter can't be), saying to write `Name = {msg.Name}`, or `Name LIKE '%' || {msg.Name} || '%'` to put text around one. A hole where SQL needs a name, as in `FROM {msg.Table}`, is only found when SQLite refuses it, and the error says a hole can only be a value. Is refusing at load right? I'd say yes (built): the quoted form is what people write from habit, and it would quietly match nothing.

**Answer:** Yes.

**Q764.** Should `Query` be read-only?

- **a. Yes** (recommended, built). It opens the database read-only, so `Query "DELETE FROM Orders"` fails with SQLite's own "attempt to write a readonly database". Then `meep.data.read` means what it says, and `--dry` can leave `Query` running, as it leaves `Fetch`. Writing with arbitrary SQL can come later, as you said, perhaps as `Insert`/`Update` with SQL, or a verb of its own.
- **b. No**, any SQL. Then `Query` needs `meep.data.write` too, and a dry run must stub it.

**Answer:** a, yes.

**Q765.** What about SQL a message chooses, as in `Query msg.Sql`?

- **a. Allowed, for messages trusted with the database** (recommended, built). SQL written in the pipeline, with or without holes, is "written in full" (Q372), so a request from outside can trigger it as it can trigger a `Save` to a path the pipeline wrote. SQL a message chose isn't, so the message must hold `meep.data.read` itself: text from an `[Untrusted]` source, such as `Listen`, holds nothing until a module above trusts it with `@trust`. That's how I read "sanitised upstream". A `where` a message chose works the same way with `meep.data.write`.
- **b. Refused outright**: SQL is always written in the pipeline. Safer still, and nothing needs it yet.

**Answer:** a.

**Q766.** Which of a message's members become columns? As described in [The convention](#the-convention) (recommended, built): the type's own data properties, by the codec's rule, so what `Record` keeps is what `Insert` stores; plus `Created`, and `Id` when it's the key. Properties holding messages (`Batched.Items`, `Zipped.Left`) and live things aren't stored. Should `Id` be stored even when `[Key]` names another key? I'd say no: it only says which message last wrote the row.

**Answer:** I think `Id` should be stored by default, because even though the message may evaporate at the end of the pipeline, `Id` can still be valuable for tracing and rebuilding a history. It's also a V7 GUID, so it's not a terrible choice for a primary key if a natural key is not available.

**Built.** A type with `[Key]`s has an `Id` column too, just before `Created`, which is last: `Number, Customer, Total, Status, Id, Created` for the tests' `Order`. It isn't indexed; `[Key]`-less tables have it as their key, first, as before. `Update` leaves it as it is, since it's one of the values every message has, so a row keeps the `Id` of the message that inserted it; `Insert existing=update` changes it to the new message's, since it replaces the row with that message's values.

**Q767.** How are types stored, and when don't a value and a column "match"?

| .NET type | Column made as | Stored as |
|---|---|---|
| `bool` | `BOOLEAN` | 0 or 1 |
| whole numbers | `INTEGER` | integer |
| `double`, `float` | `REAL` | real |
| `decimal` | `DECIMAL` | a number; exact to 15 significant digits, SQLite's limit |
| `string`, `char`, an enum (by name), `BigDecimal` | `TEXT` | text |
| `DateTime`, `DateTimeOffset` | `DATETIME` | UTC text, `2026-12-19 10:00:00.5`, which SQLite's date functions read and which sorts in order |
| `DateOnly`, `TimeOnly`, `TimeSpan` | `DATE`, `TIME`, `TIMESPAN` | text |
| `Guid` | `UUID` | text |
| `byte[]`, `ReadOnlyMemory<byte>` | `BLOB` | bytes |
| `JsonElement`, lists, records, anything else | `JSON` | JSON text |

  Reading back, a `Row`'s values follow the column's declared type: `BOOLEAN` gives `true` or `false`, `DECIMAL` a decimal, `DATETIME` a UTC `DateTime`, `UUID` a `Guid`, `JSON` a JSON value that `msg.Address.City` can read into. Other columns give what SQLite holds: whole numbers, reals, text, bytes or null.

  For "the types don't match" (recommended, built): a value matches a column by SQLite's own type affinity. Numbers go into `INTEGER`, `REAL` and `NUMERIC` columns (`INTEGER` only when the number is whole, since Meeplang's sums are decimals: `msg.Count * 2` is `4`, not `4.0`); text goes into `TEXT` columns, and into `NUMERIC` ones declared as a date, time or UUID; bytes go into `BLOB` columns; and a column with no type takes anything, as SQLite intends. Null matches any column; a `NOT NULL` is SQLite's to refuse.

**Answer:** As recommended and built. However, please make sure these mappings can be overridden and extended by plugins for other database engines with different column type options.

**Built.** The mappings moved from the SQL verbs into the SDK, in `Meep2.SDK.Tables`:

- **`ColumnTypes`**, an abstract class: `Declare(Type)` and `Declare(StoredKind)` for the type a column is made with, `Store(value)` for what the driver is given (a `StoredValue`, with its `StoredKind`), `Read(stored, declared)` for what a row holds, and `WhyNot(value, declared)` for whether a value fits a column, which each engine says for itself in `WhyNotOwn`. The shared rules (the table above, times as UTC text, anything else as JSON) are in protected virtual methods, `DeclareOwn`, `StoreOwn`, `ReadOwn`, `OfJson` and `AsJson`, so an engine overrides only what differs.
- **`SqliteColumnTypes`**, the map Meep's verbs use (`SqliteColumnTypes.Default`), which adds SQLite's affinity rule for `WhyNot`. A plugin can derive from it, or from `ColumnTypes`.
- **`ColumnType`**, one mapping: the type it declares, which .NET types it stores and how, and which declared types it reads back. `map.With(new PointColumn())` gives a copy of a map with it ahead of the map's own rules, for a type an engine has that SQLite doesn't (PostgreSQL's `jsonb`, `inet`), or a plugin's own kind of value.

A test makes a PostgreSQL-like map that declares `uuid` for a `Guid` and has its own `WhyNotOwn`, adds a `POINT` mapping for a type of its own, and checks that a value goes in and comes back, and that the SQLite map is unchanged. What a plugin for another engine needs besides the map is Q781, and whether a plugin's value type can extend Meep's own SQLite verbs is Q782.

**Q768.** On a `Row`, should a column win over a member every message has? `Id` and `Created` are members of every message, so `msg.Id` on a row read from `Tick` would give the row message's own `Id`, not the stored one, which is never what's meant. I built a small SDK attribute, `[DynamicMembersFirst]`, that `Row` carries: on such a message, a name its columns have reads the column, and `msg.Id` reads the stored `Id` (recommended, built). The same problem exists already on JSON, whose `"Id"` member is hidden behind the message's own, and on a CSV with an `Id` column, which is read case-insensitively. Should those carry it too? I'd say yes, but it changes what existing pipelines read, so I've left it for your answer.

**Answer:** Yes.

**Built.** `JsonMessage` and `CsvRow` carry it, so `msg.Id` on `{"Id": 7}` is 7, and on a CSV with an `Id` column it's the column. This reverses Q659 for CSV: a column called `Text` is now what `msg.Text` reads, and the row as written is `{msg}`. `RegexMatch` and `XmlNode` keep their own members first, as Q659 says, since a group or child named `Text` or `Index` is rarer than a data column named `Id`; say if they should change too.

**Q769.** Should a `Row` remember its table, so `Update` and `Delete` without a table act on the table it came from (recommended, built)? It's only set when every column of the result came from one table, so a join or a computed column (`count(*)`) leaves it unset, and then a table must be named. Without it, rows would go to a table called `Row`.

**Answer:** Yes, as recommended and built.

**Q770.** What should `Insert` do when a row with the message's key is already there?

- **a. `existing=` says, and it's an error unless set** (recommended, built): `existing=error`, `existing=ignore` (keep the row that's there), or `existing=update` (change the row to the message's values, which SQL calls an upsert). The error names the key, as in "Orders already has a row with OrderId 42".
- **b. Replace without asking.** Lazy, but it hides duplicates that are a sign of a mistake.

**Answer:** a.

**Q771.** An `Update` or `Delete` that matches no rows isn't an error, as in SQL (recommended, built). Updating an order that was never inserted is usually a sign to use `Insert existing=update` instead, which the documentation says.

**Answer:** As recommended and built.

**Q772.** A `Batched` message reaching `Insert`, `Update` or `Delete` is taken as its messages, in one transaction (recommended, built). `Batch 100 within=1s` above an `Insert` is then the way to store quickly, which matters on a Pi's SD card, where each transaction waits for the card. If any of the messages fails, none is written, and the error says which failed and why. The alternative is to write the ones that work; I chose all or nothing because that's what a transaction promises.

**Answer:** All or nothing, the way a transaction works.

**Q773.** What should happen when a table or database isn't there?

- **`Insert`** makes it (your request).
- **`Query`** reports an error, rather than making an empty database or giving no rows (recommended, built). A misspelt name would otherwise give nothing, forever, without a word.
- **`Update` and `Delete`** report an error too, since there's nothing to change.

**Answer:** As recommended.

**Q774.** A table made by an `Insert` with `column=value`s has those columns, typed by the first message's values, and no key of its own (SQLite's row number), so `Update` and `Delete` on it need `where` (recommended, built). The other way would be to add the message's `Id` as a key too, which the author didn't ask for.

**Answer:** I'd add `Id` as the key, but if the user is providing column names then it should be documented behavior that it'll treat `Id` as the primary key by convention. Then the user can assign what they want with syntax like `Id='{msg.ISBN}''`.

**Built.** `Insert into Readings sensor=msg.Name value=msg.Value` makes `Readings` with `Id UUID` as its key, holding the message's `Id`. `Insert into Books Id=msg.Isbn title=msg.Title` keys it by the ISBN, typed by its value (`TEXT`). It's written `Id=msg.Isbn`, since a value in quotes with a hole, `Id="{msg.Isbn}"`, is text made from it, which works too. Into a table someone else made, the message's `Id` goes only where there's an `Id` column it fits, so a table with no `Id`, or an `INTEGER` one that SQLite numbers itself, is left to do as it does.

`Update` and `Delete` without `where` find the row by the key, and a `column=value` for a key column now gives the value they find it by: `Update Books Id=msg.Isbn title=msg.Title` changes the book with that ISBN, rather than setting its `Id`. With a `where`, a key column named is changed like any other.

**Q775.** A message with a property its table has no column for is an error, as you asked, even in a table Meep made (built). The common case is a message type that gained a property after the table was made. Meep could add the column to a table it made itself (SQLite's `ALTER TABLE ADD COLUMN`), but it can't tell a table it made from one the author made, unless it kept a note somewhere. I'd keep the error, which says how to add the column, and see whether it comes up.

**Answer:** Yes, emit an error. This should inform us about the hazards of adding properties to message types after Meep2 has its first release.

Noted in `docs/Design/ToDo.md`, under what to settle before the first release: a property added to a built-in message type is a column missing from every table Meep made for that type, so each such change needs a note in the release's changes, or Meep needs to add the column itself (Q775's other way).

**Q776.** Should `[Indexed]` add an index to a table that already exists? I made it only when Meep makes the table (recommended, built), since a table the author made is theirs to index.

**Answer:** As recommended and built.

**Q777.** Should `database=` be settable once under `defaults`? Not built: without it, a pipeline's own database already needs nothing on each line. It's an easy addition if lines get repetitive.

**Answer:** Yes.

**Built.** `database = "shop"` under `defaults` is the database a pipeline's SQL lines use when they name none; a line's own `database=` or `file=` still wins. The name is checked when the pipeline loads, as `database=`'s is.

```
defaults
    database = "shop"
```

**Q778.** What should the SQL verbs do with errors that reach them?

- **Query** passes them on, as a step does.
- **Update** and **Delete** leave them for the error policy (`LeftAlone`), since an error names no row to change.
- **Insert** stores an error only on a line with `@errors`, which takes nothing else: `Insert @errors` stores each in its own table, `Errors` (from `[Table("Errors")]` on `ErrorMessage`), and `Insert into Problems text=msg.Error @errors` where you say. Elsewhere it leaves them for the error policy, so a table is never made from an error by mistake, and `Insert into Orders` under a `Fetch` that failed doesn't put the failure in `Orders` (recommended, built).

The other way was to store errors like any message unless the line has `@no-errors`, as `Save` writes them. I didn't, because a table has a fixed shape: the first error would make or meet a table meant for orders. A test checks all three lines.

**Answer:** As recommended.

**Q779.** A message stored as JSON keeps its dictionaries, so `Listen … Insert` would keep each request's `Authorization` and `Cookie` headers in plain SQLite. I made the SQL verbs leave out the values of `Authorization`, `Proxy-Authorization`, `Cookie` and `Set-Cookie` wherever they're keys, as `Record` does, writing `[left out]` (recommended, built). The list moved from the codec to the SDK (`SecretHeaders`), so `Record` and the column types share it. Should `Insert` take `redact=` as `Record` does, to leave out more, or `none`? I'd wait until someone needs it: a pipeline that must keep a header can name a column for it, as `token=msg.Headers['Authorization']`, which isn't left out, since the author chose it.

**Answer:** As recommended.

**Q780.** A message whose members are only known when it arrives, such as JSON or a CSV row, is stored by its members. Which is its key? I made a member called `id`, in any case, the key, and members called `Id` or `Created` win over the message's own (recommended, built), so `Extract "$.orders[*]"` then `Insert into Orders existing=update` keeps one row for each order, however often the feed is read. Without an `id` member, the message's `Id` is the key, as for any message. The other way is to always key by the message's `Id`, which would store an order again each time it's read.

**Answer:** As recommended.

**Q781.** What should a plugin for another database engine, such as PostgreSQL, look like? I'd say inflections of the same four verbs, chosen by the address, as `Fetch.HTTP` is chosen by its scheme: `Query "SELECT …" database="postgres://host/shop"` would pick `Query.Postgres`, and a pipeline would read the same whatever the engine. The plugin would bring its own `ColumnTypes` (Q767), and the parts of the SQLite verbs that aren't SQLite's, such as working out a message's values and the batch's transaction (`MessageValues`, `RowValues`, `SqlWrites`), would move into the SDK when the first such plugin is written, shaped by what it needs. Nothing is built for this yet beyond the column types; is that the way you'd want it?

**Answer:** Yes, as recommended.

**Q782.** Should a plugin's own kind of value be able to extend Meep's own SQLite verbs, as a `ColumnType` extends a map (Q767)? A place on a map, held by a plugin's message type, is stored as JSON today, which works. The way to let a plugin say otherwise would be an attribute on its value type, `[StoredBy(typeof(PlaceColumn))]`, which `SqliteColumnTypes` would look for; reading a row back would give the plugin's type only for a column declared as its `ColumnType` says. I'd wait until a plugin wants it.

**Answer:** I'd choose what you recommend, built now.

Built. `[StoredBy(typeof(PlaceColumn))]` goes on a plugin's value type, a class or a struct, and names the `ColumnType` that declares its column, stores it and reads it back.

- **Every engine's map looks for it, not only SQLite's.** The lookup is in `ColumnTypes`, after mappings added with `With` (whoever made the map chose those) and before the map's own rules.
- **One per engine.** A value type can carry several, and each `ColumnType` says which maps it suits with `Suits(map)`, which is any unless overridden, as `map is SqliteColumnTypes`.
- **Reading back.** Meep learns what the attributes say as it loads a plugin (`ColumnTypes.Learn(assembly)`, called by the module registry), so `Query` gives a `Place` for a column declared as `PlaceColumn` says, even before anything is stored in this run. A value type not learned that way is learned when one is first stored.
- **Fitting a column.** A value now remembers the mapping that stored it (`StoredValue.By`), and a column declared as that mapping says takes it whatever the engine's own rules say. So `WhyNot` is no longer each engine's to override: it checks that first, then asks the engine's `WhyNotOwn`. This was needed, not just tidy: SQLite gives a column declared `POINT` integer affinity, because it contains `INT`, so a point's text would have been refused by the column made for it.
- **A `ColumnType` it can't make,** without a parameterless constructor, is an error when the plugin loads, naming the value type.

A test stores a `Visit` with a `Spot` in SQLite as `latitude longitude` in a `LOCATION` column, reads it back as a `Spot`, and checks that a PostgreSQL-like map takes the other mapping the `Spot` names.

**Q938.** SQL could reach past the database it was run on, so a permission for one was a permission for all. This was found on 28 December 2026, while designing sensitivity levels, and confirmed on 2.0.74. What should SQL be allowed to reach? With only `meep.data.read:open`:

- `ATTACH DATABASE '…/shop.sqlite' AS o; SELECT … FROM o.T` read `shop`, or any SQLite file on the disk, Meep's own folder included.
- `VACUUM INTO '…'` wrote a new file, though `Query` opens its database read-only.
- `PRAGMA temp_store_directory='…'` moved SQLite's temporary files to any folder, for every pipeline in the process. On a Mac, `PRAGMA lock_proxy_file='…'` made a file anywhere.
- `PRAGMA hard_heap_limit=60000` made every other pipeline's SQL run out of memory, and SQLite doesn't let SQL raise that limit again.
- `PRAGMA locking_mode=EXCLUSIVE` locked writers out of a database that isn't in write-ahead mode.

With only `meep.data.write:open`, `Delete from T where "0); ATTACH …; DELETE FROM o.T; --"` deleted rows from `shop`, since a `where` can hold more than one statement.

- **a. Only the database the module names, and a `PRAGMA` may ask but not set** (recommended, built). SQLite asks Meep about each thing a statement would do as it prepares it (its "authorizer"), and Meep refuses `ATTACH`, which `VACUUM` uses too, and any `PRAGMA` given a value, except the ten whose value says what's asked about, such as `table_info(Orders)`. A setting SQLite adds later is refused too. The errors say what to do instead. The cost is under half a microsecond a statement, on the Mac.
- **b. The same, but refuse only the `PRAGMA`s known to reach further**, the five above. Settings for the connection alone would then work, such as `case_sensitive_like` and `cache_size`, but the list would need checking against each new SQLite.
- **c. `ATTACH` for a database the pipeline holds a permission for.** Then one `SELECT` could join two databases. Meep can see which file is attached, but not when its name is worked out by the SQL, and a message's own permissions would have to be checked as well as the pipeline's. If joins across databases are wanted, a parameter that names the second database would be clearer, as `also="shop"`, checked as `database=` is.

**Answer:** a.

**Q939.** Should connections be pooled? Microsoft.Data.Sqlite keeps closed connections and hands them to the next to open the same database, with what SQL left on them. So a pipeline with only `meep.data.read:open` could run `CREATE TEMP VIEW Orders AS SELECT …` in a `Query`, and another pipeline's `SELECT … FROM Orders` then read the forged rows.

- **a. No** (recommended, built). Each module opens its own connection at its first message and keeps it, so a pool saves little: opening one took 0.2 ms more on the Mac, once for each module, and again after an error from SQLite. A database's file is also let go when its pipeline stops.
- **b. Yes, dropping temporary tables, views and triggers first.** Settings left on a connection would have to be put back too, and anything SQLite adds later.

**Answer:** a. No.

## What was built

All of it is in the core, with no plugin: `Microsoft.Data.Sqlite` 11.0.1 (MIT), which brings SQLite 3.53 for each platform, linux-arm64 included.

**The verbs,** in `src/Meep2.Modules/Sql/`:

- `Query.cs`: an inflection emitting a `Row` for each row (`Row.cs`), opening the database read-only (Q764), each hole a parameter (`SqlText.cs`), its permission demanded with `writtenInFull` as Q765 says.
- `Insert.cs`, `Update.cs`, `Delete.cs`: outlets (passthroughs), sharing `TableWriter.cs` (the connection, tables' schemas, making a table, finding a row by its key), `SqlWrites.cs` (a batch in one transaction, the errors), `MessageValues.cs` (a message's values by the convention) and `TableSchema.cs`.
- `ConfinedConnection.cs`: keeps SQL to the database it's run on (Q938).
- `SqlDatabase.cs`: which database, its folder and its permissions; write-ahead mode for databases Meep makes or keeps, with `synchronous=NORMAL`.

**In the SDK:**

- `Tables/`: `[Table]`, `[Column]`, `[Key]`, `[Indexed]`, `[NotStored]`, `TableName` (the bare name after `into`), `TableLayout` (a type's table, columns and key), `DatabaseNames`, and the column types, `ColumnTypes`, `SqliteColumnTypes`, `ColumnType`, `StoredValue` and `StoredKind` (Q767), with `[StoredBy]` for a plugin's own kind of value (Q782).
- `Modules/TextWithValues.cs`: text with holes, kept apart so a verb can pass the holes' values as it likes, as parameters here. `Modules/NamedValues.cs`: the `name=value`s a verb takes as its own, as `column=value`.
- `Messages/`: `[DynamicMembersFirst]` (Q768) and `SecretHeaders` (Q779). `ModuleContext` gained `TakesOnlyErrors` (Q778) and `Database` (Q777), and `Demand` takes `writtenInFull` as `DemandFile` did.
- `MeepPermissions`: `meep.data.read` and `meep.data.write`.

**In Meeplang:** `into`, `from` and `where` as keywords beside `by` (`LineParser.cs`), highlighted as keywords, and written as keywords by the source editor; the binder's `NamedValues` and `TextWithValues` (`ParameterBinder.cs`), with a warning when a name is one letter or two from one of the verb's parameters ("Insert takes databse as a value of its own, as it has no parameter of that name. Did you mean 'database'?"); `database` under `defaults`; expressions reading a `[DynamicMembersFirst]` message's members before its typed ones.

**Message types:** each built-in message type a pipeline might store has its `[Table]`, plural as SQL tables usually are (`Ticks`, `HttpRequests`, `Errors`), `[Indexed]` on what's looked up (a file's `Path`, a request's `Path`, a response's `Url`), and `[NotStored]` on bodies kept as text already and on live things.

**Tests:** `tests/Meep2.Tests/SqlTests.cs`, with a keyed `Order` type and an `Orders` source, and a `Visit` with a `Spot` stored by `[StoredBy]`, in `Support/SqlSupport.cs`: each verb, the convention, holes and injection, quotes, read-only queries, permissions and `@trust`, batches, errors, existing rows, JSON keys, keywords, the defaults, the column types' extension points, `[StoredBy]`, secret headers, a `Row` through a recording, and what SQL can't reach (Q938, Q939).

**Docs:** a Databases section in `docs/verbs.md`, the new permissions in its table, `docs/codemap.md`, `docs/writing-verbs.md` (the parameter types, the table attributes and column types), and the VS Code grammar.

## Found while building

- **A hole inside a name's quotes** (`"{msg.Table}"`) is refused at load, as one inside text's is (Q763), since a parameter can't be a name either.
- **SQLite's read-only mode** reads a database in write-ahead mode whose other files are gone, even in a folder it can't write, so `Query` needs no write access to anything.
- **A decimal** comes back from a `DECIMAL` column as SQLite's REAL, exact to 15 digits; a `Row` read through a recording gives it as Meep's `BigDecimal`, which expressions use anyway.
- **SQLite's affinity reads names loosely:** a column declared `POINT` has integer affinity, since it contains `INT`, so a type of a plugin's own needed the column it declares to take what it stores (Q782 above).
- **What `[StoredBy]` names is held weakly.** A first version kept each value type's mappings in a static dictionary, which held a plugin's types and stopped it unloading once its pipelines finished; the plugin-unloading tests caught it. They're now in a `ConditionalWeakTable` keyed by the value type, and the list for reading back holds weak references.
- **A test fixture in Meep's folder** is refused by Q321, as it should be: a test's input file must be outside the Meep folder it uses.
