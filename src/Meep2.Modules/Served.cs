using Meep2.SDK.Security;
using Microsoft.AspNetCore.Http;

namespace Meep2.Modules;

/// <summary>Where what's sent back to a client of a Listen goes, for checking how sensitive it may be (sensitivity.md, Q848).</summary>
internal static class Served
{
    /// <summary>Where a reply to a request, or down a WebSocket it opened, goes, by the rules of <see cref="Exit.ToClient"/>.</summary>
    public static Exit To(HttpContext http) => Exit.ToClient(
        http.Connection.RemoteIpAddress,
        http.Request.IsHttps,
        name => http.Request.Headers.TryGetValue(name, out var value) ? value.ToString() : null);
}
