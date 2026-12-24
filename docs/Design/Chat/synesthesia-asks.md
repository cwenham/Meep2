# Four of Synesthesia's asks

Written 24 December 2026. From `~/Projects/Synesthesia/docs/Design/meep2-prompts.md`: the second daemon that removes the first one's socket, the small part of prompt 9 (the commit, and `meep lsp`'s version), and prompt 13 (colours for `machine` blocks); and from its `meep2-security.md`, question 7 (counting what a gate refuses as received). On the branch `synesthesia-asks`, made from `main` at ff08fd0. What a client needs to know is in [synesthesia-handover.md](../synesthesia-handover.md#four-of-synesthesias-asks-24-december-2026).

## A second daemon leaves the first alone

`MeepDaemon` deleted its socket's file whenever it stopped, even when it had never opened it. So a daemon refused with "A meep daemon is running already" took the running one's socket with it, and the next `meep daemon` started happily beside the first, on the same folder.

- **The socket is deleted only by the daemon that opened it.** One that was refused also no longer logs "meep daemon has stopped", which read as though the first one had.
- **`meep daemon status` is an error**, which says what to use instead (`meep daemon socket`, `meep list`). So is any other word of letters and hyphens that isn't a file. A path, or a name with an extension, is still taken as a pipeline, and one that isn't there is logged when it doesn't load, as before.

## Which build it is

The .NET SDK already put the commit after the version in each assembly (`2.0.68+ff08fd0…`), and Meep cut it off. `MeepBuild` (in `Meep2.Shared`) now reads both.

- **Where it's said:** `commit` and `uncommitted` in `GET /`, in `hello`'s `host`, and in `meep lsp`'s `serverInfo`, which also has `version` now.
- **`uncommitted`** is a mark `Directory.Build.props` adds, when `git status` shows a change, or a new file, in `src`, the book packer or the build's own files. Changes to docs or tests don't count, since nothing that runs is built from them.
- **Only `meep` and the daemon are marked.** The mark comes and goes with the first change after a commit, and each project that has it is compiled again then.
- **Checked in a clone:** a clean tree gives the commit alone, a changed document too; a changed or new source file adds the mark; and without git there's only `2.0.0`.

## Received includes what a gate refused

A message refused at a module's `@permission` gate was `denied`, and its `PermissionDenied` `emitted`, but it wasn't `received`. One refused by the module's own check was both, since it had reached its buffer. Now both are. Nothing in Meep reads `received` as "handled, or about to be": it goes only to `meep stats`, the API, the subscriptions and OpenTelemetry.

## Machine blocks in colour

`Highlighter` left a `machine` block's lines out with scripts' lines. Now it lexes them as Meeplang's others and lays over them what `MachineParser` made of the block. The token types are in the handover.

- **A word is a keyword only where the parser takes it as one**, so a lamp's `on` and `off` are coloured as the states they are.
- **A line that doesn't parse** keeps its keyword and whatever its words give.
- **A script's lines have no tokens**, even when its language isn't one Meep knows.
- **Hover and completion** still leave the block alone.
- **VS Code** colours `machine Name` before the server starts; the block's lines wait for the server.

**Found on the way:** an error about where a move goes ("Door has no state called ajar") pointed one column too far left. It's fixed.

**Not done:** `Lamp` in `Change Lamp` is coloured as any name is, not as the machine's.

## Questions

**Q833.** Three other outcomes stop a message at a module before its buffer, and aren't `received` either, though the ToDo entry took it that they were: one that had expired when it arrived (`expired`), one of a type the module doesn't take (`refused`), and one that arrived after the error policy stopped its branch (`dropped`). Should they count as received too? I'd say yes: `received` would then be everything that reached the module to be handled, however it ended. What only passes a module by, such as an error it doesn't take, still wouldn't count, nor what `@errors` keeps out.

**As built:** only what a gate refuses, which is what was asked.

**Answer:** As built.

**Q834.** Should `meep --version` say the commit as well, such as `meep 2.0.68 (ff08fd0, with uncommitted changes) on .NET 11.0.0`? It would help when comparing hosts by hand. I'd add it once Synesthesia takes the version from `serverInfo`, since it reads that line now.

**As built:** unchanged.

**Answer:** As built.
