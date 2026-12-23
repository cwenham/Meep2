using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// A live change to <c>#holds</c> reaches messages from before it, and what's made from them (holds-after-change.md, Q811).
/// </summary>
public class HoldsAfterChangeTests
{
    private const string Narrow = "#holds meep.files.read\n";
    private const string Wide = "#holds meep.files.read meep.files.write\n";

    private readonly FakeTime _time = new();

    // Save passes on what it was refused too, so only the file and what's under @errors say what happened.
    private static string Pipe(string module, string file) => $"""
        Interval 1d
            Sink as Idle
        Say "nothing"
            Where false
                {module}
                    Save "{file}"
                        Sink as Refused @errors
        """;

    // Sends a message the pipeline's own credential vouches for to its module of this verb.
    private static void Tell(TestRun.Live live, string verb, Message message)
    {
        var pipeline = live.Pipeline.Pipeline;
        pipeline.Inject(pipeline.Modules.First(m => m.Verb == verb), message, pipeline.OwnCredential);
    }

    private static async Task ChangeAsync(TestRun.Live live, string text)
    {
        var change = await live.Pipeline.ChangeAsync(text);
        await Assert.That(change.Applied).IsTrue().Because(string.Join("\n", change.Diagnostics));
    }

    private static int Refused(TestRun.Live live) => live.Run.At("Refused").OfType<PermissionDenied>().Count();

    // Moved in whole, as a file seen between being made and being written would be two events on a busy machine.
    private static void Write(string folder, string name)
    {
        var made = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(made, "x");
        File.Move(made, Path.Combine(folder, name));
    }

    private static StateSettings Saved(TemporaryFolder state) => new()
    {
        Folder = Path.Combine(state.Path, "p"),
        Sync = false,
        Flush = TimeSpan.FromDays(1),
        ClockSynchronised = () => true,
    };

    // Until a module has handled the message it was sent.
    private static Task HandledAsync(TestRun.Live live, string verb)
    {
        var pipeline = live.Pipeline.Pipeline;
        return Wait.Until(() => pipeline.GetStats(pipeline.Modules.First(m => m.Verb == verb)).Handled > 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Taking_a_permission_away_reaches_a_path_a_message_gave_Watch(bool restarted)
    {
        using var folder = new TemporaryFolder();
        using var output = new TemporaryFolder();
        using var state = new TemporaryFolder();
        var file = Path.Combine(output.Path, "saved.txt");
        var pipe = Pipe("Watch add=msg.Text existing=true settle=10ms", file);
        Write(folder.Path, "a.txt");
        if (restarted)
        {
            await using var earlier = TestRun.BeginLive(Wide + pipe, state: Saved(state));
            Tell(earlier, "Watch", new Said(folder.Path, "test"));
            await Wait.Until(() => File.Exists(file));
        }
        File.Delete(file);
        await using var live = TestRun.BeginLive(Wide + pipe, state: Saved(state));
        if (!restarted)
            Tell(live, "Watch", new Said(folder.Path, "test"));
        await Wait.Until(() => File.Exists(file));
        await Assert.That(Refused(live)).IsEqualTo(0);

        await ChangeAsync(live, Narrow + pipe);
        File.Delete(file);
        Write(folder.Path, "b.txt");
        await Wait.Until(() => Refused(live) > 0 || File.Exists(file));
        await Assert.That(File.Exists(file)).IsFalse();
        await Assert.That(Refused(live)).IsEqualTo(1);
    }

    [Test]
    [Arguments("Batch 10 within=1m", "Batch")]
    [Arguments("Expect every=1m by msg.Text", "Expect")]
    public async Task Taking_a_permission_away_reaches_what_a_module_has_kept(string module, string verb)
    {
        using var output = new TemporaryFolder();
        var file = Path.Combine(output.Path, "saved.txt");
        var pipe = Pipe(module, file);
        await using var live = TestRun.BeginLive(Wide + pipe, _time);
        Tell(live, verb, new Said("one", "test"));
        await HandledAsync(live, verb);

        await ChangeAsync(live, Narrow + pipe);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Wait.Until(() => Refused(live) > 0 || File.Exists(file));
        await Assert.That(File.Exists(file)).IsFalse();
        await Assert.That(Refused(live)).IsEqualTo(1);
    }

    // Q812: one already on its way isn't let through with what it had.
    [Test]
    public async Task Taking_a_permission_away_reaches_a_message_on_its_way_through()
    {
        using var output = new TemporaryFolder();
        var file = Path.Combine(output.Path, "saved.txt");
        var pipe = Pipe("Hold \"one\" for=2s", file);
        await using var live = TestRun.BeginLive(Wide + pipe);
        Tell(live, "Hold", new Said("one", "test"));

        await ChangeAsync(live, Narrow + pipe);
        await Wait.Until(() => Refused(live) > 0 || File.Exists(file));
        await Assert.That(File.Exists(file)).IsFalse();
        await Assert.That(Refused(live)).IsEqualTo(1);
    }

    [Test]
    public async Task Adding_a_permission_reaches_a_message_from_before_it_but_doesnt_undo_a_trust_on_its_way()
    {
        const string pipe = """
            Interval 1d
                Sink as Idle
            Say "nothing"
                Where false
                    Derive as Trusted
                        Batch 10 within=1m
                            Sink as Allowed @permission=meep.files.write
                    Derive as Untrusted @trust=none
                        Batch 10 within=1m
                            Sink as Barred @permission=meep.files.write
                                Sink as Refused @errors
            """;
        await using var live = TestRun.BeginLive(Narrow + pipe, _time);
        var pipeline = live.Pipeline.Pipeline;
        foreach (var derive in pipeline.Modules.Where(m => m.Verb == "Derive"))
            pipeline.Inject(derive, new Said("one", "test"), pipeline.OwnCredential);
        await Wait.Until(() => pipeline.Modules.Where(m => m.Verb == "Batch").All(m => pipeline.GetStats(m).Handled > 0));

        await ChangeAsync(live, Wide + pipe);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Wait.Until(() => Refused(live) > 0 && live.Run.At("Allowed").Count > 0);
        await Assert.That(live.Run.At("Allowed").Count).IsEqualTo(1);
        await Assert.That(live.Run.At("Barred")).IsEmpty();
        await Assert.That(live.Run.At("Refused").OfType<PermissionDenied>().Single().Reasons.Single()).Contains("has @trust=none");
    }

    [Test]
    public async Task What_somebody_elses_credential_holds_isnt_touched()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var lab = await GateLab.CreateAsync("meep.files.write");
        var pipe = $"""
            Interval 1d
                Sink as Idle
            Read "{lab.File}"
                Verify bearer=true
                    Batch 10 within=1m
                        Sink as Allowed @permission=meep.files.write
            """;
        await using var live = TestRun.BeginLive(Wide + pipe, _time, trust: TrustStoreSource.Of(lab.Store()));
        await HandledAsync(live, "Batch");

        await ChangeAsync(live, Narrow + pipe);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Wait.Until(() => live.Run.At("Allowed").Count > 0 || !live.Run.Unhandled.IsEmpty);
        await Assert.That(live.Run.Unhandled).IsEmpty();
        await Assert.That(live.Run.At("Allowed").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Verify_judges_a_permission_by_what_the_pipeline_holds_now()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var lab = await GateLab.CreateAsync("ReadNotes");
        const string pipe = """
            Interval 1d
                Sink as Idle
            Say "nothing"
                Where false
                    Hold "meep.files.write" for=2s
                        Verify against=credentials
                            Sink
            """;
        await using var live = TestRun.BeginLive(Wide + pipe, trust: TrustStoreSource.Of(lab.Store()));
        Tell(live, "Verify", new Said("meep.files.write", "test"));
        await Wait.Until(() => live.Run.At("Sink").Count > 0);
        await Assert.That(live.Run.At("Sink").OfType<VerifiedMessage>().Single().Success).IsTrue();

        Tell(live, "Hold", new Said("meep.files.write", "test"));
        await ChangeAsync(live, Narrow + pipe);
        await Wait.Until(() => live.Run.At("Sink").Count > 1);
        await Assert.That(live.Run.At("Sink").OfType<VerifiedMessage>().Last().Failures.Single().Reason).Contains("doesn't hold meep.files.write");
    }
}
