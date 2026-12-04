# Render: text from a template

Written 4 December 2026, in the worktree `render-verb` (branch `worktree-render-verb`) from `main` at 8b52d8f. Part of idea 7 in [ideas.md](ideas.md). Questions are numbered from Q391. Nothing is built yet: I'll build to your answers. Please answer inline.

## The problem

A pipeline can already fill in a line of text: `WriteLine "{msg.day}: high of {msg.high}°"` and `Send text="…"` use holes, which `ExpressionCompiler` turns into compiled code at load. But a page of output, such as idea 7's morning paper or an HTML report, needs loops ("each event today"), conditions ("only if it'll rain") and pieces shared between templates. Holes don't have those, and writing a page as a Lua script that joins strings is hard to read.

## The idea

`Render` makes text from a template and the message, and emits it as a message for the modules under it:

```
Interval 1d at=06:30
    + Fetch "https://api.open-meteo.com/v1/forecast?…" as Weather
    + Fetch "caldav://calendar.example.com/me/" range=today as Calendar
    + Fetch "https://feeds.example.com/news.rss" as News
    Batch 3 within=1m
        Render "morning.txt.liquid"
            Print "tcp://receipt-printer.local:9100"
```

```liquid
{{ "now" | date: "%A %e %B" }}
High of {{ fam.Weather.daily.temperature_2m_max[0] }}°

{% for event in fam.Calendar.Events %}
{{ event.Start | date: "%H:%M" }}  {{ event.Summary }}
{% endfor %}
```

Rather than write our own template language, I'd use an existing one for anything beyond holes.

## The engines

| Engine | Syntax | How it runs | Fit |
|---|---|---|---|
| **Fluid** | Liquid, as Shopify and Jekyll use, and close to Jinja | Parsed once into a tree, then run fast with little allocation | Best fit. It reads only the members it's allowed to, which suits the sandbox. MIT. |
| **Handlebars.Net** | Handlebars and Mustache | Compiled to delegates through expression trees | Good second. Logic-less, so a template can do little. MIT. |
| **Scriban** | Its own language, plus a Liquid mode | Parsed once; has loop and recursion limits | Capable, but its own language is nearly a scripting language, and we have Lua for that. |
| Stubble | Mustache | Has a compiling add-on | Handlebars.Net already covers Mustache. |
| Razor (RazorLight) | C# | Compiled with Roslyn | Out: a template could run any C#, and Roslyn is heavy on the Pi. |

There's no good Jinja engine for .NET. Liquid is the nearest, and people who know Jinja read it easily.

## How it would work

- **A template is a script in a template language.** It's written the ways a script is (scripts.md): on Render's line as `liquid'…'`, under it as `template = liquid:`, named as `script Morning liquid`, in a library, or in a file. So the catalog, libraries, signing, pinning and the LSP's checks all come with it, and nothing new is needed in the parser but the language names.
- **Compiled once, at load.** A template is parsed (Fluid) or compiled (Handlebars.Net) when the pipeline loads and is cached by a hash of its text and language, as scripts are. One that doesn't parse is a load error, at its line and column in the `.meep` file or in the template's own file.
- **It reads what a script reads.** Values come through `MemberReader`, the reader Lua scripts use: public properties, JSON members, dictionary entries and list items, and never a method or anything that reaches the rest of the process. Fluid and Handlebars.Net each take a hook for reading a value, so the engine never touches a .NET object directly.
- **It emits text**, as a message that carries its media type (Q397), so `Send`, `Save` and `Print` know what they've been given.

## Questions

**Q391.** Which engines, and in what order?

- **Liquid through Fluid first; Handlebars and Mustache through Handlebars.Net later, when asked for.** Liquid has loops, conditions, filters and partials; Fluid is fast and was built to be sandboxed.
- **Both at once.** More choice, but two value hooks, two sets of escaping rules and two sets of LSP checks to keep in step from the start.
- **Our own,** holes plus `{#each}` and `{#if}` blocks, compiled by `ExpressionCompiler`. No dependency, and the same expressions as everywhere else, but a template language is a big thing to design, document and get right, and nobody would know it already.

I'd start with Liquid through Fluid. Handlebars.Net would take no custom helpers from a pipeline, only its built-in ones, since a helper is C#.

**Answer:** Start with Liquid through Fluid.

**Q392.** Does a plain quoted string, `Render "Hello {msg.name}"`, mean Meeplang's holes, or a file name?

- **A file name when it ends in a template extension** (`.liquid`, `.hbs`, `.mustache`), and holes otherwise. Short, but `Render "notes.txt"` would render the text "notes.txt", which is a surprise.
- **Always a file name;** inline templates are tagged, as `liquid'…'`, and holes need no Render, since `WriteLine`, `Send text=` and the rest already take them.
- **Always holes;** a file is named with `file=`.

I'd make a plain string always a file name. A one-line template is tagged like a one-line script, and a line of holes already has a home in the verb that sends it.

**Answer:** Always file name, with tagged inline scripts of either Meeplang holes or Liquid.

**Q393.** When is a template's file read, and what covers it?

- **At load, like an `#include`d library.** The pipeline needs `meep.files.read` for it, the file gets the same ownership check as a library (Q320) or a pin of its own, and changing it reloads the pipeline as changing a library does. Its name is relative to the `.meep` file and must be written in full: no holes.
- **For each message.** The template could be edited while the pipeline runs, but each message pays to read and check it, and it can't be checked at load.

I'd read it at load. A template chosen by a hole would let the message choose what's rendered, which is the kind of choice `@trust` keeps from text that came from outside.

**Answer:** (given in chat, 4 December) Support choosing the template file per message, where template files must be relative to the `.meep` file. Asked too: can `meep lsp` find templates and offer them as completions, and, if Handlebars.Net is added, can templates be compiled ahead with something like `meep compile-template` and saved pinned to a hash? See "After your answer to Q393" below.

**Q394.** What names does a template see?

- **`msg` and `fam`, as holes do,** plus the pipeline's `const`s. `fam.Weather` works as it does in a hole, so the morning paper can find each of its three inputs by its `as` name.
- **Only `msg`.** Simpler, but a batch's items could then be told apart only by position.
- **Everything holes see, plus `now`.** Liquid's `"now" | date` already covers the time.

I'd give it `msg`, `fam` and the constants. Names follow Meeplang's spelling (`msg.Items`), not Liquid's habit of lowercase, so a member is spelt the same in a template as in a hole.

**Answer:** `msg`, `fam` and the constants, using Meeplang's case and spelling.

**Q395.** How does a template tell a batch's messages apart?

`Batch 3` puts messages in the order they arrived, so `msg.Items[1]` might be the weather one morning and the news the next.

- **By `fam`, by the `as` name of the module each came from** (Q394). This works already: `Family.Nearest` searches all of a message's parents, a generation at a time, so `fam.Weather` on a `Batched` finds the weather item wherever it came in the batch. A batch holding two from the same module would give the earlier one; `fam` can't reach the second today, though `Family.All` could back a `fam.All.Weather` later.
- **A `by=` on Batch** that names each item, as `Batch 3 by=fam.Name`, giving `msg.Weather`. More to write, and only Batch would have it.
- **By position only,** and leave the order to the pipeline. Fragile, as above.

I'd use `fam`. It's already the way to reach an earlier message by name, and it would work the same in a hole, a template or a script.

**Answer:** Use `fam`.

**Q396.** What happens when a template reads a member a message doesn't have?

- **It renders as nothing,** as Liquid does, and `{% if %}` copes with what's optional. Where the loader knows the message's type, the LSP warns about a member it doesn't have, as it does for `msg` in a hole.
- **It's an error for that message,** under the error policy. Strict, but a feed whose items sometimes lack a field would make an error every time.
- **The message skips Render,** as a `WriteLine` whose hole reads a missing member does. Consistent with holes, but a page with one missing field would vanish entirely.

I'd render nothing, as Liquid's users expect, with the LSP's warning where the type is known. A filter that fails, such as a date that won't parse, makes an error.

**Answer:** Render as nothing.

**Q397.** What does Render emit?

- **A `Rendered` message with `Text` and `ContentType`,** implementing `IHasText` and `IHasBody`. The media type comes from the template's extension, the one before the language's: `morning.txt.liquid` is `text/plain`, `report.html.liquid` is `text/html`, `glyph.svg.liquid` is `image/svg+xml`. An inline template is `text/plain` unless Render's line says `type=`.
- **A `TextMessage`,** which has no media type, so `Send` would have to be told, and escaping (Q398) couldn't follow the type.

I'd emit a `Rendered`. `Send` would then send it with its own media type, and `Plot.SVG` would know it's been given SVG.

**Answer:** Emit a `Rendered` message with a content type set by extension, unless set by `type=`.

**Q398.** How are values escaped?

Escaping happens as the template writes a value into its output, at each `{{ … }}`, not to the message before the template sees it. So `{% if msg.Title contains "<" %}` and filters see the value as it is, and the template's own text is never escaped. Fluid does this with the text encoder it's given when it renders: an HTML encoder for HTML, and one of ours for plain text.

- **By the media type, always:** HTML and XML (SVG included) escape `<`, `>`, `&` and quotes; plain text drops control characters except new lines and tabs; Markdown does that and also puts a backslash before its own marks (`*`, `#`, `_` and the rest), so a headline can't make itself bold; JSON escapes as JSON. Liquid's `raw` lets a value through as it is.
- **Not at all, unless the template asks.** Liquid's own default, and how most template bugs and injections happen.

I'd escape by the media type. Plain text matters as much as HTML here: a headline from a feed could carry ESC/POS bytes that cut the paper or open a cash drawer if it reached a receipt printer as it is. Q399 asks whether `raw` should be allowed on text from outside.

**Answer:** Escape by media type, but support an `escape=none` parameter for authors aware of it and the risk. The risk should be noted in the documentation for the verb.

**Q399.** Should `raw` work on values from a message that came from outside?

- **Yes, always.** The pipeline's author chose to write `raw`, and the LSP warns where it's used on `msg` or `fam`.
- **Only where the message is trusted,** in the sense of `@trust`: from a module that doesn't bring in text from outside, or under an `@trust` that says so. Elsewhere `raw` still escapes, and the refusal is counted as `denied` would be. Consistent with lineage, but a second meaning for trust, about content rather than what a message may trigger.
- **Never on `msg` or `fam`;** only on constants and the template's own text.

I'd allow it, with the LSP's warning. `@trust` is about what a message may make Meep do; escaping is about what it says, and mixing the two would make both harder to explain. Print should still refuse raw control bytes in what it's given (Q400), so the printer doesn't rely on Render alone.

**Answer:** Okay, allow it.

**Q400.** How does a template ask a receipt printer for bold, double height or a cut?

This is really Print's question, but it decides what Render makes for it.

- **Print takes a small markup and turns it into ESC/POS:** `**bold**`, `# heading` for double height, `---` for a cut, `![](…)` for a picture. The template's author writes the markup where they want it, as they'd write Markdown; nothing adds it on its own. Values written into the template are escaped as Markdown (Q398), so a headline with `**` in it prints the stars rather than turning bold, and Print strips any control bytes it's given before translating. Text with no markup prints as it is.
- **Liquid filters and tags that write ESC/POS,** such as `{{ "Today" | bold }}`. Then Render must know about printers, and `raw` would let control bytes through.
- **A `text/x-escpos` media type** whose bytes Print sends as they are. Simplest for Print, and the least safe.

I'd give Print a small markup, as a subset of Markdown, so a morning paper reads as text in its template and nothing but Print knows ESC/POS. Its media type would be `text/markdown`, from `morning.md.liquid`. What Print does on its own, whatever the template says, is fit the text to the paper: wrap lines at its width (32, 42 or 48 characters, from `width=`) and leave a few lines before the cut.

**Answer:** Give Print your proposed markup.

**Q401.** Partials: may a template include another?

- **Yes, from its own folder or the pipeline's libraries, named in full.** `{% render "header" %}` finds `header.liquid` beside the template, or a named template, at load, so includes are checked and covered like the template itself. No include named by a value.
- **No includes;** share pieces through named templates only.

I'd allow them, resolved at load. Fluid lets us supply the file provider, so it can see only what we give it.

**Answer:** Allow them.

**Q402.** What limits does rendering have?

- **The script limits: `timeout=` (default `script-timeout`), and a cap on what it makes,** say 1 MB by default, with `limit=` to change it. Fluid's step and recursion limits enforce the time; going over either makes an error.
- **None.** A template can only loop over what the message holds, so it can't run forever, but a nested loop over a large feed could still make gigabytes.

I'd use the same limits as scripts, with a size cap.

**Answer:** Same limits as scripts and a default 1 MB cap.

**Q403.** Does rendering need a permission?

- **None for each message,** as a hole needs none: a template only reads the message, which the module already has. The pipeline needs `meep.files.read` to read template files at load (Q393).
- **`meep.scripts.run:liquid`, as a script does.** Consistent with scripts, but a template can't fetch, write or call anything, so the permission would guard nothing.

I'd need none for each message. A template language counts as a script language only for where it's written and how it's cached, not for what it may do.

**Answer:** None for each message.

**Q404.** Where does the code go?

- **In `Meep2.Scripting`, beside Lua,** since it uses `MemberReader` and the script cache, which are internal there. Fluid comes as a package reference of that project.
- **A new `Meep2.Templates` project,** with `MemberReader` made public or shared. Cleaner to leave out, but nothing else would use it.

I'd put it in `Meep2.Scripting`. `Render` itself goes in `Meep2.Modules`, as `Run` does.

**Answer:** Put it in `Meep2.Scripting` with the `Render` verb in `Meep2.Modules`

## After your answer to Q393

### Choosing a template for each message

`Render "mail/{msg.Kind}.html.liquid"` chooses a template for each message. To keep that safe and still checked at load:

- **Only under the `.meep` file's folder.** As with `Fetch`'s holes, a name can't be absolute, start with `~`, or climb out with `..`. Here that holds for the whole name, not only what the holes give, as you asked.
- **Only template files.** The name must end in a template extension (`.liquid` now, `.hbs` later), written in full on the line. Without this, `Render "{msg.Query['t']}"` with `t=secrets.json` would print the file as it is, since text without Liquid tags renders as itself.
- **The loader works out what the name can match,** from the parts written in full: `mail/{msg.Kind}.html.liquid` becomes `mail/*.html.liquid`. It parses every match at load, so a broken template is still a load error, and a name that matches nothing is a load error too. At run time a message naming a template outside that set makes an error for that message.
- **Each template is compiled once,** at load, and kept by a hash of its text. A file that changes is parsed again, as an included library is.

### Templates in `meep lsp`

Yes. The language server already offers completions inside a quoted value: `Enumerate "Coun` offers the library's books (`LspCompletion.CompleteBooks`). Render would do the same with files:

- **Completion:** inside Render's quoted value, the template files under the `.meep` file's folder, with their paths relative to it, filtered by what's typed. It skips hidden folders, `bin` and `obj`, and stops at a few thousand files.
- **Diagnostics:** a name written in full that doesn't exist is an error; a name with holes that matches nothing is a warning, with the pattern it looked for.
- **Hover:** on a name with holes, the templates it can reach.
- **Keeping up:** the server asks the editor to tell it when `*.liquid` files are added or removed (`workspace/didChangeWatchedFiles`), so the list doesn't go stale.

Later, completion inside a template, for the members of `msg` and `fam`, would need the language server to open `.liquid` files too; I've left that out.

### Compiling templates ahead of time

Not in a way worth having, I think:

- **Handlebars.Net compiles to expression trees,** which become delegates in memory. Modern .NET can't save a compiled expression tree to disk: `CompileToMethod` was .NET Framework only. `PersistedAssemblyBuilder` (.NET 9 and later) can save an assembly, but only one written in IL, so saving templates would mean writing our own Handlebars-to-IL or Handlebars-to-C# compiler.
- **Code saved to disk is a plugin.** Loading it means running code we didn't build, which needs the plugins' signing and checks, not only a hash.
- **The saving is small.** A template is compiled once when the pipeline loads and then kept; I expect milliseconds each, though I'd measure it on strawberry, where a folder of templates would show it most. Fluid only parses, which is quicker still.

What `meep compile-template` would give you, a check that templates parse and a hash that pins them, `meep pin` can do instead (Q407).

### New questions

**Q405.** Which files can a name with holes reach?

- **What the name's pattern matches when the pipeline loads,** as above. A template added later is picked up when the folder changes, as the pipeline reloads for a changed library.
- **Any template file under the `.meep` file's folder,** whatever the name's fixed parts say. Simpler, but the pattern is what tells the reader which templates a line uses.

I'd use the pattern.

**Answer:** Use the pattern.

**Q406.** Under `@trust`, may text from outside choose the template?

- **Yes: the name counts as written in full,** as `Fetch "https://api.example.com/search?q={msg…}"` does. Every template it can reach is one the pipeline's author wrote, and each was checked at load, so the message only chooses among them.
- **No: a template chosen by text from outside is refused,** unless the line says `@trust`.

I'd count it as written in full, since a template can't fetch or write anything; it only shapes what the message already holds.

**Answer:** Yes.

**Q407.** How are templates pinned?

- **`meep pin` pins them as it pins includes:** each template a Render line can reach is hashed into the pin, and the pipeline's own SHA covers those hashes. A template changed or added later doesn't match, so it's refused until you pin again. `meep pin` also parses each template and stops at one that doesn't parse, which covers the check `meep compile-template` would make.
- **Templates aren't pinned,** only checked for ownership like a local library. Then a pinned pipeline from a URL could have its templates changed under it.

I'd pin them with `meep pin`.

**Answer:** Templates are something the user will want to tweak and modify frequently, so don't pin them, let's just use file ownership. However, please flag this in ToDo.md as something to revisit.

**Q408.** Where do templates come from for a pipeline loaded from a URL or Git?

- **From the same place:** for Git, the same commit, where the loader can list the folder, so names with holes work. A URL can't be listed, so a pipeline from a URL may only name templates in full.
- **Only from this machine,** relative to where the daemon keeps the pipeline. Simpler, but then a pipeline from Git isn't whole without files copied beside it.

I'd fetch them from the same place, at load, never for each message.

**Answer:** Fetch them from the same place, at load.

## Not in this round

The rest of idea 7 has its own questions: `Interval at=`, `Fetch caldav://`, `Print`, `Plot.SVG` and `Plot.AxiDraw`, and the HID and GPIO listeners. Q397 and Q400 decide only what Render gives Print and Plot.

## After your answers

Built 4 December 2026, in the worktree `render-verb`. `docs/verbs.md` has Render's reference.

### What was built

- **`Render`** (`src/Meep2.Modules/Render.cs`) takes a template and emits a `Rendered` message: `Text` and `ContentType`, as `IHasText` and `IHasBody`. Its parameters are `type=`, `escape=auto|none`, `max-size=` (1 MiB) and `timeout=` (the pipeline's `script-timeout`, within the machine's ceiling, as for scripts).
- **Liquid through Fluid 3.0.1** (`src/Meep2.Scripting/Templates`):
  - `LiquidLibrary` parses each template once and serves partials from what it loaded, never from disk.
  - `LiquidTemplate` renders one, within its time and size limits, with Fluid's step and depth limits besides.
  - `LiquidValues` shows a template the message through `MemberReader`, as Lua sees it.
  - `TemplateEscaping` escapes by media type.
- **Templates are written as scripts are** (Q392). On the line, as `liquid'…'` or `meep'…'`; under it, as `template = liquid:`; or as a file's name in quotes. `ScriptLanguages` knows `liquid` and `meep` as template languages: Run refuses them, and Render refuses `lua`.
- **Template files** (`src/Meep2.Meeplang/Loading/TemplateCatalog.cs`, with the name rules in `TemplateNames.cs`):
  - Names are relative to the pipeline's file. They're refused if absolute, starting with `~`, climbing out with `..`, or not ending in `.liquid` on the line.
  - A name with holes reaches what its pattern matches at load (Q405).
  - Each file and its partials is parsed at load.
  - A file someone else can change is refused for a pipeline you vouch for (Q407).
  - A message naming a template outside the set makes an error. Text from outside may choose among them (Q406), since nothing extra is checked.
- **Reloading.**
  - A pipeline's fingerprint now includes a hash of its templates' text, so changing a pipeline into the same text after a template changed gives its modules the new template.
  - `meep run --watch` and the daemon watch each template file. They also watch the folder a name with holes starts from, with its subfolders, for template files added, removed or renamed.
- **`meep lsp`.**
  - It completes template names inside Render's quotes, from the files under the pipeline's folder, each with its media type.
  - On hover, a name with holes lists the templates it can reach.
  - A missing or broken template shows as the loader's error.
- **Tests.**
  - `tests/Meep2.Tests/Scripting/RenderTests.cs` has 15 tests: inline and file templates, partials, patterns and refusals, escaping for each media type, `raw` and `escape=none`, `fam` in a batch, limits, ownership, a live change after a template edit, and the language checks.
  - `LanguageServerTests` has one more, for completion, hover and diagnostics.
  - The full suite: 1140 of 1142 pass. The two that fail, Listen over HTTPS and a WebSockets answer under TLS, are the TLS tests known to fail under load, and both pass alone. Zip's combining test failed once under load and passed on the next run. This branch doesn't touch Zip.
  - `meep run` on a pipeline choosing between two Markdown files by `msg.Count`, each with a shared footer as a partial, rendered both.

### Decisions I made while building

1. **Partials are named from the pipeline's folder, not the including template's.** Fluid gives the file provider only the name, not who asked, so "beside the template" (Q401) would have meant rewriting Fluid's syntax tree. For a template at the top of the folder the two are the same.
2. **Meeplang's holes are tagged `meep`,** as `meep'Hello, {msg.Name}'`, for your answer to Q392. Only what the holes give is escaped, not the text written around them.
3. **A hole in a file's name stands for part of one file or folder name.** It can't cross a `/`, so `mail/{msg.Kind}.html.liquid` reaches `mail/order.html.liquid` but not `mail/old/order.html.liquid`.
4. **Every media type drops control characters,** HTML, XML and JSON included, through small encoders of our own. .NET's HTML encoder writes `ESC` as `&#x1B;`, which XML, and so SVG, refuses even as a reference. JSON keeps line breaks and tabs as `\n` and `\t`.
5. **Markdown escapes** `` \ ` * _ { } [ ] ( ) # + - ! | < > ~ = ``. That covers bold, headings, `---` (Print's cut), lists, links and tables. It's more than Print's markup needs, so it's safe wherever the Markdown goes.
6. **A template someone else can change is a load error,** rather than taking the owner's vouching away from the whole pipeline, as an unsafe `#include` does. That's clearer, since templates are found while binding, after the pipeline's credential is settled.
7. **A template edit counts as a change to every module,** as a change to a constant does, rather than only to the Render lines that use it. Simpler, and a reload is cheap.
8. **Lists count from 0 in templates,** as Liquid's do, though Lua counts from 1.
9. **Named templates are refused for now** (`script Page liquid`), with a message saying to use a file or write it on the line.

### Not done

These are in `ToDo.md` under "Templates":

- Templates for a pipeline from a URL or Git (Q408).
- Named templates.
- Pinning templates (Q407, to revisit as you asked).
- The language server noticing template files change on disk.
- Handlebars.

For now, a pipeline that isn't in a file on this machine can only use templates written on its lines, and it says so.

### Found in passing

- **Fluid 3 can generate C# from a template** (`Compile`, into a `TemplateSource`). That corrects what I said about ahead-of-time compiling being Handlebars-only work. Loading what it generates would still mean compiling and running code, with a plugin's checks, so the answer to `meep compile-template` stands.
- **Template files are found from the pipeline's folder,** which is what "Relative paths follow the working folder" in `ToDo.md` suggests for `Read`, `Fetch.File` and `Save`.
