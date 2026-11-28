using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Listen.TCP and Listen.WebSocket challenge connections, and Send answers with a credential; Listen.HTTP and
/// Listen.WebSocket ask for client certificates; <c>meep-names</c> adds to the names a signature may be for
/// (permissions phase 7).
/// </summary>
public sealed class ConnectionProofTests
{
    // A trust store whose authority issued a credential to the lab's subject, whose key is in a file.
    private static async Task<(VerifyLab Lab, string Credential)> LabAsync(params string[] options)
    {
        var lab = await VerifyLab.CreateAsync();
        var text = await lab.Credentials.IssueTextAsync(["-V", "-1h:+1h", "-I", "alice", "-n", "alice", .. options]);
        var file = Path.Combine(lab.Home, "alice-cert.pub");
        File.WriteAllText(file, text);
        return (lab, file);
    }

    private static IReadOnlyList<VerifiedMessage> Verified(TestRun.Running running) => [.. running.Run.At("Sink").OfType<VerifiedMessage>()];

    [Test]
    public async Task Send_answers_a_websocket_challenge_and_Verify_checks_the_connections_proof()
    {
        var (lab, credential) = await LabAsync("-O", "extension:ReadNotes@meep");
        using var _ = lab;
        var port = TestServer.FreePort();
        await using var server = TestRun.Begin($"""
            Listen "ws://127.0.0.1:{port}/feed/" challenge=required
                Verify
                    Sink
            """, trust: TrustStoreSource.Of(lab.Store()));
        await using var client = TestRun.Begin($"""
            Interval 20ms count=2
                Send "ws://127.0.0.1:{port}/feed/" credential='{credential}' identity='{lab.Credentials.SubjectPrivateKeyFile}'
            """);

        await Wait.Until(() => Verified(server).Count >= 2);
        var verified = Verified(server);

        await Assert.That(verified.All(v => v.Success)).IsTrue().Because(string.Join(" ", verified.SelectMany(v => v.Failures).Select(f => f.Reason)));
        await Assert.That(verified.All(v => v.Proof == Proof.Connection)).IsTrue();
        await Assert.That(verified[0].Permissions.Select(p => p.ToString())).Contains("ReadNotes");
        await Assert.That(verified[0].Notes.Single()).Contains("isn't encrypted");
        await Assert.That(Ancestors(verified[0]).Any(m => m is ConnectionProof)).IsTrue();
        await Assert.That(ReferenceEquals(ProofOf(verified[0]), ProofOf(verified[1]))).IsTrue().Because("both came on one connection");
    }

    private static ConnectionProof ProofOf(Message message) => Ancestors(message).OfType<ConnectionProof>().Single();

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

    [Test]
    public async Task Send_answers_a_tcp_challenge()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        var port = TestServer.FreePort();
        await using var server = TestRun.Begin($"""
            Listen "tcp://127.0.0.1:{port}" challenge=required
                Verify
                    Sink
            """, trust: TrustStoreSource.Of(lab.Store()));
        await using var client = TestRun.Begin($"""
            Interval 20ms count=1
                Send "tcp://127.0.0.1:{port}" text="hello" credential='{credential}' identity='{lab.Credentials.SubjectPrivateKeyFile}'
            """);

        await Wait.Until(() => Verified(server).Count >= 1);
        var verified = Verified(server).Single();

        await Assert.That(verified.Success).IsTrue().Because(string.Join(" ", verified.Failures.Select(f => f.Reason)));
        await Assert.That(verified.Proof).IsEqualTo(Meep2.SDK.Security.Proof.Connection);
        await Assert.That(Ancestors(verified).OfType<IHasText>().First().Text).IsEqualTo("hello");
    }

    [Test]
    public async Task A_connection_that_doesnt_answer_a_required_challenge_is_closed_and_an_optional_one_lets_it_in()
    {
        var requiredPort = TestServer.FreePort();
        var optionalPort = TestServer.FreePort();
        await using var required = TestRun.Begin($"""
            Listen "ws://127.0.0.1:{requiredPort}/feed/" challenge=required
                Sink
            """);
        await using var optional = TestRun.Begin($"""
            Listen "tcp://127.0.0.1:{optionalPort}" challenge=optional
                Sink
            """);

        using var socket = await ConnectAsync(new Uri($"ws://127.0.0.1:{requiredPort}/feed/"));
        var challenge = await ReceiveTextAsync(socket);
        await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);
        var closed = await ReceiveTextAsync(socket);
        using var tcp = new TcpClient();
        await Wait.Until(async () =>
        {
            try
            {
                await tcp.ConnectAsync(IPAddress.Loopback, optionalPort);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        });
        var stream = tcp.GetStream();
        var line = await ReadLineAsync(stream);
        await stream.WriteAsync("plain\nsecond\n"u8.ToArray());
        await Wait.Until(() => optional.Run.At("Sink").Count >= 2);

        await Assert.That(ConnectionChallenge.TryReadChallenge(challenge!, out _)).IsTrue();
        await Assert.That(closed).IsNull();
        await Assert.That(socket.CloseStatus).IsEqualTo(WebSocketCloseStatus.PolicyViolation);
        await Wait.Until(() => !required.Run.Notices.IsEmpty);
        await Assert.That(required.Run.At("Sink").Count).IsEqualTo(0).Because("a refusal is logged, not emitted (Q330)");
        await Assert.That(required.Run.Unhandled.Count).IsEqualTo(0);
        await Assert.That(required.Run.Notices.Single()).Contains("closed the WebSocket from").And.Contains("its first message wasn't an answer to the challenge");
        await Assert.That(line).StartsWith("MEEP-CHALLENGE 1 ");
        await Assert.That(optional.Run.At("Sink").OfType<IHasText>().Select(m => m.Text)).IsEquivalentTo(["plain", "second"]);
    }

    [Test]
    public async Task An_answer_for_another_challenge_or_address_or_server_doesnt_verify_and_meep_names_add_to_the_audience()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        var text = File.ReadAllText(credential);
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var port = TestServer.FreePort();
        var address = $"ws://127.0.0.1:{port}/feed/";
        await using var server = TestRun.Begin($"""
            Listen "{address}" challenge=required
                Verify
                    Sink
            """, trust: TrustStoreSource.Of(lab.Store()), meepNames: ["meep.example.com"]);

        async Task Answer(Func<string, string> nonce, string signedAddress, string? binding)
        {
            var count = Verified(server).Count; // before connecting, so a quick verification isn't counted already
            using var socket = await ConnectAsync(new Uri(address));
            var challenge = await ReceiveTextAsync(socket);
            ConnectionChallenge.TryReadChallenge(challenge!, out var sent);
            var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce(sent), signedAddress, binding), ConnectionChallenge.Namespace);
            await socket.SendAsync(Encoding.UTF8.GetBytes(ConnectionChallenge.AnswerLine(signedAddress, text, signature.ToBinary())), WebSocketMessageType.Text, true, CancellationToken.None);
            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            await Wait.Until(() => Verified(server).Count > count);
        }

        await Answer(sent => sent, address, null);
        await Answer(_ => "an-old-challenge-from-another-connection", address, null);
        await Answer(sent => sent, $"ws://elsewhere.example.org:{port}/feed/", null);
        await Answer(sent => sent, $"ws://meep.example.com:{port}/feed/", null);
        await Answer(sent => sent, address, "a server certificate this connection didn't have");
        var verified = Verified(server);

        await Assert.That(verified[0].Success).IsTrue();
        await Assert.That(verified[1].Failures.Single().Code).IsEqualTo(VerificationFailureCode.BadSignature);
        await Assert.That(verified[2].Failures.Single().Code).IsEqualTo(VerificationFailureCode.WrongAudience);
        await Assert.That(verified[2].Failures.Single().Reason).Contains("or the daemon's meep-names (meep.example.com)");
        await Assert.That(verified[3].Success).IsTrue().Because("meep.example.com is one of meep-names");
        await Assert.That(verified[4].Failures.Single().Code).IsEqualTo(VerificationFailureCode.BadSignature);
    }

    [Test]
    public async Task A_signed_request_for_one_of_meep_names_verifies()
    {
        using var lab = await VerifyLab.CreateAsync();
        var credential = await lab.IssueAsync();
        var signer = new RequestSigner(RequestSigner.With(lab.Subject), credential) { Url = "https://meep.example.com/notes" };
        var store = TrustStoreSource.Of(lab.Store());

        var without = await VerifyAsync(store, [], signer.Request());
        var with = await VerifyAsync(store, ["meep.example.com"], signer.Request());
        var audience = await VerifyAsync(store, ["meep.example.com"], (signer with { Url = "https://api.example.org/notes" }).Request(), "api.example.org");

        await Assert.That(without.Failures.Single().Code).IsEqualTo(VerificationFailureCode.WrongAudience);
        await Assert.That(with.Success).IsTrue();
        await Assert.That(audience.Success).IsTrue().Because("audience= adds to meep-names");
    }

    private static async Task<VerifiedMessage> VerifyAsync(TrustStoreSource store, IReadOnlyList<string> meepNames, Message message, string? audience = null)
    {
        var collect = new Collect<VerifiedMessage>();
        var builder = new PipelineBuilder("verify", new PipelineOptions { Trust = store, MeepNames = meepNames });
        builder.Chain(
            builder.AddSource(() => new Messages([message])),
            builder.AddVerb("Verify", VerifyLab.Inflections(new VerifyParameters { Audience = audience, From = Computed<string>.From(m => ((Meep2.Modules.HttpRequest)m).Headers["Meep-Credential"]) })),
            builder.Add(() => collect));
        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        return collect.Received.Single();
    }

    [Test]
    public async Task Listen_asks_for_client_certificates_and_Verify_checks_the_one_tls_proved()
    {
        var (lab, _) = await LabAsync();
        using var __ = lab;
        using var pki = new TestPki("CN=Clients");
        lab.Folder.AddRoot("clients", pki.Root.RawData);
        using var serverCertificate = pki.IssueWithKey("CN=localhost", 1, server: true);
        var serverFile = Path.Combine(lab.Home, "server.pem");
        using (var key = serverCertificate.GetECDsaPrivateKey()!)
            File.WriteAllText(serverFile, serverCertificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
        using var alice = pki.IssueWithKey("CN=alice", 2);
        var port = TestServer.FreePort();
        await using var server = TestRun.Begin($$"""
            Listen "https://127.0.0.1:{{port}}/" certificate='{{serverFile}}' client-certificate=required
                Verify
                    Sink
                    Send text="{msg.Success}"
            """, trust: TrustStoreSource.Of(lab.Store()));

        using var withCertificate = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == serverCertificate.Thumbprint };
        withCertificate.ClientCertificates.Add(alice);
        using var client = new HttpClient(withCertificate) { Timeout = Wait.Limit };
        string? answer = null;
        await Wait.Until(async () =>
        {
            try
            {
                answer = await client.GetStringAsync($"https://127.0.0.1:{port}/");
                return true;
            }
            catch (HttpRequestException exception) when (exception.InnerException is SocketException)
            {
                return false;
            }
        });
        using var withoutCertificate = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var anonymous = new HttpClient(withoutCertificate) { Timeout = Wait.Limit };
        var refused = await Assert.That(async () => await anonymous.GetStringAsync($"https://127.0.0.1:{port}/")).Throws<HttpRequestException>();
        var verified = Verified(server).Single();

        await Assert.That(answer).IsEqualTo("True");
        await Assert.That(verified.Kind).IsEqualTo(VerificationKind.Certificate);
        await Assert.That(verified.Proof).IsEqualTo(Meep2.SDK.Security.Proof.Tls);
        await Assert.That(((Certificate)verified.Subject).Subject).IsEqualTo("CN=alice");
        await Assert.That(refused).IsNotNull();
    }

    [Test]
    public async Task Under_tls_a_websockets_answer_covers_the_servers_certificate()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var pki = new TestPki("CN=Servers");
        using var serverCertificate = pki.IssueWithKey("CN=localhost", 1, server: true);
        var serverFile = Path.Combine(lab.Home, "server.pem");
        using (var key = serverCertificate.GetECDsaPrivateKey()!)
            File.WriteAllText(serverFile, serverCertificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
        var port = TestServer.FreePort();
        var address = $"wss://127.0.0.1:{port}/feed/";
        await using var server = TestRun.Begin($"""
            Listen "{address}" certificate='{serverFile}' challenge=required
                Verify
                    Sink
            """, trust: TrustStoreSource.Of(lab.Store()));
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var text = File.ReadAllText(credential);

        async Task Answer(bool sameServer)
        {
            var count = Verified(server).Count; // before connecting, so a quick verification isn't counted already
            X509Certificate? seen = null;
            using var socket = await ConnectAsync(new Uri(address), (_, presented, _, _) =>
            {
                seen = presented;
                return presented?.GetCertHashString() == serverCertificate.GetCertHashString();
            });
            var challenge = await ReceiveTextAsync(socket);
            ConnectionChallenge.TryReadChallenge(challenge!, out var nonce);
            var binding = sameServer ? ConnectionChallenge.BindingOf(seen) : ConnectionChallenge.BindingOf(pki.Root);
            var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce, address, binding), ConnectionChallenge.Namespace);
            await socket.SendAsync(Encoding.UTF8.GetBytes(ConnectionChallenge.AnswerLine(address, text, signature.ToBinary())), WebSocketMessageType.Text, true, CancellationToken.None);
            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            await Wait.Until(() => Verified(server).Count > count);
        }

        await Answer(sameServer: true);
        await Answer(sameServer: false);
        var verified = Verified(server);

        await Assert.That(verified[0].Success).IsTrue().Because(string.Join(" ", verified[0].Failures.Select(f => f.Reason)));
        await Assert.That(verified[0].Notes).IsEmpty().Because("the connection is encrypted");
        await Assert.That(verified[1].Failures.Single().Code).IsEqualTo(VerificationFailureCode.BadSignature);
        await Assert.That(verified[1].Failures.Single().Reason).Contains("something in the middle");
    }

    [Test]
    public async Task Racing_a_names_addresses_connects_to_the_one_that_answers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var started = System.Diagnostics.Stopwatch.StartNew();
        // 192.0.2.1 is kept for documentation, so nothing answers there; tried one after the other, it would hold
        // the connection up until it timed out.
        using var socket = await Meep2.Modules.Racing.ConnectAsync([IPAddress.Parse("192.0.2.1"), IPAddress.Loopback], port, CancellationToken.None);

        await Assert.That(((IPEndPoint)socket.RemoteEndPoint!).Address).IsEqualTo(IPAddress.Loopback);
        await Assert.That(started.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Only_a_listen_may_mark_what_a_connection_proved()
    {
        var context = new NotAListen();
        var refused = await Assert.That(() => context.Challenge()).Throws<InvalidOperationException>();

        await Assert.That(refused!.Message).IsEqualTo("Only a Listen may issue a connection challenge.");
    }

    // A WebSocket to a Listen, waiting until it's listening.
    private static async Task<ClientWebSocket> ConnectAsync(Uri uri, RemoteCertificateValidationCallback? validate = null)
    {
        ClientWebSocket? connected = null;
        await Wait.Until(async () =>
        {
            var socket = new ClientWebSocket();
            if (validate is not null)
                socket.Options.RemoteCertificateValidationCallback = validate;
            try
            {
                await socket.ConnectAsync(uri, CancellationToken.None);
                connected = socket;
                return true;
            }
            catch (WebSocketException)
            {
                socket.Dispose();
                return false;
            }
        });
        return connected!;
    }

    // The next text message, or null once the connection closes.
    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        var count = 0;
        using var limit = new CancellationTokenSource(Wait.Limit);
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(count), limit.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            count += result.Count;
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(buffer, 0, count);
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var read = new List<byte>();
        var one = new byte[1];
        using var limit = new CancellationTokenSource(Wait.Limit);
        while (await stream.ReadAsync(one, limit.Token) == 1 && one[0] != (byte)'\n')
            read.Add(one[0]);
        return Encoding.UTF8.GetString([.. read]);
    }

    // A context for a module that isn't a Listen.
    private sealed class NotAListen : Meep2.SDK.Modules.ModuleContext
    {
        public override Meep2.SDK.Modules.ModuleInfo Module { get; } = new(1, "Sink", "Sink");

        public override CancellationToken Stopping => CancellationToken.None;

        public override void Emit(Message message)
        {
        }

        public override void Emit(Message message, Lease lease)
        {
        }

        public override Task<Meep2.SDK.Modules.MessageOutcome> EmitTracked(Message message) => throw new NotSupportedException();
    }
}
