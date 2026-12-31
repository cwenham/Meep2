using System.Net;
using Meep2.Modules;
using Meep2.SDK.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Meep2.Tests;

/// <summary>
/// Where a reply to a client goes, by its address and what a proxy says of it (sensitivity.md, Q967, Q1002, Q1003, Q1008): the rules plugins
/// share with <c>Listen</c>, through <see cref="Exit.ToClient"/>.
/// </summary>
public class ClientExitTests
{
    // Headers written a line each, looked up as a server's are: whatever the case, and with commas between a name's values.
    private static Func<string, string?> Headers(string lines) => name =>
    {
        var values = lines.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(':', 2))
            .Where(line => line[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(line => line[1].Trim())
            .ToList();
        return values.Count == 0 ? null : string.Join(", ", values);
    };

    private static Exit From(string address, bool encrypted = false, string headers = "") =>
        Exit.ToClient(IPAddress.Parse(address), encrypted, Headers(headers));

    [Test]
    [Arguments("127.0.0.1", ExitKind.ThisMachine, "127.0.0.1")]
    [Arguments("127.0.0.2", ExitKind.ThisMachine, "127.0.0.2")]
    [Arguments("::1", ExitKind.ThisMachine, "::1")]
    [Arguments("::ffff:127.0.0.1", ExitKind.ThisMachine, "127.0.0.1")]
    [Arguments("::ffff:127.0.0.2", ExitKind.ThisMachine, "127.0.0.2")]
    [Arguments("192.168.1.20", ExitKind.Network, "192.168.1.20")]
    [Arguments("::ffff:192.168.1.20", ExitKind.Network, "192.168.1.20")]
    [Arguments("2001:db8::7", ExitKind.Network, "2001:db8::7")]
    [Arguments("0.0.0.0", ExitKind.Network, "0.0.0.0")]
    public async Task A_client_is_on_this_machine_only_at_a_loopback_address(string address, ExitKind kind, string place)
    {
        foreach (var encrypted in new[] { false, true })
        {
            var exit = From(address, encrypted);

            await Assert.That(exit.Kind).IsEqualTo(kind);
            await Assert.That(exit.Place).IsEqualTo(place);
            await Assert.That(exit.Encrypted).IsEqualTo(encrypted);
            await Assert.That(exit.ChosenByMessage).IsTrue();
        }
    }

    [Test]
    [Arguments("", true)]
    [Arguments("X-Forwarded-For: 127.0.0.1\nX-Forwarded-Proto: https", true)]
    [Arguments("X-Forwarded-For: 127.0.0.1\nX-Forwarded-Proto: http", false)]
    [Arguments("X-Forwarded-For: 127.0.0.1", false)]
    public async Task A_client_with_no_address_is_on_another_machine(string headers, bool encrypted)
    {
        await Assert.That(Exit.ToClient(null, encrypted: false, Headers(headers))).IsEqualTo(Exit.Somewhere(encrypted: false));
        await Assert.That(Exit.ToClient(null, encrypted: true, Headers(headers))).IsEqualTo(Exit.Somewhere(encrypted));
    }

    [Test]
    [Arguments("X-Forwarded-For: 203.0.113.9", false)]
    [Arguments("X-Forwarded-For:", false)]
    [Arguments("X-Forwarded-For: 127.0.0.1", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: http", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto:", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https", true)]
    [Arguments("x-forwarded-for: 203.0.113.9\nx-forwarded-proto: HTTPS", true)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: wss", true)]
    [Arguments("X-Forwarded-For: 203.0.113.9, 10.0.0.2\nX-Forwarded-Proto: https, https", true)]
    [Arguments("X-Forwarded-For: 203.0.113.9, 10.0.0.2\nX-Forwarded-Proto: https, http", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9, 10.0.0.2\nX-Forwarded-Proto: http, https", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https\nX-Forwarded-Proto: http", false)]
    [Arguments("Forwarded: for=203.0.113.9", false)]
    [Arguments("Forwarded:", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=http", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https", true)]
    [Arguments("Forwarded: for=203.0.113.9; Proto=\"HTTPS\"; by=10.0.0.2", true)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https, for=10.0.0.2;proto=https", true)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https, for=10.0.0.2;proto=http", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https, for=10.0.0.2", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https\nForwarded: for=10.0.0.2;proto=http", false)]
    // Some proxies send only one of these.
    [Arguments("X-Forwarded-Proto: https", true)]
    [Arguments("X-Forwarded-Proto: http", false)]
    [Arguments("X-Forwarded-Host: example.com", false)]
    [Arguments("X-Real-IP: 203.0.113.9", false)]
    [Arguments("Via: 1.1 proxy", false)]
    [Arguments("Via: 1.1 proxy\nX-Forwarded-Proto: https", true)]
    // A proxy may write one of the two and pass on the other as the client sent it, so both have to say https.
    [Arguments("Forwarded: for=203.0.113.9;proto=http\nX-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https\nX-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: http", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https\nX-Forwarded-Proto: https", true)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https\nX-Forwarded-Proto:", false)]
    [Arguments("Forwarded: for=203.0.113.9\nX-Forwarded-Proto: https", false)]
    public async Task A_client_behind_a_proxy_here_is_on_another_machine_and_as_private_as_the_proxy_says(string headers, bool encrypted)
    {
        foreach (var address in new[] { "127.0.0.1", "::1", "::ffff:127.0.0.1", "::ffff:127.0.0.2" })
        {
            // How the proxy itself reached the server says nothing of how the client reached the proxy.
            foreach (var toProxy in new[] { false, true })
            {
                var exit = From(address, toProxy, headers);

                await Assert.That(exit.Kind).IsEqualTo(ExitKind.Network);
                await Assert.That(exit.Encrypted).IsEqualTo(encrypted);
                await Assert.That(exit.Place).IsEqualTo($"whoever is behind the proxy at {address.Replace("::ffff:", "", StringComparison.Ordinal)}");
                await Assert.That(exit.ChosenByMessage).IsTrue();
            }
        }
    }

    [Test]
    [Arguments("X-Forwarded-For: 127.0.0.1\nX-Forwarded-Proto: https", true)]
    [Arguments("Forwarded: for=127.0.0.1;proto=https", true)]
    [Arguments("X-Forwarded-For: 127.0.0.1\nX-Forwarded-Proto: http", false)]
    [Arguments("X-Forwarded-For: 127.0.0.1", false)]
    [Arguments("Forwarded: for=127.0.0.1;proto=http", false)]
    [Arguments("Via: 1.1 proxy", false)]
    public async Task A_proxy_on_another_machine_can_only_make_its_client_less_private(string headers, bool encrypted)
    {
        await Assert.That(From("192.168.1.20", encrypted: false, headers)).IsEqualTo(From("192.168.1.20", encrypted: false));
        await Assert.That(From("192.168.1.20", encrypted: true, headers)).IsEqualTo(From("192.168.1.20", encrypted));
    }

    [Test]
    [Arguments("Host: example.com\nUser-Agent: curl/8.7.1\nOrigin: http://localhost:3000\nX-Request-Id: 7")]
    public async Task Other_headers_say_nothing_of_a_proxy(string headers) =>
        await Assert.That(From("127.0.0.1", headers: headers)).IsEqualTo(From("127.0.0.1"));

    [Test]
    [Arguments("127.0.0.1", "")]
    [Arguments("192.168.1.20", "")]
    [Arguments("127.0.0.1", "X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https\nX-Forwarded-Proto: http")]
    [Arguments("127.0.0.1", "Forwarded: for=203.0.113.9;proto=https")]
    [Arguments("127.0.0.1", "Forwarded:")]
    [Arguments("127.0.0.1", "Via: 1.1 proxy")]
    public async Task A_Listen_goes_by_the_same_rules(string address, string headers)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        foreach (var line in headers.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(':', 2)))
            http.Request.Headers[line[0]] = StringValues.Concat(http.Request.Headers[line[0]], line[1].Trim());

        await Assert.That(Served.To(http)).IsEqualTo(From(address, headers: headers));
    }
}
