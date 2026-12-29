# Each host's own verbs

Written 24 December 2026. What was left of prompt 9 in `~/Projects/Synesthesia/docs/Design/meep2-prompts.md`: Synesthesia shows this Mac's verbs for every host, so a host with another build, or a plugin this Mac doesn't have, is shown wrongly. On the branch `host-verbs`, made from `main` at 2497ba4. What a client needs to know is in [clients.md](../../clients.md#what-comes-back) and [synesthesia-handover.md](../synesthesia-handover.md#each-hosts-own-verbs-prompt-9-24-december-2026).

## What's built

- **`GET /verbs`** gives the entries `meep/verbs` does (`VerbCatalogue.Describe`), for the daemon's own build, over HTTP and `/ws`. `?pipeline=<name>` gives those a running pipeline has, its plugins' included. `DaemonClient.VerbsAsync` asks it.
- **`source.path`**, the file's path in its repository, from SourceLink, or its name alone without it.
- **`source.handler`**, the line of the inflection's `HandleAsync`, or a source's `RunAsync`. It was small: the PDB is already open. Of Meep's 63 inflections, 58 have it; the other five (`Send.TCP`, `Send.WebSocket` and the three `Verify`s) inherit theirs.
- The records an entry is made of moved from `Meep2.Meeplang` to `Meep2.Shared`, so the client library can read them without the parser.

The answer is 117 kB. On this Mac (a debug build) the first took 0.7 s and the next 0.15 s. The daemon doesn't keep it: a client asks once for each build.

## A plugin's source text

I wouldn't build it yet. The daemon doesn't have a plugin's source, only its assembly and perhaps its PDB. If the PDB has SourceLink, `source.url` already says where to read it. Without one, only a PDB built with `EmbedAllSources` has the text inside. So it would help only for plugins built that way, and their authors could as easily add SourceLink.

If it's ever wanted, I'd ask for `meep.daemon.control`, not `observe`. A plugin's code may be private, and a dashboard that only watches has no need of it. A client with `control` can already change what the host runs.

## Questions

**Q862.** Should `source.file`, the path on the machine that built the assembly, be in the daemon's answer?

**As built:** no. It means nothing on another machine, and it says the builder's user name (`/Users/…`). `source.path` says the useful part. `meep lsp` keeps `file`, since it runs where the files may be.

**Answer:** No.

**Q863.** What should `GET /verbs?pipeline=` say for a pipeline that has ended but is still listed?

**As built:** 409, "greenhouse has ended, and its verbs went with it." Its plugins are unloaded when it ends. Keeping the catalogue for its canvas would mean working it out for every pipeline as it ends, in case somebody asks.

**Answer:** As built.
