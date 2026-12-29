using System.Security.Cryptography.X509Certificates;
using Meep2.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests;

// The pool Listens rent server certificates from (Q681).
[NotInParallel(MacKeychain.InUse)]
public class CertificatePoolTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);

    [Test]
    public async Task Renters_of_the_same_files_share_one_certificate()
    {
        using var files = new TemporaryFolder();
        using var pki = new TestPki();
        var first = pki.IssueToFile(Path.Combine(files.Path, "a.pem"), "CN=localhost", 1, server: true);
        var copy = files.Write("b.pem", File.ReadAllText(first));
        var pool = new CertificatePool(new FakeTime(), Idle);

        using var a = pool.Rent(first, null);
        using var b = pool.Rent(copy, null);

        await Assert.That(ReferenceEquals(a.Certificate, b.Certificate)).IsTrue().Because("the files hold the same contents");
        await Assert.That(a.Certificate.HasPrivateKey).IsTrue();
    }

    // Both kinds of file may hold the certificates between the server's and its root (Q861).
    [Test]
    public async Task A_lease_has_the_certificates_between_the_servers_and_its_root()
    {
        using var files = new TemporaryFolder();
        using var pki = new TestPki();
        var pem = pki.IssueChainToFile(Path.Combine(files.Path, "server.pem"), "CN=localhost", 1);
        using var server = X509Certificate2.CreateFromPemFile(pem);
        var pfx = Path.Combine(files.Path, "server.pfx");
        // The server's own is put last, since a PKCS#12 file has them in any order.
        X509Certificate2Collection both = [.. ServerCertificates.Chain(pem).Skip(1), server];
        File.WriteAllBytes(pfx, both.Export(X509ContentType.Pkcs12)!);
        var pool = new CertificatePool(new FakeTime(), Idle);

        foreach (var file in new[] { pem, pfx })
        {
            using var lease = pool.Rent(file, null);
            await Assert.That(lease.Certificate.Subject).IsEqualTo("CN=localhost").Because(file);
            await Assert.That(lease.Certificate.HasPrivateKey).IsTrue().Because(file);
            await Assert.That(lease.Between.Select(c => c.Subject)).IsEquivalentTo(["CN=Between"]).Because(file);
        }
    }

    [Test]
    public async Task A_changed_file_is_loaded_afresh()
    {
        using var files = new TemporaryFolder();
        using var pki = new TestPki();
        var file = pki.IssueToFile(Path.Combine(files.Path, "server.pem"), "CN=localhost", 1, server: true);
        var pool = new CertificatePool(new FakeTime(), Idle);

        using var before = pool.Rent(file, null);
        pki.IssueToFile(file, "CN=localhost", 2, server: true);
        using var after = pool.Rent(file, null);

        await Assert.That(after.Certificate.SerialNumber).IsNotEqualTo(before.Certificate.SerialNumber);
    }

    [Test]
    public async Task A_certificate_given_back_is_kept_for_its_idle_time_then_disposed()
    {
        using var files = new TemporaryFolder();
        using var pki = new TestPki();
        var file = pki.IssueToFile(Path.Combine(files.Path, "server.pem"), "CN=localhost", 1, server: true);
        var time = new FakeTime();
        var pool = new CertificatePool(time, Idle);

        X509Certificate2 certificate;
        using (var lease = pool.Rent(file, null))
            certificate = lease.Certificate;
        time.Advance(Idle / 2);
        using (var again = pool.Rent(file, null))
            await Assert.That(ReferenceEquals(again.Certificate, certificate)).IsTrue().Because("it was rented again within its idle time");
        time.Advance(Idle - TimeSpan.FromSeconds(1));
        var keptAfterSecondReturn = certificate.Handle != IntPtr.Zero;
        time.Advance(TimeSpan.FromSeconds(2));

        await Assert.That(keptAfterSecondReturn).IsTrue().Because("its idle time starts again when it's given back again");
        await Assert.That(certificate.Handle).IsEqualTo(IntPtr.Zero);
    }

    [Test]
    public async Task A_lease_disposed_twice_gives_back_once()
    {
        using var files = new TemporaryFolder();
        using var pki = new TestPki();
        var file = pki.IssueToFile(Path.Combine(files.Path, "server.pem"), "CN=localhost", 1, server: true);
        var time = new FakeTime();
        var pool = new CertificatePool(time, Idle);

        var first = pool.Rent(file, null);
        using var second = pool.Rent(file, null);
        first.Dispose();
        first.Dispose();
        time.Advance(Idle * 2);

        await Assert.That(second.Certificate.Handle).IsNotEqualTo(IntPtr.Zero).Because("the second lease still holds it");
    }

    [Test]
    public async Task A_pinned_certificate_is_kept_when_nothing_rents_it()
    {
        using var pki = new TestPki();
        var time = new FakeTime();
        var pool = new CertificatePool(time, Idle);
        var made = 0;
        X509Certificate2 Make()
        {
            made++;
            return X509CertificateLoader.LoadCertificate(pki.Root.RawData);
        }

        X509Certificate2 certificate;
        using (var lease = pool.RentPinned("test", Make))
            certificate = lease.Certificate;
        time.Advance(Idle * 2);
        using var again = pool.RentPinned("test", Make);

        await Assert.That(made).IsEqualTo(1);
        await Assert.That(ReferenceEquals(again.Certificate, certificate)).IsTrue();
    }
}
