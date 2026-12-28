namespace Meep2.Tests.Support;

/// <summary>
/// Marks tests that use the macOS keychain, which run one at a time: <c>[NotInParallel(MacKeychain.InUse)]</c>. A test
/// uses it if it loads a certificate with its key, or serves or connects over TLS with one (https://, wss:// and
/// meep://), as well as if it keeps a secret there.
/// </summary>
/// <remarks>
/// macOS takes keychain work one piece at a time for the whole machine: about a second to load a key, and half of one for
/// each TLS connection served with it (tls-certificates.md). Tests that do it at once only wait for each other, inside
/// their own time limits, and ran out of them in full runs. One at a time, each waits before it starts instead.
/// </remarks>
public static class MacKeychain
{
    /// <summary>What the tests share, for <see cref="NotInParallelAttribute"/>.</summary>
    public const string InUse = "mac-keychain";
}
