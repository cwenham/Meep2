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
        await Assert.That(Ancestors(verified[0]).OfType<VerifiedMessage>().Where(v => v != verified[0]).All(v => !v.IsGenuine)).IsTrue().Because("the other daemon's verifications aren't believed here");
        await Assert.That(verified.All(v => v.Subject is Credential)).IsTrue().Because("Verify checks the sending daemon's credential");
        await Assert.That(verified.Select(v => Ancestors(v).OfType<Number>().First().Value)).IsEquivalentTo([1, 2, 3]);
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
    public async Task Two_daemons_set_up_with_meep_trust_peer_send_to_an_inbox_on_the_daemons_own_address()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        var port = TestServer.FreePort();
        using var pki = new TestPki("CN=Daemons");
        using var certificate = pki.IssueWithKey("CN=localhost", 1, server: true);
        using var files = new TemporaryFolder();
        await using var receiving = DaemonLab.Create(options => options with { Remote = new Meep2.Daemon.RemoteAccess($"https://127.0.0.1:{port}", WritePem(certificate, Path.Combine(files.Path, "server.pem"))) });
        await using var sending = DaemonLab.Create();
        foreach (var lab in new[] { receiving, sending })
        {
            await Cli(lab, "trust", "init", "--name", lab == receiving ? "receiving" : "sending");
            await Cli(lab, "trust", "peer");
        }
        await Cli(receiving, "trust", "add-authority", "sending", TrustFolder.In(sending.Home).AuthorityPublicKey);
        await Cli(sending, "trust", "add-authority", "receiving", TrustFolder.In(receiving.Home).AuthorityPublicKey);
        await receiving.Daemon.StartAsync();
        await sending.Daemon.StartAsync();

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

    // Runs a meep command against the lab's folder, failing the test if it fails.
    private static async Task Cli(DaemonLab lab, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Meep2.Cli.MeepCommand.RunAsync(args, output, error, lab.Options.Plugins, CancellationToken.None);
        if (code != 0)
            throw new InvalidOperationException($"meep {string.Join(" ", args)} failed ({code}): {error}{output}");
    }

    private static string WritePem(X509Certificate2 certificate, string file)
    {
        using var key = certificate.GetECDsaPrivateKey()!;
        File.WriteAllText(file, certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
        return file;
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
