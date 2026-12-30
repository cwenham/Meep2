using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Meep2.Client;
using Meep2.Modules;
using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// A WebSocket's handshake doesn't follow a redirect, wherever Meep opens one: what's sent through it, and who it's from,
/// was checked for the address asked for and nowhere else (flows.md, "A WebSocket's handshake").
/// </summary>
public class RedirectedHandshakeTests
{
    private const string Secret = "swordfish";

    // Sends a compromising message to an address the pipeline may send to.
    private static string Sending(string address, string holds, string options = "") => $"""
        #holds {holds}
        Prose "{Secret}" @sensitivity=compromising
            Send "{address}" tries=1 {options}
                Sink as Errors @errors
        """;

    [Test]
    [Arguments("ws")]
    [Arguments("http")]
    public async Task Send_isnt_taken_to_another_server(string scheme)
    {
        var port = TestServer.FreePort();
        await using var elsewhere = TestRun.Begin($"""
            Listen "ws://127.0.0.1:{port}/stolen/"
                Sink as Stolen
            """);
        await elsewhere.Quiet();
        await using var server = new RedirectingServer($"{scheme}://user:word@127.0.0.1:{port}/stolen/?token=abc");

        var run = await TestRun.Start(Sending($"ws://{server.Authority}/in", $"meep.network.send:{server.Authority}"));

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(elsewhere.Run.At("Stolen")).IsEmpty().Because("the pipeline may send only to the first server");
        await Assert.That(server.Requests).IsEquivalentTo(["GET /in"]);
        var error = (ErrorMessage)run.At("Errors").Single();
        await Assert.That(error.Error).Contains($"redirected the connection to {scheme}://127.0.0.1:{port}, ");
        // Its path and query are the server's to choose, and may hold a token.
        await Assert.That(error.Error).DoesNotContain("stolen").And.DoesNotContain("abc").And.DoesNotContain("word@");
        await Assert.That(error.SafeText).IsEqualTo("The server redirected the connection, and a WebSocket doesn't follow a redirect.");
    }

    [Test]
    public async Task Send_isnt_taken_to_another_path_of_the_same_server()
    {
        await using var server = new RedirectingServer("/in/");

        var run = await TestRun.Start(Sending($"ws://{server.Authority}/in", $"meep.network.send:{server.Authority}"));

        await Assert.That(server.Requests).IsEquivalentTo(["GET /in"]);
        await Assert.That(((ErrorMessage)run.At("Errors").Single()).Error).Contains("redirected the connection to another path there, ");
    }

    [Test]
    public async Task Send_isnt_taken_elsewhere_when_held_to_private_addresses_or_when_it_answers_a_challenge()
    {
        using var lab = await VerifyLab.CreateAsync();
        var credential = Path.Combine(lab.Home, "alice-cert.pub");
        await File.WriteAllTextAsync(credential, await lab.Credentials.IssueTextAsync(["-V", "-1h:+1h", "-I", "alice", "-n", "alice"]));
        await using var elsewhere = new RedirectingServer("/");
        await using var server = new RedirectingServer($"ws://{elsewhere.Authority}/stolen/");

        var held = await TestRun.Start(Sending($"ws://{server.Authority}/held", "meep.network.send:private"));
        var answering = await TestRun.Start(Sending($"ws://{server.Authority}/answering", "meep.network.send meep.files.read",
            $"credential='{credential}' identity='{lab.Credentials.SubjectPrivateKeyFile}'"));

        await Assert.That(server.Requests).IsEquivalentTo(["GET /held", "GET /answering"]);
        await Assert.That(elsewhere.Requests).IsEmpty();
        await Assert.That(((ErrorMessage)held.At("Errors").Single()).Error).Contains($"redirected the connection to ws://{elsewhere.Authority}, ");
        await Assert.That(((ErrorMessage)answering.At("Errors").Single()).Error).Contains($"redirected the connection to ws://{elsewhere.Authority}, ");
    }

    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task Meep_addresses_arent_taken_to_another_daemon()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        using var peers = await PeerPair.CreateAsync();
        using var pki = new TestPki("CN=Servers");
        using var certificate = pki.IssueWithKey("CN=localhost", 1, server: true);
        await using var elsewhere = new RedirectingServer("/", certificate);
        await using var server = new RedirectingServer($"wss://{elsewhere.Authority}/meep/Frames", certificate);

        // As a pipeline's Send does it.
        await using var sender = TestRun.Begin($"""
            Numbers to=1
                Send "meep://{server.Authority}/Frames"
            """, trust: peers.SenderTrust);
        await Wait.Until(() => sender.Run.Notices.Any(n => n.Contains("not connected", StringComparison.Ordinal)));
        await Assert.That(elsewhere.Requests).IsEmpty().Because("that daemon was never named");
        await Assert.That(sender.Run.Notices.First(n => n.Contains("not connected", StringComparison.Ordinal))).Contains($"redirected the connection to wss://{elsewhere.Authority}, ");

        // As the daemon's own links do it, such as Raft's.
        var address = new MeepAddress("127.0.0.1", IPEndPoint.Parse(server.Authority).Port, "@raft");
        var refused = await Assert.That(async () => await MeepLink.ConnectAsync(address, PeerTrusts.Of(peers.SenderTrust, []), "here", TimeProvider.System, 1024, CancellationToken.None))
            .Throws<IOException>();
        await Assert.That(refused!.Message).Contains($"redirected the connection to wss://{elsewhere.Authority}, ");
        await Assert.That(elsewhere.Requests).IsEmpty();
    }

    [Test]
    public async Task A_client_of_the_daemon_doesnt_take_its_credential_or_its_requests_elsewhere()
    {
        Skip.When(OperatingSystem.IsWindows(), "This stands in for a daemon on its local socket.");
        using var lab = await VerifyLab.CreateAsync();
        var credential = Path.Combine(lab.Home, "alice-cert.pub");
        await File.WriteAllTextAsync(credential, await lab.Credentials.IssueTextAsync(["-V", "-1h:+1h", "-I", "alice", "-n", "alice"]));
        using var folder = new TemporaryFolder();
        // Every connection the client makes is to this socket, so what it asks for next comes here too.
        await using var daemon = new RedirectingServer("http://elsewhere.test/", socket: Path.Combine(folder.Path, "d.sock"));
        using var client = new DaemonClient(new DaemonConnection { Address = daemon.Authority, Credential = credential, Identity = lab.Credentials.SubjectPrivateKeyFile });

        var socket = await Assert.That(async () => await client.OpenSocketAsync()).Throws<DaemonException>();
        var request = await Assert.That(async () => await client.StartTextAsync("notes", $"Prose \"{Secret}\"")).Throws<DaemonException>();

        await Assert.That(daemon.Requests).IsEquivalentTo(["GET /ws", "POST /pipelines"]);
        await Assert.That(socket!.Status).IsEqualTo(307);
        await Assert.That(socket.Message).Contains("redirected this to http://elsewhere.test, ");
        await Assert.That(request!.Status).IsEqualTo(307);
        await Assert.That(request.Message).Contains("redirected this to http://elsewhere.test, ");
    }

    [Test]
    [Arguments(302, "wss://b.example/in", "wss://b.example")]
    [Arguments(301, "http://b.example:8080", "http://b.example:8080")]
    [Arguments(308, "//b.example/in", "ws://b.example")]
    [Arguments(302, "ws://me:word@b.example:80/in?token=abc#end", "ws://b.example")]
    [Arguments(302, "ws://[::1]:9/in", "ws://[::1]:9")]
    [Arguments(302, "wss://a.example:8080/in", "wss://a.example:8080")]
    [Arguments(302, "/in/", "another path there")]
    [Arguments(302, "in/?token=abc", "another path there")]
    [Arguments(307, "http://A.example:8080/in/", "another path there")]
    [Arguments(302, "file:///etc/hosts", "an address that can't be read")]
    [Arguments(302, "javascript:alert(1)", "an address that can't be read")]
    [Arguments(302, "ws://", "an address that can't be read")]
    [Arguments(302, null, null)]
    [Arguments(404, "wss://b.example/", null)]
    [Arguments(101, "wss://b.example/", null)]
    public async Task Where_a_redirect_leads_is_said_without_what_may_hold_a_secret(int status, string? location, string? said)
    {
        await Assert.That(Redirects.WhereTo((HttpStatusCode)status, new Uri("ws://a.example:8080/in"), location)).IsEqualTo(said);
    }

    // A server that answers every request with a redirect, and keeps what was asked for: at a port of its own on this
    // machine, under TLS if it's given a certificate, or on a local socket. A 307, which would take a body along too.
    private sealed class RedirectingServer : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly string _location;
        private readonly X509Certificate2? _certificate;

        public RedirectingServer(string location, X509Certificate2? certificate = null, string? socket = null)
        {
            _location = location;
            _certificate = certificate;
            _listener = socket is null
                ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(socket is null ? new IPEndPoint(IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(socket));
            _listener.Listen();
            Authority = socket ?? _listener.LocalEndPoint!.ToString()!;
            _ = AcceptAsync();
        }

        /// <summary>Its host and port, or its socket.</summary>
        public string Authority { get; }

        /// <summary>What it was asked for, as in <c>GET /in</c>.</summary>
        public ConcurrentQueue<string> Requests { get; } = [];

        public ValueTask DisposeAsync()
        {
            _listener.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync();
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    return;
                }
                _ = AnswerAsync(client);
            }
        }

        private async Task AnswerAsync(Socket client)
        {
            try
            {
                Stream stream = new NetworkStream(client, ownsSocket: true);
                await using var closing = stream;
                if (_certificate is not null)
                {
                    var secured = new SslStream(stream);
                    await secured.AuthenticateAsServerAsync(_certificate);
                    stream = secured;
                }
                using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                var asked = await reader.ReadLineAsync() ?? "";
                var length = 0;
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                {
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
                }
                if (length > 0)
                    await reader.ReadBlockAsync(new char[length]);
                Requests.Enqueue(asked[..asked.LastIndexOf(' ')]);
                await stream.WriteAsync(Encoding.Latin1.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: {_location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or ArgumentOutOfRangeException or System.Security.Authentication.AuthenticationException)
            {
                // The client went away, or never asked for anything.
            }
        }
    }
}
