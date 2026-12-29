using System.Text.Json;
using Meep2.Codec;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Which module made each message and ancestor, as a tap's JSON says it: its key, for this pipeline's own, so copies
/// that share a name are told apart; and otherwise the pipeline it's in, over <c>meep://</c> or in a recording.
/// </summary>
public sealed class MessageOriginsTests
{
    [Test]
    public async Task Copies_that_share_a_name_are_told_apart_by_key()
    {
        await using var live = TestRun.BeginLive("""
            Numbers to=20 as Nums
                Distribute 2 by msg.Value
                    Tally step=10 as Sum
                        Sink
            """);
        await Wait.Until(() => live.Run.At("Sink").Count == 20);

        var shown = live.Run.At("Sink").Select(Json).ToList();

        var keys = live.Pipeline.ModuleKeys();
        await Assert.That(shown.Select(m => m.GetProperty("emittedBy").GetString()!).Distinct()).IsEquivalentTo(["Sum"]);
        await Assert.That(shown.Select(m => m.GetProperty("module").GetString()!).Distinct())
            .IsEquivalentTo(keys.Where(k => k.Key.Name == "Sum").Select(k => k.Value));
        var parent = shown[0].GetProperty("fam")[0];
        await Assert.That(parent.GetProperty("module").GetString()).IsEqualTo(keys.Single(k => k.Key.Name == "Nums").Value);
        await Assert.That(parent.TryGetProperty("from", out _)).IsFalse();
    }

    [Test]
    public async Task Each_inflection_of_a_module_has_its_key()
    {
        var port = TestServer.FreePort();
        await using var live = TestRun.BeginLive($"""
            Numbers to=1
                Fetch "http://127.0.0.1:{port}/"
                    Sink
            """);
        await Wait.Until(() => live.Run.At("Sink").Count == 1);

        var error = live.Run.At("Sink").Single();

        await Assert.That(error.EmittedBy!.Inflection).IsEqualTo("HTTP");
        await Assert.That(Json(error).GetProperty("module").GetString()).IsEqualTo("m2");
    }

    [Test]
    public async Task A_message_keeps_its_modules_key_once_the_module_is_gone()
    {
        await using var live = TestRun.BeginLive("""
            Interval 10ms as Ticks
                Tally step=10 as Sum
                    Sink
            """);
        await Wait.Until(() => live.Run.At("Sink").Count > 0);
        var before = live.Run.At("Sink")[0];

        await live.Pipeline.ChangeAsync("""
            Interval 10ms as Ticks
                Sink
            """);
        await Wait.Until(() => live.Run.At("Sink").OfType<Tick>().Any());

        await Assert.That(live.Pipeline.ModuleKeys().Values).IsEquivalentTo(["m1", "m3"]);
        await Assert.That(Json(before).GetProperty("module").GetString()).IsEqualTo("m2");
        await Assert.That(Json(live.Run.At("Sink").OfType<Tick>().Last()).GetProperty("module").GetString()).IsEqualTo("m1");
    }

    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task Ancestors_over_meep_say_which_pipeline_made_them_however_far_back()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var (second, third) = (TestServer.FreePort(), TestServer.FreePort());
        await using var c = TestRun.BeginLive($"""
            Listen "meep://127.0.0.1:{third}/Third" as Inbox
                Sink
            """, path: "third.meep", trust: peers.SenderTrust, hostId: "host-c");
        await using var b = TestRun.BeginLive($"""
            Listen "meep://127.0.0.1:{second}/Second" as Inbox
                Tally step=10 as Sum
                    Send "meep://127.0.0.1:{third}/Third"
            """, path: "second.meep", trust: peers.ReceiverTrust, hostId: "host-b");
        await using var a = TestRun.BeginLive($"""
            Numbers to=1 as Nums
                Tally step=5 as Fives
                    Send "meep://127.0.0.1:{second}/Second" drain=1m
            """, path: "first.meep", trust: peers.SenderTrust, hostId: "host-a");
        await Wait.Until(() => c.Run.At("Sink").Count == 1);

        var arrived = Json(c.Run.At("Sink").Single());

        await Assert.That(arrived.GetProperty("module").GetString()).IsEqualTo("m1").Because("this pipeline's Listen emitted it");
        await Assert.That(arrived.TryGetProperty("from", out _)).IsFalse();
        // The message as it reached the second pipeline, which its own Inbox emitted there, and the first's before that.
        // Both are stubs, since nothing names them with fam, and say as much of where they're from.
        var numbers = arrived.GetProperty("fam").EnumerateArray().Where(m => m.GetProperty("type").GetString() == "MessageStub").ToList();
        await Assert.That(numbers.Select(m => $"{m.GetProperty("emittedBy")} {From(m)}")).IsEquivalentTo([
            "Inbox meep host-b second m1",
            "Nums meep host-a first m1",
        ]);
        await Assert.That(numbers.All(m => !m.TryGetProperty("module", out _))).IsTrue();
    }

    [Test]
    public async Task Ancestors_from_a_recording_say_so()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "sums.meeprec");
        await using (var recorded = TestRun.BeginLive($"""
            Numbers to=1 as Nums
                Tally step=10 as Sum
                    Record "{path}"
            """, path: "sums.meep", hostId: "host-a"))
        {
            await Wait.For(recorded.Running);
        }

        await using var live = TestRun.BeginLive($"""
            Replay "{path}" speed=max as Again
                Sink
            """);
        await Wait.Until(() => live.Run.At("Sink").Count == 1);
        var replayed = Json(live.Run.At("Sink").Single());

        await Assert.That(replayed.GetProperty("emittedBy").GetString()).IsEqualTo("Again");
        await Assert.That(replayed.GetProperty("module").GetString()).IsEqualTo("m1");
        // Nums made what Sum's number was made from; a pipeline's own credential, at the start of every family, has no
        // module. The recorded pipeline's comes first, then this one's, which is from nowhere else.
        await Assert.That(replayed.GetProperty("fam").EnumerateArray().Select(m => $"{m.GetProperty("type")} by {m.GetProperty("emittedBy")} {(m.TryGetProperty("from", out _) ? From(m) : "here")}")).IsEquivalentTo([
            "MessageStub by Nums recording host-a sums m1",
            "VerifiedMessage by Pipeline recording host-a sums",
            "VerifiedMessage by Pipeline here",
        ]);
    }

    [Test]
    public async Task A_segment_says_only_what_it_may_of_where_modules_are()
    {
        var elsewhere = Recordings.Module(4, "Fetch").From(new ModuleOrigin(OriginKind.Meep, "host-a", "first"), "m4");
        var own = Recordings.Module(1, "Tally", "Sum");
        own.Key = "m9";
        var message = Recordings.Emitted(new Number(1), Recordings.Module(2, "Send"),
            Recordings.Emitted(new Number(2), own, Recordings.Emitted(new Number(3), elsewhere)));
        var writer = new ModuleOrigin(OriginKind.Meep, "host-b", "second");

        // Saved state: nothing of its own keys, which start again with the pipeline, but all it knows of others'.
        await Assert.That(Places(OriginRule.Others, from: null)).IsEquivalentTo(["here -", "Meep host-a first m4"]);
        await Assert.That(Places(OriginRule.All, writer)).IsEquivalentTo(["Meep host-b second m9", "Meep host-a first m4"]);
        // A peer that may not be told isn't told of the first pipeline either, nor left to think it's the second.
        await Assert.That(Places(OriginRule.Hidden, writer with { Pipeline = null })).IsEquivalentTo(["Meep host-b ? -", "Meep ? ? -"]);

        List<string> Places(OriginRule rule, ModuleOrigin? from)
        {
            var segment = PeerMessages.Write([message], new WriteOptions { Origins = rule });
            var read = PeerMessages.Read(segment, CodecLimits.Default, new BuildOptions { Origin = from }).Messages.Single().Message;
            var parent = read.Parents.Single();
            return [Place(parent.EmittedBy!), Place(parent.Parents.Single().EmittedBy!)];
        }

        static string Place(ModuleInfo module) =>
            $"{(module.Origin is { } origin ? $"{origin.Kind} {origin.Daemon ?? "?"} {origin.Pipeline ?? "?"}" : "here")} {module.Key ?? "-"}";
    }

    private static JsonElement Json(Message message)
    {
        using var document = JsonDocument.Parse(MessageJson.ToJson(message));
        return document.RootElement.Clone();
    }

    // Where a message's JSON says it's from: how, the daemon, the pipeline and the module's key there.
    private static string From(JsonElement message) =>
        string.Join(' ', message.GetProperty("from").EnumerateObject().Select(p => p.Value.GetString()));
}
