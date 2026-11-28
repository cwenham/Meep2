using System.Text;
using BenchmarkDotNet.Attributes;
using Meep2.Daemon;
using Meep2.Runtime;
using Meep2.Security;

namespace Meep2.Benchmarks;

/// <summary>
/// What checking a daemon client costs a request (P3, phase 7): signing a request with the client's key, as a client
/// does, and verifying its credential and signature and finding its <c>meep.daemon.*</c> permissions, as the daemon does.
/// </summary>
[MemoryDiagnoser]
public class AccessBenchmarks
{
    private string _home = "";
    private ClientKeys _keys = null!;
    private TrustStoreSource _trust = null!;
    private DaemonAccess _access = null!;
    private SshSigner _signer = null!;
    private string _credential = "";
    private static readonly Uri s_address = new("http://localhost/pipelines");

    [GlobalSetup]
    public void Setup()
    {
        _home = Directory.CreateTempSubdirectory("meep-access-").FullName;
        _keys = ClientKeys.Make(_home);
        _trust = TrustStoreSource.Of(TrustStore.Load(TrustFolder.In(_home)));
        _access = new DaemonAccess(new ClientGate(_trust, []), _ => { });
        _signer = SshSigner.FromFile(_keys.Identity);
        _credential = File.ReadAllText(_keys.Credential).Trim();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _access.Dispose();
        _signer.Dispose();
        _trust.Dispose();
        Directory.Delete(_home, recursive: true);
        Directory.Delete(_keys.Folder, recursive: true);
    }

    [Benchmark]
    public async Task<int> Sign() => (await RequestSigning.HeadersAsync(_credential, _signer, "GET", s_address, null)).Count;

    [Benchmark]
    public async Task<Capabilities> SignAndVerify()
    {
        var headers = await RequestSigning.HeadersAsync(_credential, _signer, "GET", s_address, null);
        using var grant = _access.GrantOf(new Meep2.Modules.HttpRequest
        {
            Method = "GET",
            Url = s_address.ToString(),
            Path = s_address.AbsolutePath,
            Query = new Dictionary<string, string>(),
            Headers = headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase),
            Body = Encoding.UTF8.GetBytes(""),
            Text = "",
        }, local: true, peer: null);
        return grant.Capabilities;
    }
}
