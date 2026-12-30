using Meep2.Codec.State;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The state of a module taken out of a pipeline is kept for a while, and taken up again if it's put back
/// (changed.md, Q796).
/// </summary>
public sealed class RemovedStateTests : IDisposable
{
    private const string With = "Numbers to=2\n    Enumerate \"Countries\"\n        Sink";
    private const string Without = "Numbers to=2\n    Sink";

    // The same modules in a pipeline that stays up, where a test hands Enumerate its messages.
    private const string LiveWith = "Interval 1d\n    Where false\n        Enumerate \"Countries\"\n            Sink";
    private const string LiveWithout = "Interval 1d\n    Where false\n        Sink";

    private readonly TemporaryFolder _temp = new();
    private readonly FakeTime _time = new();

    private string Folder => Path.Combine(_temp.Path, "p");

    private StateSettings Settings => new() { Folder = Folder, Sync = false, Flush = TimeSpan.FromDays(1), ClockSynchronised = () => true };

    public void Dispose() => _temp.Dispose();

    private Task<TestRun> Run(string text) => TestRun.Start(text, state: Settings, time: _time);

    private static long[] Places(TestRun run) => [.. run.At("Sink").OfType<BookItem>().Select(b => b.Index)];

    private StateDetail Shown => StateReports.Read(Folder, "p", running: false, entries: true);

    // Hands the live pipeline's Enumerate a message, and waits for the item it gives.
    private static async Task<long> Next(TestRun.Live live)
    {
        var pipeline = live.Pipeline.Pipeline;
        var had = Places(live.Run).Length;
        pipeline.Inject(pipeline.Modules.Single(m => m.Verb == "Enumerate"), new Tick(1));
        await Wait.Until(() => Places(live.Run).Length > had);
        return Places(live.Run)[^1];
    }

    [Test]
    public async Task A_module_put_back_after_restarts_without_it_carries_on_from_where_it_was()
    {
        await Assert.That(Places(await Run(With))).IsEquivalentTo(new long[] { 0, 1 });

        var without = await Run(Without);
        await Assert.That(without.Notices).Contains(n => n.Contains("Enumerate #2's saved next is kept for 7d", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromDays(3));
        await Run(Without + "\n    WriteLine \"another edit\""); // it lasts through further edits and restarts

        var back = await Run(With);
        await Assert.That(Places(back)).IsEquivalentTo(new long[] { 2, 3 });
        await Assert.That(back.Notices).Contains(n => n.Contains("Enumerate #2 is back", StringComparison.Ordinal));
        await Assert.That(Shown.SetAside).IsEmpty();
    }

    [Test]
    public async Task A_live_change_keeps_what_it_takes_out_and_gives_it_back()
    {
        await using var live = TestRun.BeginLive(LiveWith, _time, state: Settings);
        await Assert.That(await Next(live)).IsEqualTo(0);
        await Assert.That(await Next(live)).IsEqualTo(1);

        await Assert.That((await live.Pipeline.ChangeAsync(LiveWithout)).Applied).IsTrue();
        await Assert.That(Shown.SetAside.Single().Containers.Single().Verb).IsEqualTo("Enumerate").Because("it's written with the change, not at the next flush");
        await Assert.That(Shown.Containers.Select(c => c.Verb)).DoesNotContain("Enumerate");

        // Back, lower down, so its number is another.
        await live.Pipeline.ChangeAsync("Interval 2d\n    Where false\n" + LiveWith);
        await Assert.That(await Next(live)).IsEqualTo(2);
        await Assert.That(Shown.SetAside).IsEmpty();
    }

    [Test]
    public async Task What_a_live_change_took_out_lasts_a_restart_and_comes_back_in_the_text_it_starts_with()
    {
        await using (var live = TestRun.BeginLive(LiveWith, _time, state: Settings))
        {
            await Next(live);
            await live.Pipeline.ChangeAsync(LiveWithout);
        }
        await using var again = TestRun.BeginLive(LiveWith, _time, state: Settings);
        await Assert.That(await Next(again)).IsEqualTo(1);
    }

    [Test]
    public async Task It_is_forgotten_after_a_while()
    {
        await Run(With);
        await Run(Without);
        _time.Advance(TimeSpan.FromDays(7));
        var late = await Run(With);
        await Assert.That(Places(late)).IsEquivalentTo(new long[] { 0, 1 });
        await Assert.That(late.Notices).Contains(n => n.Contains("forgot what was set aside", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_running_pipeline_forgets_it_when_its_time_is_up_and_says_so()
    {
        await Run("defaults\n    state-keep-removed = 2h\n" + With);
        await using var running = TestRun.Begin("defaults\n    state-keep-removed = 2h\nInterval 30d\n    Sink", state: Settings, time: _time);
        await running.Pipeline.FlushStateAsync();
        await Assert.That(Shown.SetAside.Single().Until - Shown.SetAside.Single().Since).IsEqualTo(TimeSpan.FromHours(2));
        _time.Advance(TimeSpan.FromHours(1));
        await running.Pipeline.FlushStateAsync();
        await Assert.That(Shown.SetAside).Count().IsEqualTo(1);
        _time.Advance(TimeSpan.FromHours(1));
        await running.Pipeline.FlushStateAsync();
        await Assert.That(Shown.SetAside).IsEmpty();
        await Assert.That(running.Run.Notices).Contains(n => n.Contains("forgot what was set aside", StringComparison.Ordinal) && n.Contains("Enumerate", StringComparison.Ordinal));
    }

    [Test]
    [Arguments("none")]
    [Arguments("0s")]
    public async Task Keeping_none_drops_it_at_once(string none)
    {
        await Run(With);
        var without = await Run($"defaults\n    state-keep-removed = {none}\n{Without}");
        await Assert.That(without.Diagnostics).IsEqualTo("");
        await Assert.That(without.Notices).Contains(n => n.Contains("was dropped", StringComparison.Ordinal));
        await Assert.That(Shown.SetAside).IsEmpty();
        await Assert.That(Places(await Run(With))).IsEquivalentTo(new long[] { 0, 1 });
    }

    [Test]
    public async Task The_setting_needs_a_duration()
    {
        var wrong = await TestRun.Start("defaults\n    state-keep-removed = lots\n" + Without, run: false, state: Settings);
        await Assert.That(wrong.Diagnostics).IsNotEmpty();
        var right = await TestRun.Start("defaults\n    state-keep-removed = 30d\n" + Without, run: false, state: Settings);
        await Assert.That(right.Result.Pipeline!.Options.State!.KeepRemoved).IsEqualTo(TimeSpan.FromDays(30));
    }

    [Test]
    public async Task Another_module_with_its_verb_doesnt_take_it_and_it_waits_for_the_one_it_was()
    {
        const string other = "Numbers to=3\n    Enumerate \"US States\"\n        WriteLine \"{msg.Index}\"";
        await Run(With);
        await Run(Without);
        await Assert.That((await Run(other)).Output.ToString().Trim()).IsEqualTo("0\n1\n2");
        var both = await Run(other + "\n" + With);
        await Assert.That(both.Output.ToString().Trim()).IsEqualTo("3\n4\n5");
        await Assert.That(Places(both)).IsEquivalentTo(new long[] { 2, 3 });
    }

    [Test]
    [Arguments("", 2)]
    [Arguments(" as Hourly", 4)]
    public async Task A_named_module_takes_it_up_with_other_parameters_and_an_unnamed_one_doesnt(string name, long expected)
    {
        const string text = "Interval 1h missed=skip{0}\n    Sink\nInterval 1d\n    Sink";
        await using var live = TestRun.BeginLive(string.Format(text, name), _time, state: Settings);
        for (var i = 1; i <= 2; i++)
        {
            await Wait.Until(() => _time.TimerCount >= 3); // the store's and both Intervals'
            _time.Advance(TimeSpan.FromHours(1));
            var count = i + 1; // it ticks as it starts, too
            await Wait.Until(() => live.Run.At("Sink").OfType<Tick>().Any(t => t.Count == count));
        }
        await live.Pipeline.ChangeAsync("Interval 1d\n    Sink");
        var had = live.Run.At("Sink").Count;
        await live.Pipeline.ChangeAsync(string.Format(text.Replace("1h", "2h", StringComparison.Ordinal), name));
        await Wait.Until(() => _time.TimerCount >= 3);
        _time.Advance(TimeSpan.FromHours(2));
        List<long> Since() => [.. live.Run.At("Sink").Skip(had).OfType<Tick>().Select(t => t.Count)];
        await Wait.Until(() => Since().Contains(expected));
        await Assert.That(Since().Max()).IsEqualTo(expected);
    }

    [Test]
    public async Task The_module_left_keeps_its_own_state_when_one_like_it_goes_and_comes_back()
    {
        const string both = "Numbers to=2\n    Enumerate \"Countries\"\n        Sink\nNumbers to=3\n    Enumerate \"Countries\"\n        WriteLine \"{msg.Index}\"";
        const string second = "Numbers to=3\n    Enumerate \"Countries\"\n        WriteLine \"{msg.Index}\"";
        await Run(both);
        await Assert.That((await Run(second)).Output.ToString().Trim()).IsEqualTo("3\n4\n5");
        var back = await Run(both);
        await Assert.That(Places(back)).IsEquivalentTo(new long[] { 2, 3 });
        await Assert.That(back.Output.ToString().Trim()).IsEqualTo("6\n7\n8");
    }

    [Test]
    public async Task Held_messages_come_back_whole()
    {
        const string expect = "Interval 1d\n    Where false\n        Expect by msg.Payload every=15m\n            Sink";
        await using var live = TestRun.BeginLive(expect, _time, state: Settings);
        var pipeline = live.Pipeline.Pipeline;
        pipeline.Inject(pipeline.Modules.Single(m => m.Verb == "Expect"), new Tick(1) { Payload = "bed-1" });
        await Wait.Until(() => pipeline.GetStats(pipeline.Modules.Single(m => m.Verb == "Expect")).Handled >= 1);
        await live.Pipeline.ChangeAsync(LiveWithout);
        _time.Advance(TimeSpan.FromMinutes(20));
        await live.Pipeline.ChangeAsync(expect);
        await Wait.Until(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return live.Run.At("Sink").OfType<Missing>().Any();
        });
        var missing = live.Run.At("Sink").OfType<Missing>().Single();
        await Assert.That(missing.Key).IsEqualTo("bed-1");
        await Assert.That(((Tick)missing.Parent!).Payload).IsEqualTo("bed-1");
    }

    [Test]
    public async Task It_is_shown_apart_and_cleared_on_its_own()
    {
        await Run(With);
        await Run(Without);
        await Run(Without + "\n    Enumerate \"US States\"\n        Sink");
        await Assert.That(Shown.Containers.Select(c => c.Verb)).IsEquivalentTo(["Enumerate"]);
        var aside = Shown.SetAside.Single();
        await Assert.That(aside.Containers.Single().Entries!.Single().Value.GetInt64()).IsGreaterThan(0);
        await Assert.That(Meep2.Cli.StateCommands.Describe(Shown)).Contains("in case it's put back");

        await Assert.That(StateReports.Clear(Folder, null, removed: true)).Count().IsEqualTo(1);
        await Assert.That(Shown.SetAside).IsEmpty();
        await Assert.That(Shown.Containers).Count().IsEqualTo(1);
        var none = await Assert.That(() => { StateReports.Clear(Folder, null, removed: true); }).Throws<DaemonException>();
        await Assert.That(none!.Status).IsEqualTo(404);
    }

    [Test]
    public async Task Local_state_set_aside_stays_on_this_daemon()
    {
        await Run("Numbers to=2\n    Enumerate \"Countries\" @state=local\n        Sink\n    Enumerate \"US States\"\n        Sink");
        await Run(Without);
        using var folder = StateFolder.Open(Folder, new StateFolderOptions { Sync = false, Follower = true });
        await Assert.That(folder.Saved.Aside.Groups.Single().Containers.Values.Count(c => c.Local)).IsEqualTo(1);
        var sent = folder.ReadNewest(_ => true);
        await Assert.That(sent.Containers.Count(c => StateFrames.InfoOf(c) is { IsSetAside: true, IsLocal: false })).IsEqualTo(1);
        await Assert.That(sent.Containers.Any(c => StateFrames.InfoOf(c) is { IsSetAside: true, IsLocal: true })).IsFalse();

        // What a follower installs, it has after opening it again.
        var copy = Path.Combine(_temp.Path, "follower");
        using (var follower = StateFolder.Open(copy, new StateFolderOptions { Sync = false, Follower = true }))
        {
            follower.Install(sent.Header, [.. sent.Containers.Select(c => (ReadOnlyMemory<byte>)c)]);
            follower.Compact();
        }
        await Assert.That(StateFolder.Read(copy).Aside.Groups.Single().Containers.Keys.Single().Number).IsEqualTo(4);
    }

    [Test]
    [Arguments(With, 2)]
    [Arguments(Without, 0)] // nothing saved under the old text
    public async Task A_crash_straight_after_a_changed_text_is_opened_leaves_numbers_that_match_it(string before, long next)
    {
        await Run(before);
        const string shifted = "Interval 1d\n    Where false\n        Sink\n        Enumerate \"Countries\"\n            Sink";
        var crashed = Path.Combine(_temp.Path, "crashed");
        await using (var live = TestRun.BeginLive(shifted, _time, state: Settings))
        {
            await Assert.That(await Next(live)).IsEqualTo(next);
            await live.Pipeline.Pipeline.FlushStateAsync();
            await Next(live);
            await live.Pipeline.Pipeline.FlushStateAsync();
            Directory.CreateDirectory(crashed);
            foreach (var file in Directory.GetFiles(Folder).Where(f => Path.GetFileName(f) is not ("lock" or "owner")))
                File.Copy(file, Path.Combine(crashed, Path.GetFileName(file)));
        }
        var saved = StateFolder.Read(crashed);
        await Assert.That(saved.Notices).IsEmpty();
        await Assert.That(saved.Header!.Text).IsEqualTo(shifted);
        await Assert.That(saved.Containers.Keys.Single(id => id.Verb == "Enumerate").Number).IsEqualTo(4);
    }

    [Test]
    public async Task A_follower_that_has_every_frame_still_starts_again_when_a_live_change_moves_the_numbers()
    {
        await using var live = TestRun.BeginLive(LiveWith, _time, state: Settings);
        await Next(live);
        var pipeline = live.Pipeline.Pipeline;
        var feed = pipeline.Store!.Feed;
        await pipeline.FlushStateAsync();
        using var following = await feed.JoinAsync(-1, -1, CancellationToken.None);
        var (epoch, sequence) = (feed.Epoch, feed.Sequence);
        using (var upToDate = await feed.JoinAsync(epoch, sequence, CancellationToken.None))
            await Assert.That(upToDate.Snapshot).IsNull();

        await live.Pipeline.ChangeAsync("Interval 2d\n    Where false\n" + LiveWith);
        await Assert.That((await following.ReadAsync(CancellationToken.None)).Read).IsFalse();
        await Assert.That(following.EndedBecause).Contains("text changed");
        using var again = await feed.JoinAsync(epoch, sequence, CancellationToken.None);
        await Assert.That(again.Snapshot!.Containers.Select(c => StateFrames.IdOf(c)).Single(id => id.Verb == "Enumerate").Number).IsEqualTo(5);
    }

    [Test]
    public async Task An_edit_to_an_included_file_alone_moves_state_to_the_modules_new_numbers()
    {
        const string Text = "#include \"part.meep\"\nNumbers to=2\n    Part\n        Enumerate \"Countries\"\n            Sink";
        var path = Path.Combine(_temp.Path, "main.meep");
        _temp.Write("part.meep", "template Part()\n    Where true\n");
        var first = await TestRun.Start(Text, path: path, state: Settings, time: _time);
        await Assert.That(first.Diagnostics).IsEqualTo("");
        await Assert.That(Places(first)).IsEquivalentTo(new long[] { 0, 1 });

        _temp.Write("part.meep", "template Part()\n    Where true\n        Where true\n");
        var second = await TestRun.Start(Text, path: path, state: Settings, time: _time);
        await Assert.That(Places(second)).IsEquivalentTo(new long[] { 2, 3 });
        await Assert.That(Shown.SetAside).IsEmpty();
    }

    [Test]
    public async Task The_hash_of_a_text_follows_its_included_files_but_not_where_they_are()
    {
        static string Hash(string text, params (string Path, string Text)[] files) =>
            new StateHeader { Text = text, Includes = files.ToDictionary(f => f.Path, f => f.Text) }.TextHash;
        await Assert.That(Hash("a", ("/one/x", "b"))).IsEqualTo(Hash("a", ("/two/x", "b")));
        string[] others = [Hash("a"), Hash("ab"), Hash("a", ("x", "b")), Hash("a", ("x", "c")), Hash("a", ("x", "b"), ("y", "c")), Hash("a", ("x", "bc")), Hash("a", ("x", "c"), ("y", "b"))];
        await Assert.That(others.Distinct().Count()).IsEqualTo(others.Length);
    }
}
