using System.Buffers.Binary;
using System.Text;
using Meep2.Cli;
using Meep2.Security;

namespace Meep2.Tests;

/// <summary>
/// meep secrets takes a key by its name in allowed_signers, and shows it so, while the vault keeps only fingerprints (Q674).
/// </summary>
public class SignerNamesTests
{
    // An ed25519 public key as SSH writes its blob: the type, then 32 bytes.
    private static PublicKey Key(string name, byte fill)
    {
        var type = Encoding.ASCII.GetBytes("ssh-ed25519");
        var blob = new byte[4 + type.Length + 4 + 32];
        BinaryPrimitives.WriteInt32BigEndian(blob, type.Length);
        type.CopyTo(blob, 4);
        BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(4 + type.Length), 32);
        blob.AsSpan(8 + type.Length).Fill(fill);
        return PublicKey.FromBlob(name, blob);
    }

    [Test]
    public async Task A_key_is_given_by_name_and_shown_by_name()
    {
        var alice = Key("alice", 1);
        var twin1 = Key("twin", 2);
        var twin2 = Key("twin", 3);
        var names = new SignerNames("allowed_signers", () => new TrustedKeys([alice, twin1, twin2]));

        await Assert.That(names.Fingerprint("alice")).IsEqualTo(alice.Fingerprint);
        await Assert.That(names.Fingerprint(alice.Fingerprint)).IsEqualTo(alice.Fingerprint);
        await Assert.That(names.Entry("pipeline:newsletter@alice")).IsEqualTo($"pipeline:newsletter@{alice.Fingerprint}");
        await Assert.That(names.Entry("signer:ALICE")).IsEqualTo($"signer:{alice.Fingerprint}");
        await Assert.That(names.Entry("plugin:Meep.Agents")).IsEqualTo("plugin:Meep.Agents");
        await Assert.That(names.Show($"pipeline:newsletter@{alice.Fingerprint}")).IsEqualTo("pipeline:newsletter@alice");
        await Assert.That(names.Show($"signer:{alice.Fingerprint}")).IsEqualTo("signer:alice");

        // A name two keys share, or none has, has to be given as a fingerprint.
        await Assert.That(() => names.Fingerprint("twin")).Throws<FormatException>();
        await Assert.That(() => names.Fingerprint("bob")).Throws<FormatException>();
        await Assert.That(names.Show($"signer:{twin1.Fingerprint}")).IsEqualTo("signer:twin");
    }
}
