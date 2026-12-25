using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Meep2.Security;

namespace Meep2.Client;

/// <summary>
/// How a client reaches the daemon and proves who it is: the local socket or an https:// address, and the credential
/// and key it signs requests with. The <c>meep</c> command reads it from the environment
/// (<see cref="FromEnvironment"/>).
/// </summary>
public sealed class DaemonConnection : IDisposable
{
    private SshSigner? _signer;
    private string? _credential;

    /// <summary>The daemon's local socket, or an https:// address, such as <c>https://pi.local:7380</c>.</summary>
    public required string Address { get; init; }

    /// <summary>The credential to present: a <c>-cert.pub</c> file. Needs <see cref="Identity"/>.</summary>
    public string? Credential { get; init; }

    /// <summary>The credential's private key, which signs each request.</summary>
    public string? Identity { get; init; }

    /// <summary>A certificate to show in the TLS handshake (mutual TLS): a PEM file, with its key in it or in <see cref="ClientKey"/>, or a PKCS#12 file.</summary>
    public string? ClientCertificate { get; init; }

    /// <summary>The client certificate's key, when it's in a PEM file of its own.</summary>
    public string? ClientKey { get; init; }

    /// <summary>
    /// The certificate of the authority that issued the daemon's, or the daemon's own, as PEM, to trust it by rather
    /// than the system's roots, as for a daemon whose certificate is self-signed.
    /// </summary>
    public string? ServerAuthority { get; init; }

    /// <summary>
    /// Whether a WebSocket proves who opened it by answering the daemon's challenge, its first message, rather than by
    /// signing its upgrade (Q326), as a client that can't sign an upgrade must. Both need the credential and its key.
    /// </summary>
    public bool AnswerChallenge { get; init; }

    /// <summary>Whether it reaches the daemon over the network rather than its local socket.</summary>
    public bool IsRemote => Address.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The connection the environment describes: <c>MEEP_DAEMON</c>, an https:// address, or else the local socket in
    /// <paramref name="home"/>; <c>MEEP_CREDENTIAL</c> and <c>MEEP_IDENTITY</c>, the credential and its key;
    /// <c>MEEP_CLIENT_CERTIFICATE</c> and <c>MEEP_CLIENT_KEY</c>, for mutual TLS; and <c>MEEP_DAEMON_CA</c>, the authority
    /// to trust the daemon's certificate by.
    /// </summary>
    public static DaemonConnection FromEnvironment(string home) => new()
    {
        Address = Variable("MEEP_DAEMON") ?? DefaultSocket(home),
        Credential = Variable("MEEP_CREDENTIAL"),
        Identity = Variable("MEEP_IDENTITY"),
        ClientCertificate = Variable("MEEP_CLIENT_CERTIFICATE"),
        ClientKey = Variable("MEEP_CLIENT_KEY"),
        ServerAuthority = Variable("MEEP_DAEMON_CA"),
    };

    /// <summary>The usual control socket for a Meep folder: <c>daemon/meep.sock</c> inside it.</summary>
    public static string DefaultSocket(string home) => Path.Combine(home, "daemon", "meep.sock");

    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    /// <summary>The credential's text and its key's signer, loaded the first time they're asked for, or null without a credential.</summary>
    /// <exception cref="DaemonException">Only one of the credential and its key is given, or one can't be read.</exception>
    internal (string Credential, SshSigner Signer)? Signing()
    {
        if (Credential is null && Identity is null)
            return null;
        if (Credential is null || Identity is null)
            throw new DaemonException(0, "Signing requests needs both a credential and its key (MEEP_CREDENTIAL and MEEP_IDENTITY).");
        try
        {
            _credential ??= File.ReadAllText(Meep2.Shared.HomeFolder.Expand(Credential)).Trim();
            _ = SDK.Security.Credential.Parse(_credential);
            _signer ??= SshSigner.FromFile(Identity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
        {
            throw new DaemonException(0, $"The credential or its key can't be read: {exception.Message}", innerException: exception);
        }
        return (_credential, _signer);
    }

    /// <summary>Sets up TLS for a remote daemon: the client certificate to show, and the authority to trust the daemon's by.</summary>
    internal void ConfigureTls(SslClientAuthenticationOptions options)
    {
        // The daemon's certificate is noted as it's checked, for a WebSocket's answer to a challenge to cover.
        var check = options.RemoteCertificateValidationCallback;
        options.RemoteCertificateValidationCallback = (sender, presented, chain, errors) =>
        {
            ServerCertificate = presented is null ? null : new X509Certificate2(presented);
            return check is null ? errors == SslPolicyErrors.None : check(sender, presented, chain, errors);
        };
        if (ClientCertificate is { } certificate)
            options.ClientCertificates = [TlsClientCertificates.Load(certificate, ClientKey)];
        if (ServerAuthority is { } authority)
        {
            var anchors = X509CertificateLoader.LoadCertificateFromFile(Meep2.Shared.HomeFolder.Expand(authority));
            check = (_, presented, sent, errors) =>
            {
                if (presented is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
                    return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(anchors);
                // Those the daemon sent with its own, which lead from it to the root.
                if (sent is not null)
                    chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                using var leaf = new X509Certificate2(presented);
                return leaf.Thumbprint == anchors.Thumbprint || chain.Build(leaf);
            };
        }
    }

    /// <summary>The certificate the daemon last presented, over TLS.</summary>
    internal X509Certificate2? ServerCertificate { get; private set; }

    /// <inheritdoc/>
    public void Dispose() => _signer?.Dispose();
}

/// <summary>Presents a credential with each request, and signs it (RFC 9421) with the credential's key.</summary>
internal sealed class SigningHandler(string credential, SshSigner signer) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? body = null;
        if (request.Content is { } content)
        {
            await content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        var address = request.RequestUri!;
        foreach (var (name, value) in await RequestSigning.HeadersAsync(credential, signer, request.Method.Method, address, body, cancellationToken).ConfigureAwait(false))
        {
            if (name == "Content-Digest" && request.Content is not null)
                request.Content.Headers.TryAddWithoutValidation(name, value);
            else
                request.Headers.TryAddWithoutValidation(name, value);
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
