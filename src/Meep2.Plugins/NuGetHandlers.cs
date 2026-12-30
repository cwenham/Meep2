using Meep2.Shared;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

namespace Meep2.Plugins;

/// <summary>
/// NuGet's own HTTP handlers for a feed, with the proxy NuGet chose kept from this machine's addresses
/// (<see cref="ProxyToOthers"/>). A feed here may be plain <c>http://</c>, as what it sends isn't meant to leave the
/// machine, so nothing on another may answer for it.
/// </summary>
internal sealed class NuGetHandlers() : ResourceProvider(typeof(HttpHandlerResource), nameof(NuGetHandlers), before: nameof(HttpHandlerResourceV3Provider))
{
    private readonly HttpHandlerResourceV3Provider _usual = new();

    /// <summary>The feed at <paramref name="source"/>, an address or a folder, read through these handlers.</summary>
    public static SourceRepository Repository(string source) =>
        new(new NuGet.Configuration.PackageSource(source), [new Lazy<INuGetResourceProvider>(() => new NuGetHandlers()), .. NuGet.Protocol.Core.Types.Repository.Provider.GetCoreV3()]);

    /// <inheritdoc/>
    public override async Task<Tuple<bool, INuGetResource?>> TryCreate(SourceRepository source, CancellationToken token)
    {
        var created = await _usual.TryCreate(source, token).ConfigureAwait(false);
        // Without one of its own, from nuget.config or http_proxy, NuGet leaves it to .NET's usual proxy.
        if (created.Item2 is HttpHandlerResource { ClientHandler: { } handler })
            handler.Proxy = handler.Proxy is { } chosen ? new ProxyToOthers(chosen) : ProxyToOthers.Usual;
        return created;
    }
}
