using Meep2.SDK.Security;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// No pipeline may read or write Meep's trust folder, whatever it holds (Q321, Q753): every verb that touches files is
/// refused there, through <c>~</c>, an absolute path, <c>..</c> and a symbolic link, when the pipeline loads for a path
/// written in full, and when it's used for one worked out for each message.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public class TrustFolderGuardTests
{
    // How a path into the trust folder is written: from ~, in full, out of the trees folder with .., or through a link.
    public enum Way
    {
        Tilde,
        Absolute,
        DotDot,
        Link,
    }

    /// <summary>
    /// A Meep folder in the home folder, so a path can reach it from <c>~</c>, with its trust folder and a link to it
    /// from elsewhere. Deleted when disposed.
    /// </summary>
    private sealed class MeepInHome : IDisposable
    {
        private readonly TemporaryFolder _elsewhere = new();

        public MeepInHome()
        {
            Directory.CreateDirectory(Roots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "trees"));
            File.WriteAllText(System.IO.Path.Combine(Trust, "authority.key"), "PRIVATE KEY");
            File.CreateSymbolicLink(System.IO.Path.Combine(_elsewhere.Path, "into-trust"), Trust);
        }

        public string Name { get; } = $".meep-guard-test-{Guid.NewGuid():N}";

        public string Path => System.IO.Path.Combine(HomeFolder.Path, Name);

        public string Trust => System.IO.Path.Combine(Path, "trust");

        public string Roots => System.IO.Path.Combine(Trust, "roots");

        /// <summary>The trust folder, written the given way.</summary>
        public string TrustWritten(Way way) => way switch
        {
            Way.Tilde => $"~/{Name}/trust",
            Way.Absolute => Trust,
            Way.DotDot => $"{Path}/trees/../trust",
            Way.Link => System.IO.Path.Combine(_elsewhere.Path, "into-trust"),
            _ => throw new ArgumentOutOfRangeException(nameof(way)),
        };

        public void Dispose()
        {
            _elsewhere.Dispose();
            Directory.Delete(Path, recursive: true);
        }
    }

    private static int Refusals(TestRun run) =>
        run.Result.Diagnostics.Count(d => d.IsError && d.Message.Contains("is in the trust store", StringComparison.Ordinal));

    private static string Denied(TestRun run, string module) =>
        run.At(module).OfType<PermissionDenied>().Single().Reasons.Single();

    [Test]
    [Arguments(Way.Tilde)]
    [Arguments(Way.Absolute)]
    [Arguments(Way.DotDot)]
    [Arguments(Way.Link)]
    public async Task A_path_written_in_full_into_the_trust_folder_is_refused_when_the_pipeline_loads(Way way)
    {
        using var meep = new MeepInHome();
        var trust = meep.TrustWritten(way);

        var run = await TestRun.Start($"""
            Read "{trust}/authority.key"
            Watch "{trust}/**"
            Numbers to=1
                Save "{trust}/roots/x.pem" mode=overwrite
                Record "{trust}/roots/x.rec"
                Learn "guard" class="a" file="{trust}/roots/tree.json"
                Fetch "{trust}/authority.key"
            """, meepFolder: meep.Path);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(Refusals(run)).IsEqualTo(6);
        await Assert.That(Directory.EnumerateFileSystemEntries(meep.Roots)).IsEmpty();
    }

    [Test]
    [Arguments(Way.Tilde)]
    [Arguments(Way.Absolute)]
    [Arguments(Way.DotDot)]
    [Arguments(Way.Link)]
    public async Task A_path_whose_fixed_start_is_in_the_trust_folder_is_refused_when_the_pipeline_loads(Way way)
    {
        using var meep = new MeepInHome();
        var trust = meep.TrustWritten(way);

        var run = await TestRun.Start($$"""
            Numbers to=1
                Save "{{trust}}/roots/{msg.Value}.pem" mode=overwrite
                Record "{{trust}}/roots/{msg.Value}.rec"
            """, meepFolder: meep.Path);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(Refusals(run)).IsEqualTo(2);
    }

    [Test]
    public async Task A_relative_path_that_climbs_out_of_its_root_into_the_trust_folder_is_refused_when_the_pipeline_loads()
    {
        using var meep = new MeepInHome();

        var run = await TestRun.Start($"""
            Numbers to=1
                Save "../trust/roots/x.pem" root="{meep.Path}/trees"
                Record "../trust/roots/x.rec" root="{meep.Path}/trees"
            """, meepFolder: meep.Path);

        await Assert.That(run.Result.Pipeline).IsNull();
        await Assert.That(Refusals(run)).IsEqualTo(2);
    }

    [Test]
    [Arguments(Way.Tilde)]
    [Arguments(Way.Absolute)]
    [Arguments(Way.DotDot)]
    [Arguments(Way.Link)]
    public async Task A_path_worked_out_into_the_trust_folder_is_refused_when_its_used(Way way)
    {
        using var meep = new MeepInHome();

        // A constant's hole hides where the path goes until the message comes, so loading can't tell.
        var run = await TestRun.Start($$"""
            const Trust = "{{meep.TrustWritten(way)}}"
            Numbers to=1
                Save "{Trust}/roots/{msg.Value}.pem" mode=overwrite
                    Sink as Saved @errors
                Record "{Trust}/roots/{msg.Value}.rec"
                    Sink as Recorded @errors
                Fetch "{Trust}/authority.key{msg.Value}"
                    Sink as Fetched @errors
            """, meepFolder: meep.Path);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Denied(run, "Saved")).Contains("is in the trust store");
        await Assert.That(Denied(run, "Recorded")).Contains("is in the trust store");
        await Assert.That(Denied(run, "Fetched")).Contains("is in the trust store");
        await Assert.That(Directory.EnumerateFileSystemEntries(meep.Roots)).IsEmpty();
    }

    [Test]
    [Arguments(Way.Tilde)]
    [Arguments(Way.Absolute)]
    [Arguments(Way.DotDot)]
    [Arguments(Way.Link)]
    public async Task A_script_cant_read_list_or_look_for_files_in_the_trust_folder(Way way)
    {
        using var meep = new MeepInHome();
        var trust = meep.TrustWritten(way);

        var run = await TestRun.Start($"""
            Numbers to=1
                Run lua'return meep.read("{trust}/authority.key")' holds="meep.files.read"
                    Sink as Read @errors
                Run lua'return meep.list("{trust}")' holds="meep.files.read"
                    Sink as Listed @errors
                Run lua'return meep.exists("{trust}/authority.key")' holds="meep.files.read"
                    Sink as Found @errors
            """, meepFolder: meep.Path);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Denied(run, "Read")).Contains("is in the trust store");
        await Assert.That(Denied(run, "Listed")).Contains("is in the trust store");
        await Assert.That(Denied(run, "Found")).Contains("is in the trust store");
    }

    [Test]
    public async Task A_meep_folder_not_made_yet_is_refused_in_any_case()
    {
        // On a Mac's disk, ~/.MEEP made now would be ~/.meep once meep trust init ran, and what's in it trusted.
        using var parent = new TemporaryFolder();
        var meep = Path.Combine(parent.Path, "meep");

        var run = await TestRun.Start($"""
            Numbers to=1
                Save "{parent.Path}/MEEP/Trust/roots/x.pem" mode=overwrite
            """, meepFolder: meep);

        await Assert.That(Refusals(run)).IsEqualTo(1);
        await Assert.That(Directory.Exists(Path.Combine(parent.Path, "MEEP"))).IsFalse();
    }

    [Test]
    public async Task Trees_and_web_addresses_are_still_a_pipelines_to_use()
    {
        using var meep = new MeepInHome();

        var run = await TestRun.Start($"""
            Numbers to=1
                Save "{meep.Path}/trees/notes.txt" mode=overwrite
                    Sink as Saved @errors
                Learn "guard" class="a" file="{meep.Path}/trees/guard.json"
            """, meepFolder: meep.Path, run: false);
        var fetching = await TestRun.Start("""
            Numbers to=1
                Fetch "https://example.invalid/trust/roots/x.pem"
            """, run: false);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(fetching.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Meep_trust_still_adds_to_the_trust_folder()
    {
        using var meep = new TemporaryFolder();
        var folder = Meep2.Security.TrustFolder.In(meep.Path);
        folder.Create();

        using var key = System.Security.Cryptography.ECDsa.Create();
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Guard Test Root", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using var root = request.SelfSignedWith(key, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var added = folder.AddRoot("guard", root.RawData);

        await Assert.That(File.Exists(added)).IsTrue();
        await Assert.That(Meep2.Security.TrustStore.Load(folder).Roots.Count).IsEqualTo(1);
    }
}
