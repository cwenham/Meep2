using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>Which end of a meep:// connection a daemon's proof comes from, and so what it must hold (Q453).</summary>
public enum PeerEnd
{
    /// <summary>The sending daemon, which must hold <c>meep.peer.send</c> for the inbox.</summary>
    Sender,

    /// <summary>The receiving daemon, which must hold <c>meep.peer.receive</c> for the host name the sender wrote.</summary>
    Receiver,
}

/// <summary>
/// What a meep:// Send or Listen asks the runtime about the daemon at the other end (meep-transport.md): challenges for
/// it to answer, its answers checked against this machine's trust store, and this daemon's own answers, made with its
/// peer identity. Only the runtime makes one, through <see cref="ModuleContext.PeerTrust"/>.
/// </summary>
public abstract class PeerTrust
{
    internal PeerTrust()
    {
    }

    /// <summary>A new challenge for the other daemon to answer, once, within a minute.</summary>
    public string Challenge() => Challenges.Issue();

    /// <summary>Forgets a challenge that won't be answered.</summary>
    public void ForgetChallenge(string nonce) => Challenges.Forget(nonce);

    /// <summary>
    /// Checks the other daemon's proof: its credential against this machine's trust store, its signature over the
    /// challenge, and that it holds what <paramref name="end"/> must, for <paramref name="scope"/> (the inbox, or the host
    /// name). Never throws for a bad proof: the result says why it's refused.
    /// </summary>
    public abstract PeerCheck Check(ConnectionProof proof, PeerEnd end, string scope);

    /// <summary>
    /// Checks the other daemon's answer to <paramref name="nonce"/>, a challenge from <see cref="Challenge"/>, as
    /// <see cref="Check"/> does, using up the challenge.
    /// </summary>
    public PeerCheck CheckAnswer(string nonce, string answer, string? binding, PeerEnd end, string scope)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(answer);
        ConnectionProof proof;
        try
        {
            proof = ConnectionProof.From(nonce, answer, binding, encrypted: binding is not null);
        }
        catch (FormatException exception)
        {
            return PeerCheck.Refused(exception.Message);
        }
        return Check(proof, end, scope);
    }

    /// <summary>
    /// This daemon's answer to the other's challenge, made with its peer identity: a <c>MEEP-PROOF</c> line over the
    /// nonce, the address and the binding.
    /// </summary>
    /// <exception cref="InvalidOperationException">This daemon has no peer identity, saying how to make one.</exception>
    public abstract Task<string> AnswerAsync(string nonce, string address, string? binding, CancellationToken cancellationToken);
}

/// <summary>What a <see cref="PeerTrust"/> found of the other daemon's proof.</summary>
/// <param name="Verified">The verification of its credential, or null if its answer couldn't be read at all.</param>
/// <param name="Refusal">Why it's refused, or null if it isn't.</param>
/// <param name="Vouches">Whether its credential holds <c>meep.peer.vouch</c>, so the proofs it sends are believed here (Q454).</param>
public sealed record PeerCheck(VerifiedMessage? Verified, string? Refusal, bool Vouches)
{
    /// <summary>A refusal before anything could be verified.</summary>
    public static PeerCheck Refused(string why) => new(null, why, false);

    /// <summary>Whether it's refused.</summary>
    public bool IsRefused => Refusal is not null;

    /// <summary>Who the other daemon is, as its credential's key ID, or "the other daemon".</summary>
    public string Who => Verified?.Subject is Credential credential ? credential.KeyId : "the other daemon";
}
