using Meep2.Cli;
using Meep2.Daemon;
using Meep2.Meeplang.Editing;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// What <c>--watch</c> sees when a pipeline, or a file it includes, is a symbolic link: changes to the file it leads to,
/// and to where it leads (whole-files.md).
/// </summary>
public class PipelineWatcherTests
{
    // Longer than the files are given to settle, and than macOS takes to tell of a change.
    private static readonly TimeSpan s_quiet = 4 * PipelineWatcher.Settle;

    // A pipeline's watcher, with what its file, and the one it includes if there is one, held at each reload.
    private sealed class Watched : IDisposable
    {
        private readonly List<string> _read = [];

        public Watched(string file, string? include = null)
        {
            Watcher = new PipelineWatcher(
                file,
                "main",
                _ =>
                {
                    var text = File.ReadAllText(file) + (include is null ? "" : File.ReadAllText(include));
                    lock (_read)
                        _read.Add(text);
                    return Task.FromResult(new LiveChange(false, null, [], []));
                },
                _ => { },
                () => include is null ? [] : [include]);
        }

        public PipelineWatcher Watcher { get; }

        public IReadOnlyList<string> Read
        {
            get
            {
                lock (_read)
                    return [.. _read];
            }
        }

        // Writes to a file until a reload has seen it, then waits for the last one: on macOS, a watcher that has only just
        // started can miss a change, or be told of one from before it did. Gives how many reloads there have been.
        public async Task<int> SeesChangesTo(string file)
        {
            var before = Read.Count;
            await Wait.Until(async () =>
            {
                await File.AppendAllTextAsync(file, "// seen\n");
                await Task.Delay(s_quiet);
                return Read.Count > before;
            });
            await Task.Delay(s_quiet);
            return Read.Count;
        }

        public void Dispose() => Watcher.Dispose();
    }

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Link(string path, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.CreateSymbolicLink(path, target);
        return path;
    }

    // Points a link elsewhere in one step, as `ln -sfn` does on Linux.
    private static void PointElsewhere(string link, string target) => File.Move(Link(link + ".new", target), link, overwrite: true);

    private static string FolderOf(string path) => Path.GetDirectoryName(path)!;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_save_to_the_file_a_link_leads_to_reloads_once(bool replaced)
    {
        using var folder = new TemporaryFolder();
        var real = Write(Path.Combine(folder.Path, "kept", "greenhouse.meep"), "// 0\n");
        var link = Link(Path.Combine(folder.Path, "greenhouse.meep"), Path.Combine("kept", "greenhouse.meep"));
        using var watched = new Watched(link);
        var before = await watched.SeesChangesTo(real);

        if (replaced)
            await WholeFile.WriteTextAsync(real, WholeFileReaders.AsUsual, "// saved\n");
        else
            await File.WriteAllTextAsync(real, "// saved\n");
        await Wait.Until(() => watched.Read.Count > before);
        await Task.Delay(s_quiet);

        await Assert.That(watched.Read.Skip(before)).IsEquivalentTo(["// saved\n"]);
    }

    [Test]
    public async Task A_save_through_the_link_reloads_once()
    {
        using var folder = new TemporaryFolder();
        Write(Path.Combine(folder.Path, "kept", "greenhouse.meep"), "// 0\n");
        var link = Link(Path.Combine(folder.Path, "greenhouse.meep"), Path.Combine("kept", "greenhouse.meep"));
        using var watched = new Watched(link);
        var before = await watched.SeesChangesTo(link);

        await WholeFile.WriteTextAsync(link, WholeFileReaders.AsUsual, "// saved\n");
        await Wait.Until(() => watched.Read.Count > before);
        await Task.Delay(s_quiet);

        await Assert.That(watched.Read.Skip(before)).IsEquivalentTo(["// saved\n"]);
    }

    [Test]
    public async Task A_change_to_the_file_an_included_link_leads_to_reloads()
    {
        using var folder = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        var main = folder.Write("main.meep", "// main\n");
        var real = elsewhere.Write("shared.meep", "// 0\n");
        var link = Link(Path.Combine(folder.Path, "shared.meep"), real);
        using var watched = new Watched(main, include: link);

        await watched.SeesChangesTo(real);

        await Assert.That(watched.Read[^1]).StartsWith("// main\n// 0\n// seen\n");
    }

    // The link, a link it leads to, and the file at the end, each in a folder of its own.
    [Test]
    [Arguments("greenhouse.meep")]
    [Arguments("links/second.meep")]
    public async Task Pointing_a_link_elsewhere_reloads_and_follows_the_new_file(string moved)
    {
        using var folder = new TemporaryFolder();
        var old = Write(Path.Combine(folder.Path, "old", "one.meep"), "// old\n");
        var next = Write(Path.Combine(folder.Path, "next", "two.meep"), "// next\n");
        Link(Path.Combine(folder.Path, "links", "second.meep"), Path.Combine("..", "old", "one.meep"));
        var link = Link(Path.Combine(folder.Path, "greenhouse.meep"), Path.Combine("links", "second.meep"));
        using var watched = new Watched(link);
        await watched.SeesChangesTo(old);

        PointElsewhere(Path.Combine(folder.Path, moved), next);
        await Wait.Until(() => watched.Read[^1].StartsWith("// next\n", StringComparison.Ordinal));
        await Wait.Until(() => !watched.Watcher.Folders.Contains(RealPaths.Of(FolderOf(old))));
        await Task.Delay(s_quiet);
        await watched.SeesChangesTo(next);

        await Assert.That(watched.Read[^1]).StartsWith("// next\n// seen\n");
        await Assert.That(watched.Watcher.Folders).Contains(RealPaths.Of(FolderOf(next)));
    }

    [Test]
    public async Task A_file_that_isnt_a_link_is_watched_in_its_own_folder_alone()
    {
        using var folder = new TemporaryFolder();
        var main = folder.Write("main.meep", "// main\n");

        using var watched = new Watched(main);

        await Assert.That(watched.Watcher.Files).IsEquivalentTo([main]);
        await Assert.That(watched.Watcher.Folders).IsEquivalentTo([folder.Path]);
    }

    // As a Mac's disk usually takes them: the name on disk is the one that the system says has changed.
    [Test]
    [Arguments("kept/GREENHOUSE é.meep")]
    [Arguments("KEPT/greenhouse é.meep")]
    [Arguments("kept/greenhouse e\u0301.meep")]
    public async Task A_file_named_another_way_than_on_disk_is_watched(string named)
    {
        using var folder = new TemporaryFolder();
        var real = Write(Path.Combine(folder.Path, "kept", "greenhouse é.meep"), "// 0\n");
        var path = Path.Combine(folder.Path, named);
        Skip.Unless(File.Exists(path), "This disk takes them for different files.");
        using var watched = new Watched(path);
        using var linked = new Watched(Link(Path.Combine(folder.Path, "link.meep"), named));

        await watched.SeesChangesTo(real);
        await linked.SeesChangesTo(real);

        await Assert.That(watched.Read[^1]).StartsWith("// 0\n// seen\n");
        await Assert.That(linked.Read[^1]).StartsWith("// 0\n// seen\n");
    }

    [Test]
    public async Task A_link_named_in_another_case_than_on_disk_is_watched_for_where_it_leads()
    {
        using var folder = new TemporaryFolder();
        var old = Write(Path.Combine(folder.Path, "old", "one.meep"), "// old\n");
        var next = Write(Path.Combine(folder.Path, "next", "two.meep"), "// next\n");
        var link = Link(Path.Combine(folder.Path, "greenhouse.meep"), old);
        var named = Path.Combine(folder.Path, "Greenhouse.meep");
        Skip.Unless(File.Exists(named), "This disk takes them for different files.");
        using var watched = new Watched(named);
        await watched.SeesChangesTo(old);

        PointElsewhere(link, next);

        await Wait.Until(() => watched.Read[^1].StartsWith("// next\n", StringComparison.Ordinal));
    }

    [Test]
    public async Task Meep_run_watch_follows_the_files_that_links_lead_to()
    {
        using var folder = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        var ticker = elsewhere.Write("ticker.meep", "#include \"say.meep\"\nInterval 20ms\n    Say\n");
        var say = elsewhere.Write("words.meep", "template Say\n    WriteLine \"tick {msg.Count}\"\n");
        Link(Path.Combine(folder.Path, "say.meep"), say);
        var link = Link(Path.Combine(folder.Path, "ticker.meep"), ticker);
        var output = new SharedText();
        var error = new SharedText();
        using var stop = new CancellationTokenSource();

        var run = MeepCommand.RunAsync(["run", "--watch", link], output, error, folder.Path, stop.Token);
        await Wait.Until(() => output.ToString().Contains("tick ", StringComparison.Ordinal));
        await Until(() => output.ToString().Contains("tock ", StringComparison.Ordinal), say, "template Say\n    WriteLine \"tock {msg.Count}\"\n");
        await Until(() => output.ToString().Contains("done", StringComparison.Ordinal), ticker, "Interval 20ms\n    WriteLine \"done\"\n");
        await stop.CancelAsync();

        await Assert.That(await Wait.For(run)).IsEqualTo(0);

        // Writes the file again every second, as on macOS a change soon after another can be missed.
        static Task Until(Func<bool> seen, string file, string text) => Wait.Until(async () =>
        {
            await File.WriteAllTextAsync(file, text);
            await Task.Delay(s_quiet);
            return seen();
        });
    }
}
