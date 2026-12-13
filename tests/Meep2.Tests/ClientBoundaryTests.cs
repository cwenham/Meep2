using Meep2.Client;

namespace Meep2.Tests;

/// <summary>The client library has to stay usable by a tool that isn't Meep: no server, runtime, Raft or Git.</summary>
public class ClientBoundaryTests
{
    [Test]
    public async Task The_client_does_not_carry_the_server_or_the_runtime()
    {
        var referenced = typeof(DaemonClient).Assembly.GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .ToHashSet(StringComparer.Ordinal);

        await Assert.That(referenced).DoesNotContain("Meep2.Daemon");
        await Assert.That(referenced).DoesNotContain("Meep2.Runtime");
        await Assert.That(referenced).DoesNotContain("Meep2.Raft");
        await Assert.That(referenced).DoesNotContain("Meep2.Git");
        await Assert.That(referenced).DoesNotContain("Microsoft.AspNetCore.App");
    }
}
