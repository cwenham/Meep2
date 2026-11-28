using System.Diagnostics;
using Meep2.Security;

namespace Meep2.Benchmarks;

/// <summary>
/// A trust store in a Meep folder with an SSH certificate authority, and a client's key and credential from it holding
/// <c>meep.daemon.observe</c>, made with <c>ssh-keygen</c>, for measuring what verifying the daemon's clients costs.
/// </summary>
internal sealed class ClientKeys
{
    private ClientKeys(string folder, string credential, string identity)
    {
        Folder = folder;
        Credential = credential;
        Identity = identity;
    }

    /// <summary>The folder the keys are in.</summary>
    public string Folder { get; }

    /// <summary>The client's credential, a -cert.pub file.</summary>
    public string Credential { get; }

    /// <summary>The client's private key.</summary>
    public string Identity { get; }

    /// <summary>Makes the keys in a folder of their own, and trusts the authority in <paramref name="home"/>'s trust store.</summary>
    public static ClientKeys Make(string home)
    {
        var folder = Directory.CreateTempSubdirectory("meep-keys-").FullName;
        var ca = Path.Combine(folder, "ca");
        var client = Path.Combine(folder, "client");
        Run("-q", "-t", "ed25519", "-N", "", "-f", ca);
        Run("-q", "-t", "ed25519", "-N", "", "-f", client);
        Run("-q", "-s", ca, "-I", "bench", "-n", "bench", "-V", "-1h:+1d", "-O", "extension:meep.daemon.observe@meep", client + ".pub");
        var trust = TrustFolder.In(home);
        trust.Create();
        trust.AddAuthority("ca", PublicKey.Parse("ca", File.ReadAllText(ca + ".pub")), [TrustStore.CredentialNamespace]);
        return new ClientKeys(folder, client + "-cert.pub", client);
    }

    private static void Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ssh-keygen {string.Join(' ', arguments)} failed: {process.StandardError.ReadToEnd()}");
    }
}
