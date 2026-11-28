using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meep2.Security;

/// <summary>
/// Signs as a credential's holder, to prove they hold its key (Q253): an unencrypted Ed25519 key in OpenSSH's format
/// is used in the process, and any other key (one with a passphrase, one held by ssh-agent or a security key, an ECDSA
/// or RSA key) through <c>ssh-keygen -Y sign</c>, which asks the agent or the person as it would for <c>ssh</c>.
/// </summary>
public abstract class SshSigner : IDisposable
{
    /// <summary>Signs <paramref name="data"/> in the namespace <paramref name="ns"/>, as <c>ssh-keygen -Y sign -n {ns}</c> would.</summary>
    /// <exception cref="InvalidOperationException">The key couldn't sign, saying why.</exception>
    public abstract Task<SshSignature> SignAsync(byte[] data, string ns, CancellationToken cancellationToken = default);

    /// <summary>
    /// A signer for the private key in <paramref name="path"/>. Read now; a key Meep can't use itself is left to
    /// <c>ssh-keygen</c>, which is only run when signing.
    /// </summary>
    /// <exception cref="FileNotFoundException">There's no such file.</exception>
    public static SshSigner FromFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(Meep2.Shared.HomeFolder.Expand(path));
        var text = File.ReadAllText(full);
        try
        {
            return new InProcess(SshKeyPair.FromOpenSsh(Path.GetFileName(full), text));
        }
        catch (FormatException)
        {
            return new KeygenSigner(full);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Lets go of the key.</summary>
    protected virtual void Dispose(bool disposing)
    {
    }

    private sealed class InProcess(SshKeyPair key) : SshSigner
    {
        public override Task<SshSignature> SignAsync(byte[] data, string ns, CancellationToken cancellationToken = default) =>
            Task.FromResult(key.Sign(data, ns));

        protected override void Dispose(bool disposing) => key.Dispose();
    }

    // ssh-keygen -Y sign, given the data on standard input, writes the armored signature on standard output.
    private sealed class KeygenSigner(string keyFile) : SshSigner
    {
        public override async Task<SshSignature> SignAsync(byte[] data, string ns, CancellationToken cancellationToken = default)
        {
            var start = new ProcessStartInfo("ssh-keygen")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[] { "-Y", "sign", "-q", "-f", keyFile, "-n", ns })
                start.ArgumentList.Add(argument);
            Process process;
            try
            {
                process = Process.Start(start) ?? throw new InvalidOperationException("ssh-keygen didn't start.");
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                throw new InvalidOperationException($"Signing with {keyFile} needs ssh-keygen, which comes with OpenSSH, and it couldn't be run: {exception.Message}", exception);
            }
            using (process)
            {
                await process.StandardInput.BaseStream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var said = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"ssh-keygen couldn't sign with {keyFile}: {(await said.ConfigureAwait(false)).Trim()}");
                return SshSignature.Parse(await output.ConfigureAwait(false));
            }
        }
    }
}

/// <summary>
/// Signs an HTTP request as a credential's holder (HTTP Message Signatures, RFC 9421, with an SSH signature in the
/// <c>meep-request</c> namespace), as <c>Verify</c> and the daemon check: <c>Meep-Credential</c>, <c>Content-Digest</c>
/// for a body, <c>Signature-Input</c> and <c>Signature</c>. Covers <c>@method</c>, <c>@authority</c>, <c>@path</c> and
/// <c>@query</c> (not <c>@target-uri</c>, whose scheme a proxy or a WebSocket's upgrade may change), and
/// <c>content-digest</c> when there's a body.
/// </summary>
public static class RequestSigning
{
    /// <summary>The headers a request needs, in order, for its method, address and body.</summary>
    /// <param name="credential">The credential, as a <c>-cert.pub</c> file has it.</param>
    /// <param name="signer">Its key.</param>
    /// <param name="method">The method, such as <c>GET</c>.</param>
    /// <param name="address">The whole address, whose authority (host, and port unless the scheme's own) and path are signed.</param>
    /// <param name="body">The body, or null for none.</param>
    /// <param name="cancellationToken">Stops signing.</param>
    public static async Task<IReadOnlyList<KeyValuePair<string, string>>> HeadersAsync(string credential, SshSigner signer, string method, Uri address, byte[]? body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(address);
        var parts = credential.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var certificate = parts.Length >= 2 ? $"{parts[0]} {parts[1]}" : parts[0];
        var key = SDK.Security.Credential.Parse(certificate);
        var headers = new List<KeyValuePair<string, string>> { new("Meep-Credential", certificate) };

        var covered = new List<string> { "@method", "@authority", "@path", "@query" };
        var values = new List<string>
        {
            method.ToUpperInvariant(),
            Authority(address),
            address.AbsolutePath,
            address.Query.Length == 0 ? "?" : address.Query,
        };
        if (body is { Length: > 0 })
        {
            var digest = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(body))}:";
            headers.Add(new("Content-Digest", digest));
            covered.Add("content-digest");
            values.Add(digest);
        }
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var input = $"({string.Join(' ', covered.Select(c => $"\"{c}\""))});created={created};nonce=\"{nonce}\";keyid=\"{key.KeyFingerprint}\"";
        var signatureBase = new StringBuilder();
        for (var i = 0; i < covered.Count; i++)
            signatureBase.Append('"').Append(covered[i]).Append("\": ").Append(values[i]).Append('\n');
        signatureBase.Append("\"@signature-params\": ").Append(input);

        var signature = await signer.SignAsync(Encoding.UTF8.GetBytes(signatureBase.ToString()), "meep-request", cancellationToken).ConfigureAwait(false);
        headers.Add(new("Signature-Input", $"meep={input}"));
        headers.Add(new("Signature", $"meep=:{Convert.ToBase64String(signature.ToBinary())}:"));
        return headers;
    }

    // The authority as RFC 9421 has it: the host in lower case, with the port unless it's the scheme's default.
    private static string Authority(Uri address) =>
        (address.IsDefaultPort ? address.Host : $"{address.Host}:{address.Port.ToString(CultureInfo.InvariantCulture)}").ToLowerInvariant();
}
