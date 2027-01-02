# Code map

Where things are in Meep2, for people and agents finding their way around. Written 13 December 2026, against `main` at 50fb33c. Paths are from the repository's root. When you move or add something this map names, update it.

For what Meep does and how to use it, start with [tutorial.md](tutorial.md). For the words used here: a **verb** is a word in Meeplang such as `Fetch`; an **inflection** is the C# class that does a verb's work (`Fetch.HTTP`, `Fetch.File`); a **module** is an inflection on a line of a pipeline; a **message** is an immutable record flowing between modules. [writing-verbs.md](writing-verbs.md#the-words) has more.

## The path a pipeline takes

```
.meep text
  → Lexer, MeeplangParser          src/Meep2.Meeplang/Parsing        → PipelineSyntax (src/Meep2.Meeplang/Syntax)
  → TemplateExpander, VerbResolver,
    ParameterBinder, Wiring,
    TypeFlow, PipelineLoader       src/Meep2.Meeplang/Loading         → a built Pipeline, or Diagnostics
  → ExpressionCompiler             src/Meep2.Meeplang/Compilation     (expressions in parameters and Where)
  → Pipeline, Node, InflectionNode src/Meep2.Runtime                  (running: messages flow between modules)
  → your inflection's Handle       src/Meep2.Modules, or a plugin
```

Hosts drive that path: `meep run` ([src/Meep2.Cli/FileRun.cs](../src/Meep2.Cli/FileRun.cs)), the daemon ([src/Meep2.Daemon/HostedPipeline.cs](../src/Meep2.Daemon/HostedPipeline.cs), [PipelineBootstrap.cs](../src/Meep2.Daemon/PipelineBootstrap.cs)), the language server, and the tests' `TestRun`. The daemon does it as a pipeline of its own, with the `Parse`, `Build` and `Host` modules in [src/Meep2.Meeplang/Hosting](../src/Meep2.Meeplang/Hosting).

## Projects

The solution is [Meep2.slnx](../Meep2.slnx). Everything targets `net11.0` with nullable on and warnings as errors ([Directory.Build.props](../Directory.Build.props)); a public member without an XML doc comment fails the build. Package versions are central, in [Directory.Packages.props](../Directory.Packages.props).

| Project | What it's for | Depends on |
|---|---|---|
| `src/Meep2.SDK` | The public contract for module authors and plugins: base classes, attributes, `Message`, security types, state, `BigDecimal`, `StableHash`, the table attributes in `Tables/`, and `Scheduling` (schedules such as `"07:00 on weekdays"`). Plugins reference only this. | nothing |
| `src/Meep2.Shared` | Small helpers every project uses: `ValueOrWhyNot`, `DurationText`, `MeepBuild` (which build an assembly is: version, commit, and whether everything was committed, from [Directory.Build.props](../Directory.Build.props)), `Reaching` and `Racing` (how HTTP, WebSocket and TCP connections are made, and which addresses they may be to), `ProxyToOthers` (the proxy HTTP handlers are given, which is never asked for this machine; one limited to public or private addresses has none), `LongTimer` (waits of any length, past the 49.7 days a .NET timer takes), `VerbEntries.cs` (what the verb catalogue says of an inflection, which `meep/verbs` and the daemon's `GET /verbs` give), `HomeFolder`, `PrivateFolders`, `ProgramRunner`, `RealPaths` (a path with its links followed, each file on the way, and how paths are compared), `WholeFile` (replaces a file whole, by writing another and renaming it, as `Save mode=overwrite`, edits to a running pipeline's file, `meep pin`, the plugin lock file and the feeds do, and waits for the disk if asked), `FileStatus` (a file's owner, group, kind and hard links, which .NET doesn't say), and `MeepsOwnFolder`, which says whether a path is in Meep's own folder, out of every pipeline's reach (Q321, Q753). | SDK |
| `src/Meep2.Security` | SSH keys and signatures, the trust store (`~/.meep/trust`), revocations; the marks on databases and files (`Marks/`, `~/.meep/marks`). | SDK, Shared |
| `src/Meep2.Codec` | CBOR encoding of messages, recordings (`Record`/`Replay` files), state files and frames, the peer wire format, machine tables; and which pipeline each module in them is in (`SegmentOrigin` in `Tables.cs`, read back as `ModuleInfo.Origin`). | SDK, Security, Shared |
| `src/Meep2.Runtime` | The engine: `Pipeline`, `PipelineBuilder`, nodes, fan-out, error policy, live changes, telemetry, local state; and the security verbs `Verify`, `Parse`, `Authorise`, `Revoke` with gates. | SDK, Security, Shared, Codec |
| `src/Meep2.Scripting` | Embedded Lua (`Run`) and Liquid templates (`Render`). | SDK, Shared |
| `src/Meep2.Meeplang` | The language: lexer, parser, syntax tree, loader, expression compiler, editing support for the LSP, hosting modules. | SDK, Shared, Runtime, Scripting |
| `src/Meep2.Modules` | The core verbs (all but the security ones) and their message types; the library of books for `Enumerate` and `library[…]` (`Books/`, `Library/*.tsv`); SQLite through Microsoft.Data.Sqlite for the SQL verbs. | SDK, Security, Shared, Codec |
| `src/Meep2.Plugins` | Finding, installing, verifying and loading plugins: folders, GitHub releases, NuGet feeds, the lock file, load contexts. | SDK, Security, Shared, Meeplang |
| `src/Meep2.Secrets` | The secret store: vault file, Keychain and passphrase wrappers, pipeline secrets. | SDK, Shared |
| `src/Meep2.Client` | The client library for the daemon's API: connection, request signing, client certificates, JSON contracts. | SDK, Shared, Security |
| `src/Meep2.Raft` | A self-contained Raft implementation: log, node, replicated state, client sessions. No Meep dependencies. | nothing |
| `src/Meep2.Git` | Write-back to Git: snapshots, branches, signed commits. `PendingBranch.CommitAsync` makes an edit's commit, one at a time in each repository (`RepositoryTurn.cs`), and `LibGit2.cs` moves the branch only from the commit it was built on. Design in `docs/Design/Chat/commits-at-once.md`, tests in `PendingBranchTests.cs` and `WriteBackTests.cs`. `TextHistory.cs` and `KnownTexts.cs` choose where the commit goes, so that it keeps changes to the file that the running pipeline doesn't have (Q1021, in `docs/Design/Chat/initial-implementation/step-8.md`); tests in `TextHistoryTests.cs` and `EditsBesideCommitsTests.cs`. | Shared |
| `src/Meep2.Daemon` | `meep daemon`: hosts pipelines, the control API, subscriptions, Raft hosting, standby, merging, peer links. | most of the above |
| `src/Meep2.Cli` | The `meep` executable (assembly name `meep`): every command, and `meep lsp`. | most of the above |
| `src/Meep2.Mcp` | `meep-mcp`: an MCP server for controlling the daemon, and a gateway that serves pipelines' `Serve.MCP` endpoints (`Serve.MCP` itself is in the Agents plugin, now in its own repository). `CallerPlace.cs` tells a pipeline where each call's client is. | Client, Shared, Secrets |
| `tests/Meep2.Tests` | All tests (TUnit). | everything |
| `tests/Meep2.TestPlugin`, `tests/Meep2.TestPlugin.Words` | Small plugins the plugin tests build, sign and load. | SDK |
| `benchmarks/Meep2.Benchmarks` | BenchmarkDotNet benchmarks, one file per area. | everything |
| `tools/library-sources` | The scripts that made the Subdivisions, Cities and Rivers books from GeoNames, iso-codes and Wikidata, and how to run them again. | — |
| `tools/Meep2.BookPacker` | Packs the library's `Library/*.tsv` into compressed `.book` files when `Meep2.Modules` builds; not shipped. | Codec |
| `editors/vscode` | The VS Code extension: TextMate grammar in `syntaxes/`, client in `src/extension.ts`, which starts `meep lsp`; the pipeline graph preview in `src/graphPreview.ts` (the panel), `src/graphModel.ts` (what to draw) and `src/webview/` (the page, laid out by elkjs). | — |
| `examples/` | Runnable `.meep` pipelines, and `examples/tutorial/` for the tutorial. | — |

The empty folder `Meep2.SDK/` at the root is a leftover, not a project; the SDK is `src/Meep2.SDK`.

## The language (Meeplang)

All in `src/Meep2.Meeplang`.

| Folder | What's there | Start with |
|---|---|---|
| `Parsing/` | Text to syntax. `Lexer` tokenises one line; `MeeplangParser` reads a whole file (indentation, directives such as `#plugin`, `#include`, `#permission`, `#holds`, templates, machine blocks); `ExpressionParser` parses expressions by precedence; `TemplateParser` reads `"…{expr}…"` strings; `MachineParser` reads machine blocks; `Durations` reads `5m` and the like. | `MeeplangParser.cs` |
| `Syntax/` | The syntax tree records: `PipelineSyntax`, `ModuleSyntax`, `ExpressionSyntax`, `Directives`, `MachineBlock`, `TemplateBlock`, `Diagnostic`, `Source` (spans). | `PipelineSyntax.cs` |
| `Loading/` | Syntax to a runnable pipeline. `PipelineLoader` runs the steps; `ModuleRegistry` holds the verbs; `VerbResolver` picks inflections; `ParameterBinder` and `OptionsBuilder` fill parameters records; `MeepsOwnPaths` refuses a `[FilePath]` parameter written into Meep's own folder (Q753); `Wiring` connects modules by indentation, `+` lines and named references; `TypeFlow` works out which message types reach each module and reports mismatches; `LevelFlow` then works out how sensitive they can be, and reports what `@clear` would have to allow (Q852), with the result in `ModuleLevels` for a module and `RouteLevel` for a link, and warns where a `[FollowsInstructions]` verb could be talked into giving something away (Q856); `TemplateExpander` expands templates; `ErrorPolicyParser` reads `@errors`; `ScriptCatalog`, `TemplateCatalog`, `MachineCatalog` hold what `#include` and machine blocks bring in; `VerbCatalogue` describes each inflection for editors and the daemon's clients, with `SourceLocator` finding where its class is written. | `PipelineLoader.cs` |
| `Compilation/` | Expressions to .NET delegates, with gradual typing: `ExpressionCompiler`, `ExpressionBinder` (conversion to parameter types), `Dynamic` (members not known until run time), `TypeTests` (`is`), `LevelTests` (tests of `msg.Sensitivity`), `MessageCondition` (what `Where` uses, including type narrowing), `Numbers`/`NumberKind` (`BigDecimal` arithmetic), `Choices` (an enumeration's values by name, for parameters and comparisons), `DeclaredChoices` (a pipeline's own `choices` lines, each made into a .NET enumeration), `Suggestions` ("did you mean"). | `ExpressionCompiler.cs` |
| `Editing/` | Support for the language server and live editing: `SourceEditor` and `DraftEditor` change text, `ModuleMatcher` decides which modules of an edited pipeline are "the same" so state survives, `Highlighter` for semantic tokens (machine blocks' too), `PipelineShape` for the graph view. | `ModuleMatcher.cs` |
| `Hosting/` | `Parse`, `Build`, `Host`: the language as modules, used by the daemon to load and run pipelines. | `Host.cs` |

The user-facing reference for the language is [expressions.md](expressions.md); for the parser's tests, `tests/Meep2.Tests/Meeplang/ParserTests.cs` and `ExpressionTests.cs`.

## Verbs and inflections

How to write one: [writing-verbs.md](writing-verbs.md). What each does: [verbs.md](verbs.md). The base classes and attributes are in `src/Meep2.SDK/Modules`: `AInflection<TIn>`, `APassthrough<TIn>`, `ASource`, `Attributes.cs` (`[Verb]`, `[Emits]`, `[Role]`, `[Untrusted]`, `[Sensitivity]`, `[KeepsState]`, …), `Computed<T>`, `ModuleContext`, `IChosenByParameters`, `IHasExit` (where a verb lets messages out); for parameters, `ICheckedParameters` (checks at load), `IDescribedParameters` (what they mean, for the editor's hover, `meep check` and the drawing), `IReadsDuration<T>` (a type told how a duration was written) and `TextFormatException` (a parse error that says which word). Message base types are in `src/Meep2.SDK/Messages` (`Message`, `ErrorMessage`, `Family`/`Parents`, `Lease`, `Deadline`, `Sensitivity`).

Every public class with `[Verb]` in `src/Meep2.Modules` is registered automatically through `CoreModules.Assembly`; the security verbs through `RuntimeModules` in `src/Meep2.Runtime`.

| Verb | Inflections | File |
|---|---|---|
| Interval | — | `src/Meep2.Modules/Interval.cs`; its schedules are `src/Meep2.SDK/Scheduling/` (`Schedule`, the phrase's grammar in `ScheduleReader`, the times in a zone in `Timetable`, `Zone`, a day's place in a week in `Week`) |
| Read | — | `src/Meep2.Modules/Read.cs` |
| Watch | —, and one that takes messages | `src/Meep2.Modules/Watch.cs`, `FedWatch.cs`; both drive `FileWatch.cs`, with `WatchMemory.cs` (`existing=changed`), `WatchPattern.cs` and `WatchItem.cs` (what `add=` and `done=` are given) |
| Changed | — | `src/Meep2.Modules/Changed.cs`; what it and Watch remember is `src/Meep2.SDK/State/RememberedOnFinish.cs` |
| Listen | HTTP, TCP, WebSocket, Meep | `src/Meep2.Modules/HttpListen.cs`, `TcpListen.cs`, `WebSocketListen.cs`, `MeepListen.cs` (+ `Listens.cs`, `HttpServer.cs`, `CertificatePool.cs`, `CertificateFiles.cs`, `Certificates.cs`) |
| Replay | — | `src/Meep2.Modules/Replay.cs` (+ `ReplaySession.cs`, `ReplayClock.cs`) |
| Fetch | HTTP, File, Event | `src/Meep2.Modules/Fetch.cs` |
| Extract | JSON, Split, Regex, CSV, XPath | `src/Meep2.Modules/Extract/` (`ExtractJson.cs` + `JsonPath.cs`, `ExtractSplit.cs`, `ExtractRegex.cs` + `RegexSearch.cs` (finds the matches within `timeout=`, for either engine), `ExtractCsv.cs`, `ExtractXml.cs`; shared `ExtractText.cs`; messages in `Messages/Extracted.cs`) |
| Enumerate | — | `src/Meep2.Modules/Enumerate.cs` (+ `Library.cs`; books' sources in `Library/*.tsv`, packed by `tools/Meep2.BookPacker` into `.book` files as the project builds; `Books/` for the pool, packed books, sequences, root certificates and `BookView`, and `Books/Fetched/` for the books made from fetched lists (`FetchedFile` keeps copies in `~/.meep/library`; readers for OneCRL, Microsoft's signed list and CCADB's CSV; Revoked and CA Certificates); `BookItem` and `Book<T>` in `src/Meep2.SDK/Library/`; the `.book` format in `src/Meep2.Codec/Books/`; `library[…]` in `ExpressionBinder.LibraryBook`) |
| Audit | — | `src/Meep2.Modules/Auditing/` (`Audit.cs` with `AuditFinding`; RSA checks in `RsaKeys.cs`; P-256/384/521 arithmetic in `EllipticCurve.cs`); takes any `ICarriesCertificate` (`src/Meep2.SDK/Security/`) |
| Where | — | `src/Meep2.Modules/Where.cs` |
| Tap | — | `src/Meep2.Modules/Tap.cs` |
| Mark | — | `src/Meep2.Modules/Mark.cs` |
| Batch | Origin (`by fam.X`) | `src/Meep2.Modules/Batch.cs`, `BatchByOrigin.cs` |
| Zip | — | `src/Meep2.Modules/Zip.cs` |
| Expect | — | `src/Meep2.Modules/Expect.cs` (+ `DueQueue.cs`) |
| Distribute | — | `src/Meep2.Modules/Distribute.cs` (hashing in `src/Meep2.SDK/Hashing/StableHash.cs`; the loader copies the branch in `Loading/Load.cs`, `CopyDistributedBranches`, copies of a named module share its name, Q711, and how many it makes is bounded, Q713) |
| Change, Check | — | `src/Meep2.Modules/Machines/` (engine in `src/Meep2.SDK/Machines`) |
| Run | — | `src/Meep2.Modules/Run.cs` (Lua in `src/Meep2.Scripting`) |
| Render | — | `src/Meep2.Modules/Render.cs` (Liquid in `src/Meep2.Scripting/Templates`) |
| Learn, Classify, Forget | — | `src/Meep2.Modules/Learn.cs`, `Classify.cs`, `Forget.cs` (+ `BayesTree.cs`; `TreeInUse.cs`, which opens, shares and saves the tree each names; `WordHash.cs`, its words hashed with a key from the vault, by `src/Meep2.Shared/SipHash.cs`) |
| Save | — | `src/Meep2.Modules/Save.cs` (+ `SaveMode.cs`, `TreeStore.cs`); files are written by `MessageFiles.cs`, and replaced whole by `src/Meep2.Shared/WholeFile.cs` |
| Record | — | `src/Meep2.Modules/Record.cs` (+ `RecordingFiles.cs`; format in `src/Meep2.Codec`) |
| Send | HTTP, TCP, WebSocket, Broadcast, Reply, Meep | `src/Meep2.Modules/Send.cs`, `MeepSend.cs` (+ `ConnectionSend.cs`, `*ConnectionLease.cs`) |
| WriteLine | — | `src/Meep2.Modules/WriteLine.cs` |
| Query, Insert, Update, Delete | — | `src/Meep2.Modules/Sql/`: the verbs in `Query.cs`, `Insert.cs`, `Update.cs`, `Delete.cs`; which database and its permissions in `SqlDatabase.cs`; what keeps SQL to that database, with SQLite's authorizer, in `ConfinedConnection.cs` (Q938); holes as SQL parameters, and the check for holes inside quotes, in `SqlText.cs`; making tables and running writes in `TableWriter.cs`, `TableSchema.cs`, `SqlWrites.cs` (batches in one transaction); a message's columns in `MessageValues.cs`; `Row.cs`, what Query emits. A type's table comes from `src/Meep2.SDK/Tables/` (`TableLayout`, `[Table]`, `[Column]`, `[Key]`, `[Indexed]`, `[NotStored]`, and `[StoredBy]` for a plugin's value type, Q782), and how .NET values become a column's and come back from `ColumnTypes.cs` and `SqliteColumnTypes.cs` there, which a plugin for another engine derives from (Q767). The module registry calls `ColumnTypes.Learn` for each plugin it loads. Design: [sql.md](Design/Chat/sql.md) |
| Confirm | — | `src/Meep2.Modules/Confirm.cs` (receipts: `src/Meep2.SDK/Modules/SendReceipt.cs`, given in `Runtime/Pipeline.cs` `DeliverTo`, settled in `Runtime/Internal/InflectionNode.cs`, marked by `Meeplang/Loading/Confirmations.cs`) |
| Ack | — | `src/Meep2.Modules/Ack.cs` (leases implement `src/Meep2.SDK/Messages/IAckLease.cs`; settling shared with Reject in `Verdict.cs`) |
| Reject | — | `src/Meep2.Modules/Reject.cs` (settles through `Verdict.cs`, as Ack does) |
| Verify | Credential, Certificate, Permission | `src/Meep2.Runtime/Verifying/Verify.cs` |
| Parse | Text | `src/Meep2.Runtime/Verifying/Parse.cs` |
| Authorise | Authority, Certificate, Permission | `src/Meep2.Runtime/Verifying/Authorise.cs` |
| Revoke | Credential, Certificate, Grant | `src/Meep2.Runtime/Verifying/Revoke.cs` |

Core message types are in `src/Meep2.Modules/Messages/` (`General.cs`, `Http.cs`, `Tcp.cs`, `WebSockets.cs`, `Combined.cs` for `Batched` and `Zipped`, `Expected.cs`) or beside their verb. The `meep://` transport between daemons is `MeepLink.cs`, `MeepWire.cs`, `MeepOutbox.cs`, `MeepHosts.cs` and `MeepAddress.cs` in `src/Meep2.Modules`.

Test-only verbs (`Echo`, `Say`, `Tally`, `Numbers`, …) live in `tests/Meep2.Tests/Support/MeeplangSupport.cs`, `TestModules.cs` and `GateModules.cs`.

## The runtime

All in `src/Meep2.Runtime`.

- **Building and running:** `PipelineBuilder.cs` → `Pipeline.cs`. `Internal/Node.cs` is a module's place in the graph; `Internal/SourceNode.cs` runs a source; `Internal/InflectionNode.cs` buffers and hands messages to an inflection; `Internal/Fanout.cs` sends a module's output on.
- **Finishing and stopping:** `Pipeline.ReleaseHold` halts it once `Internal/InFlightCounter.cs` reaches zero, after `FlushKept` gives modules that keep messages a last flush. While stopping, `LetSourcesFinish` does that as soon as only sources are left, if a module keeps a message with a lease, which its source may be waiting for. Tests: `FinishingTests.cs`, `StoppingWhileHoldingTests.cs`.
- **Choosing an inflection:** `InflectionOrder.cs` (by message type), `VerbInflection.cs`, `Internal/InflectionContext.cs`.
- **Errors:** `ErrorPolicy.cs`, `ErrorDelivery.cs`, `Internal/ErrorScope.cs`, `Internal/OutcomeScope.cs`.
- **Gathering back (`Batch by fam.X`):** `Internal/OriginScope.cs` counts what's made from a message of a module marked `NodeOptions.Gathered` (by `Meeplang/Loading/Gatherings.cs`, from parameters of type `OriginReference`, `Changed`'s `per` included, which also warns where pieces cross to another daemon); `InflectionContext.KeepUntilDone` keeps a piece out of the count and waits for it to finish.
- **Sensitivity:** `Internal/Stamper.cs` works out each message's level as it's emitted; `Internal/Discretion.cs` decides what may be said of a sensitive message in the log, traces, notices and dry runs. `Internal/Lowering.cs` decides whether `@lower` and `@expose` may do what they say. Marks on databases and files (`meep mark`): `src/Meep2.Security/Marks` has the list and what matches; `MarkedPlaces.cs` turns the place a line names into a file; `ModuleContext.DemandFile` and `Taken` raise what's made from a marked one. `Clearance.cs` is the table of what may leave where, and `@clear`; `Internal/Clearing.cs` applies it when a module calls `ModuleContext.DemandClear` with an `Exit` (`SDK/Security/Exit.cs`), or, for a module without `IHasExit`, before it's handed a message. `Modules/MessageFiles.cs` makes the files kept to your account, `Modules/SafeText.cs` says what went wrong without quoting a message, and `Exit.ToClient` where a request's reply goes, by its client's address and what a proxy's headers say (`SDK/Security/ProxyHeaders.cs`); `Modules/Served.cs` asks it for a Listen, and plugins' reply leases ask it themselves. What a tap, a saved state or a list of machines shows of a marked message is `SensitivityLevels.IsShown`, asked by the daemon's `MessageJson.cs`, `StateReports.cs` and `MachineReports.cs`; `DaemonAccess.Reveal` checks that a client may ask, and the CLI's `RevealOption.cs` reads `--reveal`. What standby and merging may copy is `State/StateCopies.cs`. What may be read of an ancestor is `SDK/Messages/AncestorReads.cs` and `Exposures.cs`, asked by `Meep2.Meeplang/Compilation/Dynamic.cs` for expressions, `Meep2.Scripting/MemberReader.cs` for Lua, and `Templates/LiquidValues.cs` for Liquid; `Loading/ExposedNames.cs` reads `@expose`, and `SegmentWriter.cs` leaves such ancestors out of what's written. The levels are `SDK/Messages/Sensitivity.cs`, their names in a pipeline `Meeplang/Loading/LevelNames.cs`, and the scopes of `meep.sensitivity.reveal` `SDK/Security/LevelScopes.cs`.
- **Live edits:** `PipelineChange.cs`, `PipelineChangeReport.cs`, `Internal/ChangePlan.cs`.
- **Counts, timing, tracing:** `ModuleStats.cs`, `HandlingTimes.cs`, `MeepTelemetry.cs`, `DebugTap.cs`, `Internal/NodeCounters.cs`, `Internal/LinkCount.cs`, `Internal/Tracing.cs`.
- **Permissions and gates:** `Verifying/Gates.cs` (`@permission`, and every file check refused in Meep's own folder, `MeepsOwn`), `Verifying/PermissionLines.cs` (whether a message's family holds a permission; the pipeline's own credential counts as it is now, Q811), `Verifying/PipelineCredentials.cs` (what a pipeline holds), `ClientGate.cs`.
- **State:** `State/PipelineStore.cs` (a saved message's credential is checked again as it's read, by `Verifying/SavedVerification.cs`), `State/StateCopies.cs` (which modules' state may go to the group's other daemons, Q854), `State/StateChange.cs` (what a live change does to saved state, with `SetAside.cs` in `src/Meep2.Codec/State` for modules taken out and put back), `State/Merging.cs`, `State/Standby.cs`; the state types modules use are in `src/Meep2.SDK/State` (`StateMap`, `Crdt`, `HybridClock`); files on disk in `src/Meep2.Codec/State`.
- **Machines:** `Machines/LocalMachines.cs`.

## The daemon

All in `src/Meep2.Daemon`. `MeepDaemon.cs` is the entry and lists the routes; `DaemonApi.cs` maps each route to a handler and the capability it needs; `ControlSocket.cs` serves it on a Unix socket and optionally HTTPS (`RemoteListener.cs`, which `ListenerReport.cs` describes); `SocketSession.cs` handles a WebSocket.

- **Pipelines it hosts:** `HostedPipeline.cs`, `PipelineBootstrap.cs`, `PipelineSources.cs`, `PipelineWatcher.cs` (file changes, followed through symbolic links; tests in `PipelineWatcherTests.cs`), `Reloading.cs` (applying an edit). Edits and reloads of a pipeline are made one at a time, saving included, by `HostedPipeline.ChangeInTurnAsync`; tests in `ConcurrentEditsTests.cs`. `PipelineFile.cs` knows what the daemon last read from the pipeline's file or wrote to it, and which edits aren't in it: it writes an edit to the file unless someone has changed it (Q1020), or commits it (Q1021), and has a reload warn before undoing one (Q120); tests in `FileChangedSinceLoadedTests.cs` and `WriteBackTests.cs`.
- **Who may do what:** `DaemonAccess.cs`, `AccessGrant.cs`, `Capabilities.cs`, `CapabilityNames.cs`, `PeerCredentials.cs`, `SystemAccounts.cs`.
- **Its log:** `TimestampedWriter.cs` starts each line with the time (Q784); `MeepDaemon.StopAsync` writes why it stops; `ClientOrigin.cs` says where a request came from, for a stop over the socket (Q786); `src/Meep2.Cli/StopSignal.cs` carries a signal's reason from `Program.cs` (Q785). Design: `docs/Design/Chat/daemon-log.md`.
- **Configuration:** `DaemonConfig.cs`, `DaemonConfigReader.cs`, `DaemonOptions.cs`, `SmallMachine.cs` (settings for Pis), `ServicePlan.cs`/`DaemonService.cs` (systemd and launchd).
- **Live updates to clients:** `Subscriptions/` (plans, slots, JSON and CBOR writers); `Graphs.cs` for the graph view; `StateReports.cs` and `MachineReports.cs` for saved state and machines.
- **Several daemons:** `Raft/` (hosting `src/Meep2.Raft` on the wire and disk), `Standby/`, `Merge/`, `RemoteListener.cs`, `DaemonMachines.cs`, `MachineAddresses.cs`.

Clients reach it through `src/Meep2.Client` (`DaemonClient.cs`; request and reply shapes in `Contracts/`). [clients.md](clients.md) covers credentials and signing from the client's side.

## The command line and editor

- `src/Meep2.Cli/Program.cs` → `MeepCommand.cs`, which builds the command tree. Each group of commands has its own file: `DaemonCommands.cs`, `TrustCommands.cs`, `KeysCommands.cs`, `SecretsCommands.cs`, `FeedsCommands.cs`, `MachinesCommands.cs`, `MarkCommand.cs`, `PeerCommands.cs`, `RaftCommands.cs`, `ReplayCommands.cs`, `StateCommands.cs`, `EditCommand.cs`, `ListenerCommand.cs`. `meep run` is `FileRun.cs`; `meep check` is `CheckCommand.cs`, which loads a file as `meep lsp` does and prints its problems and what its modules' parameters say (`IDescribedParameters`).
- `meep lsp`: `LanguageServer.cs` with the pieces in `Lsp/` (completion, hover, semantic tokens, edits, the graph view, permissions). Its tests are `tests/Meep2.Tests/LanguageServer*.cs`, driven by `Support/LspSession.cs`.
- The VS Code extension is `editors/vscode`; syntax colouring before the server starts comes from `syntaxes/meeplang.tmLanguage.json`. Its graph preview asks `meep lsp` for `meep/graph` with `subscribe: true` (`src/graphPreview.ts`); `src/graphModel.ts` turns the graph into boxes, stubs and lines (roles, Taps' colours, advice) and ELK's input, tested with Node in `src/graphModel.test.ts`; `src/webview/graph.ts` lays it out with elkjs and draws it. `npm run compile` bundles the page with esbuild (`build-webview.mjs`).

## Plugins, security and secrets

- **Plugins:** `src/Meep2.Plugins`. `PluginInstaller.cs` fetches and checks; `PluginCatalog.cs` finds installed ones; `PluginLoadContext.cs` isolates each; `NuGetResolver.cs` and `NuGetFeeds.cs` for NuGet; `PluginLock.cs` for the lock file; `Signatures/` for `meep-files.txt`. Guide: [writing-plugins.md](writing-plugins.md).
- **Credentials, certificates, permissions:** the types are in `src/Meep2.SDK/Security`; checking them is `src/Meep2.Runtime/Verifying`; keys and the trust store are `src/Meep2.Security`. Design: `docs/Design/Chat/permissions/`.
- **Secrets:** `src/Meep2.Secrets` (the vault; `PipelineSecretStore.cs` turns its exceptions into the SDK's). Modules read one through `ModuleContext.ReadSecretAsync`, which checks `meep.secrets.read` and calls the host's `src/Meep2.SDK/Secrets/ISecretStore.cs`; `SecretUnavailableException` is the SDK's error for a missing secret or a locked vault, which `InflectionNode` emits without restarting the module. The daemon opens one vault for all its pipelines (`MeepDaemon`'s `_secrets`). Who is asking is a `SecretAsker` (SDK), made by `NodeContext` with the plugin's signer from its load context (`IPluginOrigin`, implemented by `PluginLoadContext`); `SecretUse` and `AllowEntry` match it against a secret's allow-list. `SecretStoreProvider` asks the person in `meep run` (`SecretQuestion`, answered in `FileRun.cs`) and, in `meep run` and the daemon, opens the vault before a pipeline whose verbs declare `meep.secrets.read` starts, failing the pipeline if it can't, or have `[UsesOwnKey]`, which carry on without it (`VaultBeforeStart` in Daemon, given to `Host` as `starting`; `BuiltPipeline.ModulesDeclaring`). `VaultPassphrase` is where a passphrase comes from without a terminal; `SystemdCredentials` (Daemon) seals it for `meep daemon install`. `meep secrets` resolves key names in `SignerNames.cs`.

## Tests

Run with `dotnet test` from the root (the SDK is in `~/.dotnet`; see [global.json](../global.json) for the version). Unset `MEEP_DAEMON`, `MEEP_CREDENTIAL` and `MEEP_IDENTITY` first, or tests that start their own daemon talk to yours.

- `tests/Meep2.Tests/Support/MeeplangSupport.cs`: `TestRun.Start` (run Meeplang to completion and look at what reached each `Sink`), `TestRun.Begin` (one that keeps running), `TestRun.BeginLive` (live edits). Most verb tests use these. To wait until every source has started and all that has come is dealt with, use `Quiet()` on what `Begin` and `BeginLive` return, not a sleep or `FakeTime.TimerCount`. A test that needs longer than `Wait.Limit` passes `Start` its `limit`.
- Other helpers in `Support/`: `TemporaryFolder`, `FakeTime`, `Wait`, `GitRepo`, `HeldSigning` (holds up the signing of a repository's next commit), `GateLab` (permissions), `ClientSupport` (a daemon and a client), `PluginSupport`, `FakeMcpServer`, `HttpGateway` (`meep-mcp pipelines --http`, in the tests' process), `RecordingServer` (an HTTP server that keeps what it's asked for) and `ProxyForEverything` (one standing in for the process's proxy, so the tests that use it, `ProxyTests.cs`, are `[NotInParallel]`), `Stopping` (stops a test's pipeline, and fails the test afterwards if it didn't stop, so a test's own error isn't hidden).
- Ports: a test that listens takes its port from `TestServer.FreePort()`, which hands out each once (`Support/TestPorts.cs`). Each run of the tests claims blocks of ports below the range the system takes its own from, so nothing else gets one between a test asking for it and listening on it, or while the test has its server stopped. Don't bind a port to find a free one: a process another test is starting holds a copy of the socket for a moment after it's closed, and the port can't be bound again until it lets go. A server can also listen on port 0 itself and say which it got.
- Test certificates: `TestPki` (in `TrustStoreTests.cs`) and `TestCa` (in `Support/VerifySupport.cs`) sign with keys kept in memory (`Support/SignedInMemory.cs`), and `TestPki.IssueToFile` writes a server's certificate and key straight to PEM. On macOS, a key joined to a certificate goes through a temporary keychain, one at a time for the whole machine, which timed tests out in full runs; see [tls-certificates.md](Design/Chat/tls-certificates.md). So make self-signed ones with `SelfSignedWith`, not `CreateSelfSigned`, and mark a test that can't avoid the keychain, such as one with a TLS server, `[NotInParallel(MacKeychain.InUse)]`.
- About 32 tests run at once, in one process, so anything `static` in the product is shared by dozens of daemons and pipelines. The project uses the server garbage collector, since the usual one kept pausing them all.
- Where a test for a given area lives: language in `Meeplang/`, scripts in `Scripting/`, machines in `Machines/`, Raft, standby and merging in `Raft/` (with a simulator in `RaftSimulation.cs`; `RaftHost.Saving` lets a test hold up a daemon's save); everything else is a file named for the area at the top (`VerbTests.cs`, `VerifyTests.cs`, `SubscriptionTests.cs`, `StateStoreTests.cs`, …). Sensitivity's are `SensitivityTests.cs`, `LoweringTests.cs`, `ClearanceTests.cs`, `ClientExitTests.cs` (where a request's reply goes), `MarksTests.cs`, `RevealingTests.cs` (taps and clients), `MeepMcpGatewayClientTests.cs` (clients of the MCP gateway), `CopiedStateTests.cs` (standby and merging), `FollowsInstructionsTests.cs` (the warning about agents) and `Meeplang/HashedTreeTests.cs` (trees without their words).

## Where to look when…

| You're working on… | Look at |
|---|---|
| A pipeline won't load, or a confusing load error | The message's text in `src/Meep2.Meeplang/Loading` (usually `TypeFlow.cs`, `VerbResolver.cs`, `ParameterBinder.cs` or `Wiring.cs`); known ones are in [troubleshooting.md](troubleshooting.md). |
| A syntax error, or new syntax | `Parsing/Lexer.cs`, `Parsing/MeeplangParser.cs`, `Syntax/`; then teach `editors/vscode/syntaxes/meeplang.tmLanguage.json` and `Editing/Highlighter.cs`. |
| A new expression operator or function | `Parsing/ExpressionParser.cs`, `Syntax/ExpressionSyntax.cs`, `Compilation/ExpressionCompiler.cs`, and [expressions.md](expressions.md). |
| `Where msg is T` not narrowing | `Compilation/MessageCondition.cs`, `Loading/TypeFlow.cs`; design in `docs/Design/Chat/where-narrowing.md`. |
| A new verb or inflection | [writing-verbs.md](writing-verbs.md) and its checklist; put it in `src/Meep2.Modules`, add it to [verbs.md](verbs.md). |
| The wrong inflection is chosen | `src/Meep2.Runtime/InflectionOrder.cs`, the inflections' `WhyNot`, `Loading/VerbResolver.cs`. |
| Messages lost, dropped or piling up | `Runtime/Internal/InflectionNode.cs` (buffers), `Internal/Fanout.cs`, `Loading/Wiring.cs` (the "can emit more than it can hold" warning), counts in `ModuleStats.cs`. |
| Errors and `@errors` policies | `Runtime/ErrorPolicy.cs`, `ErrorDelivery.cs`, `Loading/ErrorPolicyParser.cs`. |
| A declaration at the left margin, as `const` and `choices` are | `Parsing/LineParser.cs` (`ParseConstant`, `ParseChoices`), a record in `Syntax/` and a list on `PipelineSyntax`; worked out in `Loading/OptionsBuilder.cs` and handed to expressions in `CompileScope`; also `LivePipeline.Fingerprints`, `SourceEditor`, `Highlighter`, `Cli/Lsp/LspCompletion.cs` and the VS Code grammar's `header`. |
| A keyword argument (`by`, `into`, `from`, `where`) | `Parsing/LineParser.cs` (`s_keywordArguments`, `IsKeywordArgument`), `ArgumentSyntax.IsKeyword`, `Editing/SourceEditor.cs` and `Highlighter.cs`; the VS Code grammar's `keyword-arguments`. |
| A parameter of text with holes, or `name=value`s a verb takes as its own | `TextWithValues` and `NamedValues` in `src/Meep2.SDK/Modules/`, bound in `Loading/ParameterBinder.cs` (`TextWithValuesOf`, `AddNamedValue`). |
| State lost after editing a running pipeline | `Meeplang/Editing/ModuleMatcher.cs`, `Runtime/PipelineChange.cs`, `IReconfigurable` in the SDK. |
| A file `Save` or Meep itself left cut short, or whose permissions or link changed | `src/Meep2.Shared/WholeFile.cs`; design in `docs/Design/Chat/whole-files.md`, tests in `WholeFileTests.cs`, and in `WholeFileWritersTests.cs` for the files Meep writes itself. |
| Saved state, recordings, file formats | `src/Meep2.Codec` (`State/`, `Recording*.cs`), `src/Meep2.SDK/State`. |
| A refused message or permission error | `Runtime/Verifying/Gates.cs`, `PipelineCredentials.cs`; `SDK/Security/MeepPermissions.cs` for Meep's own permission names. |
| A connection that went somewhere it shouldn't, or a redirect | `Shared/Reaching.cs` (the handler that Fetch, Send, scripts and WebSockets share, which follows no redirects) and `Shared/WebSocketHandshake.cs` (a WebSocket's, which fails); `Modules/Fetch.cs` (`SendAsync`) and `Modules/Addresses.cs` (`CheckedAddress.Redirected`), where Fetch and Send.HTTP check one and follow it. |
| A daemon API route, or a `meep` command talking to it | `Daemon/DaemonApi.cs`, `Client/DaemonClient.cs`, `Client/Contracts/`, the matching `Cli/*Commands.cs`. |
| What Synesthesia or another client sees | `Daemon/Subscriptions/`, `Daemon/Graphs.cs`; `docs/Design/synesthesia-handover.md`; how drawings of a pipeline agree, `docs/drawing-pipelines.md`. |
| Raft, standby or merging between daemons | `src/Meep2.Raft`, `Daemon/Raft/`, `Daemon/Standby/`, `Daemon/Merge/`; design in `docs/Design/Chat/state-management/`. |
| A plugin won't install or load | `src/Meep2.Plugins`; [writing-plugins.md](writing-plugins.md#when-it-wont-load). |
| Lua or templates | `src/Meep2.Scripting` (`Lua/Sandbox.lua` for what scripts may call). |
| Editor features (completion, hover, graph) | `src/Meep2.Cli/Lsp/`, `src/Meep2.Meeplang/Editing/`. |
| The editor shows no graph and no problems | `LanguageServer.AnalyseAsync` in `src/Meep2.Cli`: an exception while loading becomes a problem on line 1 that says so (Q711); find what threw and make it a diagnostic where it arose. |
| The MCP server or gateway | `src/Meep2.Mcp`; [meep-mcp.md](meep-mcp.md). |
| A new book for the library | A `.tsv` in `src/Meep2.Modules/Library/` (its `#` lines are documented on `BookSource`), an item record in `Books/Items.cs`, a `[LibraryBook]` property in `Library.cs`, its source and licence in `Library/NOTICE.md`; a book worked out rather than stored derives from `Book<T>` (see `Books/Sequences.cs`). |
| Memory or speed on small machines | `Daemon/SmallMachine.cs`, `benchmarks/Meep2.Benchmarks`; `docs/Design/Chat/state-management/memory.md`. |

## Environment variables

`MEEP_HOME` (Meep's folder, default `~/.meep`), `MEEP_DAEMON` (which daemon the CLI talks to), `MEEP_CREDENTIAL` and `MEEP_IDENTITY` (who the CLI is), `MEEP_CLIENT_CERTIFICATE`, `MEEP_CLIENT_KEY` and `MEEP_DAEMON_CA` (TLS to a remote daemon), `MEEP_VAULT_PASSPHRASE` (the secret store), `MEEP_NUGET_FEEDS` (plugin feeds), `MEEP_MCP_SERVERS` (the gateway), `MEEP_RAFT_TRACE` (Raft debugging). Search for the name to find where each is read.

## Design history

Decisions are recorded as numbered questions (Q1, Q2, … now past Q600) in `docs/Design/Chat/`. Code comments cite them, as in `(Q105)`; search the folder for the number to find why something is the way it is.

- `initial-design/`: the goals and the first three rounds of questions. `initial-implementation/step-*.md`: how the first version was built.
- One file per feature since: `expect.md`, `render.md`, `watch.md`, `changed.md` (`Changed`, `Watch existing=changed` and taking messages), `acknowledgements.md`, `where-narrowing.md`, `scripts.md`, `subscriptions.md`, `lineage-holds.md` (`@trust`), `enums.md` (choices in expressions), `sensitivity.md` (how bad a leak would be), `trust-folder-guard.md` (Q753, Q757–Q759, Q783), `whole-files.md` (files replaced whole), `nuget-feeds.md`, `mcp-discovery.md`, …
- `permissions/` and `state-management/`: the two larger pieces of work, in phases.
- `ideas.md`: ideas for verbs not built yet. `docs/Design/ToDo.md`: things left for later, with where they came from.
