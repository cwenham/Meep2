# Embedded scripts

Written 30 November 2026, on the branch `scripts-design` from `main` at 4ea988d. A design for scripts written inside Meeplang: inline under a verb, named at the top or bottom of a `.meep` file, or named in an included file's library, run sandboxed and gated by the permissions built in `permissions.md`. Nothing is built yet. It gathers what was settled in chat on 23 and 29 November (Q333–Q336, answered below) and asks new questions from Q337; please answer inline.

## The idea, as I understand it

- Some new verbs (yours to choose; see Q340) take a script instead of, or beside, a Meeplang expression.
- A script can be written in three places:
  - **inline**, under the verb that uses it, and usable only there;
  - **named**, at the left margin, before or after the pipeline's modules;
  - **named in a library**, a named container in another Meeplang file brought in with `#include`.
- Named scripts can be passed anywhere a script is taken.
- Scripts are compiled once and run as fast as the engine allows, and are sandboxed so they can't reach the rest of the system except through Meep, under Meep's permissions.

## What's already there to build on

- **The parser** ([LineParser.cs](../../../src/Meep2.Meeplang/Parsing/LineParser.cs)) splits a file into lines and lexes each one on its own. Nothing spans lines except by indentation. Script text must never reach the `Lexer`: `//` is a Meeplang comment but Lua's floor division, and quotes and braces mean things in Meeplang.
- **Templates** are named, declared at the left margin, and usable after an `#include`, which is the shape named scripts want.
- **`defaults`**, a block before the modules, holds settings for the whole pipeline (`on-error` today).
- **Permissions** (`permissions.md`, phases 1–7):
  - `meep.scripts.run` is defined but nothing uses it yet.
  - [writing-verbs.md](../../writing-verbs.md) sets the contract for a verb that runs scripts: the script's messages descend from the message it ran for; it may read the security types but never construct a `VerifiedMessage` or a `ConnectionProof`, or mark a certificate as proven by TLS; and a language that can reach .NET's reflection runs as trusted code.
  - `ModuleContext.Demand`, `DemandFile` and `DemandEndpoint` check a message's permissions against a target. Scopes after a colon (Q260), `#holds`, `@permission`, `@proof`, `[ChecksPermission]` for tools, and re-checking running modules when the store changes (Q319).
- **Signing and pinning:** a pipeline's signature or `#sha256=` pin covers its whole text, so it covers its scripts. Files a pipeline includes from this machine are checked for ownership (Q320).

## Syntax

A script's body is the lines indented deeper than its header, blank lines included, with their common indent taken off. This is the rule Meeplang already uses for what belongs to a module. A line at the header's indent or less ends the script. Settings go on the header line, since the lines under it are the body.

**Named, at the left margin, before or after the modules:**

```
script Fahrenheit lua
    return msg.celsius * 9 / 5 + 32
```

**In a library, in another file:**

```
// conversions.meep
library Conversions
    script Fahrenheit lua
        return msg.celsius * 9 / 5 + 32
```

used as `Conversions.Fahrenheit` once the file is `#include`d.

**Inline, confined to the verb it's under**, with a language-tagged raw string for one line:

```
Run                                      // the first scripted verb (Q340)
    value = lua:
        local f = msg.celsius * 9 / 5 + 32
        return f
    where = lua'msg.size > 1024'
```

The one-line form works because the lexer can see an identifier followed at once by a raw string.

**With permissions**, as worked out below:

```
#holds meep.files.read "meep.scripts.run:lua"

defaults
    script-timeout = 2s

script NoteTitle lua holds="meep.files.read:~/notes/**" @permission=ReadNotes
    local text = meep.read("~/notes/" .. msg.name)
    return text:match("^# (.-)\n")

Listen "http://0.0.0.0:8080/notes" signature=required
    Verify from=msg.Headers["Meep-Credential"]
        Run @proof=signed
            title = NoteTitle          // ReadNotes travels with the script
            kb = lua:                  // inline: holds nothing, only computes
                return msg.size / 1024
```

### What the parser needs

- In `LineParser.Parse`'s loop, when a line opens a script (a `script` header, or a parameter whose value is `lang:`), take the raw lines that follow until the indent falls back, record the line each starts on, and skip them. About 100 lines. The recorded lines let an engine's error at the script's line 3 be reported at the right line of the `.meep` file.
- `script` and `library` become reserved at the left margin, as `template` is (Q339).
- `meep lsp`'s colouring ([LspTokens.cs](../../../src/Meep2.Cli/Lsp/LspTokens.cs)) lexes each line alone, so it needs a pass over the whole file to know which lines are script, and colours them as plain text or hands them to the editor.
- The VS Code grammar (`editors/vscode`) can embed `source.lua` for highlighting. TextMate grammars end an indented block with a `begin`/`while` rule, as YAML's block strings do.
- The risk with indentation: a multi-line string inside a script with text at the left margin would end the script early. Fences are the alternative (Q338).

## Languages

### Lua, first

- Lua's sandbox is the best understood of any embeddable language: a chunk runs with an environment table holding only what it's given, and an instruction-count hook and a custom allocator limit time and memory.
- **Through KeraLua, not NLua.** KeraLua is a thin binding of Lua 5.4's C API. NLua is built on it and adds a bridge to .NET objects (`luanet`, `import`) that reaches .NET's reflection, which the scripts contract forbids. Meep would write its own small bridge on KeraLua: a read-only view of the message, the `meep` functions below, and nothing else.
- Speed: Lua 5.4 is an interpreter, not a compiler. Compiling once means loading each script's chunk once and calling it for each message. For most scripts, passing the message's fields across will cost more than running the script, so fields are handed over lazily, when the script reads them, not copied whole.
- LuaJIT would compile to machine code, but it's Lua 5.1 and needs its own builds. Something to measure later, not to start with.

### Packaging Lua's native library

Checked 30 November against NuGet and the KeraLua repository. KeraLua 1.4.11 was published 19 October 2026, has no dependencies, and is MIT licensed, as Lua is. Its `.nuspec` puts Lua's library in `runtimes/<rid>/native/`:

| Platform | Covered |
|---|---|
| Windows x64, x86, arm64 (and arm) | yes, `lua54.dll` |
| Linux x64 | yes, `liblua54.so` |
| Linux arm64, which covers 64-bit Raspberry Pi OS (strawberry.local) | yes, `liblua54.so` |
| Linux arm, 32-bit Raspberry Pi OS | **no** |
| macOS | one `runtimes/osx/` build, used for both `osx-x64` and `osx-arm64`. Whether it's universal (both architectures) isn't stated; check with `lipo -info` before relying on it on Apple silicon. |

Its Linux builds are made in Docker on Ubuntu 18, so they need only an old glibc and should load on any current Debian.

Meep can package them. `dotnet publish` for a runtime identifier copies that platform's `runtimes/<rid>/native` files beside the app, and a publish for no particular platform keeps the whole `runtimes` folder and picks the right one when it starts. A release built per platform carries one small library (a few hundred KB). Two gaps, each simple to fill by building Lua ourselves (about 30 C files, no dependencies) and shipping the result under the same folder name:

- 32-bit Raspberry Pi OS, if Meep is to run there (Q337);
- the Mac, if KeraLua's build turns out not to be universal.

The alternative is a Lua written in C#, such as Lua-CSharp, which needs no native library at all and runs wherever .NET does, at some cost in speed and maturity (Q337).

### Other languages, later

- **C# is dropped (Q334).** Roslyn would be the fastest, but C# can reach reflection, get round `Demand`, forge a `VerifiedMessage`, and ignore `#holds`, so none of the gates below would hold it. It can come back later, most likely in a worker process with the operating system's sandbox.
- **JavaScript through Jint** (C#, with limits on memory, time, recursion and statements built in) and **WebAssembly through Wasmtime** (compiled close to native speed, metered by "fuel") would fit the same gates (Q343).

## Permissions

Three gates. The answers to Q333–Q336 are built into what follows.

### 1. May this pipeline run scripts in this language?

- `meep.scripts.run` is scoped by language (Q333): `meep.scripts.run:lua`, and later `:js` or `:wasm`. A pipeline's own credential holds the unscoped name, which covers every language. `#holds "meep.scripts.run:lua"` narrows it, and `#holds` without it gives it up.
- Checked when the pipeline is built, for each language its scripts use, as a gated source is. Following Q319, a running script verb is checked again when the trust store or `#holds` changes, and one that no longer passes stops.
- A fixed `[RequiresPermission(MeepPermissions.ScriptsRun)]`, as the contract in `writing-verbs.md` has it today, would refuse a pipeline that holds only `meep.scripts.run:lua`: phase 6 found a scoped holding doesn't cover the plain name. So the scripted verbs check in code, with `Demand(MeepPermissions.ScriptsRun, message, language)`, and carry `[ChecksPermission]` so `meep lsp` shows it. The contract changes to say so.

### 2. May this message run this script?

- **By default**, each scripted verb demands `meep.scripts.run:<language>` against each message. Every message from a source descends from the pipeline's verification, so this passes wherever gate 1 did. A message sent in with the daemon's inject holds nothing until its client presents a credential, so it runs no scripts.
- **The pipeline's author** adds `@permission=Name` and `@proof=…`, on the verb's line or on a named script's header. As Q263 settled, a pipeline can add gates but never remove one.
- **A named script carries its gate.** `@permission` on a `script` header applies wherever the script is used, as if written on the line of every verb that uses it. A verb's own `@permission` adds to it. So a library can say "only for ReadNotes", and a pipeline using it can't drop that.

### 3. What may the script do?

- A script has no `io`, `os`, `require`, `load` of text or bytecode, `debug`, or `package`. What it can do on the machine goes through a small `meep` table, whose functions check, as Meep's own verbs do, against **the message the script is running for**:
  - `meep.read(path)` calls `DemandFile(meep.files.read, message, path)`;
  - later, `meep.fetch(address)` would call `DemandEndpoint(meep.network.send, …)`, and so on.
- So a script never does more than its message holds, and Meep's folder (Q321) and the `public`/`private` network scopes (Q313) apply to it unchanged.
- **A script holds nothing unless `holds=` says otherwise (Q335).** What a script may use is what its message holds narrowed by its `holds=`. Without that narrowing, a script under a Listen would hold all of `meep.files.*`, since anonymous requests descend from the pipeline's verification. With it, an inline script, which has no `holds=`, only computes, and a library script's header lists what it needs, as a manifest, which `meep lsp` can show. This is the plan's attenuation idea, done in the host, with no signed caveats needed.
- `holds=` lists Meep's own permissions, with scopes, as `#holds` does. Anything else is a load error.
- A refusal is a `PermissionDenied`, made by the runtime, following the verb's error policy and counted as denied, as everywhere else.
- `msg.holds("ReadNotes")` asks and `meep.demand("ReadNotes")` refuses, for checks a script wants to make itself, as `context.Demand` does in code.

### What scripts can make

- A script returns data (numbers, text, tables), and the verb's host builds the message from it. A script can't name a message type to construct, so the security types, which only verbs make, are out of reach by construction. A script that has a credential's text emits it as text for `Parse`.
- It can read `Credential`, `Certificate`, `Permission`, `Grant`, `AuthorityKey`, `PipelineCredential` and `VerifiedMessage` among a message's family, through the same read-only view as the message.
- Its messages descend from the message it ran for, as the contract says.

### Signing, pinning and the cache

- Nothing new is needed. A script is part of the `.meep` text, so the pipeline's signature or pin covers it, and a library's file gets Q320's ownership check, or its own pin.
- Compiled chunks are cached by a hash of the script's text and language, so the same script in two modules compiles once.

## Limits

- **Time (Q336):** a parameter on each scripted verb, `timeout`, defaulting to 1,000 ms for each run, which a pipeline can set for all its scripts in `defaults`:

  ```
  defaults
      script-timeout = 250ms
  ```

  The verb's own `timeout=` wins over the pipeline's default. Lua's instruction-count hook looks at the clock every few thousand instructions and stops the script when it's over.
- **Memory:** a custom allocator for each Lua state refuses to grow past a limit, which also stops a single call such as `string.rep("x", 1e10)` that the instruction hook can't interrupt. The default is Q341.
- Going over a limit is an error that follows the error policy, saying which limit and the script's name and line, not a `PermissionDenied`.

## Order of work

1. The parser: script blocks, indented and fenced, `script` and `library`, the one-line form, `.lua` includes, line mapping, and `meep lsp`'s colouring. Tests that a script's text never reaches the lexer.
2. The Lua host on KeraLua: the sandboxed environment, loading `.lua` modules, the read-only message view, the chunk cache, limits, and errors mapped to `.meep` lines. Measured on this Mac and strawberry.local.
3. Gates 1 and 2: `meep.scripts.run:<language>` checked in code, `@permission` on named scripts, `[ChecksPermission]`, and the change to `writing-verbs.md`'s contract.
4. Gate 3: `holds=` and the `meep` table, starting with `meep.read`.
5. `Run`, the first scripted verb, then the others you have in mind (Q340).
6. Packaging: a release per platform with Lua's library, and the gaps from Q337.

## Answered in chat

**Q333.** Scope `meep.scripts.run` by language, or keep it a plain name and add a permission for trusted languages?

**Answer:** Scope by language.

**Q334.** C# can't be held to `#holds`. A separate `meep.scripts.trusted`, only with `--dev` or a plugin signer, or a sandboxed worker process?

**Answer:** Drop C# for now. It can come back if it's needed.

**Q335.** Should a script hold nothing unless `holds=` says otherwise, or whatever its message holds?

**Answer:** Nothing unless `holds=` says otherwise.

**Q336.** Limits as parameters, or as scopes on the permission?

**Answer:** Parameters with defaults, starting at 1,000 ms, which a pipeline can override at the top of its file as it does other defaults.

## Questions

**Q337.** KeraLua has no build for 32-bit Raspberry Pi OS (`linux-arm`). Which?
- A: Meep doesn't support 32-bit Linux; strawberry.local and current Raspberry Pi OS are 64-bit.
- B: Build Lua ourselves for `linux-arm` and ship it in the same layout.
- C: Use a Lua written in C# (such as Lua-CSharp) everywhere, with no native library, at some cost in speed.

I'd do A, and B only if someone needs it.

**Answer:** A.

**Q338.** Script bodies end where the indent falls back. Should Meeplang also take fenced bodies (```` ```lua ```` … ```` ``` ````) for scripts whose strings need text at the left margin? I'd start with indentation only and add fences if one is missed.

**Answer:** Take fenced bodies as well.

**Q339.** `script` and `library` become reserved words at the left margin, as `template` is. Are those the names you want, and is a library a block in a file (`library Conversions`, as above), or the file itself, named by its `#include` (`#include "conversions.meep" as Conversions`)?

**Answer:** Those names are fine. Can the type of file be determined by its extension (`.meep`, `.lua`, etc.)?

**Q340.** Which verbs take scripts? You mentioned planning new ones. The choices I see:
- A: one verb, such as `Script`, which runs a script for each message and emits what it returns;
- B: a script anywhere a parameter takes a computed value, as `where = lua'…'` on `Where`, so every verb gains them;
- C: the new verbs you have in mind, each saying which of its parameters take a script.

B touches every verb and makes the per-message gate apply to modules that aren't otherwise gated, so I'd do C, with A as the first.

**Answer:** C, beginning with `Run` which is the same as your `Script`.

**Q341.** What memory limit should a script have by default? I'd say 16 MB for each Lua state, set the same way as `script-timeout` (`script-memory` in `defaults`, `memory=` on the verb).

**Answer:** Okay, 16 MB.

**Q342.** Should the daemon's settings set a ceiling on `script-timeout` and `script-memory`, so a pipeline from a URL can't ask for an hour and a gigabyte? I'd add one, at 10 s and 256 MB, checked when the pipeline is built.

**Answer:** Yes, with your suggested defaults.

**Q343.** Is a second sandboxed language wanted soon (JavaScript through Jint, or WebAssembly through Wasmtime), or Lua alone until it's been used?

**Answer:** JavaScript and WebAssembly would be the next.

**Q344.** Should a script keep anything between messages? Options:
- A: nothing: a fresh environment for each run, so each message is handled alone, as Meep's verbs mostly are;
- B: a `state` table kept for each module, for counters and caches, cleared when the pipeline changes.

A keeps scripts easy to reason about and to run on several threads; B makes some scripts much simpler. I'd start with A.

**Answer:** A.

**Q345.** May a script call a named script? I'd let a named script be called from another as a function in its environment, if both are in the same pipeline or library, with the caller's `holds=` applying to both, so calling a library script never adds to what a script may do.

**Answer:** Yes, with your suggested restrictions.

## After your answers

Added 30 November 2026. How each answer changes the design above. Where the two differ, this section wins.

- **Q337 (A).** Meep supports 64-bit platforms only. Releases carry KeraLua's libraries for Windows x64, x86 and arm64, Linux x64 and arm64, and the Mac. The Mac's library is checked with `lipo -info` when packaging starts; if it isn't universal, we build Lua for the missing architecture.
- **Q338 (fences too).** A script's body is either indented, as above, or fenced. A fence opens on the line after the header (or after `name = lua:`) with ```` ``` ````, and ends at the next line that is only ```` ``` ```` at the same indent. Inside a fence, indentation means nothing to Meeplang: the closing fence's indent is taken off every line, as C#'s raw strings do, and a line further left keeps what it has. A fence may name its language (```` ```lua ````), which must match the header's if both do, and lets editors highlight it.

  ```
  script Banner lua
      ```
      return [[
  Meep
  ]] .. msg.name
      ```
  ```
- **Q339 (`script` and `library`; and by extension).** Yes: an included file can be told apart by its extension. See Q346 for how a `.lua` file becomes a library.
- **Q340 (C, starting with `Run`).** `Run` runs a script for each message and emits what it returns. Other verbs come later, each saying which of its parameters take a script. Examples above now use `Run`.
- **Q341 (16 MB).** `memory=` on a scripted verb, `script-memory` in `defaults`, 16 MB unless set.
- **Q342 (a ceiling, 10 s and 256 MB).** The daemon's settings (`~/.meep/daemon/daemon.meep`, under `defaults`) take `script-timeout-limit` and `script-memory-limit`, which default to 10 s and 256 MB, and `meep run` uses the same defaults. A pipeline asking for more is refused when it's built, saying which limit and where it's set.
- **Q343.** JavaScript (Jint) and WebAssembly (Wasmtime) are next after Lua, each as a scope of `meep.scripts.run` (`:js`, `:wasm`) behind the same three gates.
- **Q344 (A).** Each run gets a fresh environment. The compiled chunk is kept, but nothing a script sets survives to the next message, so runs can go on several threads at once, one Lua state each, from a small pool.
- **Q345 (yes).** A named script can call another named script from the same pipeline or library as a function in its environment. The caller's `holds=` applies to the whole call, so calling a library script never adds to what a script may do; the called script's own `@permission` must also pass, against the same message.

## New questions

**Q346.** How should an included `.lua` file be read? Writing scripts in their own files gets editors' full support for Lua (highlighting, completion, linters), which an embedded script only partly has.
- A: The file is one named script, named after the file (`fahrenheit.lua` → `Fahrenheit`), its whole text the body.
- B: The file is a Lua module, as Lua writes them: it returns a table of functions, and each becomes a named script in a library named after the file, or by `as`:

  ```lua
  -- conversions.lua
  local M = {}
  function M.Fahrenheit(msg) return msg.celsius * 9 / 5 + 32 end
  function M.Kelvin(msg) return msg.celsius + 273.15 end
  return M
  ```

  ```
  #include "conversions.lua" as Conversions holds="meep.files.read:~/data/**" @permission=ReadData
  ```

  A `.lua` file can't write `holds=` or `@permission` in Meeplang, so they go on the `#include` line and apply to every script in it. Because of Q344, the module's chunk runs afresh for each run, so a value kept at the module's top level doesn't last between messages either.
- C: Both: a file that returns a table is B, one that returns anything else is A.

I'd do B: it's how Lua people write shared code, and it gives a library several scripts from one file. The same rule would carry to `.js` (a module's exports) and `.wasm` (its exported functions).

**Answer:** B.

**Q347.** Should `#include` of a `.lua` file be pinnable and checked as a `.meep` include is: Q320's ownership check for a file on this machine, and `#sha256=` for one from a URL or Git? I'd say yes, the same in every way, since a script library is as much the pipeline's code as an included `.meep` file.

**Answer:** Yes.

### After these answers

- **Q346 (B).** An included `.lua` file is a Lua module: it returns a table of functions, each a named script in a library named after the file (`conversions.lua` → `Conversions`) or by `as`. `holds=` and `@permission` on the `#include` line apply to every script in it. A file that doesn't return a table of functions is a load error saying so. `.js` and `.wasm` will follow the same rule with their exports.
- **Q347 (yes).** A `.lua` include is checked exactly as a `.meep` one: Q320's ownership check for a file on this machine, withdrawing the pipeline's credential if it fails, and `#sha256=` for one from a URL or Git. The parser's step in "Order of work" includes reading `.lua` includes, and the Lua host's step loading them.

## Step 1: the parser

Built 30 November 2026 on `scripts-parser`, from `scripts-design`. The whole suite passes, 993 of 993, 16 of them new (`ScriptParsingTests`), and the build has no warnings.

### What was built

- **Syntax** (`Syntax/ScriptSyntax.cs`): `ScriptLanguages` (only `lua` for now, and `.lua` for files), `ScriptBody` (the text, and `At(line, column)` to turn a place in the script into a place in the file), `ScriptSyntax` for a parameter's own script, `ScriptBlock` for a named script or a script file, and `LibraryBlock`. `PipelineSyntax` has `Scripts` and `Libraries`. `IncludeDirective` has `Alias`, `Settings` and `Modifiers`.
- **Named scripts:** `script Name lua` at the left margin or in a `library`, before or after the modules, in the pipeline's own file or an included `.meep` file. The header takes `holds=` and `@permission` and `@proof`, and nothing else.
- **Libraries:** `library Name`, holding only scripts, each name once.
- **A parameter's own script:** `name = lua:` under a module, with its lines under it, which the module's extent then covers. Not under `defaults`.
- **One line:** `lua'…'`, the language's name right against the quote, wherever an expression goes.
- **Bodies:** every line indented deeper than the header, blank lines among them, with their common indent taken off; or fenced, opening with ```` ``` ```` (and perhaps the language) on the line after the header, closing with ```` ``` ```` alone at the same indent. Script lines never reach the lexer.
- **Script files:** `#include "conversions.lua"`, with `sha256:…`, `as Name`, `holds="…"`, `@permission=…` and `@proof=…` in any order after the file. The file becomes a library named after it (`Conversions`), holding one `ScriptBlock` whose `IsModule` is true; which functions it has is for the Lua host to find out. `meep pin` pins a script file by its SHA without reading it as Meeplang.
- **Mistakes:** a script header with a mistake in it still owns the lines under it, which are passed over, so one mistake gives one error, not one for every line of Lua.
- **Elsewhere:** the expression binder refuses a script in a parameter, saying only a verb that runs scripts takes one (none does yet); `ExpressionText` writes a script as `lua'…'`, for matching modules on live edits; `meep lsp`'s colouring leaves script lines for the editor, and colours `script`, `library`, a script's name and language, and a library's name.

### Decisions I made while building

- **A fenced line further left than the fence keeps its indentation.** The fence's indent is taken off the lines that have at least that much; a line with less keeps what it has, so text in a long string comes out as written. Q338's words ("a line further left keeps what it has") read both ways; this is the reading that never changes a line that couldn't have been indented for Meeplang's sake.
- **Named scripts don't count as modules** for "goes before the modules", so `defaults`, `const` and the directives may come after a script at the top.
- **A `.meep` include refuses `as`, `holds=` and `@`**, rather than ignoring them.
- **A script file's library name** is the file's name with its first letter in capitals, and must be a word Meeplang can use; `unit-tools.lua` needs `as`.

### Not done in this step

- **The VS Code grammar** (`editors/vscode`) doesn't yet embed `source.lua`, so script lines have no colour there. `meep lsp` leaves them uncoloured on purpose, for that.
- **Completion and hover** in `meep lsp` still offer Meeplang's words inside a script's lines.
- **Using a named script** (`title = NoteTitle`) parses as a name, as any other does; resolving it is for the loader, with the Lua host in step 2.

## Step 2: the Lua host

Built 30 November 2026 on `scripts-host`, from `scripts-parser`. The whole suite passes, 1016 of 1016, 23 of them new (`LuaScriptTests`), and the build has no warnings. In one full run `Meep_run_sends_spans_and_metrics_to_a_collector` failed with "Address already in use", a port clash in its test server; it passed in three runs on its own and in the next full run.

### What was built

- **`Meep2.Scripting`**, a new project, so nothing else in Meep depends on a native library. It references only the SDK.
- **KeraLua 1.4.11 for Lua's native library only** (Lua 5.4.9). Meep calls Lua's C API itself (`LuaNative`), with unmanaged function pointers for callbacks, rather than through KeraLua's wrapper, which marshals delegates and makes an object for every coroutine.
- **`LuaScript`**: `Compile(source, limits, function?)`, `Run(message)` and `FunctionsOf(source, limits)` for a module's file (Q346). It keeps a pool of Lua states, one for each message it's running for at once, each with the script compiled in it once.
- **`ScriptSource`** (the text, its name, its file and first line), **`ScriptLimits`** (time and memory, with `Default` at 1 s and 16 MB, `Ceiling` at 10 s and 256 MB, and `WhyNot(ceiling)`), and **`ScriptException`** with a `ScriptFailure`: `Syntax`, `Runtime`, `Timeout`, `Memory` or `Result`. Errors name the line of the file: "NoteTitle, at notes.meep line 13: attempt to perform arithmetic on a nil value".
- **The sandbox** (`Sandbox.lua`, run once in each state, in the host's own environment):
  - A script sees `assert`, `error`, `getmetatable`, `ipairs`, `next`, `pairs`, `pcall`, `rawequal`, `rawget`, `rawlen`, `rawset`, `select`, `setmetatable`, `tonumber`, `tostring`, `type`, `xpcall`, `_VERSION`, and `string`, `table`, `math`, `utf8` and `coroutine`. No `io`, `os`, `debug`, `package`, `require`, `load`, `loadfile`, `dofile`, `print` or `collectgarbage`, and no `string.dump`.
  - Text only, never bytecode.
  - Each run has its own globals, a table that reads through to a shared base, so nothing a run sets reaches the next (Q344).
  - The libraries are reached through userdata that read through to copies of them and refuse changes, `rawset` included. The metatable all strings share is hidden.
- **Messages are read through views**: userdata whose reading is done in .NET (`MemberReader`).
  - Public properties, then members of messages whose members are only known when they arrive (`IHasDynamicMembers`, as JSON messages are), then JSON, dictionaries, and lists counted from 1, as Lua counts. `pairs` and `#` work on them.
  - Only data: no method is called but a property's getter. Types, members, assemblies, delegates, streams, tasks, leases, and anything in `System.Reflection`, `System.IO`, `System.Threading`, `System.Runtime`, `System.Diagnostics`, `System.Security` and the like read as nothing.
  - A view can't be changed. Times are ISO 8601 text, durations seconds, IDs and enums text, bytes Lua strings.
  - `IHasDynamicMembers` has a new member with a default, `MemberNames`, for `pairs`; `JsonMessage` lists its object's names.
- **What a script returns** becomes .NET values: nothing, booleans, numbers as decimals, text, lists for sequences, dictionaries with text keys for other tables, and a view's own value for a view, so `return msg` passes the message on. A function, a coroutine, a table key that isn't text or a whole number, or tables nested more than 64 deep, is a `Result` failure.
- **The time limit**: the debug library's hook runs a Lua function every 10,000 instructions, which asks .NET whether time is up. When it is, it raises a timeout and sets the hook to raise again at every instruction, so a script that catches it with `pcall` can't carry on. Coroutines a script makes get the same hook. Tests stop a plain loop, a loop inside `pcall`, a loop in a `table.sort` comparison, and loops in coroutines.
- **The memory limit**: Lua's allocator is Meep's own, which refuses to grow a state past its limit while a script runs. Lua then collects garbage and tries again before raising a memory error. Tests stop a huge `string.rep`, a growing table and a doubling string, and the state works afterwards.

### Decisions I made while building

- **No Lua error is ever raised from .NET.** Lua raises errors with `longjmp`, which mustn't jump over .NET's frames. So callbacks return whether they worked and the Lua wrappers in `Sandbox.lua` raise the error, and the time limit is raised by a Lua function, not by a hook written in .NET. That also lets it stop code that can't yield, such as a `table.sort` comparison, which a hook that yields couldn't.
- **The allocator is lenient outside a script's run**, and inside callbacks, so .NET's own calls into Lua, which aren't protected, can't fail for want of memory. A callback can push more than the limit (a large member of a message), but only what the message already holds.
- **A missing member is `nil`**, as Lua has it, not an error as in Meeplang, so `if msg.x then` works. Members are found as Meeplang finds them, properties first.
- **Lua's floats become decimals by their shortest text**, so `21.5 * 9 / 5 + 32` is `70.7`, not `70.700000000000002842…`. Integers become decimals. A float too large for a decimal stays a double.
- **`type(string)` is `"userdata"`**, not `"table"`, since the libraries are userdata so `rawset` can't change them. Calling them is unchanged.
- **A pool for each script**, not a cache across scripts by hash, as the design said. Compiling takes microseconds, and a pool for each script keeps one script's states from ever holding another's.

### Performance

Measured with `dotnet run -c Release -- scripts`, one thread, best of five, per run:

| | this Mac (Xeon W-2140B, x64) | strawberry.local (Pi 4, arm64) |
|---|---|---|
| `return nil` | 1.6 µs | 3.6 µs |
| a property, arithmetic | 2.9 µs | 9.0 µs |
| JSON members, arithmetic | 3.1 µs | 10.6 µs |
| a table of three fields | 4.9 µs | 14.5 µs |
| a string built from parts | 4.4 µs | 13.7 µs |
| `pairs` over a JSON message | 14.2 µs | 51 µs |
| a loop of 1,000,000 steps | 25 ms | 33.5 ms (17.3 ms without the time limit's hook) |
| every processor at once | 2.7 million runs a second | 380,000 runs a second |

- **Making each run's globals** cost 11–16 µs when it copied the base and made five library tables; reading through to a shared base brought it to the figures above.
- **The time limit's hook** roughly halves Lua's speed in a tight loop, since in Lua 5.4 any count hook makes the VM check at every instruction, however rarely the hook runs. It adds about 0.9 µs to each run.
- **Reading a member** costs about 1.3 µs on the Mac and 5 µs on the Pi: a call from Lua into .NET and back. Keeping what a view has read in a Lua table, so a second read stays in Lua, would help scripts that read the same member often.
- **KeraLua's Mac library is built without optimisation** (`-O0`: every argument is written to the stack and read back). Its Linux builds, x64 and arm64, are optimised. So this Mac's figures for Lua's own work are slower than they should be; the Pi's aren't. See Q348.

### Found in passing

- **KeraLua's Mac library is universal** (x86_64 and arm64), checked with `lipo -info`, so it covers Apple silicon.
- **KeraLua's package carries Lua 5.4.9.**

### New questions

**Q348.** KeraLua's Mac library is built without optimisation, and Lua 5.4's count hook halves its speed in tight loops. Both would be fixed by building Lua ourselves: 33 C files, no dependencies, for each platform Meep supports, with a small change so the time limit is checked where loops jump back rather than by a count hook. That's a native build in Meep's release for six platforms (Windows x64, x86 and arm64; Linux x64 and arm64; the Mac, universal), in place of KeraLua's.
- A: Keep KeraLua's libraries as they are for now, and build our own when scripts' speed matters.
- B: Build Lua ourselves for the Mac only, optimised, for now.
- C: Build our own for every platform now, with the cheaper time check.

I'd do A: a script's cost is dominated by reading members and setting up each run, not Lua's own speed, and the Pi, where speed matters most, already has an optimised build.

**Answer:** A.

**Q349.** Should a view keep what it has read, in a Lua table, so a second read of the same member stays in Lua? It would make a script that reads `msg.x` in a loop much faster, at the cost of a table for each view a run reads more than once. I'd do it with the `Run` verb (step 5), where real scripts will show whether it's needed.

**Answer:** Leave for step 5.

## Step 3: gates

Built 30 November 2026 on `scripts-gates`, from `scripts-host`. The whole suite passes but for `Listen_takes_https_with_a_certificate`, which failed in two full runs and passed on its own; it failed in one of two full runs on step 2's commit too, and on `main` before the permissions work, so it's the known flaky test, not this step. 8 tests are new (`ScriptGateTests`, and one in `GateTests`), and the build has no warnings.

### What was built

- **`EmbeddedScript`** in the SDK: what a verb takes as a parameter to run a script, with `Name`, `Language` and `Run(message)`. `LuaScript` is one. (Named so, not `Script`, which clashed with the tests' own helper and would with plugins' names.)
- **Binding.** A parameter of type `EmbeddedScript` takes a script written under it (`script = lua:`), on one line (`lua'…'`), or named (`Triple`, `Maths.Square`, `Conversions.Double` for a script file's function). `ScriptCatalog` holds a pipeline's named scripts, from its own file and every file it includes, compiled when the pipeline loads, used or not, so their mistakes are reported then, at the line of the file they're on. A script file's functions are found by running it once, sandboxed (Q350). Errors: no such script, with a suggestion; a value that isn't a script; a script that doesn't compile.
- **Gate 2** is the module's own gate. A module that takes a script gets `meep.scripts.run:<language>` among its `@permission`s, and a named script's `@permission` and `@proof` too, as if written on its line. So the runtime's gate checks every message, refuses with a `PermissionDenied` that follows the error policy, counts and traces it, and `meep lsp` and the graph's lock show it, as for any gate. A pipeline's own credential holding `meep.scripts.run`, or `meep.scripts.run:lua`, covers it.
- **Gate 1**: a module whose gates include `meep.scripts.run` can't start unless the pipeline's own credential holds it for the language, so `#holds meep.files.read` stops a pipeline with a Lua script from starting: "Calc #2 can't start: it runs scripts, which needs meep.scripts.run:lua, and the pipeline doesn't hold it."
- **`writing-verbs.md`**'s contract for scripts is rewritten for `EmbeddedScript`: the verb checks nothing itself, calls `Run(message)` with the message it's handling, and lets a failure throw, which the runtime makes an error of.

### Decisions I made while building

- **Gate 2 is declared, not checked in each verb's code.** The design said scripted verbs would `Demand` `meep.scripts.run:<language>`, since phase 6 found a fixed `[RequiresPermission]` on a plain name refuses scoped holdings. But the gate needs the scoped name, `meep.scripts.run:lua`, which both `meep.scripts.run` and `meep.scripts.run:lua` cover, so a gate works. Declared, it applies to any verb that takes a script, a plugin's too, is counted and traced, and shows in tools, and no verb can forget it. `[ChecksPermission]` isn't needed for it.
- **Gate 1 isn't checked again when the store changes.** Every message descends from the pipeline's own verification, so when the pipeline stops holding `meep.scripts.run`, gate 2 refuses every message at once. Only the start needs a check of its own, so a pipeline that could never run its scripts doesn't start.
- **A script and a constant may share a name**: the parameter's type says which is meant.
- **Limits are the defaults** (1 s, 16 MB) until step 5 adds `script-timeout` and `script-memory` under `defaults`, the daemon's ceilings, and the verb's own.

### Not done in this step

- **Closing Lua states.** Nothing tells a pipeline's scripts it has stopped, so their Lua states are closed by finalizers when the modules holding them are collected (Q351).
- **The `Run` verb**, step 5. The tests use a verb of their own, `Calc`.

### New questions

**Q350.** A script file's functions are found when the pipeline loads by running the file once, in the sandbox and within its limits, so `Conversions.Missing` is reported then. That runs a file's top level before gate 1 has checked the pipeline may run Lua at all. Keep it, or don't run it at load, and report a missing function when a message first reaches it?

I'd keep it: it's sandboxed and limited like any run, and reporting mistakes when a pipeline loads is worth more than the difference.

**Answer:** Keep it.

**Q351.** Should a pipeline close the scripts its modules use when it stops, rather than leaving it to finalizers? I'd let the loader hand them to the pipeline to dispose of when it finishes, and to a live change to dispose of those it no longer uses, with `Run` in step 5.

**Answer:** Okay, let's do that in step 5.

## Step 4: what a script may do

Built 30 November 2026 on `scripts-holds`, from `scripts-gates`. The whole suite passes, 1034 of 1034, 10 of them new (`ScriptHoldsTests`), and the build has no warnings.

### What was built

- **`holds=`** on a named script's line, or on a script file's `#include` line, lists Meep's own permissions it may use, separated by spaces, each with a scope if it has one, as `#holds` lists them: `holds="meep.files.read:~/notes/** meep.network.send:api.example.com"`. Anything that isn't one of Meep's is a load error. A script without it, every script written under a parameter among them, holds nothing (Q335).
- **The `meep` library**, which a script sees beside `string` and `table`, and which, like them, can't be changed:
  - `meep.read(path)`: the file's bytes, as a Lua string. `~` is the home folder and other relative paths are from Meep's working folder, as for Meep's verbs.
  - `meep.demand(name)`: refuses the run unless its message holds the permission.
  - `meep.holds(name)`: whether it does, as a boolean.
- **Every check is both**: the message must hold the permission, as any check in a verb's code asks, and for Meep's own permissions, the script's `holds=` must allow it too. Scopes are matched as gates match them: a file by its real form, so a link out of the script's folder is refused, and nothing in Meep's own folder is reachable (Q321).
- **`Attenuation`** in the SDK says what a part of a module may use of Meep's permissions: a script's `holds=`, and in future perhaps other parts. `ModuleContext.Demand`, `Holds` and `DemandFile` take one besides the message, and the runtime matches its scopes as it matches gates'.
- **Refusals.** A check that refuses raises an error in the script. If the script doesn't catch it, `Run` throws the `PermissionDeniedException`, so the module's message becomes a `PermissionDenied`, counted as denied, not as the module failing, as a refusal in a verb's own code is. If the script catches it with `pcall`, nothing was done, and what happens next is the script's to decide.
- **`EmbeddedScript.Run(message, context)`** takes the module's context, through which those checks are made; without one, as when a script file runs once at load to list its functions, a script can only compute.
- `writing-verbs.md`: the scripts contract now has `Run(message, context)` and how refusals come out of it, and `Attenuation` beside `Demand`.

### Decisions I made while building

- **`meep.holds`, not `msg.holds`.** The design had `msg.holds("ReadNotes")`, but `msg` is the message's view, and a message may have a member called `holds`, as a JSON one might. Everything a script does or asks of Meep is under `meep`.
- **A refusal the script doesn't catch is a refusal, not a failure.** That matches `Demand` in a verb, so the counts, traces and error policy treat a script's refusal as they treat a gate's. It's recognised by the error's text ending with the refusal's own message, so a script that catches one refusal and later fails for another reason fails as a script.
- **`meep.read` is held to the memory the script has left.** Callbacks run with the allocator lenient (step 2), so a file read into Lua there would otherwise slip past the limit. A file larger than what's left is refused before it's read: "big.bin is 20 MB, more than the 15.9 MB the script's memory limit leaves."
- **A missing file is an error**, not `nil`, so a mistaken path doesn't pass silently; a script can still `pcall` it.
- **`holds=` narrows only Meep's own permissions.** For any other, `meep.demand` and `meep.holds` ask the message alone, as the design said: `holds=` can't list them.

### New questions

**Q352.** A script written under a parameter holds nothing, and there's nowhere to give it `holds=`, so it can only compute. Should a scripted verb's line take `holds=` for the scripts written on it, as in `Run holds="meep.files.read:~/notes/**"` with the script under it? I'd say yes, with `Run` in step 5: a short script that reads one file shouldn't have to be named to do it.

**Answer:** Yes, let's do that in Step 5.

**Q353.** What should `meep` offer next, after `read`? The design mentions `meep.fetch`. I'd add, each checked as `read` is: `meep.exists(path)` and `meep.list(folder)` (both under `meep.files.read`), and `meep.fetch(url)` (under `meep.network.send`, with the public and private scopes checked at connect time as Fetch does). Writing files I'd leave to `Save`, downstream, so what a pipeline writes stays visible in its graph. Which, if any, and when?

**Answer:** Do `read`, `exists`, `list` and `fetch`. An yes, `Save` must remain outside the script's abilities: anything it produces should go in a message emitted downstream.

### After these answers

Added 30 November 2026, still on `scripts-holds`. The whole suite passes, 1037 of 1037 (3 new).

- **Q352 (yes, in step 5).** See step 5.
- **Q353 (`read`, `exists`, `list`, `fetch`; never writing).** Built, each checked against the message and the script's `holds=`:
  - `meep.exists(path)`: whether there's a file or folder there, under `meep.files.read`, so whether something exists is no easier to learn than what's in it.
  - `meep.list(folder)`: the names in it, sorted, a folder's with `/` after it; at most 100,000.
  - `meep.fetch(url)`: GETs an `http://` or `https://` address and gives the body and the status, under `meep.network.send`. Redirects are followed by hand, up to five, each checked again. A `public` or `private` scope, the message's or the script's, limits which addresses it connects to, checked at connect time as Fetch checks it; an address written as one is checked at once.
  - A script has no way to write: what it makes goes in the message it returns, for a `Save` downstream, where the graph shows it.
- **`Racing` and `Reaching` moved** from `Meep2.Modules` to `Meep2.Shared`, which now references the SDK, so `meep.fetch` connects exactly as Fetch, Send and the daemon's client do rather than through a copy.
- **`DemandEndpoint` takes an `Attenuation`** too. The addresses a connection may reach are those both the message and the attenuation allow: a script holding `meep.network.send:public` connects only to public addresses, even for a message that may send anywhere.
- **`meep.fetch` blocks in .NET**, where the time limit's hook can't run, so it's given only the time the script has left; running out is the script's timeout. Its body is held to the memory the script has left, as `meep.read`'s is.

## Step 5: Run, limits, and closing scripts

Built 30 November 2026 on `scripts-run`, from `scripts-holds`. The whole suite passes but for `Listen_takes_https_with_a_certificate`, the known flaky test, which failed once and passes on its own; 6 tests are new (`RunTests`), and the build has no warnings. `verbs.md` has a new section, Scripts, on `Run`, the `meep` library, the defaults and the daemon's ceilings.

### What was built

- **`Run`** (`Meep2.Modules`): runs a script for each message and emits what it returns. The message it was given is passed on as it is; text, numbers, booleans, lists and tables become a `JsonMessage`; `nil` emits nothing, so `Run` filters as well as computes. Another message, or one inside a table, or an object that isn't data, is an error.
- **`holds=`, `timeout=` and `memory=` on a module's line** (Q352, Q336): any verb that takes an `EmbeddedScript` takes them for its script, unless its own parameters have those names. `holds=` is for a script written on the line; a named script has its own, and giving it another is an error.
- **Limits** (Q336, Q341, Q342):
  - `ScriptLimits` moved from `Meep2.Scripting` to the SDK, so `PipelineOptions` can carry them: `ScriptLimits` (the pipeline's, from `script-timeout` and `script-memory` under `defaults`) and `ScriptCeiling` (the most they may be, set by whoever runs the pipeline).
  - The daemon's settings take `script-timeout-limit` and `script-memory-limit`; `meep run` uses the defaults, 10 s and 256 MB.
  - A limit above the ceiling, or memory below 1 MB, is a load error where it's written: "A script may run for at most 10 s on this machine, not 60 s."
  - A named script a module runs with other limits is compiled again for it; the pipeline's own compile is shared by every module that uses the defaults.
- **Closing scripts** (Q351): `PipelineBuilder.Owns(resource)` gives the pipeline what its modules use, to dispose of when it finishes. The loader hands it every script it compiled. It's held weakly, so a script a live change leaves unused is closed by its finalizer, and each Lua state tells the collector about its native memory (`GC.AddMemoryPressure`) so that happens before memory runs short.

### Decisions I made while building

- **Disposed when the pipeline finishes, not when a module goes.** A module kept across a live change can carry on with its old parameters while taking a new spec, so disposing scripts by spec could close one still running. Finishing is the one moment nothing can be using them; between, the collector knows what's unused.
- **Memory in bytes**, as Listen's `max-size` is, and since settings are expressions, `script-memory = 32 * 1024 * 1024` reads plainly.
- **A script written on a module's line is named after the module and the parameter**, as in "Calc's script, at notes.meep line 5", and refusals say "Inline's script holds none of Meep's permissions", using the module's `as` name when it has one.
- **`PipelineBootstrap` takes the daemon's options** rather than one more argument for each setting it passes on to pipelines (now the names it answers to and the script ceilings).

### Found in passing

- **`meep lsp` compiles scripts on each edit**, since drafts are defined as pipelines are, and a script file's top level runs once to list its functions. That's what lets the editor show a script's mistakes, and it's sandboxed and limited like any run; the states it makes are closed by finalizers.

### New questions

**Q354.** Step 1 left `meep lsp` offering Meeplang's completions inside a script's lines, and the VS Code grammar not colouring them as Lua. Should I do those next: no Meeplang completions or hovers inside scripts, and the grammar embedding `source.lua` for indented and fenced bodies and `lua'…'`? I'd do it before another language, as it's what anyone writing scripts sees first.

**Answer:** Yes, do it now.

**Q355.** Q343 put JavaScript and WebAssembly next. Which first? I'd do JavaScript through Jint first: it's C#, so there's no native library, and its own limits on time, memory, recursion and statements fit the gates as they are. WebAssembly needs Wasmtime's native library and a way to compile scripts written inline, which is a bigger design.

**Answer:** Then JavaScript will be next, but save this for the near future because there are other projects that depend on scripting and have a higher priority. We can exercise Lua to see how well it works for those before adding more.

### After these answers

Added 30 November 2026, on `scripts-editing`, from `scripts-run`.

- **Q354 (do it now).**
  - `meep lsp` gives no completions and no hovers in a script's own text: on a named script's or a parameter's script's lines, fences included, or between the quotes of `lua'…'`. `PipelineSyntax.IsInScript(line, column)` says where that is, and `ScriptLines()` which lines, which the colouring now uses too.
  - The VS Code grammar embeds Lua (`source.lua`, VS Code's own) for a named script's lines, a parameter's (`name = lua:`), fenced lines (which may sit further left than the header), and `lua'…'`, and colours `script`, `library`, a script's and a library's names, and the language. A script's lines end at the first line that isn't indented deeper than its header. `package.json` maps the embedded scopes to `lua`, so comments and brackets work as Lua's inside them. The grammar test has 23 new checks, 77 in all.
  - Found in passing: `vscode-textmate` drops a rule whose embedded grammar can't be found, so the grammar test gives it an empty stand-in for Lua. In VS Code, Lua's grammar is built in; with that extension turned off, scripts would be coloured as Meeplang.
- **Q355 (JavaScript next, later).** Noted: JavaScript through Jint comes after Lua has been used in the projects that need scripting, not before.

## Step 6: packaging

Built 30 November 2026 on `scripts-packaging`, from `scripts-editing`. Meep has no release process in the repository yet; the installed copies, such as strawberry.local's, are self-contained publishes of `meep` for one platform. So this step makes sure any such publish carries Lua, and checks one on each kind of machine there is to hand.

### What was built

- **A check after publishing `meep`** (`CheckLuaIsPublished`, in `Meep2.Cli.csproj`): a publish for a platform whose output has no Lua library fails, saying which platforms Meep supports, rather than shipping a `meep` whose scripts can't run. A publish for no particular platform passes if it keeps the `runtimes` folder, where every platform's library is.
- **`THIRD-PARTY-NOTICES.md`**, at the repository's root and beside `meep` in every publish, with Lua's and KeraLua's MIT licences.

### Checked

Published self-contained for each 64-bit platform (Q337 A), from this Mac:

| Platform | Lua's library | Ran a pipeline with a script |
|---|---|---|
| osx-x64 | `liblua54.dylib`, universal (x86_64 and arm64) | yes, on this Mac |
| osx-arm64 | the same file | not to hand |
| linux-x64 | `liblua54.so`, ELF x86-64 | not to hand |
| linux-arm64 | `liblua54.so`, ELF aarch64 | yes, on strawberry.local |
| win-x64 | `lua54.dll`, PE32+ x86-64 | not to hand |
| win-arm64 | `lua54.dll`, PE32+ Aarch64 | not to hand |
| linux-arm (32-bit) | none | the publish fails, as it should |

On both machines, `meep run` of a pipeline that reads a file and `Run`s a named script on it printed the script's table as JSON, with `_VERSION` "Lua 5.4". The Pi's copy and its test folder are deleted; the installed daemon wasn't touched.

### New questions

**Q356.** `THIRD-PARTY-NOTICES.md` lists only what scripts brought in. Meep's releases also include BouncyCastle (MIT), LibGit2Sharp (MIT) with libgit2's native library (GPL 2 with a linking exception, which allows shipping it unchanged with Meep), NuGet's client libraries and OpenTelemetry (both Apache 2.0, which asks for their NOTICE files too), and .NET's own runtime in a self-contained publish (MIT). Shall I fill in the rest, as a small task of its own? I'd do it before Meep's first release, from each package's own licence file.

**Answer:** Yes.

**Q357.** Should Meep have a release process in the repository: a script, or a GitHub Actions workflow, that publishes `meep` for the six platforms, zips each with its SHA-256, and runs the test suite on Linux, the Mac and Windows first? It would be the first time Meep's tests run on Windows, which none of its work has yet. I'd write the workflow when you're ready to make a first release, since it's also where signing `meep` itself, as plugins are signed, would go.

**Answer:** Okay, wait until the first release.

### After these answers

- **Q356 (yes).** `THIRD-PARTY-NOTICES.md` now lists everything a release includes, with its version, copyright and licence, and the `licenses` folder holds each licence and notices file, copied unchanged from its package (and .NET's from the SDK). Both go beside `meep` in every publish. libgit2's native library is the one under the GPL (version 2, with a linking exception that allows shipping it unchanged beside Meep).
- **Q357 (at the first release).** The release workflow waits until then.
