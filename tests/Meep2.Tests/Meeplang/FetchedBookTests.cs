using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Meep2.Modules;
using Meep2.Modules.Books;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>The books made from lists Meep fetches: revocations and CA certificates (library-expansion.md, Q749–Q751).</summary>
[NotInParallel("library-offline")]
public sealed class FetchedBookTests
{
    private static LibraryPool Pool() => new(TimeProvider.System, TimeSpan.FromMinutes(2), 16L * 1024 * 1024);

    private static byte[] Sample(string name)
    {
        using var stream = typeof(FetchedBookTests).Assembly.GetManifestResourceStream($"Fixtures.Library.{name}")!;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    // The lists as a server would give them, counting what's asked for.
    private sealed class Server(byte[] oneCrl, byte[] microsoft, byte[] ccadb)
    {
        public int Asked { get; private set; }

        public bool Down { get; set; }

        public byte[] Get(Uri address)
        {
            Asked++;
            if (Down)
                throw new HttpRequestException("the server didn't answer");
            return address == OneCrl.Address ? oneCrl : address == MicrosoftDisallowed.Address ? microsoft : ccadb;
        }
    }

    // While a test turns fetching on, nothing else may run that reads the shared books.
    private static IDisposable Online()
    {
        Environment.SetEnvironmentVariable("MEEP_LIBRARY_OFFLINE", null);
        return new Restore();
    }

    private sealed class Restore : IDisposable
    {
        public void Dispose() => Environment.SetEnvironmentVariable("MEEP_LIBRARY_OFFLINE", "1");
    }

    private static (X509Certificate2 Ca, X509Certificate2 Leaf) Chain(string name)
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest($"CN={name} CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var ca = caRequest.SelfSignedWith(caKey, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leafRequest = new CertificateRequest($"CN={name}", leafKey, HashAlgorithmName.SHA256);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var leaf = leafRequest.IssuedBy(ca, caKey, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), [0x00, 0x7F, 0x10, 0x01]);
        return (ca, leaf);
    }

    private static byte[] OneCrlListing(params object[] entries) =>
        JsonSerializer.SerializeToUtf8Bytes(new { changes = entries });

    private static byte[] CcadbListing(params X509Certificate2[] certificates)
    {
        var csv = new StringBuilder("\"CA Owner\",\"Parent Name\",\"Certificate Name\",\"PEM Info\"\n");
        foreach (var certificate in certificates)
            csv.Append($"\"Test CA\",\"Test Root\",\"{certificate.GetNameInfo(X509NameType.SimpleName, false)}\",\"'{certificate.ExportCertificatePem()}'\"\n");
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    [Test]
    public async Task The_lists_read_as_published()
    {
        var oneCrl = OneCrl.Parse(Sample("onecrl-sample.json"));
        var microsoft = MicrosoftDisallowed.Parse(Sample("disallowedcertstl.cab"));
        var ccadb = Ccadb.Parse(Sample("ccadb-sample.csv"));

        await Assert.That(oneCrl.Count).IsEqualTo(5);
        await Assert.That(oneCrl.Count(i => i.Issuer?.Contains("CN=emSign Root TLS CA - G3", StringComparison.Ordinal) == true)).IsEqualTo(3);
        await Assert.That(oneCrl[0].Reference).IsEqualTo("https://bugzilla.mozilla.org/show_bug.cgi?id=2083382");
        await Assert.That(oneCrl[0].Text).StartsWith("serial ");
        await Assert.That(oneCrl[3].KeyHash!.Length).IsEqualTo(64);
        await Assert.That(oneCrl[4].Enabled).IsFalse();
        await Assert.That(microsoft.Count).IsEqualTo(96);
        await Assert.That(microsoft.Count(i => i.HashOf == "signed-part-md5" && i.Hash!.Length == 32)).IsEqualTo(90);
        await Assert.That(microsoft.Count(i => i.HashOf == "sha384" && i.Hash!.Length == 96)).IsEqualTo(6);
        await Assert.That(microsoft[0].Listed).IsEqualTo(new DateTime(2026, 10, 19, 1, 53, 30, DateTimeKind.Utc));
        await Assert.That(ccadb.Select(c => c.KeyAlgorithm)).IsEquivalentTo(["RSA", "ECDSA", "RSA"]);
        await Assert.That(ccadb[0].Owner).IsEqualTo("Actalis");
        await Assert.That(ccadb[0].IssuedBy).IsEqualTo("Actalis Authentication Root CA");
    }

    [Test]
    public async Task Microsofts_list_is_refused_unless_Microsoft_signed_it()
    {
        var cabinet = Sample("disallowedcertstl.cab");
        var changed = (byte[])cabinet.Clone();
        changed[^200] ^= 0x01;

        await Assert.That(MicrosoftDisallowed.WhyNot(cabinet)).IsNull();
        await Assert.That(MicrosoftDisallowed.WhyNot(changed)).IsNotNull();
        await Assert.That(MicrosoftDisallowed.WhyNot(Sample("onecrl-sample.json"))).IsEqualTo("it isn't a cabinet file");
    }

    [Test]
    public async Task A_list_is_kept_fetched_again_after_six_hours_and_the_last_copy_serves_when_fetching_fails()
    {
        using var folder = new TemporaryFolder();
        using var online = Online();
        var time = new FakeTime();
        var server = new Server(Sample("onecrl-sample.json"), [], []);
        var file = new FetchedFile("Mozilla's OneCRL", OneCrl.Address, "onecrl.json", OneCrl.WhyNot, folder.Path, server.Get, time);

        var first = file.Get();
        time.Advance(TimeSpan.FromHours(5));
        var kept = file.Get();
        time.Advance(TimeSpan.FromHours(2));
        server.Down = true;
        var stale = file.Get();
        time.Advance(TimeSpan.FromMinutes(5));
        var soon = file.Get();

        await Assert.That(first.Problem).IsNull();
        await Assert.That(first.Bytes).IsEquivalentTo(Sample("onecrl-sample.json"));
        await Assert.That(File.Exists(Path.Combine(folder.Path, "onecrl.json.br"))).IsTrue();
        await Assert.That(kept.Problem).IsNull();
        await Assert.That(stale.Bytes).IsEquivalentTo(Sample("onecrl-sample.json"));
        await Assert.That(stale.Problem).IsEqualTo($"couldn't fetch Mozilla's OneCRL from {OneCrl.Address}: the server didn't answer, so it uses the copy from 2026-12-03 09:00 UTC.");
        await Assert.That(soon.Problem).IsEqualTo(stale.Problem);
        await Assert.That(server.Asked).IsEqualTo(2);
    }

    [Test]
    public async Task What_isnt_the_list_isnt_kept()
    {
        using var folder = new TemporaryFolder();
        using var online = Online();
        var file = new FetchedFile("Mozilla's OneCRL", OneCrl.Address, "onecrl.json", OneCrl.WhyNot, folder.Path, _ => "<html>Down for maintenance</html>"u8.ToArray());

        var copy = file.Get();

        await Assert.That(copy.Bytes).IsNull();
        await Assert.That(copy.Problem).StartsWith($"couldn't fetch Mozilla's OneCRL from {OneCrl.Address}: it isn't OneCRL's JSON");
        await Assert.That(copy.Problem).EndsWith(", and there's no earlier copy.");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "onecrl.json.br"))).IsFalse();
    }

    [Test]
    public async Task Certificates_are_found_revoked_however_each_list_names_them()
    {
        var (ca, byIssuer) = Chain("By Issuer");
        var (_, byKey) = Chain("By Key");
        var (_, byHash) = Chain("By Hash");
        var (_, fine) = Chain("Fine");
        using var folder = new TemporaryFolder();
        using var online = Online();
        var server = new Server(
            OneCrlListing(
                new { issuerName = Convert.ToBase64String(byIssuer.IssuerName.RawData), serialNumber = Convert.ToBase64String(byIssuer.SerialNumberBytes.Span), enabled = true, last_modified = 1797465540404 },
                new { subject = Convert.ToBase64String(byKey.SubjectName.RawData), pubKeyHash = Convert.ToBase64String(SHA256.HashData(byKey.PublicKey.ExportSubjectPublicKeyInfo())), enabled = true }),
            Sample("disallowedcertstl.cab"),
            CcadbListing(byIssuer, byKey, fine));
        var lists = new FetchedLists(folder.Path, server.Get);
        var revoked = new RevokedCertificateBook(Pool(), lists);
        var intermediates = new CaCertificateBook(Pool(), lists, revoked);
        var hashed = new Revocations([new RevokedCertificate { Source = "Microsoft", Hash = Revocations.SignedPartMd5(byHash.RawData), HashOf = "signed-part-md5" }]);

        await Assert.That(revoked.Problems).IsEmpty();
        await Assert.That(revoked.Count ?? 0).IsGreaterThanOrEqualTo(92L);
        await Assert.That(revoked.FromOutside).IsTrue();
        await Assert.That(revoked.Revocations.Of(byIssuer)).IsEquivalentTo(["OneCRL"]);
        await Assert.That(revoked.Revocations.Of(byKey)).IsEquivalentTo(["OneCRL"]);
        await Assert.That(revoked.Revocations.Of(fine)).IsEmpty();
        await Assert.That(revoked.Revocations.Of(ca)).IsEmpty();
        await Assert.That(hashed.Of(byHash)).IsEquivalentTo(["Microsoft"]);
        await Assert.That(intermediates.Find(byIssuer.GetCertHashString(HashAlgorithmName.SHA256))!.RevokedBy).IsEquivalentTo(["OneCRL"]);
        await Assert.That(intermediates.Find(fine.GetCertHashString(HashAlgorithmName.SHA256))!.Revoked).IsFalse();
        await Assert.That(intermediates["By Key"].Revoked).IsTrue();
    }

    [Test]
    public async Task A_list_it_cant_fetch_is_warned_about_when_the_pipeline_loads()
    {
        using var folder = new TemporaryFolder();
        using var online = Online();
        var server = new Server([], [], []) { Down = true };
        var lists = new FetchedLists(folder.Path, server.Get);
        var revoked = new RevokedCertificateBook(Pool(), lists);
        var intermediates = new CaCertificateBook(Pool(), lists, revoked);

        var run = await TestRun.Start("""
            Interval 1ms count=1
                Enumerate "CA Certificates" all=true
                    Sink
            """, run: false, books: [intermediates]);

        await Assert.That(run.Diagnostics).Contains("The book CA Certificates is empty. Couldn't fetch CCADB's intermediate certificates from");
        await Assert.That(intermediates.Problems).Contains($"Couldn't fetch Mozilla's OneCRL from {OneCrl.Address}: the server didn't answer, and there's no earlier copy.");
    }

    [Test]
    public async Task Fetched_certificates_are_audited_and_saved_as_PEM_but_cant_choose_a_file()
    {
        var (_, leaf) = Chain("Weakly Revoked");
        using var folder = new TemporaryFolder();
        using var online = Online();
        var server = new Server(
            OneCrlListing(new { issuerName = Convert.ToBase64String(leaf.IssuerName.RawData), serialNumber = Convert.ToBase64String(leaf.SerialNumberBytes.Span) }),
            Sample("disallowedcertstl.cab"),
            CcadbListing(leaf));
        var lists = new FetchedLists(folder.Path, server.Get);
        var revoked = new RevokedCertificateBook(Pool(), lists);
        var intermediates = new CaCertificateBook(Pool(), lists, revoked);

        var run = await TestRun.Start($$"""
            Interval 1ms count=1
                Enumerate "CA Certificates" all=true
                    Audit
                        Sink as Findings
                    Save "{{folder.Path}}/bundle.pem" format=pem
                    Save "{{folder.Path}}/{msg.Text}.pem" format=pem
                        Sink as Refusals @errors
            """, books: [intermediates]);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Findings").Cast<Meep2.Modules.Auditing.AuditFinding>().Select(f => f.Check)).IsEquivalentTo(["revoked"]);
        await Assert.That(File.ReadAllText(Path.Combine(folder.Path, "bundle.pem"))).IsEqualTo(leaf.ExportCertificatePem() + "\n");
        await Assert.That(File.Exists(Path.Combine(folder.Path, "Weakly Revoked.pem"))).IsFalse();
        await Assert.That(run.At("Refusals")).IsNotEmpty();
    }
}
