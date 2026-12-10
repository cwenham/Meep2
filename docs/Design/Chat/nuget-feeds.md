# NuGet feeds other than nuget.org

Written 10 December 2026, on the branch `claude/writing-plugins-tutorial-099489` from `main` at 2dc1863, while writing [writing-plugins.md](../../writing-plugins.md). Questions are numbered from Q620, leaving Q587 to Q619 to the merging step, whose worktree is at Q604 and still asking. As for recent steps, I've built to my recommendation on each question, and I'll change it to your answer. Please answer inline.

## The problem

`#plugin nuget:Id 1.0.0` installs from nuget.org and nowhere else. `PluginOptions.NuGetSources` takes a list of feeds, URLs of v3 feeds or folders of packages, but only the tests set it: neither `meep run` nor the daemon has a way to. So a plugin's author can't try a package from a folder before pushing it, and a team can't keep its plugins on a feed of its own.

## What was built

- **The list of feeds is a file**, `~/.meep/nuget-feeds` (or `nuget-feeds` in `MEEP_HOME`), one feed to a line, in the order they're searched (Q620). Without the file, the list is nuget.org alone, as before.
- **`MEEP_NUGET_FEEDS`**, feeds separated by `;`, is used in place of the file when it's set, for CI and one-off runs (your answer to Q620). It takes the same feeds, and `nuget.org` as a word; a relative folder is found from where Meep runs. `meep feeds list` shows its feeds and says where they come from, and `meep feeds add` and `remove` say that it's set, since a change to the file does nothing until it's unset.
- **`meep feeds add <url or folder>`, `meep feeds remove <feed>` and `meep feeds list`** change and show it, as `meep keys` does the keys you trust. `nuget.org` is a word for nuget.org's v3 address.
- **A feed added goes before nuget.org** (Q621), so a package your feed has is never taken from nuget.org instead. `meep feeds remove nuget.org` leaves your own feeds alone.
- **Feeds are `https://` addresses or folders** (Q622). `http://` is refused, except to this machine (`localhost`, `127.0.0.1`, `::1`). A folder is stored as its full path; `~` is expanded, and a relative path is made full from where the command runs. A line in the file Meep can't use makes NuGet plugins fail to install, saying which line, rather than being skipped.
- **The file is read each time a plugin is installed**, so the daemon and a `--watch` run use a feed added while they run. It's in Meep's own folder, which no pipeline may write to, whatever its permissions, so a pipeline can't add a feed to its own daemon.
- **The cache doesn't depend on the feed.** A package installed once is used from the cache whichever feed it came from, as before. It's still checked against its signature, and its dependencies against the pipeline's lock file, so a feed that serves a different package under the same ID and version is caught on the next install from a pipeline with a lock file.

## Questions

**Q620.** Where the list of feeds is set.

- **A file in Meep's folder, `nuget-feeds`, changed with `meep feeds`.** `meep run`, the daemon and `meep lsp` read it alike, and pipelines can't write it.
- **An environment variable, `MEEP_NUGET_FEEDS`.** Easy in CI, awkward for a daemon under systemd or launchd, and easy to set in one shell and not another.
- **NuGet's own `nuget.config`**, as `dotnet` reads it. People have one already, but it holds the feeds a developer uses for every project, often with credentials, and Meep would install plugins from whatever it lists.
- **A setting in the daemon's `daemon.meep`.** `meep run` doesn't read it.

The first. It's how the keys you trust are kept (`allowed_signers`), and Meep's folder is already out of reach of pipelines (Q321). An environment variable could be added later for CI, overriding the file, if it's wanted.

**Answer:** Keep the first as built, but also add the `MEEP_NUGET_FEEDS` environment variable now, too.

**Q621.** Where a feed goes in the list.

- **Before nuget.org.** NuGet takes a package from the first feed with a version that fits, so a feed listed after nuget.org would lose any package nuget.org also has. Someone could publish a package on nuget.org under the name of one of your private dependencies and have it installed instead ("dependency confusion").
- **After nuget.org,** as `nuget.config` usually lists them.
- **A mapping of package IDs to feeds,** as NuGet's package source mapping does. Exact, but more to set up and explain than a plugin's author should need.

The first. The plugin itself must be signed by a key you trust wherever it comes from, but its dependencies aren't signed: they're trusted by the lock file, from the first install on. Putting your feeds first keeps that first install from reaching nuget.org for a package your feed has.

**Answer:** The first.

**Q622.** Which feeds are allowed.

- **`https://` addresses and folders, and `http://` only to this machine.** Dependencies aren't signed, so one fetched over plain HTTP could be changed on the way the first time it's installed.
- **Anything NuGet accepts,** with a warning for `http://`.

The first. A local test feed on `http://localhost:5555` still works.

**Answer:** The first.

**Q623.** Whether a `#plugin` line can name its feed, as in `#plugin nuget:Meep.Dice 1.2.0 from https://…`.

- **Not now.** The feeds are the machine's, set by whoever runs Meep there.
- **Yes,** searched before the machine's feeds. A pipeline would carry everything needed to install it, but a pipeline from a URL would choose where its plugin's dependencies come from.

The first. It can come later, if pipelines shared between machines need it, and then probably only for pipelines on this machine or pinned by their SHA.

**Answer:** The first for now.

**Q624.** Feeds that need signing in, such as GitHub Packages or Azure Artifacts.

- **Not now:** say in the guide to sync such a feed into a folder and add the folder.
- **Read credentials from NuGet's `nuget.config`** for a feed whose address it lists.
- **Keep credentials in Meep's folder,** beside the list.

The first, for now. A token for a private feed is a secret, and Meep should decide where secrets live once rather than for this alone. Noted in [ToDo.md](../ToDo.md).

**Answer:** The first for now. The problem of secrets storage needs to be addressed separately first, since it'll be used in lots of places.

## What's left

- Q623 and Q624, which wait: Q624 on deciding where Meep keeps secrets, which many things will use.
