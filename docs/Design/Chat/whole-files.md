# Files replaced whole

Written 1 January 2027, on the branch `save-whole-files` from `main` at 914796c. Questions are numbered from Q1014 (Q1012 and Q1013 are in edit.md, on its own branch).

## The problem

`Save mode=overwrite` opened the file it was replacing, emptied it, and wrote the new text into it. If Meep was killed in between, what was left was the start of the new text and nothing of the old. The cookbook's `agent-chats` showed how that could go unnoticed: it decides whether a Markdown file is up to date from a value on its first line, so one cut short would be taken as done and never written again. A full disk, or text that can't be written as UTF-8, did the same without anyone killing anything.

## As built

`WholeFile` in `src/Meep2.Shared` writes to a temporary file in the same folder, then renames it over the old one, which the system does in one step. Whoever reads the file finds all of the old text or all of the new. `Save mode=overwrite` uses it through `MessageFiles`, and so do the trees `Learn` saves, in place of their own copy of the same steps.

- **Permissions stay.** The new file gets the old one's owner, group and permissions, with its access-control list, and on a Mac its extended attributes, such as Finder's tags. Only then is anything written to it, so nobody can read it who couldn't before. A new file for a compromising message is yours alone, as before (Q848).
- **A read-only file isn't replaced.** A rename asks only whether the folder can be changed, so a file that's read-only, or someone else's, is opened for writing first and the error is what it always was.
- **Links stay.** The file at the end of them is replaced, and the temporary file is made beside that one.
- **The permission needed is for the file named.** `meep.files.write` is checked as before, and the temporary file needs none.
- **Watch never reports the temporary file,** whose name is `.meep-<random>.saving`. Its name starts with a dot and doesn't match a pattern such as `*.md`, and Watch also leaves it out by name, for `hidden=true`. The file replaced is one `Changed`.
- **The temporary file is deleted** if anything goes wrong or the pipeline is stopped.

I killed `meep run` with `kill -9` while it saved 20 MB over and over, eight times with the version before this and eight with this one. Before, the file was cut short every time, and once empty. Now it was whole every time. It costs nothing that shows: on a Raspberry Pi 4's SD card, 9,001 saves of 2 KB took 14 seconds before and 12.5 now.

What can't be replaced is written over where it is, as it always was, and could still be left cut short:

- a device, a named pipe, and one of Meep's own open files, such as `/dev/stdout`. When the output is sent to a file, the system says `/dev/stdout` is a regular file, so this goes by the path;
- a file in a folder where a new one can't be made, or that can't be renamed over, as one mounted by itself into a container can't, or one whose access-control list on a Mac says it may not be deleted;
- a file the new one can't be made like, such as another user's that you may write to;
- a file with hard links to it (Q1015).

`Save` in its usual mode only adds to the end, and is as it was. `Record` adds to its files too, in blocks with checksums, and a recording cut short is cut back to its last whole block when it's next opened. The SQL verbs use `MessageFiles` only to see who can read a database, and SQLite keeps its own files whole.

## Questions

**Q1014. Should Save wait until the disk has the new file?** Being killed can't leave a file cut short now, but a power cut might: the rename can reach the disk before the text does, on some file systems. Waiting for the disk each time rules that out. It would take milliseconds on an SSD and far longer on a Pi's SD card, for every message. ext4, which Pis use, already writes the text first when a file is replaced this way, and Save has never waited before. *Recommendation: as built, without waiting. If it's ever wanted, it could be a parameter.*

**Answer:** I favour the recommendation as the default, but let's implement the full-wait parameter now.

**Q1015. What should happen to a file with hard links?** Replacing it would leave its other names on the old text, without saying so. Writing over it keeps them together, but it can be cut short. As built, it's written over. *Recommendation: as built. Hard links are rare, and whoever made one meant the names to stay together.*

**Answer:** As built.

**Q1016. Should Meep tidy up temporary files left by being killed?** Nothing gets the chance to delete the temporary file when Meep is killed outright, so one is left behind, hidden. It does no harm, but in a folder kept in Git, as `docs/AgentChats` is, `git add` would take it. Save could look for old ones the first time it writes to a folder, at the cost of listing the folder. It would have to leave recent ones alone, since another pipeline may be writing them. *Recommendation: leave them, and say so in verbs.md, as built. One is left only if Meep is killed in the moment a file is being written. That's rare with notes, but seven of the eight kills above left one, as that pipeline was always writing.*

**Answer:** Leave them.

## As built: waiting for the disk

`Save … wait-for-disk=true` (Q1014) waits in both modes, since a line added to a log can be lost to a power cut too.

- **Overwriting:** the temporary file is flushed to the disk before it's renamed, so the name never leads to less than the whole text, and then the folder is, so the rename itself lasts.
- **Appending:** the file is flushed after each line, and its folder when the file is new.
- **Folders Save makes** are flushed as well, as a file is no use in a folder the disk has forgotten.
- **On a Mac** it uses `F_FULLFSYNC`, which empties the drive's own cache as well. Plain `fsync` doesn't.
- **If the disk can't take it,** Save makes an error, even though the file may be there, since waiting is what was asked for.
- **Save no longer makes the folder** for a message that `format=pem` can't write. It used to be made before the message was looked at.

What it costs for each 2 KB save, over the same save without it:

| | Overwriting | Adding a line |
|---|---|---|
| Raspberry Pi 4, SD card | 11 ms | 3.5 ms |
| Mac, SSD | 37 ms | 19 ms |

The Mac is the slower of the two because `F_FULLFSYNC` waits for the drive itself. `strace` on the Pi showed the flushes in the order above, and nothing skipped.

## As built: the files Meep writes itself

Written later on 1 January 2027, on the branch `whole-files-writers` from `main` at 630c786. These four wrote over their files where they were, and now use `WholeFile` too, through `WriteTextAsync`, which takes the text:

- **A running pipeline's file** (`DaemonApi.cs`), when a client edits a pipeline that isn't in a Git repository (Q124). It waits for the disk (Q1018).
- **The files `meep pin` pins** (`Pinning.cs`): the pipeline and each file it includes. It waits for the disk too.
- **A pipeline's lock file** (`PluginLock.cs`).
- **The list of NuGet feeds** (`NuGetFeeds.cs`).

`WholeFile` has no synchronous form. The last three weren't async, but everything that calls them is, so they are now: `PluginLock.SaveAsync` and `NuGetFeeds.SaveAsync` in place of `Save`.

Two things changed for an edit that's been made to the running pipeline but isn't in its file yet:

- **It's saved even if the client goes.** Going away used to cancel the write. The pipeline ran on with the edit, its file didn't have it, and nothing said so. An edit that's committed to Git was already finished whatever the client did.
- **If it can't be saved, the client is told why,** in `NotSaved`, as when a commit can't be made, and a reload warns before undoing it (Q120). It used to get an empty error 500, though the edit was running.

**A watched pipeline** (`meep start --watch`, `meep run --watch`) behaves as it did. `PipelineWatcher` watches the folder and looks only at the names of the pipeline's own files, so it never sees the temporary file. The rename counts as one change, and the daemon's own edit, read again, changes nothing. A file that's been replaced goes on being watched. A pipeline that's a symbolic link keeps its link, and `--watch` sees a change to the file it leads to (next section).

The tests, in `WholeFileWritersTests.cs`, hold the old file open while each writer runs. It must still hold its old text afterwards, which is what being killed part-way would have left. They pass on a Mac and on a Raspberry Pi 4, where file changes are reported differently.

**Q1018. Should Meep wait for the disk when it writes over a pipeline's file?** The file can be the only copy of someone's work, and the daemon tells the client that the edit is written. Waiting means a power cut just after can't lose it or leave it cut short. It adds about 11 ms on a Raspberry Pi 4's SD card and 37 ms on a Mac, for something a person does now and then. The lock file and the feeds don't wait: Meep writes the lock file again if it's lost, and a feed is one command to add again. *Recommendation: as built, waiting for an edit and for `meep pin`, and not for the other two.*

**Answer:** As built.

## As built: watching through links

Written on 1 January 2027, on the branch `watch-linked-files` from `main` at 9ea2084. `--watch` used to look only in the folder a file's path is in. If `greenhouse.meep` was a link to `kept/greenhouse.meep`, an editor that saved the real file changed nothing in the link's folder, so nothing reloaded. The same went for a file the pipeline includes, or a template it renders.

`PipelineWatcher` now watches every file a path goes through, which `RealPaths.Trail` gives: the path itself, each link it leads to in turn, and the real file at the end.

- **A save is still one reload,** whether it's made to the real file or through the link, and whether the file is replaced or written over. All the folders share one wait for the files to settle.
- **Pointing a link elsewhere is a change too,** wherever in the chain the link is. After the reload, the new file is watched and the old one isn't.
- **A file that isn't a link** is watched as before, in its own folder alone.
- **A name in another case than on disk is watched too,** on a Mac, as is one whose accents are written another way. `meep run --watch TICKER.meep` ran `ticker.meep`, but never reloaded it, since the system reports the name on disk and the two were compared exactly. They're now compared as `meep mark` compares paths, with `RealPaths.Comparable`, which was in `Marks`.
- **A linked folder is followed, but not watched for being pointed elsewhere** (Q1019).

The tests are in `PipelineWatcherTests.cs`. They pass on a Mac and on a Raspberry Pi 4.

**Q1019. Should `--watch` notice a linked folder being pointed elsewhere?** If `current` is a link to `releases/41` and the pipeline is `current/greenhouse.meep`, pointing `current` at `releases/42` changes which file the path leads to, and nothing reloads until that file changes or you run `meep reload`. To notice it, Meep would have to watch the folder that `current` is in. That's cheap on Linux, but macOS reports every change beneath a watched folder, at any depth, so a link in the home folder would have Meep told of every file written anywhere in it. *Recommendation: as built. A script that points the folder elsewhere can run `meep reload` afterwards. If it's wanted for deployments, it could be for Linux alone.*

**Answer:** As built.

## Left for later

- The vault, the trust store, marks, saved state and a few others have their own versions of writing and renaming, which work, and could use `WholeFile` if they're being changed anyway.
- `meep daemon install` still writes the service file over the old one. Running it again puts it right.
- Signing a plugin writes its list and signature the same way. A plugin with either cut short is refused, and signing it again puts it right.
