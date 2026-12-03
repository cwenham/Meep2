using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Tests.Support;

/// <summary>
/// A trust store defining ReadNotes, WriteNotes and Other, and a credential for alice holding the permissions given,
/// which its issuer lets be used as a bearer credential, written to a file for Read and Verify bearer=true.
/// </summary>
internal sealed class GateLab : IDisposable
{
    /// <summary>The permissions its trust store defines.</summary>
    public const string Definitions = "#permission ReadNotes\n#permission WriteNotes\n#permission Other\n";

    private GateLab(VerifyLab lab, Credential credential, string file)
    {
        Lab = lab;
        Credential = credential;
        File = file;
    }

    public VerifyLab Lab { get; }

    public Credential Credential { get; }

    /// <summary>The credential's file, for Read.</summary>
    public string File { get; }

    public TrustStore Store() => Lab.Store();

    public static async Task<GateLab> CreateAsync(params string[] permissions)
    {
        var lab = await VerifyLab.CreateAsync();
        lab.Define(Definitions);
        var options = new List<string> { "-z", "7", "-O", "extension:permit-bearer@meep" };
        foreach (var permission in permissions)
        {
            var colon = permission.IndexOf(':', StringComparison.Ordinal);
            options.AddRange(["-O", colon < 0 ? $"extension:{permission}@meep" : $"extension:{permission[..colon]}@meep={permission[(colon + 1)..]}"]);
        }
        var credential = await lab.IssueAsync([.. options]);
        var file = Path.Combine(lab.Home, "alice.credential");
        System.IO.File.WriteAllText(file, credential.ToText() + " alice@laptop\n");
        return new GateLab(lab, credential, file);
    }

    public void Dispose() => Lab.Dispose();
}
