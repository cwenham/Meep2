using System.Runtime.Versioning;
using System.Text;
using Meep2.Cli;
using Meep2.Client;
using Meep2.Daemon;
using Meep2.Meeplang.Editing;
using Meep2.Plugins;
using Meep2.Shared;
using Meep2.Tests.Support;
using static System.IO.UnixFileMode;

namespace Meep2.Tests;

/// <summary>
/// The files Meep writes besides a pipeline's own, each replaced whole (whole-files.md): a running pipeline's file when
/// it's edited through the daemon, the files <c>meep pin</c> pins, a pipeline's lock file and the list of NuGet feeds.
/// </summary>
public class WholeFileWritersTests
{
    // Not what a new file is given, so that a file made afresh shows.
    private const UnixFileMode Shared = UserRead | UserWrite | GroupRead | OtherExecute;

    private const string Ticker = """
        // Ticks, written out.
        Interval 20ms
            WriteLine "tick {msg.Count}"
        """;

    private static readonly EditRequest s_tock = new([new EditItem("WriteLine", "set", null, "\"tock {msg.Count}\"")]);

    private static async Task<(int Code, string Output, string Error)> Cli(PluginOptions options, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Wait.For(MeepCommand.RunAsync(args, output, error, options, CancellationToken.None));
        return (code, output.ToString(), error.ToString());
    }

    // Puts a file in a folder of its own, with a link to it where it was, as people keep their files in one place.
    private static string Linked(string path)
    {
        var kept = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "kept")).FullName, Path.GetFileName(path));
        File.Move(path, kept);
        File.CreateSymbolicLink(path, Path.Combine("kept", Path.GetFileName(path)));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(kept, Shared);
        return kept;
    }

    private static async Task IsStillLinked(string path, string kept)
    {
        await Assert.That(new FileInfo(path).LinkTarget).IsEqualTo(Path.Combine("kept", Path.GetFileName(path)));
        await Assert.That(new FileInfo(kept).LinkTarget).IsNull();
        if (!OperatingSystem.IsWindows())
            await Assert.That(File.GetUnixFileMode(kept)).IsEqualTo(Shared);
    }

    // ---- The text itself ----

    [Test]
    public async Task Text_is_written_as_utf8_with_no_byte_order_mark()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "note.md");

        await WholeFile.WriteTextAsync(path, WholeFileReaders.AsUsual, "naïve — ✓\n");

        await Assert.That(await File.ReadAllBytesAsync(path)).IsEquivalentTo(Encoding.UTF8.GetBytes("naïve — ✓\n"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Text_that_cant_be_written_leaves_what_was_there()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("note.md", "before");

        await Assert.That(async () => await WholeFile.WriteTextAsync(path, WholeFileReaders.AsUsual, "half a pair: \ud83d")).Throws<EncoderFallbackException>();

        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("before");
        await Assert.That(Directory.EnumerateFileSystemEntries(folder.Path).Count()).IsEqualTo(1);
    }

    // ---- A running pipeline's file, edited through the daemon ----

    [Test]
    public async Task An_edit_replaces_the_pipelines_file_and_keeps_a_link_to_it()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        var kept = Linked(file);
        await lab.Client.StartAsync(file);
        using var held = new HeldFile(file);

        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(result.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(kept)).IsEqualTo(Ticker.Replace("tick {", "tock {", StringComparison.Ordinal));
        await held.WasReplaced();
        await IsStillLinked(file, kept);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task An_edit_that_cant_be_written_says_so_and_a_reload_warns_before_undoing_it()
    {
        Skip.When(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Root may write anything.");
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        File.SetUnixFileMode(file, UserRead);
        await lab.Client.StartAsync(file);

        var result = await lab.Client.EditAsync("ticker", s_tock);
        var source = await lab.Client.SourceAsync("ticker");
        var warned = await Assert.That(async () => { await lab.Client.ReloadAsync("ticker"); }).Throws<DaemonException>();

        await Assert.That(result.Applied).IsTrue();
        await Assert.That(result.WrittenTo).IsNull();
        await Assert.That(result.NotSaved).IsEqualTo($"Couldn't write {file}: Access to the path '{file}' is denied.");
        await Assert.That(source.Edited).IsTrue();
        await Assert.That(warned!.Message).Contains("They weren't saved anywhere.");
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(Ticker);
    }

    // The daemon's own edit is a change to a file it watches, which it reads again and finds it has already.
    [Test]
    public async Task A_watched_pipeline_sees_its_own_edit_as_no_change_and_goes_on_being_watched()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file, developerMode: false, watch: true);

        await lab.Client.EditAsync("ticker", s_tock);
        await Wait.Until(() => lab.Output.ToString().Contains("tock ", StringComparison.Ordinal));
        await Task.Delay(4 * PipelineWatcher.Settle);
        var log = lab.Log.ToString();

        // The file it watches now is another one with the same name. On macOS, a change soon after another can be missed.
        var next = Ticker.Replace("tick {", "tack {", StringComparison.Ordinal);
        await Wait.Until(async () =>
        {
            await File.WriteAllTextAsync(file, next);
            await Task.Delay(1000);
            return lab.Output.ToString().Contains("tack ", StringComparison.Ordinal);
        });

        await Assert.That(log).Contains($"[ticker] wrote the edit to {file}");
        await Assert.That(log).DoesNotContain("reloaded"); // nor "couldn't be reloaded"
        await Assert.That(log).DoesNotContain("its file changed");
        await Assert.That(lab.Log.ToString()).Contains("[ticker] reloaded: replaced WriteLine #2");
    }

    [Test]
    public async Task A_watcher_reloads_once_for_a_file_replaced_and_never_for_the_temporary_one()
    {
        using var folder = new TemporaryFolder();
        var file = folder.Write("main.meep", "// 0\n");
        var read = new List<string>();
        using var watcher = new PipelineWatcher(
            file,
            "main",
            _ =>
            {
                lock (read)
                    read.Add(File.ReadAllText(file));
                return Task.FromResult(new LiveChange(false, null, [], []));
            },
            _ => { });
        List<string> Read()
        {
            lock (read)
                return [.. read];
        }

        // On macOS a watcher that has only just started can miss a change, or be told of one from before it did.
        await Wait.Until(async () =>
        {
            await File.AppendAllTextAsync(file, "// started\n");
            await Task.Delay(4 * PipelineWatcher.Settle);
            return Read().Count > 0;
        });
        await Task.Delay(4 * PipelineWatcher.Settle);
        var before = Read().Count;

        // The temporary file is there for longer than the files are given to settle, and written to all the while.
        await WholeFile.WriteAsync(file, WholeFileReaders.AsUsual, async (stream, cancel) =>
        {
            for (var i = 0; i < 6; i++)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"// {i}\n"), cancel);
                await stream.FlushAsync(cancel);
                await Task.Delay(PipelineWatcher.Settle / 2, cancel);
            }
            await Assert.That(Read().Count).IsEqualTo(before);
        }, waitForDisk: true);
        await Wait.Until(() => Read().Count > before);
        await Task.Delay(4 * PipelineWatcher.Settle);

        await Assert.That(Read().Skip(before)).IsEquivalentTo(["// 0\n// 1\n// 2\n// 3\n// 4\n// 5\n"]);
    }

    // ---- meep pin ----

    [Test]
    public async Task Pinning_replaces_each_file_and_keeps_links_to_them()
    {
        using var folder = new TemporaryFolder();
        folder.Write("deeper.meep", "const Word = \"tick\"\n");
        var shared = folder.Write("shared.meep", "#include \"deeper.meep\"\ntemplate Say\n    WriteLine \"{Word} {msg.Count}\"\n");
        var main = folder.Write("main.meep", "#include \"shared.meep\"\nInterval 10ms count=1\n    Say\n");
        var keptShared = Linked(shared);
        var keptMain = Linked(main);
        using var heldShared = new HeldFile(shared);
        using var heldMain = new HeldFile(main);
        var options = new PluginOptions { Home = Path.Combine(folder.Path, "home") };

        var pin = await Cli(options, "pin", main);
        var run = await Cli(options, "run", main);

        await Assert.That(pin.Output).StartsWith($"Pinned 2 includes of {main}.");
        await heldShared.WasReplaced();
        await heldMain.WasReplaced();
        await IsStillLinked(shared, keptShared);
        await IsStillLinked(main, keptMain);
        await Assert.That(run.Output).Contains("tick 1");
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task Pinning_a_file_that_may_not_be_written_says_so_and_leaves_it()
    {
        Skip.When(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Root may write anything.");
        using var folder = new TemporaryFolder();
        folder.Write("shared.meep", "const Word = \"tick\"\n");
        const string Text = "#include \"shared.meep\"\nInterval 10ms count=1\n";
        var main = folder.Write("main.meep", Text);
        File.SetUnixFileMode(main, UserRead);

        var pin = await Cli(new PluginOptions { Home = Path.Combine(folder.Path, "home") }, "pin", main);

        await Assert.That(pin.Code).IsEqualTo(1);
        await Assert.That(pin.Error.Trim()).IsEqualTo($"Access to the path '{main}' is denied.");
        await Assert.That(await File.ReadAllTextAsync(main)).IsEqualTo(Text);
    }

    // ---- The lock file ----

    [Test]
    public async Task A_plugin_added_to_the_lock_file_replaces_it_and_keeps_a_link_to_it()
    {
        using var lab = new PluginLab();
        lab.Options = lab.Options with { NuGetSources = [lab.SignedFeed()] };
        var other = $"nuget:Other 1.0.0\n  Other 1.0.0 sha256:{new string('0', 64)}\n";
        var file = Path.Combine(lab.Path, "shout.meep.lock");
        await File.WriteAllTextAsync(file, other);
        var kept = Linked(file);
        using var held = new HeldFile(file);

        var run = await lab.RunAsync("#plugin nuget:Meep2.TestPlugin 1.0.0\nInterval 10ms count=1\n    Shout \"tick\"\n", new PluginCatalog(), file: "shout.meep");

        await Assert.That(run.AllErrors).IsEmpty();
        await Assert.That(run.Warnings).IsEmpty();
        await held.WasReplaced();
        await IsStillLinked(file, kept);
        await Assert.That(await File.ReadAllTextAsync(file)).Contains("\nnuget:Meep2.TestPlugin 1.0.0\n  Meep2.TestPlugin 1.0.0 sha256:");
        await Assert.That(await File.ReadAllTextAsync(file)).EndsWith("\n" + other);
    }

    // ---- The list of NuGet feeds ----

    [Test]
    public async Task A_feed_added_or_removed_replaces_the_list_and_keeps_a_link_to_it()
    {
        using var lab = new PluginLab();
        var file = lab.Options.NuGetFeedsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, NuGetFeeds.NuGetOrg + "\n");
        var kept = Linked(file);

        using (var held = new HeldFile(file))
        {
            var added = await Cli(lab.Options, "feeds", "add", lab.Path);
            await Assert.That(added.Code).IsEqualTo(0);
            await held.WasReplaced();
        }
        await Assert.That(NuGetFeeds.Load(file).Feeds).IsEquivalentTo([lab.Path, NuGetFeeds.NuGetOrg], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        using (var held = new HeldFile(file))
        {
            var removed = await Cli(lab.Options, "feeds", "remove", lab.Path);
            await Assert.That(removed.Code).IsEqualTo(0);
            await held.WasReplaced();
        }
        await Assert.That(NuGetFeeds.Load(file).Feeds).IsEquivalentTo([NuGetFeeds.NuGetOrg]);
        await IsStillLinked(file, kept);
    }
}
