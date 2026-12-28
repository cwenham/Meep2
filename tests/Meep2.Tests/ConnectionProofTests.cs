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
        using var tcp = await ConnectTcpAsync(optionalPort);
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
    [NotInParallel(MacKeychain.InUse)]
    public async Task Listen_asks_for_client_certificates_and_Verify_checks_the_one_tls_proved()
    {
        var (lab, _) = await LabAsync();
        using var __ = lab;
        using var pki = new TestPki("CN=Clients");
        lab.Folder.AddRoot("clients", pki.Root.RawData);
        var serverFile = pki.IssueToFile(Path.Combine(lab.Home, "server.pem"), "CN=localhost", 1, server: true);
        using var serverCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(serverFile));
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
    [NotInParallel(MacKeychain.InUse)]
    public async Task Under_tls_a_websockets_answer_covers_the_servers_certificate()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var pki = new TestPki("CN=Servers");
        var serverFile = pki.IssueToFile(Path.Combine(lab.Home, "server.pem"), "CN=localhost", 1, server: true);
        using var serverCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(serverFile));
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

    // A pipeline that saves what comes to a Listen at an address, and may only while its #holds says so. Save passes on
    // what it was refused too, and before it's written, so only the file says what was saved.
    private static string Saving(string listen, string file) => $"""
        #holds meep.network.listen meep.files.read meep.files.write
        Listen {listen}
            Save "{file}"
                Sink as Passed @no-errors
                Sink as Refused @errors
        """;

    // Sends a message on each open connection, takes meep.files.write out of the running pipeline's #holds, and sends two
    // more on each, none of which may be saved.
    private static async Task NarrowsHoldsAsync(TestRun.Live server, string text, string file, params Func<string, Task>[] connections)
    {
        var before = connections.Length * "before\n".Length;
        foreach (var send in connections)
            await send("before");
        await Wait.Until(() => Saved() >= before);
        await Assert.That(server.Run.At("Refused")).IsEmpty();

        var change = await server.Pipeline.ChangeAsync(text.Replace(" meep.files.write", "", StringComparison.Ordinal));
        await Assert.That(change.Applied).IsTrue().Because(string.Join("\n", change.Diagnostics));
        foreach (var send in connections)
        {
            await send("after");
            await send("again");
        }
        await Wait.Until(() => server.Run.At("Refused").Count >= connections.Length * 2 || Saved() > before);

        await Assert.That(Saved()).IsEqualTo(before).Because("the pipeline no longer holds meep.files.write");
        await Assert.That(server.Run.At("Refused").OfType<PermissionDenied>().Count()).IsEqualTo(connections.Length * 2);

        // The file's length, without opening it, which could get in Save's way.
        long Saved() => new FileInfo(file) is { Exists: true } info ? info.Length : 0;
    }

    // Answers the challenge on a new WebSocket, and returns what sends text on it.
    private static async Task<Func<string, Task>> ProveAsync(ClientWebSocket socket, string address, string? binding, SshSigner signer, string credential)
    {
        ConnectionChallenge.TryReadChallenge((await ReceiveTextAsync(socket))!, out var nonce);
        var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce, address, binding), ConnectionChallenge.Namespace);
        await SendAsync(socket, ConnectionChallenge.AnswerLine(address, credential, signature.ToBinary()));
        return text => SendAsync(socket, text);
    }

    // The same on a new TCP connection, whose messages are lines.
    private static async Task<Func<string, Task>> ProveAsync(TcpClient tcp, string address, SshSigner signer, string credential)
    {
        var stream = tcp.GetStream();
        ConnectionChallenge.TryReadChallenge(await ReadLineAsync(stream), out var nonce);
        var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce, address, null), ConnectionChallenge.Namespace);
        await SendLineAsync(ConnectionChallenge.AnswerLine(address, credential, signature.ToBinary()));
        return SendLineAsync;

        Task SendLineAsync(string line) => stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask();
    }

    private static Task SendAsync(ClientWebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    [Test]
    public async Task A_live_change_to_holds_reaches_a_websocket_that_has_proved_itself_already()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var address = $"ws://127.0.0.1:{TestServer.FreePort()}/feed/";
        var file = Path.Combine(lab.Home, "saved.txt");
        var text = Saving($"\"{address}\" challenge=required", file);
        await using var server = TestRun.BeginLive(text, trust: TrustStoreSource.Of(lab.Store()));
        using var socket = await ConnectAsync(new Uri(address));

        await NarrowsHoldsAsync(server, text, file, await ProveAsync(socket, address, binding: null, signer, File.ReadAllText(credential)));
    }

    [Test]
    public async Task A_live_change_to_holds_reaches_a_tcp_connection_that_has_proved_itself_already()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var port = TestServer.FreePort();
        var address = $"tcp://127.0.0.1:{port}";
        var file = Path.Combine(lab.Home, "saved.txt");
        var text = Saving($"\"{address}\" challenge=required", file);
        await using var server = TestRun.BeginLive(text, trust: TrustStoreSource.Of(lab.Store()));
        using var tcp = await ConnectTcpAsync(port);

        await NarrowsHoldsAsync(server, text, file, await ProveAsync(tcp, address, signer, File.ReadAllText(credential)));
    }

    // One connection that also answers the challenge and one that doesn't, to one Listen, since on macOS each certificate
    // with a key costs a turn in securityd's queue (Q681).
    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task A_live_change_to_holds_reaches_websockets_whose_client_certificate_tls_proved()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var pki = new TestPki("CN=Clients");
        var serverFile = pki.IssueToFile(Path.Combine(lab.Home, "server.pem"), "CN=localhost", 1, server: true);
        using var alice = pki.IssueWithKey("CN=alice", 2);
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var address = $"wss://127.0.0.1:{TestServer.FreePort()}/feed/";
        var file = Path.Combine(lab.Home, "saved.txt");
        var text = Saving($"\"{address}\" certificate='{serverFile}' client-certificate=required challenge=optional", file);
        await using var server = TestRun.BeginLive(text, trust: TrustStoreSource.Of(lab.Store()));
        X509Certificate? seen = null;
        bool Accept(object sender, X509Certificate? presented, X509Chain? chain, SslPolicyErrors errors)
        {
            seen = presented;
            return true;
        }
        using var unproven = await ConnectAsync(new Uri(address), Accept, alice);
        using var proven = await ConnectAsync(new Uri(address), Accept, alice);
        var binding = ConnectionChallenge.BindingOf(seen);

        await NarrowsHoldsAsync(server, text, file,
            await ProveAsync(proven, address, binding, signer, File.ReadAllText(credential)),
            line => SendAsync(unproven, line));

        // What each connection proved is still there to verify, whatever the pipeline's credential.
        await Wait.Until(() => server.Run.At("Passed").Count >= 6);
        var messages = server.Run.At("Passed").ToList();
        foreach (var message in messages)
            await Assert.That(Ancestors(message).OfType<Certificate>().Single(c => c.ProvenByTls).Subject).IsEqualTo("CN=alice");
        await Assert.That(messages.Count(m => Ancestors(m).OfType<ConnectionProof>().Any(p => p.IsGenuine))).IsEqualTo(3);
    }

    // A pipeline whose messages last two hours unless something says otherwise, while a credential from LabAsync has one
    // left. Hours, so that a slow machine can't make a message expire: what counts is when each one's time starts.
    private static string Lasting(string listen) => $"""
        defaults
            expires = 2h
        Listen {listen}
            Sink as Arrived
            Verify
                Sink as Checked
        """;

    // Sends two messages on a connection that has proved itself, and checks that each has the pipeline's two hours from
    // when it arrived, that what proved the connection has no deadline, and that verifying a credential still brings
    // the deadline forward to the credential's end.
    private static async Task EachHasItsOwnLifetimeAsync(TestRun.Running server, Func<string, Task> send)
    {
        var before = server.Run.At("Arrived").Count;
        await send("one");
        await Wait.Until(() => server.Run.At("Arrived").Count > before);
        var earliest = Deadline.After(TimeSpan.FromHours(2)); // the least the second may have, as it hasn't been sent
        await send("two");
        await Wait.Until(() => server.Run.At("Arrived").Count > before + 1 && server.Run.At("Checked").Count > before + 1);

        var second = server.Run.At("Arrived")[^1];
        await Assert.That(second.Expires!.Value >= earliest).IsTrue().Because("its two hours start when it arrives, not when the first message did");
        var proofs = Ancestors(second).Where(a => a is ConnectionProof or Certificate).ToList();
        await Assert.That(proofs).IsNotEmpty();
        await Assert.That(proofs.All(p => p.Expires is null)).IsTrue().Because("it lasts as long as the connection");
        var verified = (VerifiedMessage)server.Run.At("Checked")[^1];
        await Assert.That(verified.Success).IsTrue().Because(string.Join(" ", verified.Failures.Select(f => f.Reason)));
        if (verified.Kind == VerificationKind.Credential)
            await Assert.That(verified.Expires!.Value.Remaining).IsLessThan(TimeSpan.FromMinutes(61)).Because("the credential has an hour left");
    }

    [Test]
    public async Task Each_message_on_a_websocket_that_proved_itself_has_its_own_lifetime()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var address = $"ws://127.0.0.1:{TestServer.FreePort()}/feed/";
        await using var server = TestRun.Begin(Lasting($"\"{address}\" challenge=required"), trust: TrustStoreSource.Of(lab.Store()));
        using var socket = await ConnectAsync(new Uri(address));

        await EachHasItsOwnLifetimeAsync(server, await ProveAsync(socket, address, binding: null, signer, File.ReadAllText(credential)));
    }

    [Test]
    public async Task Each_message_on_a_tcp_connection_that_proved_itself_has_its_own_lifetime()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var port = TestServer.FreePort();
        var address = $"tcp://127.0.0.1:{port}";
        await using var server = TestRun.Begin(Lasting($"\"{address}\" challenge=required"), trust: TrustStoreSource.Of(lab.Store()));
        using var tcp = await ConnectTcpAsync(port);

        await EachHasItsOwnLifetimeAsync(server, await ProveAsync(tcp, address, signer, File.ReadAllText(credential)));
    }

    // With the certificate alone, then with an answer to the challenge too, to one Listen, as for a live change above.
    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task Each_message_on_a_websocket_with_a_client_certificate_has_its_own_lifetime()
    {
        var (lab, credential) = await LabAsync();
        using var _ = lab;
        using var pki = new TestPki("CN=Clients");
        lab.Folder.AddRoot("clients", pki.Root.RawData);
        var serverFile = pki.IssueToFile(Path.Combine(lab.Home, "server.pem"), "CN=localhost", 1, server: true);
        using var alice = pki.IssueWithKey("CN=alice", 2);
        using var signer = SshSigner.FromFile(lab.Credentials.SubjectPrivateKeyFile);
        var address = $"wss://127.0.0.1:{TestServer.FreePort()}/feed/";
        await using var server = TestRun.Begin(Lasting($"\"{address}\" certificate='{serverFile}' client-certificate=required challenge=optional"), trust: TrustStoreSource.Of(lab.Store()));
        X509Certificate? seen = null;
        bool Accept(object sender, X509Certificate? presented, X509Chain? chain, SslPolicyErrors errors)
        {
            seen = presented;
            return true;
        }
        using var unproven = await ConnectAsync(new Uri(address), Accept, alice);
        await EachHasItsOwnLifetimeAsync(server, line => SendAsync(unproven, line));

        using var proven = await ConnectAsync(new Uri(address), Accept, alice);
        await EachHasItsOwnLifetimeAsync(server, await ProveAsync(proven, address, ConnectionChallenge.BindingOf(seen), signer, File.ReadAllText(credential)));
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
        using var socket = await Meep2.Shared.Racing.ConnectAsync([IPAddress.Parse("192.0.2.1"), IPAddress.Loopback], port, CancellationToken.None);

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
    private static async Task<ClientWebSocket> ConnectAsync(Uri uri, RemoteCertificateValidationCallback? validate = null, X509Certificate2? certificate = null)
    {
        ClientWebSocket? connected = null;
        await Wait.Until(async () =>
        {
            var socket = new ClientWebSocket();
            if (validate is not null)
                socket.Options.RemoteCertificateValidationCallback = validate;
            if (certificate is not null)
                socket.Options.ClientCertificates.Add(certificate);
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

    // A TCP connection to a Listen on this machine, waiting until it's listening.
    private static async Task<TcpClient> ConnectTcpAsync(int port)
    {
        TcpClient? connected = null;
        await Wait.Until(async () =>
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                connected = client;
                return true;
            }
            catch (SocketException)
            {
                client.Dispose();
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
