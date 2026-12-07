using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime.Verifying;

/// <summary>
/// A pipeline's checks of the daemon at the other end of a meep:// connection, against its trust store, as the daemon's
/// API checks a client's (<see cref="ClientGate"/>), and its answers to the other daemon, made with this daemon's peer
/// identity (<see cref="TrustFolder.PeerKey"/>).
/// </summary>
/// <param name="trust">The pipeline's trust store.</param>
/// <param name="meepNames">The names the daemon answers to besides this machine's own.</param>
internal sealed class PipelinePeerTrust(TrustStoreSource trust, IReadOnlyList<string> meepNames) : PeerTrust
{
    private readonly ClientGate _gate = new(trust, meepNames);

    public override PeerCheck Check(ConnectionProof proof, PeerEnd end, string scope)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ArgumentNullException.ThrowIfNull(scope);
        // The receiver's answer is for the address the sender wrote, which is the receiver's name, not this machine's.
        var audience = end == PeerEnd.Receiver && Uri.TryCreate(proof.Address, UriKind.Absolute, out var address) ? address.Authority : null;
        var verified = _gate.VerifyProof(proof, audience);
        if (!verified.Success)
            return new PeerCheck(verified, $"Its credential didn't verify here: {string.Join(" ", verified.Failures.Select(f => f.Reason))}", false);
        var permission = end == PeerEnd.Sender ? MeepPermissions.PeerSend : MeepPermissions.PeerReceive;
        if (_gate.WhyNot(verified, $"{permission}:{scope}") is { } why)
            return new PeerCheck(verified, $"It doesn't hold {permission} for {scope}: {why}", false);
        return new PeerCheck(verified, null, _gate.WhyNot(verified, MeepPermissions.PeerVouch) is null);
    }

    public override async Task<string> AnswerAsync(string nonce, string address, string? binding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(address);
        var folder = trust.Current?.Folder ?? throw new InvalidOperationException(Trust.NoStore);
        string credential;
        try
        {
            credential = (await File.ReadAllTextAsync(folder.PeerCredential, cancellationToken).ConfigureAwait(false)).Trim();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException($"This daemon has no peer identity to prove who it is with ({folder.PeerCredential}). Make one with: meep trust peer", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Can't read {folder.PeerCredential}: {exception.Message}", exception);
        }
        using var signer = SshSigner.FromFile(folder.PeerKey);
        var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce, address, binding), ConnectionChallenge.Namespace, cancellationToken).ConfigureAwait(false);
        return ConnectionChallenge.AnswerLine(address, credential, signature.ToBinary());
    }
}
