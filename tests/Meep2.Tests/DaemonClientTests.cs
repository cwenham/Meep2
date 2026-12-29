using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The daemon's clients present credentials and sign their requests, and their <c>meep.daemon.*</c> permissions say
/// what they may do; what they inject and start holds no more than their credentials do (permissions phase 7).
/// </summary>
public sealed class DaemonClientTests
{
    private const string Ticker = """
        Interval 20ms
            WriteLine "{msg}"
        """;

    // A daemon with a trust store whose authority issues clients' credentials, made before the daemon starts.
    private static async Task<(DaemonLab Lab, ClientCredentials Credentials)> StartAsync(Func<DaemonOptions, DaemonOptions>? change = null)
    {
        var lab = DaemonLab.Create(change);
        var credentials = await ClientCredentials.InAsync(lab.Home);
        await lab.Daemon.StartAsync();
        return (lab, credentials);
    }

    [Test]
    public async Task A_credential_gives_only_the_daemon_permissions_it_holds()
    {
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        await lab.Client.StartAsync(lab.Write("ticker.meep", Ticker));
        var (file, _) = await credentials.IssueAsync("dashboard", "meep.daemon.observe");
        using var dashboard = new DaemonClient(credentials.Connect(lab.Options.Socket, file));

        var info = await dashboard.InfoAsync();
        var listed = await dashboard.ListAsync();
        var inject = await Assert.That(async () => { await dashboard.InjectAsync("ticker", "1", "hi"); }).Throws<DaemonException>();
        var stop = await Assert.That(() => dashboard.StopAsync("ticker")).Throws<DaemonException>();
        var owner = await lab.Client.InfoAsync();

        await Assert.That(info.Permissions).IsEquivalentTo(["meep.daemon.observe"]);
        await Assert.That(info.Client).IsEqualTo("dashboard");
        await Assert.That(listed.Count).IsEqualTo(1);
        await Assert.That(inject!.Status).IsEqualTo(403);
        await Assert.That(inject.Message).IsEqualTo("That needs meep.daemon.inject, and your credential holds meep.daemon.observe.");
        await Assert.That(stop!.Status).IsEqualTo(403);
        await Assert.That(owner.Permissions).IsEquivalentTo(["meep.daemon.observe", "meep.daemon.inject", "meep.daemon.control"]);
        await Assert.That(owner.Client).Contains("the daemon's own user");
    }

    [Test]
    public async Task A_credential_that_doesnt_verify_or_a_request_that_isnt_signed_is_refused()
    {
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        var (file, credential) = await credentials.IssueAsync("dashboard", "meep.daemon.observe");
        using var stranger = await CredentialLab.CreateAsync();
        var foreign = Path.Combine(stranger.Folder, "foreign-cert.pub");
        File.WriteAllText(foreign, await stranger.IssueTextAsync("-V", "-1h:+1h", "-I", "mallory", "-O", "extension:meep.daemon.control@meep"));
        using var mallory = new DaemonClient(new DaemonConnection { Address = lab.Options.Socket, Credential = foreign, Identity = stranger.SubjectPrivateKeyFile });

        var untrusted = await Assert.That(async () => { await mallory.ListAsync(); }).Throws<DaemonException>();
        var unsigned = await RawAsync(lab.Options.Socket, "GET", "/pipelines", ("Meep-Credential", credential.ToText()));

        await Assert.That(untrusted!.Status).IsEqualTo(401);
        await Assert.That(untrusted.Message).IsEqualTo("The request's credential didn't verify.");
        await Assert.That(string.Join("\n", untrusted.Details)).Contains("UnknownAuthority");
        await Assert.That(unsigned.Status).IsEqualTo(401);
        await Assert.That(unsigned.Body).Contains("NoProofOfPossession");
        await Assert.That(unsigned.Body).Contains("The request isn\\u0027t signed");
    }

    [Test]
    public async Task Starting_a_pipeline_without_control_is_refused_before_its_oversized_body_is_read()
    {
        Skip.Unless(SshKeygen.Available, "This needs OpenSSH's ssh-keygen.");
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        var (_, credential) = await credentials.IssueAsync("dashboard", "meep.daemon.observe");

        // Headers only: a 2 MiB Content-Length with nothing behind it, and a credential that may watch but not start
        // a pipeline. Reading the body first would leave the daemon waiting for bytes that never come; it must answer
        // 413 from the declared length, before the body.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(lab.Options.Socket));
        var head = $"POST /pipelines HTTP/1.1\r\nHost: localhost\r\nMeep-Credential: {credential.ToText()}\r\nContent-Length: {2 * 1024 * 1024}\r\nConnection: close\r\n\r\n";
        await socket.SendAsync(Encoding.UTF8.GetBytes(head), SocketFlags.None);
        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[8192];
        var read = await socket.ReceiveAsync(buffer, SocketFlags.None, within.Token);
        var response = Encoding.UTF8.GetString(buffer, 0, read);

        await Assert.That(response).Contains("413").Because("a body over the ordinary limit is refused from its declared length, before it is read");
        await Assert.That(response).Contains($"{ControlSocket.MaxBody} bytes");
    }

    [Test]
    public async Task A_message_a_client_injects_holds_only_what_its_credential_does()
    {
        using var output = new TemporaryFolder();
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        await lab.Client.StartAsync(lab.Write("keep.meep", $"""
            Interval 1h
                Save "{output.Path}/sent.txt" as Keep
            """));
        var (injector, _) = await credentials.IssueAsync("injector", "meep.daemon.inject");
        var (writer, _) = await credentials.IssueAsync("writer", "meep.daemon.inject", "meep.files.write");
        using var onlyInject = new DaemonClient(credentials.Connect(lab.Options.Socket, injector));
        using var mayWrite = new DaemonClient(credentials.Connect(lab.Options.Socket, writer));

        await onlyInject.InjectAsync("keep", "Keep", "from the injector");
        await Wait.Until(() => lab.Log.ToString().Contains("injector's credential doesn't hold meep.files.write", StringComparison.Ordinal));
        await mayWrite.InjectAsync("keep", "Keep", "from the writer");
        await lab.Client.InjectAsync("keep", "Keep", "from the owner");
        var sent = Path.Combine(output.Path, "sent.txt");
        await Wait.Until(() => File.Exists(sent) && File.ReadAllText(sent).Contains("from the owner", StringComparison.Ordinal));

        var written = File.ReadAllText(sent);
        await Assert.That(written).Contains("from the writer");
        await Assert.That(written).DoesNotContain("from the injector");
    }

    [Test]
    public async Task A_pipeline_a_client_starts_holds_no_more_than_its_credential()
    {
        using var output = new TemporaryFolder();
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        var (controller, _) = await credentials.IssueAsync("controller", "meep.daemon.control");
        var (writer, _) = await credentials.IssueAsync("writer", "meep.daemon.control", "meep.files.write");
        using var onlyControl = new DaemonClient(credentials.Connect(lab.Options.Socket, controller));
        using var mayWrite = new DaemonClient(credentials.Connect(lab.Options.Socket, writer));
        string Saving(string name) => $"""
            Interval 20ms
                Save "{output.Path}/{name}.txt"
            """;

        await onlyControl.StartTextAsync("refused", Saving("refused"));
        await mayWrite.StartTextAsync("written", Saving("written"));
        await Wait.Until(() => File.Exists(Path.Combine(output.Path, "written.txt")));
        await Wait.Until(() => lab.Log.ToString().Contains("[refused] error from Save", StringComparison.Ordinal));
        var edit = await Assert.That(async () => { await onlyControl.EditAsync("written", new EditRequest([new EditItem("Interval", "set", "count", "2")], Save: false)); }).Throws<DaemonException>();

        await Assert.That(File.Exists(Path.Combine(output.Path, "refused.txt"))).IsFalse();
        await Assert.That(lab.Log.ToString()).Contains("[refused] was started by controller, so it holds no more than nothing");
        await Assert.That(lab.Log.ToString()).Contains("as started by controller");
        await Assert.That(edit!.Status).IsEqualTo(403);
        await Assert.That(edit.Message).Contains("controller may not edit written: the pipeline holds meep.files.write");
    }

    [Test]
    public async Task Revoking_a_credential_ends_what_it_opened_at_once()
    {
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        await lab.Client.StartAsync(lab.Write("ticker.meep", Ticker));
        var (revokedFile, revoked) = await credentials.IssueAsync("dashboard", "meep.daemon.observe");
        var (keptFile, _) = await credentials.IssueAsync("monitor", "meep.daemon.observe");
        using var dashboard = new DaemonClient(credentials.Connect(lab.Options.Socket, revokedFile));
        using var monitor = new DaemonClient(credentials.Connect(lab.Options.Socket, keptFile));
        await using var socket = await dashboard.OpenSocketAsync();
        await using var other = await monitor.OpenSocketAsync();
        using var limit = new CancellationTokenSource(Wait.Limit);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in dashboard.WatchAsync("ticker", TimeSpan.FromMilliseconds(100), limit.Token))
                    open.TrySetResult();
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException)
            {
                // The stream was cut off.
            }
        });
        await Wait.For(open.Task);

        credentials.Folder.Revoke(Revoking.Credential(revoked));
        await Wait.For(watching); // the stats stream ends, though it was asked for until the limit
        while (await socket.ReceiveAsync(limit.Token) is not null)
        {
        }
        var refused = await Assert.That(async () => { await dashboard.ListAsync(); }).Throws<DaemonException>();
        await other.SendAsync("1", "GET", "/");
        var answered = await other.ReceiveAsync(limit.Token);

        await Assert.That(limit.IsCancellationRequested).IsFalse();
        await Assert.That(refused!.Status).IsEqualTo(401);
        await Assert.That(string.Join("\n", refused.Details)).Contains("Revoked");
        await Assert.That(answered).IsNotNull(); // another credential's socket carries on
        await Assert.That(lab.Log.ToString()).Contains("what dashboard had open was closed");
    }

    [Test]
    public async Task A_websocket_has_the_permissions_of_the_credential_that_signed_its_upgrade()
    {
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        await lab.Client.StartAsync(lab.Write("ticker.meep", Ticker));
        var (file, _) = await credentials.IssueAsync("dashboard", "meep.daemon.observe");
        using var client = new DaemonClient(credentials.Connect(lab.Options.Socket, file));
        await using var socket = await client.OpenSocketAsync();

        await socket.SendAsync("1", "GET", "/pipelines");
        await socket.SendAsync("2", "POST", "/pipelines/ticker/modules/WriteLine/inject", text: "not allowed");
        var replies = new Dictionary<string, JsonElement>();
        using var limit = new CancellationTokenSource(Wait.Limit);
        while (replies.Count < 2 && await socket.ReceiveAsync(limit.Token) is { } frame)
            replies[frame.GetProperty("id").GetString()!] = frame;

        await Assert.That(replies["1"].GetProperty("status").GetInt32()).IsEqualTo(200);
        await Assert.That(replies["2"].GetProperty("status").GetInt32()).IsEqualTo(403);
        await Assert.That(replies["2"].GetProperty("body").GetProperty("error").GetString()).StartsWith("That needs meep.daemon.inject");
    }

    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task A_remote_client_needs_a_credential_and_with_mutual_tls_a_trusted_certificate()
    {
        var port = TestServer.FreePort();
        ClientCredentials? made = null;
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        made = await ClientCredentials.InAsync(lab.Home);
        using var credentials = made;
        var serverFile = credentials.Pki.IssueToFile(Path.Combine(credentials.Lab.Folder, "server.pem"), "CN=localhost", 100, server: true);
        var rootFile = Path.Combine(credentials.Lab.Folder, "root.pem");
        File.WriteAllText(rootFile, credentials.Pki.Root.ExportCertificatePem());
        await using var remote = new MeepDaemon(lab.Options with
        {
            SocketPath = Path.Combine(lab.SocketFolder, "remote.sock"),
            Remote = new RemoteAccess($"https://127.0.0.1:{port}", serverFile, ClientCertificate: ClientCertificates.Required),
        });
        await remote.StartAsync();
        var (file, _) = await credentials.IssueAsync("far", "meep.daemon.observe");
        var trusted = credentials.Pki.IssueToFile(Path.Combine(credentials.Lab.Folder, "far.pem"), "CN=far", 101);
        using var stranger = new TestPki("CN=Strangers");
        var untrusted = stranger.IssueToFile(Path.Combine(credentials.Lab.Folder, "mallory.pem"), "CN=mallory", 102);
        var address = $"https://127.0.0.1:{port}";

        using var withBoth = new DaemonClient(new DaemonConnection { Address = address, Credential = file, Identity = credentials.Lab.SubjectPrivateKeyFile, ClientCertificate = trusted, ServerAuthority = rootFile });
        using var noCredential = new DaemonClient(new DaemonConnection { Address = address, ClientCertificate = trusted, ServerAuthority = rootFile });
        using var wrongCertificate = new DaemonClient(new DaemonConnection { Address = address, Credential = file, Identity = credentials.Lab.SubjectPrivateKeyFile, ClientCertificate = untrusted, ServerAuthority = rootFile });
        using var noCertificate = new DaemonClient(new DaemonConnection { Address = address, Credential = file, Identity = credentials.Lab.SubjectPrivateKeyFile, ServerAuthority = rootFile });

        var info = await withBoth.InfoAsync();
        await using var socket = await withBoth.OpenSocketAsync();
        await socket.SendAsync("1", "GET", "/pipelines");
        using var limit = new CancellationTokenSource(Wait.Limit);
        var listed = await socket.ReceiveAsync(limit.Token);
        var anonymous = await Assert.That(async () => { await noCredential.InfoAsync(); }).Throws<DaemonException>();
        var refusedTls = await Assert.That(async () => { await wrongCertificate.InfoAsync(); }).Throws<Exception>();
        var missingTls = await Assert.That(async () => { await noCertificate.InfoAsync(); }).Throws<Exception>();

        await Assert.That(info.Client).IsEqualTo("far");
        await Assert.That(info.Permissions).IsEquivalentTo(["meep.daemon.observe"]);
        await Assert.That(listed!.Value.GetProperty("status").GetInt32()).IsEqualTo(200);
        await Assert.That(anonymous!.Status).IsEqualTo(401);
        await Assert.That(anonymous.Message).StartsWith("A request from another machine needs a credential");
        await Assert.That(refusedTls).IsNotNull();
        await Assert.That(missingTls).IsNotNull();
        await Assert.That(lab.Log.ToString()).Contains($"takes clients with credentials at https://127.0.0.1:{port}");
    }

    [Test]
    public async Task The_daemons_settings_read_its_names_and_where_it_takes_remote_clients()
    {
        using var folder = new TemporaryFolder();
        folder.Write("server.pem", "not read here");
        var good = DaemonConfig.Load(folder.Write("good.meep", """
            defaults
                meep-names = "meep.example.com, proxy.example.com:443"
                listen = "https://0.0.0.0:7380"
                certificate = "server.pem"
                client-certificate = "required"
            """));
        var bad = await Assert.That(() => DaemonConfig.Load(folder.Write("bad.meep", """
            defaults
                listen = "http://0.0.0.0:7380"
                client-certificate = "sometimes"
            """))).Throws<FormatException>();
        var lonely = await Assert.That(() => DaemonConfig.Load(folder.Write("lonely.meep", """
            defaults
                listen = "https://0.0.0.0:7380"
            """))).Throws<FormatException>();

        await Assert.That(good.MeepNames).IsEquivalentTo(["meep.example.com", "proxy.example.com:443"]);
        await Assert.That(good.Listen).IsEqualTo("https://0.0.0.0:7380");
        await Assert.That(good.Certificate).IsEqualTo(Path.Combine(folder.Path, "server.pem"));
        await Assert.That(good.ClientCertificate).IsEqualTo(ClientCertificates.Required);
        await Assert.That(bad!.Message).Contains("listen is an https:// address");
        await Assert.That(bad.Message).Contains("client-certificate is none, optional or required");
        await Assert.That(lonely!.Message).Contains("listen needs certificate");
    }

    [Test]
    public async Task Meep_daemon_client_makes_a_key_and_a_credential_the_daemon_takes()
    {
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        var options = new Meep2.Plugins.PluginOptions { Home = lab.Home };
        var init = await CliAsync(options, "trust", "init");
        var none = await CliAsync(options, "daemon", "client", "dashboard");
        var made = await CliAsync(options, "daemon", "client", "dashboard", "--permission", "meep.daemon.observe");
        var again = await CliAsync(options, "daemon", "client", "dashboard", "--permission", "meep.daemon.observe");
        await lab.Daemon.StartAsync();
        var folder = Path.Combine(lab.Home, "clients", "dashboard");
        using var client = new DaemonClient(new DaemonConnection
        {
            Address = lab.Options.Socket,
            Credential = Path.Combine(folder, "dashboard-cert.pub"),
            Identity = Path.Combine(folder, "dashboard"),
        });
        var info = await client.InfoAsync();

        await Assert.That(init.Code).IsEqualTo(0);
        await Assert.That(none.Code).IsEqualTo(2);
        await Assert.That(none.Error).Contains("Say what the client may do");
        await Assert.That(made.Code).IsEqualTo(0).Because(made.Error);
        await Assert.That(made.Output).Contains($"MEEP_CREDENTIAL={Path.Combine(folder, "dashboard-cert.pub")}");
        await Assert.That(again.Code).IsEqualTo(1);
        await Assert.That(info.Client).IsEqualTo("dashboard");
        await Assert.That(info.Permissions).IsEquivalentTo(["meep.daemon.observe"]);
    }

    [Test]
    public async Task A_pipeline_a_client_started_holds_nothing_once_its_credential_is_revoked_by_serial()
    {
        using var output = new TemporaryFolder();
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        var (file, credential) = await credentials.IssueAsync("writer", "meep.daemon.control", "meep.files.write");
        using var writer = new DaemonClient(credentials.Connect(lab.Options.Socket, file));
        var sent = Path.Combine(output.Path, "ticks.txt");
        await writer.StartTextAsync("ticks", $"""
            Interval 20ms
                Save "{sent}"
            """);
        await Wait.Until(() => File.Exists(sent));

        credentials.Folder.Revoke(Revoking.Credential(credential));
        await Wait.Until(() => lab.Log.ToString().Contains("writer, who started it, has been revoked", StringComparison.Ordinal));

        await Assert.That(lab.Log.ToString()).Contains("writer's credential, serial");
    }

    [Test]
    public async Task A_request_with_a_credential_that_wont_verify_is_refused_before_its_body_is_read()
    {
        var (lab, credentials) = await StartAsync();
        await using var daemon = lab;
        using var issuer = credentials;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(lab.Options.Socket));
        // Twenty megabytes promised, none sent: the daemon must answer without waiting for them.
        await socket.SendAsync("POST /pipelines HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 20000000\r\nMeep-Credential: not-a-credential\r\n\r\n"u8.ToArray());
        var buffer = new byte[4096];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await socket.ReceiveAsync(buffer, SocketFlags.None, limit.Token);
        var answer = System.Text.Encoding.UTF8.GetString(buffer, 0, read);

        await Assert.That(answer).StartsWith("HTTP/1.1 401");
        await Assert.That(answer).Contains("Malformed");
    }

    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task A_websocket_from_another_machine_can_answer_a_challenge_instead_of_signing_its_upgrade()
    {
        var port = TestServer.FreePort();
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        using var credentials = await ClientCredentials.InAsync(lab.Home);
        var serverFile = credentials.Pki.IssueToFile(Path.Combine(credentials.Lab.Folder, "server.pem"), "CN=localhost", 100, server: true);
        var rootFile = Path.Combine(credentials.Lab.Folder, "root.pem");
        File.WriteAllText(rootFile, credentials.Pki.Root.ExportCertificatePem());
        await using var remote = new MeepDaemon(lab.Options with
        {
            SocketPath = Path.Combine(lab.SocketFolder, "remote.sock"),
            Remote = new RemoteAccess($"https://127.0.0.1:{port}", serverFile),
        });
        await remote.StartAsync();
        var (file, _) = await credentials.IssueAsync("browser", "meep.daemon.observe");
        using var stranger = await CredentialLab.CreateAsync();
        var foreign = Path.Combine(stranger.Folder, "foreign-cert.pub");
        File.WriteAllText(foreign, await stranger.IssueTextAsync("-V", "-1h:+1h", "-I", "mallory", "-O", "extension:meep.daemon.observe@meep"));
        var address = $"https://127.0.0.1:{port}";

        using var answering = new DaemonClient(new DaemonConnection { Address = address, Credential = file, Identity = credentials.Lab.SubjectPrivateKeyFile, ServerAuthority = rootFile, AnswerChallenge = true });
        using var unknown = new DaemonClient(new DaemonConnection { Address = address, Credential = foreign, Identity = stranger.SubjectPrivateKeyFile, ServerAuthority = rootFile, AnswerChallenge = true });
        await using var socket = await answering.OpenSocketAsync();
        await socket.SendAsync("1", "GET", "/");
        using var limit = new CancellationTokenSource(Wait.Limit);
        var about = await socket.ReceiveAsync(limit.Token);
        await using var refused = await unknown.OpenSocketAsync();
        var closed = await refused.ReceiveAsync(limit.Token);

        await Assert.That(about!.Value.GetProperty("status").GetInt32()).IsEqualTo(200);
        await Assert.That(about.Value.GetProperty("body").GetProperty("client").GetString()).IsEqualTo("browser");
        await Assert.That(closed).IsNull();
    }

    private static async Task<(int Code, string Output, string Error)> CliAsync(Meep2.Plugins.PluginOptions options, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Wait.For(Meep2.Cli.MeepCommand.RunAsync(args, output, error, options, CancellationToken.None));
        return (code, output.ToString(), error.ToString());
    }

    // A request over the daemon's socket with the headers given, and no more: its status and body.
    private static async Task<(int Status, string Body)> RawAsync(string socketPath, string method, string path, params (string Name, string Value)[] headers)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
