# Writing plugins

A guide for developers who want to add verbs to Meep without changing Meep itself: making a plugin, running it while you work on it, signing it, and sharing it so other people's pipelines can use it. It's written against Meep as it stands on 10 December 2026.

How to write the verbs inside a plugin (base classes, parameters, messages, errors, permissions, state) is in [writing-verbs.md](writing-verbs.md). This guide covers everything around them.

## The words

- **A plugin** is a .NET class library that Meep loads into its own process. It can give pipelines verbs, message types and library books.
- **A `#plugin` line** in a pipeline names a plugin the pipeline needs, and where to get it.
- **The plugin's name** is how a pipeline reaches its verbs when two plugins share one, as in `Dice.Roll`. It's the last part of the assembly's name (`Meep.Dice` is `Dice`), unless the `#plugin` line gives another with `as`.
- **The cache** is `~/.meep/plugins` (or `plugins` in `MEEP_HOME`), where Meep keeps plugins it downloaded.
- **The keys you trust** are SSH public keys in `~/.meep/allowed_signers`. Meep loads a signed plugin only if one of them signed it.

## A first plugin

This plugin rolls dice. It has one verb, `Roll`, one message type, `Rolled`, and a book of dice for `Enumerate`.

Make a class library beside your clone of Meep:

```bash
dotnet new classlib -n Meep.Dice -f net11.0
```

Replace `Meep.Dice.csproj` with:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <Version>1.0.0</Version>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
  </PropertyGroup>
  <ItemGroup>
    <!-- Meep provides the SDK when it loads the plugin, so it isn't copied beside it. -->
    <ProjectReference Include="..\Meep2\src\Meep2.SDK\Meep2.SDK.csproj" Private="false" PrivateAssets="all" />
  </ItemGroup>
</Project>
```

`Private="false"` keeps `Meep2.SDK.dll` out of the build output, and `PrivateAssets="all"` keeps a NuGet package of the plugin from depending on a `Meep2.SDK` package. A copy beside the plugin would be ignored anyway, since Meep always gives a plugin its own SDK so that the plugin's `Message` is Meep's, but it's dead weight in everything you ship. (`dotnet publish` still copies the SDK's own dependencies, such as `System.IO.Hashing.dll`. They're harmless.)

Delete `Class1.cs` and add `Roll.cs`:

```csharp
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep.Dice;

/// <summary>The result of a roll.</summary>
/// <param name="Dice">The dice rolled, as written, such as 2d6.</param>
/// <param name="Faces">What each die came up.</param>
/// <param name="Total">The faces added up.</param>
public sealed record Rolled(string Dice, IReadOnlyList<int> Faces, int Total) : Message, IHasText
{
    /// <summary>The roll as text, such as "2d6: 3 + 5 = 8".</summary>
    public string Text => $"{Dice}: {string.Join(" + ", Faces)} = {Total}";
}

/// <summary>Rolls dice for each message it receives, as in Roll "2d6".</summary>
[Verb("Roll")]
[Emits(typeof(Rolled))]
public sealed class Roll(RollParameters parameters) : AInflection<Message>
{
    private readonly Random _random = parameters.Seed is { } seed ? new Random(seed) : new Random();

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = parameters.Dice.Evaluate(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }
        if (!DiceText.TryParse(text, out var count, out var sides))
        {
            context.EmitError($"{text} isn't dice. Write them as 2d6: how many, d, and how many sides.");
            return ValueTask.CompletedTask;
        }
        var faces = Enumerable.Range(0, count).Select(_ => _random.Next(1, sides + 1)).ToList();
        context.Emit(new Rolled(text, faces, faces.Sum()));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="Roll"/>.</summary>
public sealed record RollParameters
{
    /// <summary>The dice to roll, such as 2d6 or 1d20.</summary>
    [Positional]
    public required Computed<string> Dice { get; init; }

    /// <summary>Starts the dice from a seed, so they roll the same each run, for tests.</summary>
    public int? Seed { get; init; }
}

/// <summary>Reads dice written as 2d6.</summary>
public static class DiceText
{
    /// <summary>Whether <paramref name="text"/> is dice, and if so how many and how many sides, up to 100 of each.</summary>
    public static bool TryParse(string text, out int count, out int sides)
    {
        count = sides = 0;
        var parts = text.Trim().Split('d', 'D');
        return parts is [var c, var s]
            && int.TryParse(c.Length == 0 ? "1" : c, out count) && count is >= 1 and <= 100
            && int.TryParse(s, out sides) && sides is >= 2 and <= 100;
    }
}

/// <summary>The dice people roll, for Enumerate.</summary>
public static class Books
{
    /// <summary>Common dice.</summary>
    [LibraryBook("Dice")]
    public static readonly IReadOnlyList<string> Dice = ["1d4", "1d6", "1d8", "1d10", "1d12", "1d20"];
}
```

Build it:

```bash
dotnet build
```

Now a pipeline, `dice.meep`, beside the project:

```
#plugin "bin/Debug/net11.0/Meep.Dice.dll"

Interval 1s count=6
    Enumerate "Dice"
        Roll "{msg.Text}"
            WriteLine
```

And run it:

```bash
meep run --dev dice.meep
```

Meep warns that the plugin isn't signed, loads it anyway because of `--dev`, and prints a roll of each die. That's the whole loop of developing a plugin: build, run with `--dev`. The rest of this guide is about making it something other people can use.

## What a plugin can contain

Meep reads the plugin's assembly, its *main assembly*, when a pipeline names it, and takes from its public types:

| What | How Meep finds it | How a pipeline uses it |
|---|---|---|
| Verbs | Every public, non-abstract class with `[Verb]` that derives from one of the module base classes. | `Roll "2d6"`, or `Dice.Roll "2d6"` |
| Message types | Every public type deriving from `Message`, whether a verb declares it or not. | `Where msg is Rolled`, or `is Dice.Rolled` |
| Library books | Every public static field or property with `[LibraryBook]` whose type is a list of strings, a list of a record derived from `BookItem` (whose public properties become the items' fields, as `msg.Sides`), or a `Book` (a `ListBook<T>`, or a class of your own deriving from `Book<T>` that works its items out). | `Enumerate "Dice"`, `library['Dice'][0]`, or `"Dice.Dice"` |

Everything else in the assembly, public or not, is the plugin's own business. Meep doesn't look at other assemblies the plugin depends on, so verbs in a dependency don't become verbs: put them in the main assembly.

Keep helper types that pipelines shouldn't see `internal`, or at least out of the `Message` hierarchy: every public message type becomes a name `is` can test, and shows up in `meep lsp`'s completions.

## Names

A pipeline can use a plugin's verbs by their own names, as long as nothing else has the name:

- **A core verb keeps its name.** If your plugin has a `Fetch`, a pipeline's `Fetch` is still Meep's, and yours is `Dice.Fetch`. Avoid the core verbs' names; [verbs.md](verbs.md) lists them.
- **Two plugins sharing a name** must both be reached by the plugin's name. A pipeline that writes the bare name gets an error saying which plugins have it.
- **A plugin's name can't be one of its own verbs' names**, or another verb's. A `Meep.Roll` assembly with a `Roll` verb would be named `Roll`, which clashes, so the line needs `as`:

  ```
  #plugin "bin/Debug/net11.0/Meep.Roll.dll" as Dice
  ```

  The error says so, and suggests a name. It's easier to choose an assembly name that isn't a verb.

- **Plugin names are words** of letters, digits and `_`, starting with a letter or `_`.

The same rules hold for message types and books: a book two plugins share needs the plugin's name, as in `Enumerate "Dice.Dice"`.

## The #plugin line

A pipeline names each plugin it needs on a `#plugin` line, at the left margin, after `defaults` and `const` and before its modules, in the pipeline's own file (not in an `#include`d one). There are three forms, each of which can end with `as Name`:

```
#plugin "../Meep.Dice/bin/Debug/net11.0/Meep.Dice.dll"
#plugin github.com/someone/Meep.Dice 1.2.0 sha256:3f9a…
#plugin nuget:Meep.Dice 1.2.0
```

| Form | Where it comes from | What makes Meep trust it |
|---|---|---|
| `"path"` | This machine: a DLL, or a folder holding one. A relative path starts at the pipeline file's folder. | A signature by a key you trust, or `--dev`. |
| `github.com/owner/repo version sha256:…` | The asset `repo-version.zip` in the release tagged `vversion` (or `version`). | The SHA-256 the line pins. A signature is optional. |
| `nuget:Id version [sha256:…]` | The package from nuget.org, or [another feed](#other-feeds), with its dependencies. | A signature by a key you trust, always. The SHA is optional. |

Meep downloads a GitHub or NuGet plugin the first time a pipeline needs it, keeps it in the cache, and checks it again each time it loads.

When the path is a folder, Meep picks the main assembly as the one its `.deps.json` names (which `dotnet build` and `dotnet publish` write), or else the DLL named like the folder, or else the only DLL there.

## While you develop

### Run with --dev

`--dev` turns on developer mode: plugins on this machine load without a signature, with a warning. It doesn't change anything else. A GitHub plugin still needs its SHA, and a NuGet plugin its signature.

```bash
meep run --dev --watch dice.meep
```

`--watch` changes the running pipeline when you save its file. A daemon takes `--dev` too, for the pipelines you start on it:

```bash
meep start --dev --watch dice.meep
```

### Rebuild with a new version

Meep tells loaded plugins apart by the path of their main assembly and their version. Once a plugin is loaded, a pipeline reloaded while the version is the same shares the copy already loaded, so it keeps the old build, and Meep warns:

> Meep.Dice.dll has been rebuilt since it was loaded, but its version is still 1.0.0, so pipelines keep the build they loaded. Give it a new version to load the new build.

So while you work on a plugin under `--watch` or a daemon, bump the version as you rebuild. A suffix is enough:

```bash
dotnet build -p:Version=1.0.0-dev.7
```

Then save the pipeline, or `touch` it, and Meep loads the new build and replaces the plugin's modules. A plain `meep run` starts afresh each time, so it always loads what's on disk.

### See your verbs in the editor

`meep lsp` checks a pipeline's verbs, parameters and expressions as you type, plugins' included. It only loads plugins that `meep run` would trust without `--dev`, so opening a file never runs code you haven't trusted: an unsigned plugin on this machine is reported on its `#plugin` line, and the rest of the file is only parsed. To see your verbs in the editor while you work, sign your builds (below) and trust your own key; it takes a second.

The editor's hovers and the verb catalogue (`meep/verbs`) show each verb's and parameter's summary from the plugin's XML documentation, so keep `<GenerateDocumentationFile>` on and write the comments for pipeline writers. They show the file and line of each class too, from the `.pdb` beside the plugin (or `<DebugType>embedded</DebugType>`). For a repository on GitHub, SourceLink puts an address for each file in the symbols, so the catalogue can point to it from any machine.

### Test it

Write tests as Meep's own are written: register your verbs on a `ModuleRegistry` and run Meeplang text through it. [writing-verbs.md](writing-verbs.md#testing) shows how, and what's worth testing.

In a test project of your own, reference the plugin project and `Meep2.Meeplang` and `Meep2.Runtime`, and add the plugin's verbs with `AddPlugin`, so they're registered the way Meep will register them, names and all:

```csharp
var registry = new ModuleRegistry()
    .AddAssembly(CoreModules.Assembly)
    .AddPlugin("Dice", typeof(Roll).Assembly);
```

Use `Seed` (or a parameter like it) for anything random, and the context's `Time` for anything to do with time, so a test can run the verb under a fake clock.

To test the plugin as it will really load, signature and all, sign a published copy and run a pipeline against it with `meep run` (no `--dev`), as `PluginTests.cs` in Meep's own tests does.

## Signing

A signature says who made a plugin, and that its files haven't changed since. It's two files that travel inside the plugin:

- `meep-files.txt`, listing each file with its SHA-256, as `shasum -a 256` writes it;
- `meep-files.txt.sig`, an SSH signature of that list, made with `ssh-keygen -Y sign -n meep-plugin`.

Because they travel inside, a signature works the same for a folder, a GitHub zip and a NuGet package.

### Sign with meep sign

Publish the plugin to a folder, then sign the folder with your SSH key:

```bash
dotnet publish -c Release -o publish
```

```bash
meep sign publish --key ~/.ssh/id_ed25519
```

Without `--key`, `meep sign` uses the first of `~/.ssh/id_ed25519`, `id_ecdsa` and `id_rsa` that's there. If you have none, make one with `ssh-keygen -t ed25519`. It runs `ssh-keygen`, so a key with a passphrase or in an agent works as it would for Git.

It lists every file in the folder and below, except hidden ones (starting with `.`), and tells you the key's fingerprint and how other people can trust it.

Sign last: a file changed, added or removed after signing makes the plugin fail to load, saying which. Sign again after every build you share.

### Trust your own key

Meep only loads a signed plugin if it trusts the key, and that includes yours:

```bash
meep keys trust me ~/.ssh/id_ed25519.pub
```

Now the published folder loads without `--dev`:

```
#plugin "publish"
```

`meep keys list` shows the keys you trust. They're kept in `~/.meep/allowed_signers`, in the form `ssh-keygen -Y verify` reads, so you can also edit it by hand or check a signature with `ssh-keygen` yourself.

### How people trust you

People who use your plugin trust your key once, and then every plugin you sign:

```bash
meep keys trust github:someone
```

That reads the keys on the GitHub account `someone`, from `github.com/someone.keys`. If your signing key is on your GitHub account, that's all they need. Otherwise, publish your `.pub` file and they can trust it from that, or from its text:

```bash
meep keys trust someone ssh-ed25519 AAAAC3Nza…
```

Say in your README which key you sign with, by its fingerprint, so people can check what they're trusting.

## Sharing a plugin

Pick one of three ways. The table in [The #plugin line](#the-plugin-line) says what each asks of the person using it.

### As a folder

The simplest: give people the signed `publish` folder, on a share, in a repository, however they'll get it. They put it somewhere, trust your key, and write:

```
#plugin "/opt/meep-plugins/Meep.Dice"
```

Meep uses the folder where it is, and checks the signature each time it loads.

### As a GitHub release

A GitHub plugin is a zip of the published folder, attached to a release. Its `#plugin` line pins the zip's SHA-256, so it's trusted because the pipeline says exactly which zip it wants, and needn't be signed. Signing it anyway lets Meep record who made it, and catches a zip that doesn't match its list.

1. Publish and sign:

   ```bash
   dotnet publish -c Release -o publish -p:Version=1.2.0
   ```

   ```bash
   meep sign publish
   ```

2. Zip the folder's contents, not the folder itself: Meep looks for the main assembly at the top of the zip. Name it after the repository and the version, exactly as the `#plugin` line will write them:

   ```bash
   cd publish && zip -r ../Meep.Dice-1.2.0.zip . && cd ..
   ```

3. Make a release tagged `v1.2.0` (or `1.2.0`) in `github.com/someone/Meep.Dice`, and attach the zip. With the GitHub CLI:

   ```bash
   gh release create v1.2.0 Meep.Dice-1.2.0.zip
   ```

4. Give people the line, with the zip's SHA-256:

   ```bash
   shasum -a 256 Meep.Dice-1.2.0.zip
   ```

   ```
   #plugin github.com/someone/Meep.Dice 1.2.0 sha256:3f9a…
   ```

Don't replace a release's zip once people use it: the SHA won't match, and their pipelines will refuse it, saying the release has changed. Make a new version instead.

Meep downloads the zip only once. It checks the cached copy's files against what it downloaded each time it loads, and downloads it again if any has changed.

### As a NuGet package

A NuGet plugin comes with its dependencies, which Meep fetches from the same feed, so it's the way to share a plugin that uses other packages. Its signature goes inside the package, beside the assembly in `lib/net11.0`. A NuGet plugin must always be signed by a key the user trusts, since its line needn't pin anything.

The package ID should be the main assembly's name, `Meep.Dice` for `Meep.Dice.dll`; Meep finds the main assembly by it.

The signature covers the plugin's own files, the ones in its package's `lib/net11.0`; its dependencies come in packages of their own, recorded in a lock file (below). So sign the build output for those files alone, then pack them with the signature. Add to the project:

```xml
<ItemGroup>
  <!-- The signature meep sign writes, packed beside the assembly. -->
  <None Include="$(OutputPath)meep-files.txt;$(OutputPath)meep-files.txt.sig"
        Pack="true" PackagePath="lib/$(TargetFramework)" Visible="false" />
</ItemGroup>
```

Then build, sign what goes in `lib/net11.0` (the assembly, and its XML documentation if you generate it), and pack without building again:

```bash
dotnet build -c Release -p:Version=1.2.0
```

```bash
meep sign bin/Release/net11.0/Meep.Dice.dll bin/Release/net11.0/Meep.Dice.xml
```

```bash
dotnet pack -c Release --no-build -p:Version=1.2.0
```

Given files rather than a folder, `meep sign` lists only those, and writes the list and signature into their folder. `dotnet pack` refuses to pack until they're there, which stops an unsigned package going out by mistake. Check the package holds all four files under `lib/net11.0` (a `.nupkg` is a zip), and push it:

```bash
dotnet nuget push bin/Release/Meep.Dice.1.2.0.nupkg --source https://api.nuget.org/v3/index.json --api-key …
```

People write:

```
#plugin nuget:Meep.Dice 1.2.0
```

or pin the package's SHA-256 too, with `sha256:…` after the version.

#### Other feeds

Meep installs NuGet plugins from nuget.org unless told otherwise. To try a package before pushing it, or to keep plugins on a feed of your own, add the feed with `meep feeds`. A folder of `.nupkg` files is a feed, so the folder `dotnet pack` wrote to will do:

```bash
meep feeds add bin/Release
```

```bash
meep feeds list
```

```
1. /Users/you/src/Meep.Dice/bin/Release
2. https://api.nuget.org/v3/index.json
```

A feed is a folder, an `https://` address of a v3 feed, or an `http://` address on this machine (`localhost`), for a test server. Plain `http://` elsewhere is refused, since a dependency could be changed on its way.

Meep searches the feeds in order and takes a package from the first that has a version that fits. `meep feeds add` puts a feed before nuget.org, so a package your feed has is never taken from nuget.org instead, even if someone publishes one there under the same name. `meep feeds remove nuget.org` stops using nuget.org at all, for a machine that should only install from your own feed. The list is kept in `~/.meep/nuget-feeds` (or `MEEP_HOME`), which no pipeline can write to. `meep run` and the daemon read it each time they install a plugin, so a feed added while the daemon runs is used at once.

To use other feeds for one run, or in CI, set `MEEP_NUGET_FEEDS` to feeds separated by `;`. It's used in place of the list while it's set:

```bash
MEEP_NUGET_FEEDS="$PWD/bin/Release;nuget.org" meep run dice.meep
```

The feeds are the machine's, not the pipeline's: someone using your plugin from a feed of your own adds the feed on their machine too. Feeds that need signing in, such as GitHub Packages, aren't supported yet; sync one into a folder and add the folder.

Meep keeps a package in its cache once it's installed, whichever feed it came from. While trying a package from a folder, give each build a new version, as for a plugin on this machine.

#### Dependencies and the lock file

Meep resolves a NuGet plugin's dependencies as NuGet does, from the same feeds, picking the lowest version each one allows, and unpacks their `net11.0` assemblies (or the nearest framework's) beside the plugin. It leaves out packages Meep or .NET provide: `Meep2.SDK`, `Meep2.Modules`, and .NET's own.

The first time a pipeline file installs a NuGet plugin, Meep writes every package it installed, with its version and SHA-256, into a lock file beside the pipeline, `name.meep.lock`. After that it refuses any that differ, so a dependency can't change under a pipeline unnoticed. Tell people to commit the lock file with the pipeline. To take a change on purpose, they delete the plugin's lines from the lock file and run the pipeline again.

So publishing a new version of a package your plugin depends on doesn't reach your users. A new version of your plugin, with the new dependency, does.

## Versions

Give every build you share a new version, and never change what a version means once it's out:

- A GitHub release's zip is pinned by its SHA.
- A NuGet package can't be replaced on nuget.org, and the lock file would refuse it if it could.
- A plugin on this machine is told apart from its other builds by its version, as [above](#rebuild-with-a-new-version).

Meep reads the version from the assembly's informational version (without any `+` build metadata), so `<Version>` in the project, or `-p:Version=` on the command line, sets it for all three.

Breaking a pipeline is easy: renaming a verb, a parameter, a message type or a message's property breaks every pipeline that uses it. Treat those as you would a library's public API, and bump the major version when you change them.

## How a plugin runs

A few things about how Meep loads plugins are worth knowing when writing one.

**Its own load context.** Each plugin loads into a .NET load context of its own. It shares `Meep2.SDK`, `Meep2.Modules` and .NET's own assemblies with Meep, so its messages are Meep's `Message`, and it can use the core message types such as `JsonMessage` or `HttpResponse`. Everything else comes from the plugin's own folder, so two plugins can use different versions of a library. Native libraries are found through the `.deps.json`, so include it.

**Loaded once, shared.** A plugin loads the first time a pipeline needs it, and every pipeline in the process that names the same plugin and version shares the one copy. Static fields are shared between those pipelines too; keep per-pipeline state in the module, or in the context's `Shared` dictionary, whose keys you should start with your plugin's name.

**Answering a request.** A plugin that serves a protocol with replies, such as MCP or a chat webhook, emits each request with a `Lease` that also implements `IReplyLease`, and the pipeline answers it with an ordinary `Send`. The lease owns the protocol's envelope; the pipeline needs no special reply verb. The lease's `Exit` says where its client is, which decides how sensitive a reply may be: give `Exit.ToClient`, or every reply from `compromising` up is refused. See [writing-verbs.md's Leases](writing-verbs.md#leases).

**Acknowledging and confirming.** A plugin for a queue or broker adds no `Ack` or `Confirm` of its own. Its Listen emits each message with a lease that also implements `IAckLease`, which the core `Ack` settles; its Send takes the receipt with `context.DeferReceipt()` and settles it when the broker confirms, which the core `Confirm` waits for. See [writing-verbs.md's Leases](writing-verbs.md#leases) and [Receipts](writing-verbs.md#receipts-telling-confirm-a-send-has-worked).

**Secrets.** A plugin that needs an API key asks `context.ReadSecretAsync(new SecretName("deepseek"), message, writtenInFull: true, cancellationToken)` and disposes the lease. It checks `meep.secrets.read` against the message, then the host opens `~/.meep/secrets` on the first read and checks the secret's allow-list against the pipeline and the plugin. A `plugin:` entry matches only a copy of the plugin signed by a key in `allowed_signers`, so one loaded unsigned with `--dev` is allowed by its pipeline's name instead (Q674). Never put the value in a message, a parameter or a log; see [writing-verbs.md's Secrets](writing-verbs.md#secrets).

**Settings.** `context.MeepFolder` is Meep's folder, `~/.meep` or `MEEP_HOME`, where a plugin reads its settings from `settings/<plugin>.json`. The host decides the folder, so a plugin doesn't guess a home directory or a path rule. The file is private to the user and holds names, never secret values.

**Unloaded when done.** Once the last pipeline using a plugin is finished with it, Meep unloads it. .NET only lets an assembly go once nothing refers to its types, so a static cache, a background thread, a timer or an event handler you registered with something outside the plugin can keep it loaded for good. Stop and release them in the module's `Dispose` or `DisposeAsync`.

**Trusted code.** A plugin runs in Meep's own process, with everything the process can do. That's why it must be signed or pinned. The permissions in [writing-verbs.md](writing-verbs.md#permissions) still apply to its verbs: declare `[RequiresPermission]`, check files and endpoints through the context, mark text from outside with `[Untrusted]`. Nothing forces a plugin to, but they tell the person running it what it touches, and let their pipelines' permissions mean what they say. A plugin can't vouch for anything: only the runtime makes a `VerifiedMessage` or a `ConnectionProof`. Don't try to get round that with reflection.

**Small machines.** Meep may run on a Raspberry Pi with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, where .NET doesn't load ICU. Text sorted with the default comparer then comes out in character-code order, so sort with `StringComparer.Ordinal` or `OrdinalIgnoreCase` for the same order everywhere. Keep in mind too that some Pis run .NET without ReadyToRun code, so a plugin's start-up cost is JIT time there; a plugin that does a lot at load (a large book built eagerly, say) shows it most on them. Books are read when a pipeline names them, so build a large one lazily.

## When it won't load

Meep reports a plugin that won't load on its `#plugin` line, and the pipeline doesn't start. The usual reasons:

| Meep says | What to do |
|---|---|
| `… isn't signed` … `needs signing with meep sign, unless meep runs in developer mode` | Run with `--dev`, or sign it and trust your key. |
| `… is signed with the key SHA256:…, which isn't one you trust` | `meep keys trust` the author's key, having checked its fingerprint. |
| `…'s X has changed since it was signed`, `… has X, which its signature doesn't cover`, `… is missing X` | A file changed after `meep sign`. Sign last, after anything that writes to the folder. |
| `… is signed for …, not for Meep plugins` | It was signed with another `-n` namespace. Use `meep sign`, or `ssh-keygen -Y sign -n meep-plugin`. |
| `Couldn't tell which assembly is …'s own` | Include the `.deps.json`, or name the assembly after the repository or package. |
| `Couldn't find X.zip in the vN release` | The zip's name must be `repo-version.zip`, exactly as the line writes the repository, in a release tagged `vversion` or `version`. |
| `… has the SHA-256 …, but the #plugin line says …` | The release or package changed, or the line has the wrong SHA. |
| `… installed packages that differ from name.meep.lock` | A dependency changed. If that's expected, delete the plugin's lines from the lock file. |
| `… has nothing for .NET 11 in its lib folder` | The package needs a `lib/net11.0` folder: target `net11.0`. |
| `… can't be called X: X is a verb's name` | Give the plugin another name with `as`. |
| `… has been rebuilt since it was loaded, but its version is still …` | A warning: bump the version to load the new build. |
| `… isn't in Meep's cache, and plugins aren't downloaded while editing` | From `meep lsp`: run the pipeline once to install it. |
| `Couldn't find Id version on …` | No feed has that version. `meep feeds list` shows where Meep looked; add the feed that has it. |
| `Line N of …/nuget-feeds isn't a feed Meep can use` | Remove the line with `meep feeds remove`, and add the feed again with `meep feeds add`. |

See also [troubleshooting.md](troubleshooting.md).

## Checklist

Before sharing a plugin:

- [ ] It targets `net11.0` and references `Meep2.SDK` with `Private="false" PrivateAssets="all"`.
- [ ] Its assembly name isn't a verb's name, core or its own, and its verbs avoid the core verbs' names.
- [ ] Its verbs meet [writing-verbs.md's checklist](writing-verbs.md#checklist).
- [ ] Only what pipelines should see is public: verbs, their parameters, message types, books.
- [ ] XML documentation on, and written for pipeline writers; the `.pdb` shipped or embedded.
- [ ] Nothing static that outlives its pipelines: timers, threads and handlers stopped in `Dispose`.
- [ ] A new version for this build.
- [ ] Signed last, with a key whose fingerprint your README gives.
- [ ] Loaded once without `--dev`, from what you're about to share, by a pipeline that uses each verb.
- [ ] For GitHub: the zip named `repo-version.zip`, holding the folder's contents, in a release tagged `vversion`, and the `#plugin` line with its SHA in your README.
- [ ] For NuGet: the package ID the assembly's name, and `meep-files.txt` and its `.sig` in `lib/net11.0`.
