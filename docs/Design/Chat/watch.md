# Watch: files as they change

Written 7 December 2026, in the worktree `watch-verb` (branch `worktree-watch-verb`) from `main` at 726fd6c. Questions are numbered from Q469. Unlike earlier steps, this one is already built, to my recommendation on each question, since you asked for the verb itself; an answer that differs will be built in its place. Please answer inline.

## The problem

MeepCookbook's `agent-chats` recipe keeps a Markdown copy of each Claude Code chat in its project. With the verbs there were, it had to sweep `~/.claude/projects` every five minutes: an `Interval`, a Lua script listing folders with `meep.list`, and then reading every history in full just to compare its length with what was rendered last time, since nothing could tell it a file's size or that it had changed. That's 1.1 GB read every five minutes, about a tenth of a core all the time, and up to five minutes late.

## The idea

`Watch` is a source that emits a message for each file created, changed or deleted, and with `existing=true`, one for each file already there:

```
Watch "~/.claude/projects/*/*.jsonl" existing=true settle=5s
    Where msg.Event != "Deleted"
        Run Chats.Transcript
            Render "chat.md.liquid"
                Save "{fam.Transcript.project}/docs/AgentChats/{fam.Transcript.file}" root="~/Projects" mode=Overwrite
```

It listens for the system's file events (`FileSystemWatcher`: FSEvents on macOS, inotify on Linux), but never reports an event as it comes. Each path an event names is held until it has been quiet for `settle=`, then looked at: its size and time of last change are compared with what Watch saw before. So a burst of appends is one `Changed`, the duplicate and spurious events FSEvents sends are nothing, and a rename made by an atomic save (write a temporary file, rename it over) is one `Changed`. When the system says events were lost (an inotify queue overflowing), and every `poll=` if set, every file is looked at again in the same way, and only what changed is reported.

With the recipe built on it, a running pipeline rewrites a chat's Markdown within seconds of a reply, and reads nothing else. Starting it with `existing=true` still reads every history once to catch up.

## What was built

- `src/Meep2.Modules/Watch.cs`: the verb and its parameters.
- `src/Meep2.Modules/WatchPattern.cs`: which folder to watch, whether to reach into folders under it, and which files match.
- `src/Meep2.Modules/SettlingPaths.cs`: `SettlingPaths` (settle and max-wait), `FileSnapshot` and `FileState` (what was seen before).
- `FileEvent` and `FileEvents` in `Messages/General.cs`.
- `tests/Meep2.Tests/WatchTests.cs`: 19 tests. The verb in [verbs.md](../../verbs.md).

Found while building:

- **The pattern language was already there.** `PermissionScope` matches parts, `*`, `?` and `**`, as a file scope needs, so Watch uses it rather than another glob syntax. The useful side effect is that `Watch "~/notes/**"` and `meep.files.read:~/notes/**` are written the same way.
- **The watcher starts before the folder is listed,** so a file written while Watch lists what's there at start isn't missed. If it was also listed, comparing with the snapshot makes the event nothing.
- **A deleted folder sends one event, not one per file,** so a path Watch doesn't know as a file is taken as a folder, and every file known under it is looked at.
- **Claude Code moved this session's history** into a new folder when the session entered its worktree. Watch reported it as a new file there, in a new "project" folder, which is the case of a new project the recipe needed.

## Questions

**Q469. One message type, or one per event?** I'd have one, `FileEvent`, with `Event` as text (`Found`, `Created`, `Changed`, `Deleted`), plus `Path`, `Size`, `Modified`, `Relative` (the path from the folder watched) and `Name`. Templates and scripts then read one shape, and `Where msg.Event != "Deleted"` picks some. The alternative is a type for each (`FileCreated`, …), as `Expect` has `Missing` and `Late`, so `Where msg is FileDeleted` works and the loader can check what reaches a module; but four types with the same members is a lot for little. Meeplang has no enums, so `Event` is text; `IsFound` and `IsDeleted` are there for the common tests.

**Answer:** One message type, and `FileEvent` is fine. Can you add enums to `ToDo.md` as something to consider in the future?

*Done:* in ToDo.md under "Meeplang". `Renamed` (Q473) is there too, under "Watch".

**Q470. How the path is written.** I'd write it as a file scope is (above). A folder named without wildcards means every file under it; any other path without wildcards is one file, there or not yet. The folder watched is the pattern's start, up to its first part with a wildcard, so `~/a/*/b/**` watches `~/a`.

**Answer:** By file scope.

**Q471. `existing=` defaults to false.** A watch that reports what's already there on every start surprises anyone who wanted only changes, such as a log watcher; a pipeline keeping something in step, like the recipe, says `existing=true`. The other way round is defensible: most uses I can think of want the catch-up. Which do you prefer?

**Answer:** Default to false.

**Q472. Settling: `settle=1s` and `max-wait=30s`.** One second joins a burst of writes without feeling slow. A file written to all the time, such as a chat being typed into or a busy log, would never be quiet, so `max-wait=` lets it through 30 s after its first event, and its next events start a new wait. The recipe uses `settle=5s max-wait=1m`, since Claude writes a reply in many lines over several seconds.

**Answer:** That's fine.

**Q473. Renames are a `Deleted` and a `Created`.** The system's rename events don't reliably pair across folders, or at all on some file systems, and a pipeline acting on `Created` needs no special case. A `Renamed` event with `OldPath` could come later, if something needs to follow a file by identity.

**Answer:** Okay, leave `Renamed` to later.

**Q474. Hidden files are left out unless `hidden=true`.** A `**` over a project would otherwise report every write in `.git`, `.DS_Store` and editors' swap files. A name in the fixed start, as in `~/.claude/projects/**`, isn't hidden by this, since you wrote it.

**Answer:** That's fine.

**Q475. Files the pipeline can't read are left out without a word.** Watch needs `meep.files.read` on the folder it watches, at start, or it stops with a `PermissionDenied`, as `Read` does. Each file is checked again by its real path, so `#holds` can keep it out of a folder within, `~/.meep` stays out of reach, and a link can't lead it elsewhere; a file that fails is skipped. Reporting each as a `PermissionDenied` would flood the error policy from a folder the pipeline was told to stay out of. I'd skip them, but a count of skipped files in the module's metrics might be worth having. Should it be?

**Answer:** Skip them.

**Q476. `limit=100000` files.** Watch keeps a size and a time for each file it watches, so `Watch "~"` could grow without end. Past the limit it says so once, as an error, and doesn't watch new files until some are deleted. I chose 100,000 rather than the pipeline's `key-limit` (10,000), since a source tree passes 10,000 files easily. On Linux, inotify also limits how many folders a user can watch (`fs.inotify.max_user_watches`), and past that the watcher fails; Watch then relies on what it found at start, and `poll=` is the answer.

**Answer:** That's fine.

**Q477. A folder that isn't there yet is waited for,** looked for every second (or `poll=` if sooner), then watched. The other choice is to fail at start, as `Read` does for a missing file. Waiting suits a watch better: `Watch "~/inbox/**"` before anything has made `~/inbox`.

**Answer:** No, it should fail at start.

*Built:* a folder that isn't there when Watch starts is one error, "Watch can't watch … the folder … isn't there", and the source stops. It's emitted, not thrown, so it isn't restarted three times as `Read` is (see ToDo.md, "A missing file is reported three times"). A single file named without wildcards still needn't be there, as long as its folder is.

**Q478. Next steps, not built.** Each of these came up with the recipe:

- `Fetch` without an address could read the file a `FileEvent` names, since `Fetch "{msg.Path}"` needs `any-path=true` (the message chose an absolute path). Watch's paths are as trusted as the pipeline that wrote the pattern, so this is safe; I'd add it as a small change to `Fetch.File`.
- `meep.stat(path)` in Lua, giving a file's size and time of last change, so a script can tell if a file changed without reading it.
- A way to read only what was added to a file, such as `Fetch … from=` with an offset, or a `Follow` inflection that keeps an offset per file. With the state store (state.md), the recipe could then render only new turns.
- A way to read JSON lines (`Extract lines=true`, or `meep.json.decode` in Lua), so the recipe needn't decode JSON in Lua, which is why an 88 MB history only just fits in a script's 10 s.

Do you want any of these next?
