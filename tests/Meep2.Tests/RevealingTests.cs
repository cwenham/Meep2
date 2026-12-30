using System.Text.Json;
using Meep2.Cli;
using Meep2.Codec.State;
using Meep2.Daemon;
using Meep2.Mcp;
using Meep2.Modules;
using Meep2.Plugins;
using Meep2.Runtime.Machines;
using Meep2.Runtime;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;
using static Meep2.SDK.Messages.Sensitivity;

namespace Meep2.Tests;

/// <summary>
/// What whoever watches a daemon sees of marked messages (sensitivity.md, Q847): their type, ID, time and level in a tap,
/// and their content, saved state and machines' names only when they ask, and may.
/// </summary>
public class RevealingTests
{
    private const string Secret = "swordfish";

    // Ticks whose payload is a secret, and something that remembers one.
    private static string Ticker(string level = "compromising", string between = "Where msg.Count > 0 as Passing") => $"""
        Interval 20ms payload="{Secret}" @sensitivity={level}
            {between}
        Interval 1h payload="{Secret}" @sensitivity={level}
            Expect by msg.Payload every=1d as Watcher
        """;

    private static async Task<List<TapEvent>> TakeAsync(DaemonClient client, int count, TapRequest? request = null, string module = "Passing")
    {
        using var limit = new CancellationTokenSource(Wait.Limit);
        var taken = new List<TapEvent>();
        await foreach (var tapped in client.TapAsync("ticker", module, request, limit.Token))
        {
            taken.Add(tapped);
            if (taken.Count == count)
                break;
        }
        return taken;
    }

    [Test]
    public async Task A_tap_shows_what_a_marked_message_is_and_its_content_only_when_asked()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker()));

        var hidden = (TappedMessage)(await TakeAsync(lab.Client, 1)).Single();
        var less = (TappedMessage)(await TakeAsync(lab.Client, 1, new TapRequest { Reveal = Delicate })).Single();
        var shown = (TappedMessage)(await TakeAsync(lab.Client, 1, new TapRequest { Reveal = Classified })).Single();
        var grave = await Assert.That(async () => await TakeAsync(lab.Client, 1, new TapRequest { Reveal = Grave })).Throws<DaemonException>();

        await Assert.That(hidden.IsHidden).IsTrue();
        await Assert.That(hidden.Sensitivity).IsEqualTo("compromising");
        await Assert.That(hidden.Message.GetProperty("type").GetString()).IsEqualTo("Tick");
        await Assert.That(hidden.Message.GetProperty("id").GetGuid()).IsNotEqualTo(Guid.Empty);
        await Assert.That(hidden.Message.TryGetProperty("created", out _)).IsTrue();
        await Assert.That(hidden.Message.TryGetProperty("content", out _)).IsFalse();
        await Assert.That(hidden.Message.GetRawText()).DoesNotContain(Secret);
        await Assert.That(less.Message.GetRawText()).DoesNotContain(Secret);
        await Assert.That(shown.IsHidden).IsFalse();
        await Assert.That(shown.Message.GetProperty("content").GetProperty("Payload").GetString()).IsEqualTo(Secret);
        await Assert.That(shown.Message.GetProperty("sensitivity").GetString()).IsEqualTo("compromising");
        await Assert.That(grave!.Status).IsEqualTo(400);
        await Assert.That(grave.Message).Contains("Nothing shows a grave message");
    }

    [Test]
    public async Task A_message_as_JSON_says_its_level_only_if_it_has_one_and_what_is_safe_of_an_error()
    {
        await Assert.That(MessageJson.ToJson(new Word(Secret))).Contains(Secret).And.DoesNotContain("sensitivity");
        await Assert.That(MessageJson.ToJson(new Word(Secret) { Sensitivity = Benign })).Contains(Secret).And.Contains("\"sensitivity\":\"benign\"");
        await Assert.That(MessageJson.ToJson(new Word(Secret) { Sensitivity = Grave }, reveal: Grave)).DoesNotContain(Secret).And.Contains("\"hidden\":true");
        var error = new ErrorMessage { Error = $"can't say {Secret}", SafeText = "can't say it", Sensitivity = Delicate };
        await Assert.That(MessageJson.ToJson(error)).DoesNotContain(Secret).And.Contains("\"safeText\":\"can\\u0027t say it\"");
        await Assert.That(MessageJson.ToJson(error, reveal: Delicate)).Contains(Secret);
    }

    [Test]
    public async Task A_condition_is_never_tried_on_what_the_one_asking_cant_see()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker()));
        var guess = new TapRequest { Where = $"msg.Payload == \"{Secret}\"" };

        // Being told whether the guess was right would be as good as being told the secret.
        var right = (TapNotice)(await TakeAsync(lab.Client, 1, guess)).Single();
        var wrong = (TapNotice)(await TakeAsync(lab.Client, 1, new TapRequest { Where = "msg.Payload == \"tr0ub4dor\"" })).Single();
        await Assert.That(right).IsEqualTo(wrong);
        await Assert.That(right.Text).Contains("Some messages are held back").And.Contains("ask with reveal=compromising");

        var shown = (TappedMessage)(await TakeAsync(lab.Client, 1, guess with { Reveal = Compromising })).Single();
        await Assert.That(shown.Message.GetRawText()).Contains(Secret);
    }

    [Test]
    public async Task A_tap_counts_what_it_holds_back_and_shows_the_rest()
    {
        var builder = new PipelineBuilder("tapped");
        var source = builder.AddSource(() => new Messages(new Number(1), new Number(2) { Sensitivity = Delicate }, new Number(3) { Sensitivity = Grave }, new Number(4)));
        builder.Connect(source, builder.Add(() => new Collect<Number>()));
        await using var pipeline = builder.Build();
        var tried = new List<long>();
        using var tap = pipeline.Tap(source, new DebugTapOptions
        {
            Reveal = Classified,
            Where = message =>
            {
                lock (tried)
                    tried.Add(((Number)message).Value);
                return true;
            },
        });
        using var plain = pipeline.Tap(source);

        await Wait.For(pipeline.RunAsync());

        await Assert.That(tried).IsEquivalentTo([1L, 2L, 4L]);
        await Assert.That(tap.Withheld).IsEqualTo(1);
        await Assert.That(await tap.Withholding).IsEqualTo(Grave);
        await Assert.That(plain.Withheld).IsEqualTo(0);
        await Assert.That(plain.Withholding.IsCompleted).IsFalse();
        await Assert.That(plain.Messages.Count).IsEqualTo(4);
    }

    [Test]
    public async Task A_client_sees_only_what_its_credential_reveals_and_only_while_it_does()
    {
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        using var credentials = await ClientCredentials.InAsync(lab.Home);
        await lab.Daemon.StartAsync();
        await lab.Client.StartAsync(lab.Write("ticker.meep", Ticker()));
        var (plainFile, _) = await credentials.IssueAsync("plain", "meep.daemon.observe", "meep.state.read:ticker");
        var (trustedFile, _) = await credentials.IssueAsync("trusted", "meep.daemon.observe", "meep.state.read:ticker", "meep.sensitivity.reveal:compromising");
        using var plain = new DaemonClient(credentials.Connect(lab.Options.Socket, plainFile));
        using var trusted = new DaemonClient(credentials.Connect(lab.Options.Socket, trustedFile));

        // Without the permission: as before, but for the content.
        await Assert.That(((TappedMessage)(await TakeAsync(plain, 1)).Single()).IsHidden).IsTrue();
        var refused = await Assert.That(async () => await TakeAsync(plain, 1, new TapRequest { Reveal = Delicate })).Throws<DaemonException>();
        var state = await Assert.That(async () => { await plain.StateAsync("ticker", entries: true, reveal: Compromising); }).Throws<DaemonException>();
        await Assert.That(refused!.Status).IsEqualTo(403);
        await Assert.That(refused.Message).Contains("needs meep.sensitivity.reveal:delicate");
        await Assert.That(state!.Status).IsEqualTo(403);

        // With it, up to its level, and it still has to ask.
        await Assert.That(((TappedMessage)(await TakeAsync(trusted, 1)).Single()).IsHidden).IsTrue();
        await Assert.That(((TappedMessage)(await TakeAsync(trusted, 1, new TapRequest { Reveal = Compromising })).Single()).Message.GetRawText()).Contains(Secret);
        var above = await Assert.That(async () => await TakeAsync(trusted, 1, new TapRequest { Reveal = Classified })).Throws<DaemonException>();
        await Assert.That(above!.Status).IsEqualTo(403);

        // What it's watching ends when that's taken away, though it may still observe.
        using var limit = new CancellationTokenSource(Wait.Limit);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in trusted.TapAsync("ticker", "Passing", new TapRequest { Reveal = Compromising }, limit.Token))
                    open.TrySetResult();
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException)
            {
                // The stream was cut off.
            }
        });
        await Wait.For(open.Task);
        File.WriteAllText(credentials.Folder.Permissions, "#permission meep.sensitivity.reveal authority=nobody\n");
        await Wait.For(watching);
        await Assert.That(limit.IsCancellationRequested).IsFalse();
        await Assert.That(lab.Log.ToString()).Contains("what trusted had open was closed");
        await Assert.That(((TappedMessage)(await TakeAsync(trusted, 1)).Single()).IsHidden).IsTrue();
    }

    [Test]
    public async Task Saved_state_is_listed_without_what_marked_messages_left_in_it_unless_asked()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker()));
        await lab.Client.InjectAsync("ticker", "Watcher", "ignored");
        async Task<StateContainerDetail?> KeysAsync(Sensitivity reveal) =>
            (await lab.Client.StateAsync("ticker", entries: true, reveal: reveal)).Containers.FirstOrDefault(c => c.Verb == "Expect" && c.Count > 0);
        await Wait.Until(async () => await KeysAsync(Unmarked) is not null);

        var hidden = (await KeysAsync(Delicate))!;
        var shown = (await KeysAsync(Compromising))!;
        var counted = await lab.Client.StateAsync("ticker");

        await Assert.That((hidden.Sensitivity, hidden.Hidden, hidden.Entries)).IsEqualTo(("compromising", true, null));
        await Assert.That(shown.Hidden).IsNull();
        await Assert.That(JsonSerializer.Serialize(shown)).Contains(Secret);
        await Assert.That(StateCommands.Describe(counted)).Contains("compromising").And.DoesNotContain(Secret);

        // The command says the same with the daemon gone, reading the files itself.
        await lab.Daemon.StopAsync();
        using var home = DaemonLab.ShortFolder(); // as the lab's own path is too long for a socket's
        var folder = Directory.CreateDirectory(StateFolder.For(home.Path, "ticker")).FullName;
        foreach (var file in Directory.GetFiles(counted.Folder).Where(f => Path.GetFileName(f) is not ("lock" or "owner")))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        async Task<(int Code, string Output, string Error)> Show(params string[] options)
        {
            var (output, error) = (new SharedText(), new SharedText());
            var code = await StateCommands.RunAsync(["show", "ticker", .. options], new PluginOptions { Home = home.Path }, output, error, CancellationToken.None);
            return (code, output.ToString(), error.ToString());
        }
        var without = await Show("--json");
        await Assert.That(without.Output).Contains("\"hidden\":true").And.DoesNotContain(Secret);
        await Assert.That(without.Error).Contains("What's in compromising messages is hidden. To see it, add --reveal=compromising.");
        await Assert.That((await Show("--json", "--reveal=compromising")).Output).Contains(Secret);
        await Assert.That((await Show("--reveal", "compromising", "--json")).Output).Contains(Secret);
        await Assert.That((await Show("--reveal=compromising")).Error).Contains("--reveal goes with --json");
        await Assert.That((await Show("--json", "--reveal=grave")).Error).Contains("Nothing shows a grave message");
        await Assert.That((await Show("--json", "--reveal")).Code).IsEqualTo(2);
    }

    [Test]
    public async Task Machines_moved_by_marked_messages_are_listed_without_their_names_unless_asked()
    {
        using var home = DaemonLab.ShortFolder();
        using (var machines = LocalMachines.Open(LocalMachines.For(home.Path)))
        {
            foreach (var (name, level) in new[] { ("alice", Unmarked), (Secret, Compromising), ("zoe", Delicate) })
            {
                await machines.MoveAsync(
                    new MachineMove(new MachineKey("Order", name), 0, "x", "paid", MachineRecord.NoneRemembered, "h1", Guid.NewGuid(), DateTime.UtcNow) { Sensitivity = level }, CancellationToken.None);
            }
        }
        async Task<string> List(params string[] options)
        {
            var (output, error) = (new SharedText(), new SharedText());
            await MachinesCommands.RunAsync(options, new PluginOptions { Home = home.Path }, output, error, CancellationToken.None);
            return $"{output}{error}";
        }

        var plain = await List();
        await Assert.That(plain).Contains("Order: 3 machines").And.Contains("alice").And.DoesNotContain("zoe").And.DoesNotContain(Secret);
        await Assert.That(plain).Contains("(compromising, hidden)").And.Contains("To see them, add --reveal=compromising.");
        await Assert.That(await List("--reveal=delicate")).Contains("zoe").And.DoesNotContain(Secret);
        await Assert.That(await List("--json")).DoesNotContain(Secret).And.Contains("\"hidden\":true");
        await Assert.That(await List("--reveal=compromising")).Contains(Secret).And.DoesNotContain("hidden");
        await Assert.That(await List("forget", "Order", "alice", "--reveal=delicate")).Contains("Usage:");
    }

    [Test]
    public async Task The_MCP_server_never_reveals_a_marked_message()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", Ticker()));
        var control = new MeepControl(lab.Client, new MeepMcpOptions { Allow = MeepMcpAllow.Observe | MeepMcpAllow.Content | MeepMcpAllow.State });

        var sample = await control.TapAsync("ticker", "Passing", limit: 2, seconds: 5);
        var guess = await control.TapAsync("ticker", "Passing", limit: 1, seconds: 1, where: $"msg.Payload == \"{Secret}\"");
        var state = await control.StateAsync("ticker", entries: true);

        await Assert.That(sample).Contains("\"hidden\":true").And.DoesNotContain(Secret);
        await Assert.That(guess).Contains("\"notice\":\"Some messages are held back").And.DoesNotContain("\"message\"");
        await Assert.That(state).DoesNotContain(Secret);
    }

    [Test]
    public async Task Meep_tap_says_once_what_would_show_whats_hidden()
    {
        using var home = DaemonLab.ShortFolder();
        var options = new PluginOptions { Home = home.Path };
        using var stopDaemon = new CancellationTokenSource();
        var daemon = MeepCommand.RunAsync(["daemon"], new SharedText(), new SharedText(), options, stopDaemon.Token);
        await DaemonLab.UntilAnswering(Path.Combine(home.Path, "daemon", "meep.sock"), daemon);
        await MeepCommand.RunAsync(["start", home.Write("ticker.meep", Ticker())], new SharedText(), new SharedText(), options, CancellationToken.None);

        async Task<(string Output, string Error)> Tap(Func<string, bool> enough, params string[] more)
        {
            var (output, error) = (new SharedText(), new SharedText());
            using var stop = new CancellationTokenSource();
            var tapping = MeepCommand.RunAsync(["tap", "ticker", "Passing", .. more], output, error, options, stop.Token);
            await Wait.Until(() => enough($"{output}{error}"));
            await stop.CancelAsync();
            await tapping;
            return (output.ToString(), error.ToString());
        }
        static bool Three(string text) => text.Split("\"type\":\"Tick\"").Length > 3;

        var hidden = await Tap(Three);
        var shown = await Tap(Three, "--reveal=compromising");
        var held = await Tap(text => text.Contains("held back", StringComparison.Ordinal), "--where", "msg.Count > 0");
        await MeepCommand.RunAsync(["daemon", "stop"], new SharedText(), new SharedText(), options, CancellationToken.None);
        await Wait.For(daemon);

        await Assert.That(hidden.Output).DoesNotContain(Secret);
        await Assert.That(hidden.Error.Split("To see it, add --reveal=compromising.").Length).IsEqualTo(2);
        await Assert.That(shown.Output).Contains(Secret);
        await Assert.That(shown.Error).IsEmpty();
        await Assert.That(held.Output).IsEmpty();
    }
}
