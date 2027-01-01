using System.Text;
using Meep2.Daemon;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Edits and reloads of one running pipeline that reach the daemon together: each is made to what the one before it
/// left, and saved before the next begins, so none is lost from the pipeline, its file or its branch.
/// </summary>
public class ConcurrentEditsTests
{
    private const int Edits = 5;

    // A module for each edit to change, so that every one of them shows in the text.
    private static readonly string s_before = TextWith(i => $"before {i}");
    private static readonly string s_after = TextWith(i => $"after {i}");

    private const string Holding = """
        Interval 20ms
            WriteLine "held" as Held
            WriteLine "free" as Free
        """;

    private const string WithoutHeld = """
        Interval 20ms
            WriteLine "free" as Free
        """;

    private static readonly EditRequest s_removeHeld = new([new EditItem("Held", "remove")]);

    [Test]
    public async Task Edits_made_at_once_are_all_in_the_running_pipeline_and_its_file()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("many.meep", s_before);
        await lab.Client.StartAsync(file);

        var results = await AllAtOnce(lab);
        var source = await lab.Client.SourceAsync("many");

        await Assert.That(results.All(r => r.Applied && r.WrittenTo == file)).IsTrue();
        await Assert.That(source.Text).IsEqualTo(s_after);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(s_after);
        await Assert.That(source.Edited).IsFalse(); // the file has them all
    }

    [Test]
    public async Task Edits_made_at_once_in_a_repository_are_all_in_the_running_pipeline_and_on_pending()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("many.meep", s_before);
        GitRepo.Init(lab.Home);
        await lab.Client.StartAsync(file);

        var results = await AllAtOnce(lab);
        var source = await lab.Client.SourceAsync("many");
        var commits = GitRepo.Run(lab.Home, "log", "--format=%H", "main..pending").Output.Split('\n');

        await Assert.That(source.Text).IsEqualTo(s_after);
        await Assert.That(GitRepo.Run(lab.Home, "show", "pending:many.meep").Output).IsEqualTo(s_after);
        await Assert.That(commits).IsEquivalentTo(results.Select(r => r.Saved!.Sha)); // a commit for each, one on top of another
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(s_before);
    }

    [Test]
    public async Task An_edit_that_comes_while_another_is_being_made_keeps_it()
    {
        var output = new HeldOutput();
        await using var lab = await DaemonLab.StartAsync(options => options with { Output = output });
        var file = lab.Write("held.meep", Holding);
        await lab.Client.StartAsync(file);

        var first = await RemovingHeld(lab, output);
        var second = lab.Client.EditAsync("held", new EditRequest([new EditItem("Free", "set", null, "\"freed\"")]));
        await Task.Delay(200); // long enough for it to reach the daemon, which the first is still changing
        output.LetGo();
        await Wait.For(Task.WhenAll(first, second));
        var source = await lab.Client.SourceAsync("held");

        var both = WithoutHeld.Replace("\"free\"", "\"freed\"", StringComparison.Ordinal);
        await Assert.That(source.Text).IsEqualTo(both);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(both);
    }

    [Test]
    public async Task A_reload_that_comes_while_an_edit_is_being_made_reads_the_file_with_the_edit_in_it()
    {
        var output = new HeldOutput();
        await using var lab = await DaemonLab.StartAsync(options => options with { Output = output });
        var file = lab.Write("held.meep", Holding);
        await lab.Client.StartAsync(file);

        var edit = await RemovingHeld(lab, output);
        var reload = lab.Client.ReloadAsync("held");
        await Task.Delay(200);
        output.LetGo();
        await Wait.For(Task.WhenAll(edit, reload));
        var source = await lab.Client.SourceAsync("held");

        await Assert.That((await reload).Added).IsEmpty(); // the file as it was would have put Held back
        await Assert.That(source.Text).IsEqualTo(WithoutHeld);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(WithoutHeld);
    }

    [Test]
    public async Task An_edit_the_pipeline_has_is_saved_though_its_client_has_gone()
    {
        var output = new HeldOutput();
        await using var lab = await DaemonLab.StartAsync(options => options with { Output = output });
        var file = lab.Write("held.meep", Holding);
        await lab.Client.StartAsync(file);
        using var client = new CancellationTokenSource();

        var edit = await RemovingHeld(lab, output, client.Token);
        await client.CancelAsync();
        await Assert.That(async () => { await edit; }).Throws<OperationCanceledException>();
        await Task.Delay(200); // long enough for the daemon to see that it's gone
        output.LetGo();
        await Wait.Until(() => File.ReadAllText(file) == WithoutHeld);

        // The next one isn't kept waiting by it.
        await Wait.For(lab.Client.EditAsync("held", new EditRequest([new EditItem("Free", "set", null, "\"freed\"")])));
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(WithoutHeld.Replace("\"free\"", "\"freed\"", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_change_whose_client_goes_while_it_waits_isnt_made()
    {
        await using var lab = await DaemonLab.StartAsync();
        await lab.Client.StartAsync(lab.Write("many.meep", s_before));
        var hosted = lab.Daemon.Find("many");
        using var client = new CancellationTokenSource();
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = false;

        var first = hosted.ChangeInTurnAsync(_ => finish.Task, CancellationToken.None);
        var second = hosted.ChangeInTurnAsync(_ => Task.FromResult(made = true), client.Token);
        await client.CancelAsync();
        await Assert.That(async () => { await Wait.For(second); }).Throws<OperationCanceledException>();
        finish.SetResult(1);

        await Assert.That(await Wait.For(first)).IsEqualTo(1);
        await Assert.That(await Wait.For(hosted.ChangeInTurnAsync(_ => Task.FromResult(3), CancellationToken.None))).IsEqualTo(3); // its turn wasn't used up
        await Assert.That(made).IsFalse();
    }

    private static string TextWith(Func<int, string> written) =>
        "Interval 1s\n" + string.Join('\n', Enumerable.Range(0, Edits).Select(i => $"    WriteLine \"{written(i)}\" as Line{i}"));

    // All the edits at once, each from a thread of its own. They're made one after another, and each waits for the disk or
    // for ssh-keygen, which on a busy machine is a second or two apiece, so they have longer than Wait.Limit.
    private static async Task<ChangeResult[]> AllAtOnce(DaemonLab lab)
    {
        var edits = Task.WhenAll(Enumerable.Range(0, Edits).Select(i => Task.Run(
            () => lab.Client.EditAsync("many", new EditRequest([new EditItem($"Line{i}", "set", null, $"\"after {i}\"")])))));
        await Wait.For(edits, TimeSpan.FromMinutes(1));
        return await edits;
    }

    // Starts an edit that takes out the module that's being held up, and returns it once the pipeline has changed. The
    // change isn't finished until the module has, and that waits for LetGo.
    private static async Task<Task<ChangeResult>> RemovingHeld(DaemonLab lab, HeldOutput output, CancellationToken cancellationToken = default)
    {
        await Wait.For(output.Holding);
        var edit = lab.Client.EditAsync("held", s_removeHeld, cancellationToken);
        await Wait.Until(async () => (await lab.Client.GetAsync("held")).Modules.All(m => m.Name != "Held"));
        return edit;
    }

    // Keeps whoever writes "held" waiting until it's let go.
    private sealed class HeldOutput : TextWriter
    {
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Holding => _holding.Task;

        public override Encoding Encoding => Encoding.UTF8;

        public void LetGo() => _letGo.TrySetResult();

        public override void Write(char value)
        {
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (!buffer.Span.SequenceEqual("held"))
                return Task.CompletedTask;
            _holding.TrySetResult();
            return _letGo.Task.WaitAsync(cancellationToken);
        }
    }
}
