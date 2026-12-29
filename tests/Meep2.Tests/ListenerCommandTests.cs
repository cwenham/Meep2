using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Meep2.Cli;
using Meep2.Client;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.Plugins;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// <c>meep daemon listener</c> and <c>GET /listener</c>: where a daemon takes clients from other machines, and the
/// certificate it shows them, chain included.
/// </summary>
public sealed class ListenerCommandTests
{
    [Test]
    [NotInParallel(MacKeychain.InUse)]
    public async Task A_running_daemon_says_where_it_listens_and_shows_the_certificate_it_says()
    {
        var port = TestServer.FreePort();
        var lab = DaemonLab.Create();
        await using var daemon = lab;
        using var credentials = await ClientCredentials.InAsync(lab.Home);
        var serverFile = credentials.Pki.IssueChainToFile(Path.Combine(credentials.Lab.Folder, "server.pem"), "CN=localhost", 100);
        var rootFile = Path.Combine(credentials.Lab.Folder, "root.pem");
        File.WriteAllText(rootFile, credentials.Pki.Root.ExportCertificatePem());
        var socket = Path.Combine(lab.SocketFolder, "remote.sock");
        await using var remote = new MeepDaemon(lab.Options with
        {
            SocketPath = socket,
            MeepNames = ["meep.example.com", "proxy.example.com:443"],
            Remote = new RemoteAccess($"https://127.0.0.1:{port}", serverFile),
        });
        await remote.StartAsync();
        var (file, _) = await credentials.IssueAsync("far", "meep.daemon.observe");

        using var local = new DaemonClient(socket);
        var said = await local.ListenerAsync();
        // Trusting only the root, so it can't reach the daemon unless it's sent the certificate between.
        using var far = new DaemonClient(new DaemonConnection { Address = $"https://127.0.0.1:{port}", Credential = file, Identity = credentials.Lab.SubjectPrivateKeyFile, ServerAuthority = rootFile });
        var sameFromFar = await far.ListenerAsync();

        await Assert.That(said.From).IsEqualTo("daemon");
        await Assert.That(said.Id).IsEqualTo(remote.Id);
        await Assert.That(said.Listen).IsEqualTo($"https://127.0.0.1:{port}");
        await Assert.That(said.Addresses!).IsEquivalentTo([$"https://meep.example.com:{port}", "https://proxy.example.com:443", $"https://127.0.0.1:{port}"]);
        await Assert.That(said.Names!).IsEquivalentTo(["meep.example.com", "proxy.example.com:443"]);
        await Assert.That(said.ClientCertificate).IsEqualTo("none");
        await Assert.That(said.Chain!.Count).IsEqualTo(1);
        using var certificate = X509Certificate2.CreateFromPem(said.Certificate!);
        using var between = X509Certificate2.CreateFromPem(said.Chain![0]);
        await Assert.That(between.Subject).IsEqualTo("CN=Between");
        await Assert.That(said.Fingerprint).IsEqualTo(certificate.GetCertHashString(HashAlgorithmName.SHA256));
        await Assert.That(far.Connection.ServerCertificate!.GetCertHashString(HashAlgorithmName.SHA256)).IsEqualTo(said.Fingerprint);
        await Assert.That(sameFromFar.Fingerprint).IsEqualTo(said.Fingerprint);
        await Assert.That(said.Certificate + string.Concat(said.Chain!)).DoesNotContain("PRIVATE KEY");
    }

    [Test]
    public async Task Without_a_daemon_it_says_what_the_settings_do()
    {
        using var home = DaemonLab.ShortFolder();
        using var pki = new TestPki();
        Directory.CreateDirectory(Path.Combine(home.Path, "daemon"));
        pki.IssueToFile(Path.Combine(home.Path, "daemon", "server.pem"), "CN=studio.local", 7, server: true);
        home.Write("daemon/daemon.meep", """
            defaults
                meep-names = "meep.example.com"
                listen = "https://0.0.0.0:7380"
                certificate = "server.pem"
                client-certificate = "required"
            """);
        var options = new PluginOptions { Home = home.Path };

        var (code, output, error) = await CliAsync(options, "daemon", "listener", "--json");
        var plain = await CliAsync(options, "daemon", "listener");
        using var json = JsonDocument.Parse(output);
        var listener = json.RootElement;
        var addresses = listener.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()!).ToList();

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(error).Contains("No daemon is running, so this is what its settings say.");
        await Assert.That(listener.GetProperty("from").GetString()).IsEqualTo("settings");
        await Assert.That(listener.GetProperty("id").GetString()).IsEqualTo(HostIdentity.IdOf(home.Path));
        await Assert.That(listener.GetProperty("clientCertificate").GetString()).IsEqualTo("required");
        await Assert.That(listener.GetProperty("certificate").GetString()!).StartsWith("-----BEGIN CERTIFICATE-----");
        await Assert.That(addresses[0]).IsEqualTo("https://meep.example.com:7380");
        await Assert.That(addresses).Contains($"https://{Environment.MachineName}:7380");
        await Assert.That(addresses.Any(a => a.Contains("0.0.0.0", StringComparison.Ordinal) || a.Contains('['))).IsFalse();
        await Assert.That(plain.Output).Contains("at https://0.0.0.0:7380, which may be reached as:");
        await Assert.That(plain.Output).Contains("A client must also show a certificate");
        await Assert.That(plain.Output).Contains(listener.GetProperty("fingerprint").GetString()!);
    }

    [Test]
    public async Task A_daemon_without_listen_says_it_takes_clients_on_its_socket_alone()
    {
        using var home = DaemonLab.ShortFolder();
        var options = new PluginOptions { Home = home.Path };

        var json = await CliAsync(options, "daemon", "listener", "--json");
        var plain = await CliAsync(options, "daemon", "listener");
        var missing = await CliAsync(options, "daemon", "listener", "--config", Path.Combine(home.Path, "other.meep"));
        var unknown = await CliAsync(options, "daemon", "listener", "--verbose");

        await Assert.That(json.Code).IsEqualTo(0);
        await Assert.That(json.Output.Trim()).IsEqualTo($$"""{"id":"{{HostIdentity.IdOf(home.Path)}}","from":"settings"}""");
        await Assert.That(plain.Output).Contains("on its socket alone");
        await Assert.That(missing.Code).IsEqualTo(2);
        await Assert.That(missing.Error).Contains("There's no settings file");
        await Assert.That(unknown.Code).IsEqualTo(2);
    }

    [Test]
    public async Task A_certificate_file_gives_its_certificates_without_their_keys_the_servers_own_first()
    {
        using var folder = new TemporaryFolder();
        using var pki = new TestPki();
        var pem = pki.IssueChainToFile(Path.Combine(folder.Path, "server.pem"), "CN=localhost", 3);
        var empty = folder.Write("empty.pem", "nothing here");

        var chain = ServerCertificates.Chain(pem);
        await Assert.That(chain.Select(c => c.Subject)).IsEquivalentTo(["CN=localhost", "CN=Between"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chain.Any(c => c.HasPrivateKey)).IsFalse();
        await Assert.That(() => ServerCertificates.Chain(empty)).Throws<CryptographicException>();
    }

    private static async Task<(int Code, string Output, string Error)> CliAsync(PluginOptions options, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Wait.For(MeepCommand.RunAsync(args, output, error, options, CancellationToken.None));
        return (code, output.ToString(), error.ToString());
    }
}
