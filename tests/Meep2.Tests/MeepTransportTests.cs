using System.Security.Cryptography.X509Certificates;
using System.Formats.Cbor;
using Meep2.Codec;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;
using PublicKey = Meep2.Security.PublicKey;

namespace Meep2.Tests;

/// <summary>
/// meep:// between daemons (meep-transport.md): the wire's frames and compression, addresses, Send's outbox, and Send
/// and Listen between two pipelines on this machine, each with a trust store of its own, as two daemons would have.
/// </summary>
[NotInParallel(MacKeychain.InUse)]
public sealed class MeepTransportTests
{
    // ---- The wire ----

    [Test]
    public async Task Frames_go_through_one_compressed_stream_and_come_back_the_same()
    {
        using var packer = new PeerPacker();
        using var unpacker = new PeerUnpacker();
        var sent = new List<PeerFrame>();
        var sizes = new List<int>();
        var got = new List<PeerFrame>();
        var noise = new byte[1000];
        new Random(5).NextBytes(noise);
        for (var i = 0; i < 5; i++)
        {
            var frame = new MessagesFrame(0, i * 10 + 1, new DateTime(2026, 12, 5, 12, 0, i, DateTimeKind.Utc), (byte[])[.. noise, (byte)i]);
            sent.Add(frame);
            var bytes = packer.Pack(frame, new AckFrame(0, i, 256));
            sizes.Add(bytes.Length);
            got.AddRange(unpacker.Unpack(bytes));
        }
        got.AddRange(unpacker.Unpack(packer.Pack(new CloseFrame("Goodbye."))));

        var messages = got.OfType<MessagesFrame>().ToList();
        await Assert.That(messages.Count).IsEqualTo(5);
        await Assert.That(messages.Select(m => m.First)).IsEquivalentTo(sent.Cast<MessagesFrame>().Select(m => m.First));
        await Assert.That(messages[3].Sent).IsEqualTo(((MessagesFrame)sent[3]).Sent);
        await Assert.That(messages[4].Segment.ToArray()).IsEquivalentTo(((MessagesFrame)sent[4]).Segment.ToArray());
        await Assert.That(got.OfType<AckFrame>().Last().Through).IsEqualTo(4);
        await Assert.That(got.Last()).IsTypeOf<CloseFrame>();
        await Assert.That(sizes.Skip(1).All(s => s < sizes[0] / 4)).IsTrue().Because($"later frames like the first should cost little: {string.Join(", ", sizes)}");
    }

    [Test]
    public async Task A_frame_past_the_limit_or_of_an_unknown_kind_is_refused()
    {
        using var packer = new PeerPacker();
        using var small = new PeerUnpacker(maxFrameBytes: 100);
        await Assert.That(() => small.Unpack(packer.Pack(new MessagesFrame(0, 1, DateTime.UtcNow, new byte[1000])))).Throws<RecordingFormatException>();

        var writer = new CborWriter();
        writer.WriteStartArray(2);
        writer.WriteInt32(99);
        writer.WriteInt32(0);
        writer.WriteEndArray();
        await Assert.That(() => PeerFrame.Read(writer.Encode())).Throws<RecordingFormatException>();
    }

    [Test]
    public async Task Addresses_name_a_host_a_port_and_an_inbox()
    {
        await Assert.That(MeepAddress.TryParse("meep://blackberry.local/Frames", out var plain, out _)).IsTrue();
        await Assert.That(plain!.Signed).IsEqualTo("meep://blackberry.local:7380/Frames");
        await Assert.That(plain.WebSocket.ToString()).IsEqualTo("wss://blackberry.local:7380/meep/Frames");
        await Assert.That(MeepAddress.TryParse("meep://10.0.0.5:7390/Frames", out var ported, out _)).IsTrue();
        await Assert.That(ported!.Port).IsEqualTo(7390);
        await Assert.That(MeepAddress.TryParse("meep:///Frames", out var own, out _)).IsTrue();
        await Assert.That(own!.Host).IsNull();
        await Assert.That(own.Port).IsNull();
        await Assert.That(MeepAddress.TryParse("meep://:7390/Frames", out var anyHost, out _)).IsTrue();
        await Assert.That(anyHost!.Host).IsNull();
        await Assert.That(anyHost.Port).IsEqualTo(7390);
        await Assert.That(MeepAddress.TryParse("meep://pi.local/@raft", out _, out var kept)).IsFalse();
        await Assert.That(kept!).Contains("kept for the daemon");
        await Assert.That(MeepAddress.TryParse("meep://pi.local", out _, out var none)).IsFalse();
        await Assert.That(none!).Contains("no inbox");
    }

    [Test]
    public async Task The_outbox_holds_its_window_sends_again_after_a_reconnect_and_drops_what_expired()
    {
        var outbox = new MeepOutbox(3);
        for (var i = 1; i <= 3; i++)
            await outbox.AddAsync(new Number(i), CancellationToken.None);
        var fourth = outbox.AddAsync(new Number(4), CancellationToken.None).AsTask();
        await Task.Delay(50);
        await Assert.That(fourth.IsCompleted).IsFalse().Because("the outbox is full");

        var first = outbox.Take(64, through: 2, out var from);
        await Assert.That(from).IsEqualTo(1);
        await Assert.That(first.Count).IsEqualTo(2).Because("the receiver's window reaches 2");
        outbox.Acknowledge(1);
        await fourth.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(outbox.Count).IsEqualTo(3);

        outbox.Rewind();
        var again = outbox.Take(64, through: 100, out var resent);
        await Assert.That(resent).IsEqualTo(2);
        await Assert.That(again.Cast<Number>().Select(n => n.Value)).IsEquivalentTo([2, 3, 4]);

        var expiring = new Number(5) { Expires = Deadline.After(TimeSpan.FromMilliseconds(-1)) };
        outbox.Acknowledge(4);
        await outbox.AddAsync(expiring, CancellationToken.None);
        await Assert.That(outbox.Take(64, through: 100, out _).Count).IsEqualTo(0);
        await Assert.That(outbox.Expired).IsEqualTo(1);
        await Assert.That(outbox.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_frame_without_the_senders_clock_comes_back_without_it()
    {
        using var packer = new PeerPacker();
        using var unpacker = new PeerUnpacker();
        var frame = unpacker.Unpack(packer.Pack(new MessagesFrame(0, 1, null, new byte[] { 1, 2, 3 }))).Single();
        await Assert.That(((MessagesFrame)frame).Sent).IsNull().Because("deadlines=utc leaves it out, so the receiver reads deadlines on its own clock");
    }

    [Test]
    public async Task A_welcome_says_how_long_the_receiver_held_the_handshake()
    {
        var welcome = new MeepWelcome(7, 256, ["Camera"], 1_000, "far", Held: 1_250);
        await Assert.That(MeepWelcome.Read(welcome.ToLine())!.Held).IsEqualTo(1_250)
            .Because("the sender takes it off the round trip, which a slow receiver checking and signing would otherwise swell");
        await Assert.That(MeepWelcome.Read("MEEP-WELCOME 1 {\"through\":0,\"window\":256,\"held\":-5}")!.Held).IsEqualTo(0);
        await Assert.That(MeepWelcome.Read("MEEP-WELCOME 1 {\"through\":0,\"window\":256}")!.Held).IsEqualTo(0);
    }

    [Test]
    public async Task A_hello_says_which_Send_it_is_from_and_junk_there_is_ignored()
    {
        var hello = new MeepHello(Guid.NewGuid(), "0123456789abcdef", 1_000, "here", "here/ticks/m2");
        await Assert.That(MeepHello.Read(hello.ToLine())).IsEqualTo(hello);
        await Assert.That(MeepHello.Read((hello with { Origin = null }).ToLine())!.Origin).IsNull();
        foreach (var junk in new[] { "here", "here/ticks", "here//m2", "here/my ticks/m2", new string('a', 300) + "/b/c" })
            await Assert.That(MeepHello.Read((hello with { Origin = junk }).ToLine())!.Origin).IsNull().Because(junk);
    }

    [Test]
    public async Task A_message_of_a_type_not_loaded_here_goes_on_as_the_type_it_was()
    {
        var limits = CodecLimits.Default;
        var options = new WriteOptions { Clock = TimeProvider.System };
        var first = PeerMessages.Write([new Number(42)], options);
        var here = PeerMessages.Read(first, limits, new BuildOptions { FindType = _ => null }).Messages.Single().Message;
        await Assert.That(here).IsTypeOf<RecordedMessage>();
        await Assert.That(((RecordedMessage)here).Type.Name).IsEqualTo(typeof(Number).FullName);

        var onward = PeerMessages.Write([here], options);
        var there = PeerMessages.Read(onward, limits, new BuildOptions()).Messages.Single().Message;
        await Assert.That(there).IsTypeOf<Number>().Because("a third daemon that has the type makes it again (Q463)");
        await Assert.That(((Number)there).Value).IsEqualTo(42);
        await Assert.That(there.Id).IsEqualTo(here.Id);
    }

    [Test]
    public async Task An_inbox_remembers_the_last_ids_it_took()
    {
        var seen = new MeepSeen(2);
        Guid a = Guid.CreateVersion7(), b = Guid.CreateVersion7(), c = Guid.CreateVersion7();
        await Assert.That(seen.Add(a)).IsTrue();
        await Assert.That(seen.Add(b)).IsTrue();
        await Assert.That(seen.Add(a)).IsFalse();
        await Assert.That(seen.Add(c)).IsTrue();
        await Assert.That(seen.Add(b)).IsFalse();
        await Assert.That(seen.Add(a)).IsTrue().Because("a was the oldest, forgotten when c came");
        seen.Forget(a);
        await Assert.That(seen.Add(a)).IsTrue();
    }

    [Test]
    public async Task Send_waits_a_random_time_under_a_limit_that_doubles_to_30_seconds()
    {
        var backoff = new MeepBackoff();
        var limits = new[] { 1, 2, 4, 8, 16, 30, 30 };
        var waits = limits.Select(_ => backoff.Next()).ToList();
        for (var i = 0; i < limits.Length; i++)
            await Assert.That(waits[i]).IsLessThanOrEqualTo(TimeSpan.FromSeconds(limits[i]));
        await Assert.That(waits.Distinct().Count()).IsGreaterThan(1).Because("each wait is drawn at random (Q459)");
        backoff.Reset();
        await Assert.That(backoff.Next()).IsLessThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    // ---- Between two pipelines ----

    [Test]
    public async Task A_message_crosses_to_another_daemon_as_itself_with_the_family_its_pipeline_reads()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Frames"
                Verify
                    Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=3 as Nums
                Send "meep://127.0.0.1:{port}/Frames"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 3, because: () => Said(receiver, sender));
        var verified = receiver.Run.At("Sink").Cast<VerifiedMessage>().ToList();

        await Assert.That(verified.All(v => v.Success)).IsTrue().Because(string.Join(" ", verified.SelectMany(v => v.Failures).Select(f => f.Reason)));
        await Assert.That(Ancestors(verified[0]).OfType<ConnectionProof>().Single().IsGenuine).IsTrue().Because("each message descends from this daemon's proof of the connection");
        await Assert.That(Ancestors(verified[0]).OfType<VerifiedMessage>().Where(v => v != verified[0] && v.IsGenuine).Single()).IsSameReferenceAs(receiver.Pipeline.OwnCredential)
            .Because("the other daemon's verifications aren't believed here, only this pipeline's own");
        await Assert.That(verified.All(v => v.Subject is Credential)).IsTrue().Because("Verify checks the sending daemon's credential");
        await Assert.That(verified.Select(v => Ancestors(v).OfType<Number>().First().Value)).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    public async Task A_message_from_a_peer_may_do_what_one_from_any_Listen_may()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        using var folder = new TemporaryFolder();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Plain"
                Run
                    script = lua'return msg.Value * 2'
                    Sink as Doubled
                Save "{folder.Path}/written.txt"
                    Sink as Written
                Save "{folder.Path}/chosen-{"{msg.Value}"}.txt"
                    Sink as Chosen @errors
                Sink as Gated @permission=meep.files.write
                    Sink as Denied @errors
            Listen "meep://127.0.0.1:{port}/Trusted" @trust="meep.files.write:{folder.Path}/inbox/**"
                Save "{folder.Path}/inbox/{"{msg.Value}"}.txt"
                    Sink as Inside
                Save "{folder.Path}/outside-{"{msg.Value}"}.txt"
                    Sink as Outside @errors
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1
                Send "meep://127.0.0.1:{port}/Plain"
                Send "meep://127.0.0.1:{port}/Trusted"
            """, trust: peers.SenderTrust);

        foreach (var sink in new[] { "Doubled", "Written", "Chosen", "Denied", "Inside", "Outside" })
            await Until(() => receiver.Run.At(sink).Count >= 1, because: () => $"nothing came to {sink}\n{Said(receiver, sender)}");

        await Assert.That(receiver.Run.At("Doubled").Single().ToText()).IsEqualTo("2").Because(Said(receiver, sender));
        // Save passes a message on without waiting for its file, so the file can come after the message does.
        await Until(() => File.Exists(Path.Combine(folder.Path, "written.txt")), because: () => $"the pipeline named the file in full\n{Said(receiver, sender)}");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "chosen-1.txt"))).IsFalse();
        await Assert.That(receiver.Run.At("Chosen").OfType<PermissionDenied>().Single().Reasons.Single()).Contains("brings in text from outside, so what's made from its messages can't choose ");
        await Assert.That(receiver.Run.At("Gated")).IsEmpty().Because("a gate asks who vouches for the message");
        await Until(() => File.Exists(Path.Combine(folder.Path, "inbox", "1.txt")), because: () => $"@trust lets the message choose a file there\n{Said(receiver, sender)}");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "outside-1.txt"))).IsFalse();
    }

    [Test]
    public async Task What_the_sending_pipeline_narrowed_stays_narrowed_whatever_the_Listen_trusts()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        using var folder = new TemporaryFolder();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/All" @trust=all
                Save "{folder.Path}/{"{msg.Value}"}.txt"
                    Sink as Saved
                    Sink as Refused @errors
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1
                Send "meep://127.0.0.1:{port}/All"
            Numbers to=1 @trust=none
                Tally step=10
                    Send "meep://127.0.0.1:{port}/All"
            """, trust: peers.SenderTrust);

        await Until(() => File.Exists(Path.Combine(folder.Path, "1.txt")) && receiver.Run.At("Refused").Count >= 1, because: () => Said(receiver, sender));
        await Assert.That(receiver.Run.At("Refused").OfType<PermissionDenied>().Single().Reasons.Single()).Contains("has @trust=none");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "10.txt"))).IsFalse();
    }

    [Test]
    public async Task A_live_change_to_holds_reaches_messages_from_a_peer_already_connected()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        using var folder = new TemporaryFolder();
        var port = TestServer.FreePort();
        var text = $"""
            #holds meep.network.listen meep.files.write
            Listen "meep://127.0.0.1:{port}/Notes"
                Save "{folder.Path}/written.txt"
                    Sink as Saved
                    Sink as Refused @errors
            """;
        await using var receiver = TestRun.BeginLive(text, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Interval 50ms
                Send "meep://127.0.0.1:{port}/Notes" connections=true
                    Sink
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Saved").Count >= 1, because: () => Said(sender));
        await Assert.That(receiver.Run.At("Refused")).IsEmpty();

        var change = await receiver.Pipeline.ChangeAsync(text.Replace(" meep.files.write", "", StringComparison.Ordinal));
        await Assert.That(change.Applied).IsTrue().Because(string.Join("\n", change.Diagnostics));

        await Until(() => receiver.Run.At("Refused").OfType<PermissionDenied>().Any(), because: () => Said(sender));
        await Assert.That(sender.Run.At("Sink").OfType<MeepConnected>().Count()).IsEqualTo(1).Because("the peer stayed connected through the change");
    }

    [Test]
    public async Task Each_message_keeps_its_type_order_and_named_ancestors()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Words"
                WriteLine "{"{fam.Nums.Value}"}"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=20 as Nums
                Tally step=10
                    Send "meep://127.0.0.1:{port}/Words"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 20 && receiver.Run.Output.ToString().Count(c => c == '\n') >= 20, because: () => Said(receiver, sender));
        await Assert.That(receiver.Run.Output.ToString()).IsEqualTo(string.Concat(Enumerable.Range(1, 20).Select(n => $"{n}\n"))).Because(Said(receiver, sender));
        var tallies = receiver.Run.At("Sink").Cast<Number>().ToList();

        await Assert.That(tallies.Select(n => n.Value)).IsEquivalentTo(Enumerable.Range(1, 20).Select(n => n * 10).ToList()).Because("they arrive in order, as Numbers");
        await Assert.That(tallies.Select(n => ((Number)n.Fam["Nums"]!).Value)).IsEquivalentTo(Enumerable.Range(1, 20).ToList()).Because("the ancestor the pipeline names keeps its content");
    }

    [Test]
    public async Task A_message_that_cant_be_read_here_arrives_as_a_stub_and_the_Listen_says_why()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Words"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Fussy
                Send "meep://127.0.0.1:{port}/Words"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 1 && receiver.Run.Notices.Any(n => n.Contains("Fuss couldn't be read")), because: () => Said(receiver, sender));
        await Assert.That(((MessageStub)receiver.Run.At("Sink").Single()).Why).IsEqualTo("Fuss couldn't be read: this version doesn't know Dire");
        await Assert.That(receiver.Run.Notices.Single(n => n.Contains("Fuss couldn't be read"))).IsEqualTo("Listen #1 couldn't read all of what arrived at inbox Words: Fuss couldn't be read: this version doesn't know Dire");
    }

    [Test]
    public async Task An_ancestor_read_after_msg_in_an_expression_keeps_its_content_too()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        // Each name is read in one place, after a member of msg the loader can't know a peer's messages have.
        await using var receiver = TestRun.Begin($$"""
            Listen "meep://127.0.0.1:{{port}}/Words"
                WriteLine "{msg.Value}: {fam.Nums.Value}"
                Where msg.Value == fam.Pairs.Value * 5
                    Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=3 as Nums
                Tally step=2 as Pairs
                    Tally step=10
                        Send "meep://127.0.0.1:{port}/Words"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 3 && receiver.Run.Output.ToString().Count(c => c == '\n') >= 3, because: () => Said(receiver, sender));
        await Assert.That(receiver.Run.Output.ToString()).IsEqualTo("10: 1\n20: 2\n30: 3\n").Because(Said(receiver, sender));
        await Assert.That(receiver.Run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([10, 20, 30]);
    }

    [Test]
    public async Task A_sender_without_meep_peer_send_is_refused_before_anything_is_read()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync(senderPermissions: [MeepPermissions.PeerReceive]);
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Frames"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1
                Send "meep://127.0.0.1:{port}/Frames"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.Notices.Any(n => n.Contains("refused a connection")), because: () => Said(receiver, sender));
        await Until(() => sender.Run.Notices.Any(n => n.Contains("not connected") && n.Contains("meep.peer.send")), because: () => Said(receiver, sender));

        await Assert.That(receiver.Run.Notices.First(n => n.Contains("refused"))).Contains("meep.peer.send");
        await Assert.That(receiver.Run.At("Sink").Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_receiver_without_meep_peer_receive_is_sent_nothing()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync(receiverPermissions: [MeepPermissions.PeerSend]);
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Frames"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1
                Send "meep://127.0.0.1:{port}/Frames"
            """, trust: peers.SenderTrust);

        await Until(() => sender.Run.Notices.Any(n => n.Contains("isn't trusted to receive")), because: () => Said(receiver, sender));

        await Assert.That(sender.Run.Notices.First(n => n.Contains("isn't trusted to receive"))).Contains("meep.peer.receive");
        await Assert.That(receiver.Run.At("Sink").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Messages_sent_while_the_other_daemon_is_down_arrive_once_it_is_up()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var sender = TestRun.Begin($"""
            Numbers to=5 as Nums
                Send "meep://127.0.0.1:{port}/Late" connections=true drain=1m
                    Sink
            """, trust: peers.SenderTrust);
        await Until(() => sender.Run.At("Sink").OfType<MeepDisconnected>().Any());

        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Late"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);

        // Send waits up to 30 s between tries, and under load the receiver can take long enough to start that it has.
        await Until(() => receiver.Run.At("Sink").Count >= 5, because: () => Said(receiver, sender), timeout: TimeSpan.FromSeconds(45));
        await Assert.That(receiver.Run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo([1, 2, 3, 4, 5]);
        await Assert.That(sender.Run.At("Sink").OfType<MeepConnected>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task A_Send_counts_the_tries_that_didnt_connect_and_what_it_sent_once_one_did()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var sender = TestRun.Begin($"""
            Numbers to=5 as Nums
                Send "meep://127.0.0.1:{port}/Counted" connections=true drain=1m
                    Sink
            """, trust: peers.SenderTrust);
        await Until(() => sender.Run.At("Sink").OfType<MeepDisconnected>().Any());
        var down = Places(sender, arrivals: false).Single();
        await Assert.That(down.Place).IsEqualTo($"127.0.0.1:{port}");
        await Assert.That(down.Failed).IsGreaterThanOrEqualTo(1).Because("nothing was listening there");
        await Assert.That((down.Sent, down.Rejected)).IsEqualTo((0L, 0L));

        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Counted"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await Until(() => receiver.Run.At("Sink").Count >= 5, because: () => Said(receiver, sender), timeout: TimeSpan.FromSeconds(45));

        await Until(() => Places(sender, arrivals: false).Single().Sent == 5, because: () => Said(receiver, sender));
        var from = Places(receiver, arrivals: true).Single();
        await Assert.That(from.Place).IsEqualTo("127.0.0.1").Because("a Send whose host has no ID has no origin, so it's counted by its address");
        await Assert.That(from.Received).IsEqualTo(5);
        await Assert.That(from.BytesReceived).IsEqualTo(Places(sender, arrivals: false).Single().BytesSent).Because("both ends count the same segments");
    }

    [Test]
    public async Task A_refused_connection_is_counted_as_rejected_at_both_ends()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync(senderPermissions: [MeepPermissions.PeerReceive]);
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Refused"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1 as Nums
                Send "meep://127.0.0.1:{port}/Refused" drain=1m
            """, trust: peers.SenderTrust);

        await Until(() => Places(sender, arrivals: false).Any(p => p.Rejected > 0), because: () => Said(receiver, sender));
        var to = Places(sender, arrivals: false).Single();
        await Assert.That((to.Sent, to.Failed)).IsEqualTo((0L, 0L));
        var from = Places(receiver, arrivals: true).Single();
        await Assert.That(from.Place).IsEqualTo("127.0.0.1").Because("it said nothing of who it is that can be believed");
        await Assert.That(from.Rejected).IsGreaterThanOrEqualTo(1);
        await Assert.That(from.Received).IsEqualTo(0);
    }

    [Test]
    public async Task A_frame_too_long_for_the_inbox_is_counted_as_rejected_at_both_ends()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Short" max-size=200
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=20 as Nums
                Send "meep://127.0.0.1:{port}/Short" drain=1m
            """, trust: peers.SenderTrust);

        await Until(() => Places(sender, arrivals: false).Any(p => p.Rejected > 0) && Places(receiver, arrivals: true).Any(p => p.Rejected > 0), because: () => Said(receiver, sender));
        await Assert.That(Places(sender, arrivals: false).Single().Failed).IsEqualTo(0).Because("the connection opened");
        await Assert.That(Places(receiver, arrivals: true).Single().Received).IsEqualTo(0);
    }

    [Test]
    public async Task A_deadline_travels_as_the_time_it_had_left()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Soon"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1 @expires=1h
                Send "meep://127.0.0.1:{port}/Soon"
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 1, because: () => Said(receiver, sender));
        var left = receiver.Run.At("Sink").Single().Expires!.Value.Remaining;

        await Assert.That(left).IsGreaterThan(TimeSpan.FromMinutes(59));
        await Assert.That(left).IsLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [Test]
    public async Task Each_message_from_a_peer_has_the_receivers_default_lifetime_from_when_it_arrives()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            defaults
                expires = 1h
            Listen "meep://127.0.0.1:{port}/Steady"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Interval 50ms
                Send "meep://127.0.0.1:{port}/Steady" connections=true
                    Sink
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 1, because: () => Said(receiver, sender));
        var earliest = Deadline.After(TimeSpan.FromHours(1)); // the least a message that arrives from now on may have
        // Not simply the next few: a slow start leaves a backlog, which arrives together and may be here already.
        await Until(() => receiver.Run.At("Sink")[^1].Expires!.Value >= earliest, because: () => $"a message's hour starts when it arrives, not when the first one did\n{Said(receiver, sender)}");

        await Assert.That(sender.Run.At("Sink").OfType<MeepConnected>().Count()).IsEqualTo(1).Because("they all came on one connection");
    }

    [Test]
    public async Task With_deadlines_utc_a_deadline_is_read_on_the_receivers_clock()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Clock"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=1 @expires=1h
                Send "meep://127.0.0.1:{port}/Clock" deadlines=utc
            """, trust: peers.SenderTrust);

        await Until(() => receiver.Run.At("Sink").Count >= 1, because: () => Said(receiver, sender));
        var got = receiver.Run.At("Sink").Single();
        var expected = got.Created.ToUniversalTime() + TimeSpan.FromHours(1) - DateTime.UtcNow;
        var left = got.Expires!.Value.Remaining;

        await Assert.That((left - expected).Duration()).IsLessThan(TimeSpan.FromSeconds(1));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task With_lossless_a_slow_module_further_down_slows_the_sender_instead_of_dropping(bool lossless)
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Slow" lossless={(lossless ? "true" : "false")}
                Tally step=1
                    Dawdle @buffer=2
                        Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=200
                Send "meep://127.0.0.1:{port}/Slow"
            """, trust: peers.SenderTrust);

        if (lossless)
        {
            await Until(() => receiver.Run.At("Sink").Count >= 200, because: () => Said(receiver, sender));
            await Assert.That(receiver.Run.At("Sink").Cast<Number>().Select(n => n.Value)).IsEquivalentTo(Enumerable.Range(1, 200));
        }
        else
        {
            // Without it, Dawdle's buffer of 2 drops its oldest, as any buffer does.
            await Until(() => receiver.Run.At("Sink").Cast<Number>().Any(n => n.Value == 200), because: () => Said(receiver, sender));
            await Assert.That(receiver.Run.At("Sink").Count).IsLessThan(200);
        }
    }

    [Test]
    public async Task A_message_that_comes_again_by_another_send_is_taken_once()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        var port = TestServer.FreePort();
        await using var receiver = TestRun.Begin($"""
            Listen "meep://127.0.0.1:{port}/Twice"
                Sink
            """, trust: peers.ReceiverTrust);
        await ListeningAsync(port);
        await using var sender = TestRun.Begin($"""
            Numbers to=3
                Send "meep://127.0.0.1:{port}/Twice"
                Send "meep://127.0.0.1:{port}/Twice"
            """, trust: peers.SenderTrust);

        // Once all three have come by both ways, three were dropped.
        int Again() => receiver.Run.Notices.Select(n => System.Text.RegularExpressions.Regex.Match(n, @"dropped (\d+) messages? that arrived at inbox Twice again")).Where(m => m.Success).Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        await Until(() => Again() >= 3 && receiver.Run.At("Sink").Count >= 3, because: () => Said(receiver, sender));

        await Assert.That(receiver.Run.At("Sink").Cast<Number>().Select(n => n.Value).Order()).IsEquivalentTo([1, 2, 3]).Because("each ID is taken once (Q456)");
    }

    [Test]
    public async Task Two_daemons_set_up_with_meep_trust_peer_send_to_an_inbox_on_the_daemons_own_address()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        var port = TestServer.FreePort();
        await using var daemons = await PeerDaemons.StartAsync(port);
        var (receiving, sending) = (daemons.Receiving, daemons.Sending);

        await receiving.Daemon.StartPipelineAsync(receiving.Write("inbox.meep", """
            Listen "meep:///Ticks"
                WriteLine "got {msg.Payload} {msg.Count}"
            """));
        await sending.Daemon.StartPipelineAsync(sending.Write("ticks.meep", $"""
            Interval 20ms count=5 payload="tick"
                Send "meep://127.0.0.1:{port}/Ticks"
            """));

        await Until(() => receiving.Output.ToString().Contains("got tick 5", StringComparison.Ordinal), because: () => $"receiving: {receiving.Output}{receiving.Log}\nsending: {sending.Output}{sending.Log}");
        await Assert.That(receiving.Output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)).IsEquivalentTo(Enumerable.Range(1, 5).Select(n => $"got tick {n}"));
    }

    [Test]
    public async Task Meep_peer_add_makes_two_machines_trust_each_other_and_can_run_again()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var here = DaemonLab.Create();
        await using var there = DaemonLab.Create();
        // Both are this Mac, so their authorities would both take its name.
        await Cli(here, "trust", "init", "--name", "here");
        await Cli(there, "trust", "init", "--name", "there");
        var remote = new InProcessMeep(there, "there.local");

        var said = new StringWriter();
        var failed = new StringWriter();
        var code = await new Meep2.Cli.PeerSetup(here.Options.Plugins, remote, said, failed).RunAsync(recordings: true, CancellationToken.None);

        await Assert.That(code).IsEqualTo(0).Because($"{said}{failed}");
        await Assert.That(said.ToString()).Contains("On there.local, the peer identity:");
        foreach (var lab in new[] { here, there })
            await Assert.That(File.Exists(TrustFolder.In(lab.Home).PeerCredential)).IsTrue();
        await Assert.That(await TrustListAsync(here)).Contains("there");
        await Assert.That(await TrustListAsync(there)).Contains("here");

        var again = new StringWriter();
        await Assert.That(await new Meep2.Cli.PeerSetup(here.Options.Plugins, remote, again, failed).RunAsync(recordings: true, CancellationToken.None)).IsEqualTo(0);
        await Assert.That(again.ToString()).Contains("already");
    }

    [Test]
    public async Task Meep_peer_add_says_which_step_failed_and_how_to_do_it_by_hand()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        await using var here = DaemonLab.Create();
        await Cli(here, "trust", "init", "--name", "here");
        var said = new StringWriter();
        var failed = new StringWriter();

        var code = await new Meep2.Cli.PeerSetup(here.Options.Plugins, new UnreachableMeep(), said, failed).RunAsync(recordings: false, CancellationToken.None);

        await Assert.That(code).IsEqualTo(1);
        await Assert.That(failed.ToString()).Contains("On far.local, the trust store, failed: ssh: connect to host far.local port 22: Connection refused");
        await Assert.That(failed.ToString()).Contains("ssh far.local 'PATH=\"$HOME/.local/bin:$PATH\" meep trust init'");
    }

    [Test]
    public async Task Over_ssh_each_word_is_quoted_for_the_other_machines_shell()
    {
        var ssh = new Meep2.Cli.SshMeep("pi@blackberry.local");
        await Assert.That(ssh.Host).IsEqualTo("blackberry.local");
        var manual = ssh.Manual(["trust", "add-authority", "my mac", "ssh-ed25519", "AAAA+/=", "it's"]);
        await Assert.That(manual).StartsWith("ssh pi@blackberry.local ");

        // What a shell here hands ssh: the destination, then the other machine's command untouched by this shell.
        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf '%s\\n' " + manual["ssh ".Length..]);
        using var shell = System.Diagnostics.Process.Start(start)!;
        await Assert.That(await shell.StandardOutput.ReadToEndAsync()).IsEqualTo(
            "pi@blackberry.local\n" +
            "PATH=\"$HOME/.local/bin:$PATH\" meep trust add-authority 'my mac' ssh-ed25519 AAAA+/= 'it'\\''s'\n");
    }

    private static async Task<string> TrustListAsync(DaemonLab lab)
    {
        var output = new StringWriter();
        await Meep2.Cli.MeepCommand.RunAsync(["trust", "list"], output, new StringWriter(), lab.Options.Plugins, CancellationToken.None);
        return output.ToString();
    }

    // Another machine's meep, run in this process against another lab's folder, as SSH would run it there.
    private sealed class InProcessMeep(DaemonLab lab, string host) : Meep2.Cli.IRemoteMeep
    {
        public string Host => host;

        public async Task<Meep2.Shared.ProgramResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var code = await Meep2.Cli.MeepCommand.RunAsync([.. arguments], output, error, lab.Options.Plugins, cancellationToken);
            return new Meep2.Shared.ProgramResult(code, output.ToString(), error.ToString());
        }

        public string Manual(IReadOnlyList<string> arguments) => new Meep2.Cli.SshMeep(host).Manual(arguments);
    }

    // A machine SSH can't reach.
    private sealed class UnreachableMeep : Meep2.Cli.IRemoteMeep
    {
        public string Host => "far.local";

        public Task<Meep2.Shared.ProgramResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            Task.FromResult(new Meep2.Shared.ProgramResult(255, "", "ssh: connect to host far.local port 22: Connection refused"));

        public string Manual(IReadOnlyList<string> arguments) => new Meep2.Cli.SshMeep(Host).Manual(arguments);
    }

    // Runs a meep command against the lab's folder, failing the test if it fails.
    internal static async Task Cli(DaemonLab lab, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Meep2.Cli.MeepCommand.RunAsync(args, output, error, lab.Options.Plugins, CancellationToken.None);
        if (code != 0)
            throw new InvalidOperationException($"meep {string.Join(" ", args)} failed ({code}): {error}{output}");
    }

    [Test]
    public async Task The_daemons_inbox_needs_a_daemon_or_a_port()
    {
        var run = await TestRun.Start("""
            Listen "meep:///Frames"
                Sink
            """);
        var said = run.Diagnostics + string.Join(" ", run.At("Sink").OfType<ErrorMessage>().Select(u => u.Error)) + string.Join(" ", run.Notices);
        await Assert.That(said).Contains("isn't run by a daemon").Because(said);
    }

    // Long enough for a Listen to make its certificate and start, and a Send to try again, on a machine running every test.
    private static readonly TimeSpan s_crossing = TimeSpan.FromSeconds(30);

    // Waits until something takes connections on the port: the receiving Listen, once it has made its certificate.
    private static async Task ListeningAsync(int port)
    {
        await Until(() =>
        {
            using var probe = new System.Net.Sockets.TcpClient();
            try
            {
                probe.Connect(System.Net.IPAddress.Loopback, port);
                return true;
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
        }, timeout: s_crossing);
    }

    // Waits for a condition, saying why the test waited in vain if it never came true.
    private static async Task Until(Func<bool> condition, Func<string>? because = null, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? s_crossing);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The condition never came true.\n{because?.Invoke()}");
            await Task.Delay(10);
        }
    }

    // The places the pipeline's one module that counts any has counted: where messages came from, or where they went.
    private static IReadOnlyList<Meep2.Runtime.PeerCount> Places(TestRun.Running running, bool arrivals) =>
        running.Pipeline.ReadPeers(arrivals).SingleOrDefault().Places ?? [];

    // What both pipelines said, for a test that waited in vain.
    private static string Said(TestRun.Running receiver, TestRun.Running sender) =>
        $"receiver: {Said(receiver)}\nsender: {Said(sender)}";

    private static string Said(TestRun.Running running) =>
        string.Join(" | ", running.Run.Notices.Concat(running.Run.Unhandled.Select(u => u.Error)).Append(running.Run.Diagnostics).Append(running.Run.Output.ToString())
            .Concat(running.Run.Received.Select(r => $"{r.Module} got {r.Message}")).Append(running.Pipeline.ToString() ?? ""));

    // A message and all its ancestors, nearest first.
    private static List<Message> Ancestors(Message message)
    {
        var found = new List<Message>();
        var queue = new Queue<Message>([message]);
        while (queue.TryDequeue(out var next))
        {
            if (found.Contains(next))
                continue;
            found.Add(next);
            foreach (var parent in next.Parents)
                queue.Enqueue(parent);
        }
        return found;
    }
}

/// <summary>
/// Two daemons running with a peer identity each, trusting each other's authority, as <c>meep trust peer</c> and
/// <c>meep trust add-authority</c> set them up: one with a <c>listen</c> address of its own, for inboxes, and one that
/// sends to it.
/// </summary>
internal sealed class PeerDaemons : IAsyncDisposable
{
    private readonly TestPki _pki = new("CN=Daemons");
    private readonly TemporaryFolder _files = new();

    private PeerDaemons(int port)
    {
        var serverFile = _pki.IssueToFile(Path.Combine(_files.Path, "server.pem"), "CN=localhost", 1, server: true);
        Receiving = DaemonLab.Create(options => options with { Remote = new Meep2.Daemon.RemoteAccess($"https://127.0.0.1:{port}", serverFile) });
        Sending = DaemonLab.Create();
    }

    /// <summary>The daemon that listens on the port.</summary>
    public DaemonLab Receiving { get; }

    /// <summary>The daemon that sends to it.</summary>
    public DaemonLab Sending { get; }

    public static async Task<PeerDaemons> StartAsync(int port)
    {
        var daemons = new PeerDaemons(port);
        var (receiving, sending) = (daemons.Receiving, daemons.Sending);
        foreach (var lab in new[] { receiving, sending })
        {
            await MeepTransportTests.Cli(lab, "trust", "init", "--name", lab == receiving ? "receiving" : "sending");
            await MeepTransportTests.Cli(lab, "trust", "peer");
        }
        await MeepTransportTests.Cli(receiving, "trust", "add-authority", "sending", TrustFolder.In(sending.Home).AuthorityPublicKey);
        await MeepTransportTests.Cli(sending, "trust", "add-authority", "receiving", TrustFolder.In(receiving.Home).AuthorityPublicKey);
        await receiving.Daemon.StartAsync();
        await sending.Daemon.StartAsync();
        return daemons;
    }

    public async ValueTask DisposeAsync()
    {
        await Sending.DisposeAsync();
        await Receiving.DisposeAsync();
        _files.Dispose();
        _pki.Dispose();
    }
}

/// <summary>
/// Two daemons' trust stores, each trusting the other's authority, and each with a peer identity issued by its own
/// authority, holding the permissions given: both <c>meep.peer.send</c> and <c>.receive</c> unless the test says.
/// </summary>
internal sealed class PeerPair : IDisposable
{
    private readonly VerifyLab _sender;
    private readonly VerifyLab _receiver;

    private PeerPair(VerifyLab sender, VerifyLab receiver)
    {
        _sender = sender;
        _receiver = receiver;
        SenderTrust = TrustStoreSource.Of(sender.Store());
        ReceiverTrust = TrustStoreSource.Of(receiver.Store());
    }

    public TrustStoreSource SenderTrust { get; }

    public TrustStoreSource ReceiverTrust { get; }

    public static async Task<PeerPair> CreateAsync(string[]? senderPermissions = null, string[]? receiverPermissions = null)
    {
        var sender = await VerifyLab.CreateAsync();
        var receiver = await VerifyLab.CreateAsync();
        await IdentityAsync(sender, "sender", senderPermissions ?? [MeepPermissions.PeerSend, MeepPermissions.PeerReceive]);
        await IdentityAsync(receiver, "receiver", receiverPermissions ?? [MeepPermissions.PeerSend, MeepPermissions.PeerReceive]);
        sender.Folder.AddAuthority("receiver-ca", PublicKey.Parse("receiver-ca", receiver.Credentials.AuthorityPublicKey), [TrustStore.CredentialNamespace]);
        receiver.Folder.AddAuthority("sender-ca", PublicKey.Parse("sender-ca", sender.Credentials.AuthorityPublicKey), [TrustStore.CredentialNamespace]);
        return new PeerPair(sender, receiver);
    }

    // The lab's subject key as the daemon's peer key, with a credential holding the permissions.
    private static async Task IdentityAsync(VerifyLab lab, string name, string[] permissions)
    {
        var options = new List<string> { "-V", "-1h:+1h", "-I", name, "-n", name };
        foreach (var permission in permissions)
            options.AddRange(["-O", $"extension:{permission}@meep"]);
        var credential = await lab.Credentials.IssueTextAsync([.. options]);
        File.Copy(lab.Credentials.SubjectPrivateKeyFile, lab.Folder.PeerKey);
        File.WriteAllText(lab.Folder.PeerCredential, credential);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(lab.Folder.PeerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(lab.Folder.PeerCredential, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public void Dispose()
    {
        _sender.Dispose();
        _receiver.Dispose();
    }
}
