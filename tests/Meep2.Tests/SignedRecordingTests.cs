using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.Cli;
using Meep2.Modules;
using Meep2.Codec;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Security;
using Meep2.Tests.Support;
using PublicKey = Meep2.Security.PublicKey;

namespace Meep2.Tests;

// Signed recordings and the trust a replay of one carries (record-replay.md, Q436).
public class SignedRecordingTests
{
    private const string Address = "ws://localhost:9000/";

    [Test]
    public async Task A_signed_recording_reads_back_with_every_signature_checked()
    {
        using var key = SshKeyPair.CreateEd25519("recorder");

        var bytes = Recordings.Write([new Number(1), new Number(2)], signer: new KeySigner(key));

        using var reader = RecordingReader.Open(new MemoryStream(bytes));
        var segment = reader.ReadSegments().Single();
        await Assert.That(reader.Header.SigningKey).IsEqualTo(key.Public.Text);
        await Assert.That(segment.Signature).IsNotNull();
        await Assert.That(reader.End!.Signature).IsNotNull();
        await Assert.That(segment.Read().Messages.Select(m => ((Number)m.Message).Value)).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task A_byte_changed_in_a_signed_segment_stops_the_read_there()
    {
        using var key = SshKeyPair.CreateEd25519("recorder");
        var bytes = Recordings.Write([new Number(1)], signer: new KeySigner(key));
        int at;
        using (var reader = RecordingReader.Open(new MemoryStream(bytes)))
        {
            var segment = reader.ReadSegments().Single();
            at = FrameStart(segment) + segment.CompressedLength / 2;
        }

        bytes[at] ^= 0x01;

        using var tampered = RecordingReader.Open(new MemoryStream(bytes));
        await Assert.That(() => tampered.ReadSegments().ToList()).Throws<RecordingFormatException>().WithMessageContaining("changed since it was signed");
    }

    [Test]
    public async Task Any_change_inside_a_signed_segments_frame_is_caught()
    {
        using var key = SshKeyPair.CreateEd25519("recorder");
        var bytes = Recordings.Write(Enumerable.Range(1, 200).Select(n => new Number(n)), signer: new KeySigner(key));
        int start, length;
        using (var reader = RecordingReader.Open(new MemoryStream(bytes)))
        {
            var segment = reader.ReadSegments().Single();
            (start, length) = (FrameStart(segment), segment.CompressedLength);
        }
        var unnoticed = new List<int>();

        for (var at = start; at < start + length; at += 7)
        {
            var tampered = (byte[])bytes.Clone();
            tampered[at] ^= 0x01;
            using var reader = RecordingReader.Open(new MemoryStream(tampered));
            try
            {
                _ = reader.ReadSegments().ToList();
                unnoticed.Add(at - start);
            }
            catch (RecordingFormatException refused) when (refused.Message.Contains("changed since it was signed", StringComparison.Ordinal))
            {
                // Caught by the signature, before anything is decompressed.
            }
        }

        await Assert.That(unnoticed).IsEmpty();
        await Assert.That(length).IsGreaterThan(100);
    }

    [Test]
    public async Task A_signature_by_another_key_than_the_header_names_is_refused()
    {
        using var named = SshKeyPair.CreateEd25519("named");
        using var other = SshKeyPair.CreateEd25519("other");

        var bytes = Recordings.Write([new Number(1)], signer: new KeySigner(other, named.Public.Text));

        using var reader = RecordingReader.Open(new MemoryStream(bytes));
        await Assert.That(() => reader.ReadSegments().ToList()).Throws<RecordingFormatException>().WithMessageContaining("not the key its header names");
    }

    [Test]
    public async Task Recorded_challenges_and_tls_are_believed_only_when_vouched_for_and_only_if_genuine_then()
    {
        using var lab = await VerifyLab.CreateAsync();
        var credential = await lab.IssueAsync();
        var presented = Presented(lab, credential);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var x509 = new CertificateRequest("CN=client", ecdsa, HashAlgorithmName.SHA256).SelfSignedWith(ecdsa, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var certificate = Recordings.Emitted(Certificate.FromDer(x509.RawData).MarkProvenByTls(), Recordings.Module(1, "Listen", "In"));
        var bytes = Recordings.Write([presented, certificate]);

        var vouched = Recordings.Read(bytes, new BuildOptions { Vouched = true });
        var not = Recordings.Read(bytes);
        // Read without being vouched for, recorded again, and then vouched for: still not genuine.
        var laundered = Recordings.Read(Recordings.Write([not[0].Message]), new BuildOptions { Vouched = true });

        await Assert.That(((ConnectionProof)vouched[0].Message.Parent!).IsGenuine).IsTrue();
        await Assert.That(((Certificate)vouched[1].Message).ProvenByTls).IsTrue();
        await Assert.That(((ConnectionProof)not[0].Message.Parent!).IsGenuine).IsFalse();
        await Assert.That(((Certificate)not[1].Message).ProvenByTls).IsFalse();
        await Assert.That(((ConnectionProof)laundered[0].Message.Parent!).IsGenuine).IsFalse();
    }

    [Test]
    public async Task Verify_takes_a_replayed_challenge_as_proof_only_from_a_vouched_recording()
    {
        using var lab = await VerifyLab.CreateAsync();
        var credential = await lab.IssueAsync();
        var bytes = Recordings.Write([Presented(lab, credential)]);

        var vouched = Recordings.Read(bytes, new BuildOptions { Vouched = true, ToEmit = true }).Single().Message;
        var not = Recordings.Read(bytes, new BuildOptions { ToEmit = true }).Single().Message;

        var believed = await VerifyLab.VerifyAsync(lab.Store(), new VerifyParameters(), vouched);
        var doubted = await VerifyLab.VerifyAsync(lab.Store(), new VerifyParameters(), not);
        await Assert.That(believed.Success).IsTrue();
        await Assert.That(believed.Proof).IsEqualTo(Proof.Connection);
        await Assert.That(doubted.Success).IsFalse();
        await Assert.That(doubted.Failures.Select(f => f.Code)).Contains(VerificationFailureCode.NoProofOfPossession);
    }

    [Test]
    public async Task Verify_checks_dates_against_its_verify_clock()
    {
        using var lab = await VerifyLab.CreateAsync();
        // Valid for an hour either side of the fake clock's time, two days ago.
        var credential = await lab.IssueAsync("-V", "20261203080000Z:20261203100000Z", "-O", "extension:permit-bearer@meep");
        var bearer = new VerifyParameters { Bearer = true };

        var then = await VerifyAtAsync(lab.Store(), bearer, new FakeTime(), credential);
        var now = await VerifyAtAsync(lab.Store(), bearer, null, credential);

        await Assert.That(then.Success).IsTrue();
        await Assert.That(now.Success).IsFalse();
        await Assert.That(now.Failures.Select(f => f.Code)).Contains(VerificationFailureCode.Expired);
    }

    [Test]
    public async Task Record_sign_true_signs_with_this_machines_authority_key()
    {
        using var lab = await VerifyLab.CreateAsync();
        var key = await OwnKeyAsync(lab);
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        var run = await TestRun.Start($$"""
            Numbers to=3 as Src
                Record "{{path}}" sign=true
            """, trust: TrustStoreSource.Of(lab.Store()));

        await Assert.That(run.Unhandled).IsEmpty();
        using var reader = RecordingReader.Open(path);
        await Assert.That(reader.ReadSegments().Sum(s => s.Count)).IsEqualTo(3);
        await Assert.That(PublicKey.Parse("signer", reader.Header.SigningKey!).SameKeyAs(key)).IsTrue();
        await Assert.That(RecordingTrust.Of(lab.Store()).AuthorityOf(reader.Header)).IsEqualTo("this");
    }

    [Test]
    public async Task Record_sign_true_without_an_authority_key_says_so()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        var run = await TestRun.Start($$"""
            Numbers to=1 as Src
                Record "{{path}}" sign=true
            """);

        await Assert.That(run.Unhandled.Single().Error).Contains("Couldn't sign a recording");
        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task A_replay_vouches_for_runs_signed_by_an_authority_trusted_for_recordings_alone()
    {
        using var lab = await VerifyLab.CreateAsync();
        using var trusted = SshKeyPair.CreateEd25519("recorder");
        using var grantsOnly = SshKeyPair.CreateEd25519("granter2");
        lab.Folder.AddAuthority("recorder", trusted.Public, [TrustStore.RecordingNamespace]);
        lab.Folder.AddAuthority("granter2", grantsOnly.Public, [TrustStore.GrantNamespace]);
        using var folder = new TemporaryFolder();
        var pending = folder.Write("ticks.meep", """
            Interval 1m as Ticks
                WriteLine "tick"
            """);
        var options = new PipelineOptions { Trust = TrustStoreSource.Of(lab.Store()) };

        PipelineOptions Applied(string name, IRecordingSigner? signer) =>
            ReplayRun.Prepare(pending, TickRecording(folder, name, signer), _ => { })!.Apply(options);

        var signed = Applied("signed.meeprec", new KeySigner(trusted));
        var unsigned = Applied("unsigned.meeprec", null);
        var untrusted = Applied("untrusted.meeprec", new KeySigner(grantsOnly));

        await Assert.That(signed.StandIns![1].Vouched).IsTrue();
        await Assert.That(signed.VerifyTime).IsSameReferenceAs(signed.Time);
        await Assert.That(unsigned.StandIns![1].Vouched).IsFalse();
        await Assert.That(unsigned.VerifyTime).IsNull();
        await Assert.That(untrusted.StandIns![1].Vouched).IsFalse();
        await Assert.That(untrusted.VerifyTime).IsNull();
    }

    [Test]
    public async Task Meep_run_replay_of_a_signed_recording_passes_verify_where_an_unsigned_one_does_not()
    {
        using var lab = await VerifyLab.CreateAsync();
        using var recorder = SshKeyPair.CreateEd25519("recorder");
        lab.Folder.AddAuthority("recorder", recorder.Public, [TrustStore.RecordingNamespace]);
        var credential = await lab.IssueAsync();
        using var folder = new TemporaryFolder();
        var pending = folder.Write("verify.meep", """
            Interval 1h as In
                Verify
                    WriteLine "{msg.Success} {msg.Proof}"
            """);

        async Task<string> Replay(string name, IRecordingSigner? signer)
        {
            var path = Path.Combine(folder.Path, name);
            var header = new RecordingHeader { Pipeline = "verify", Started = DateTime.UtcNow.AddMinutes(-5) };
            using (var writer = RecordingWriter.Open(path, header, signer: signer))
                writer.Add(Presented(lab, credential));
            var output = new SharedText();
            var error = new SharedText();
            var code = await Wait.For(MeepCommand.RunAsync(["run", "--replay", path, pending], output, error, lab.Home, CancellationToken.None));
            await Assert.That(code).IsEqualTo(0).Because(error.ToString());
            return output.ToString().Trim();
        }

        await Assert.That(await Replay("signed.meeprec", new KeySigner(recorder))).IsEqualTo("True Connection");
        await Assert.That(await Replay("unsigned.meeprec", null)).IsEqualTo("False None");
    }

    [Test]
    public async Task Meep_replay_says_who_signed_a_recording_and_whether_this_machine_trusts_them()
    {
        using var lab = await VerifyLab.CreateAsync();
        using var recorder = SshKeyPair.CreateEd25519("recorder");
        lab.Folder.AddAuthority("recorder", recorder.Public, [TrustStore.RecordingNamespace]);
        using var folder = new TemporaryFolder();
        var path = TickRecording(folder, "ticks.meeprec", new KeySigner(recorder));
        var summary = new StringWriter();

        var code = await MeepCommand.RunAsync(["replay", path], summary, new StringWriter(), lab.Home, CancellationToken.None);

        await Assert.That(code).IsEqualTo(0);
        await Assert.That(summary.ToString()).Contains($"Signed with ssh-ed25519 {recorder.Public.Fingerprint}, by recorder, whom this machine trusts to sign recordings. Every signature checks out.");
    }

    // A credential presented on a connection whose challenge was answered, as a Listen with challenge= emits it.
    private static Credential Presented(VerifyLab lab, Credential credential)
    {
        var nonce = Challenges.Issue();
        var signature = lab.Subject.Sign(ConnectionChallenge.SignedData(nonce, Address, null), ConnectionChallenge.Namespace);
        var proof = ConnectionProof.From(nonce, ConnectionChallenge.AnswerLine(Address, credential.ToText(), signature.ToBinary()), binding: null, encrypted: true);
        proof.EmittedBy = Recordings.Module(1, "Listen", "In");
        return Recordings.Emitted(Credential.Parse(credential.ToText()), Recordings.Module(1, "Listen", "In"), proof);
    }

    // Three ticks from an Interval called Ticks, recorded from a minute apart, signed by signer if one's given.
    private static string TickRecording(TemporaryFolder folder, string name, IRecordingSigner? signer)
    {
        var path = Path.Combine(folder.Path, name);
        var header = new RecordingHeader
        {
            Pipeline = "ticks",
            PipelineText = "Interval 1m as Ticks\n    Record \"ticks.meeprec\"\n",
            Started = FakeTime.Start.UtcDateTime,
        };
        using var writer = RecordingWriter.Open(path, header, signer: signer);
        for (var i = 0; i < 3; i++)
        {
            var tick = new Tick(i + 1) { EmittedBy = Recordings.Module(1, "Interval", "Ticks") };
            tick.Restore(Guid.CreateVersion7(FakeTime.Start.AddMinutes(i)), FakeTime.Start.UtcDateTime.AddMinutes(i));
            writer.Add(tick);
        }
        return path;
    }

    // This machine's own authority key, made as meep trust init makes it, and trusted for what that trusts it for.
    private static async Task<PublicKey> OwnKeyAsync(VerifyLab lab)
    {
        var own = await SshKeygen.NewKeyAsync(Path.Combine(lab.Home, "own"), "ed25519");
        File.Copy(own, lab.Folder.AuthorityKey);
        File.Copy(own + ".pub", lab.Folder.AuthorityPublicKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(lab.Folder.AuthorityKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(lab.Folder.AuthorityPublicKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        var key = PublicKey.Parse("this", File.ReadAllText(own + ".pub"));
        lab.Folder.AddAuthority("this", key, [TrustStore.CredentialNamespace, TrustStore.GrantNamespace, TrustStore.RecordingNamespace]);
        return key;
    }

    // Runs one message through a Verify whose dates are checked on verifyTime (the system's if null).
    private static async Task<VerifiedMessage> VerifyAtAsync(TrustStore store, VerifyParameters parameters, TimeProvider? verifyTime, Message message)
    {
        var collect = new Collect<VerifiedMessage>();
        var builder = new PipelineBuilder("verify", new PipelineOptions { Trust = TrustStoreSource.Of(store), VerifyTime = verifyTime });
        builder.Chain(builder.AddSource(() => new Messages(message)), builder.AddVerb("Verify", VerifyLab.Inflections(parameters)), builder.Add(() => collect));
        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        return collect.Received.Single();
    }

    // Where a segment's compressed frame starts in the file.
    private static int FrameStart(RecordedSegment segment)
    {
        static int Head(int length) => length < 24 ? 1 : length < 256 ? 2 : length < 65536 ? 3 : 5;
        return (int)segment.Position + RecordingFile.BlockHead + 1 + Head(segment.Info.Length) + segment.Info.Length
            + Head(segment.CompressedLength);
    }

    // Signs with one key, and says it's another if told to, as a forger would.
    private sealed class KeySigner(SshKeyPair key, string? claimed = null) : IRecordingSigner
    {
        public string PublicKey => claimed ?? key.Public.Text;

        public byte[] Sign(ReadOnlySpan<byte> data) => key.Sign(data.ToArray(), IRecordingSigner.Namespace).ToBinary();
    }
}
