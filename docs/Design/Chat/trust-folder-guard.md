# The trust folder guard (Q753)

Q753, in `library-expansion.md` on the `library-expansion` branch, asked whether pipelines should be refused writing into Meep's trust folder by any verb, whatever permissions they hold, leaving `meep trust` and `Authorise` as the only ways in. The answer was "Yes, refuse it."

## What I found

The hole Q753 described was already closed. Q321 (permissions phase 6, November 2026) put the whole of Meep's own folder, `~/.meep` or `MEEP_HOME`, out of reach of every `meep.files.*` check, except its `trees` folder. `Gates.WhyNot` asks it first, before any scope or `@trust` is considered, and the daemon and `meep run` both give each pipeline the folder they use (`PipelineOptions.MeepFolder`). So `Save "~/.meep/trust/roots/x.pem"`, written in full by the pipeline's author, was refused by `main` at run time: I checked it with `meep run` against a fresh home, through `~`, an absolute path and `..` out of `trees`, and the existing test `Meeps_own_folder_is_out_of_reach_but_its_trees` covers a link. The note in `library-expansion.md` read `Save`'s own path rules (S2), which only stop a *message* steering a path, and missed the gate behind them.

Of the verbs Q753 named, `Zip` pairs messages and never touches a file, and a Lua script can't write at all: `meep.read`, `meep.list` and `meep.exists` are all it has, and each goes through `ModuleContext.DemandFile` with `meep.files.read`. So reads of `authority.key` and `peer.key` were refused too.

What was missing, and what this branch adds:

- **Refusal when the pipeline loads.** A path written in full, or whose fixed start before a `{…}` hole names a folder in Meep's folder, stops the pipeline loading, with the line and column. Verbs mark the parameters that name files with a new SDK attribute, `[FilePath]` (`RelativeTo` names a `root=`-style parameter that relative paths start from). Meep's own verbs that read or write files have it: Save, Record, Fetch, Read, Watch, Replay, Learn, Classify, Forget, the Listens' certificate and key, and Send's credential and identity.
- **Case.** The check compared paths exactly. On a Mac's disk, which ignores case, a pipeline run before `~/.meep` existed could save to `~/.MEEP/trust/roots/x.pem`; `meep trust init` would then make `~/.meep`, find the folder already there, and the store would trust what was in it. On Windows, where `RealPaths` doesn't look at the disk at all, `~/.MEEP` would pass even with the folder there.
- **Saying which.** A refusal in the trust folder now says it's the trust store, and that it changes only through `meep trust`, `Authorise` and `Revoke`.

The check is in one place, `Meep2.Shared.MeepsOwnFolder`, which the runtime's gates and the loader both ask.

## Questions

757. The comparison ignores case on every system, so on Linux `~/.Meep/x`, a different folder from `~/.meep`, is refused too. Telling which disks ignore case would mean asking the disk, and a refusal of an oddly named folder costs little. Is that the right trade? The `trees` folder is matched exactly, so `~/.meep/TREES/x` is refused rather than let through.

     **Recommendation:** As built.

     **Answer:** Yes, as built.

758. A path whose fixed start names a folder in Meep's folder is refused when the pipeline loads, even with `any-path=true`, where the hole could climb out with `..`. Nobody would write `~/.meep/trust/{msg.Path}` meaning somewhere else. Refuse it at load, as built, or only when it's used?

     **Recommendation:** At load, as built.

     **Answer:** At load, as built.

759. On Windows, `RealPaths` resolves `..` but doesn't follow symbolic links or junctions, so a junction into `%USERPROFILE%\.meep` from elsewhere would pass the check. Follow them there too, with `FileSystemInfo.ResolveLinkTarget` part by part? Meep isn't run on Windows yet.

     **Recommendation:** Yes, when Windows is next looked at; noted in ToDo rather than built now.

     **Answer:** As recommended.

(Numbered Q760 when it was written; renumbered Q783 because the SQL verbs' questions had taken Q760–Q782.)

783. A plugin's verb that opens files itself, without `DemandFile`, isn't stopped by any of this: plugins run as trusted code. `[FilePath]` gives a plugin's parameters the load-time check for free, and writing-verbs.md says to call `DemandFile`. Should `meep plugins install` warn about a verb that has a path-like parameter without `[FilePath]`, or is the documentation enough?

     **Recommendation:** The documentation, for now.

     **Answer:** The documentation, as recommended.
