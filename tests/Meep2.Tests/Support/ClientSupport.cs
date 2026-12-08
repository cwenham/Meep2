using System.Security.Cryptography.X509Certificates;
using Meep2.Daemon;
using Meep2.SDK.Security;
using Meep2.Security;
using PublicKey = Meep2.Security.PublicKey;

namespace Meep2.Tests.Support;

/// <summary>
/// A trust store in a daemon's Meep folder, with an SSH certificate authority, <c>ca</c>, that issues credentials to
/// the daemon's clients, and a root CA for client certificates, for testing what the daemon's clients may do (phase 7).
/// </summary>
internal sealed class ClientCredentials : IDisposable
{
    private int _issued;

    private ClientCredentials(CredentialLab lab, string home)
    {
        Lab = lab;
        Folder = TrustFolder.In(home);
        Folder.Create();
        Folder.AddAuthority("ca", PublicKey.Parse("ca", lab.AuthorityPublicKey), [TrustStore.CredentialNamespace]);
        Folder.AddRoot("clients", Pki.Root.RawData);
    }

    /// <summary>The SSH keys: the authority, and the subject every credential is issued to.</summary>
    public CredentialLab Lab { get; }

    /// <summary>The daemon's trust store.</summary>
    public TrustFolder Folder { get; }

    /// <summary>A root CA in the store, for client certificates.</summary>
    public TestPki Pki { get; } = new("CN=Clients");

    /// <summary>A trust store in <paramref name="home"/>, which should be the daemon's Meep folder, made before it starts.</summary>
    public static async Task<ClientCredentials> InAsync(string home) => new(await CredentialLab.CreateAsync(), home);

    /// <summary>
    /// A credential for the subject's key, called <paramref name="name"/>, holding these permissions, valid for an hour
    /// either side of now: its <c>-cert.pub</c> file, and the credential. A permission may have a scope, as
    /// <c>meep.state.read:greenhouse</c>.
    /// </summary>
    public async Task<(string File, Credential Credential)> IssueAsync(string name, params string[] permissions)
    {
        var serial = ++_issued;
        var text = await Lab.IssueTextAsync(["-V", "-1h:+1h", "-I", name, "-n", name, "-z", serial.ToString(System.Globalization.CultureInfo.InvariantCulture),
            .. permissions.SelectMany(p => new[] { "-O", p.Split(':', 2) is [var named, var scope] ? $"extension:{named}@meep={scope}" : $"extension:{p}@meep" })]);
        var file = Path.Combine(Lab.Folder, $"{name}-{serial}-cert.pub");
        File.WriteAllText(file, text);
        return (file, Credential.Parse(text));
    }

    /// <summary>A connection to <paramref name="address"/> presenting <paramref name="credential"/>, signed with the subject's key.</summary>
    public DaemonConnection Connect(string address, string credential, string? clientCertificate = null) => new()
    {
        Address = address,
        Credential = credential,
        Identity = Lab.SubjectPrivateKeyFile,
        ClientCertificate = clientCertificate,
    };

    /// <summary>Writes a certificate with its key to a PEM file, for a client or server to load.</summary>
    public string Write(X509Certificate2 certificate, string name)
    {
        var file = Path.Combine(Lab.Folder, name + ".pem");
        using var key = certificate.GetECDsaPrivateKey()!;
        File.WriteAllText(file, certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
        return file;
    }

    public void Dispose()
    {
        Pki.Dispose();
        Lab.Dispose();
    }
}
