using Meep2.SDK.Modules;

namespace Meep2.TestPlugin;

/// <summary>Reports an MCP endpoint so tests can exercise the daemon's discovery route.</summary>
[Verb("AnnounceMcp")]
public sealed class AnnounceMcp(AnnounceMcpParameters parameters) : ASource
{
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        context.Listening(parameters.Url, new ListeningService("mcp", parameters.Token));
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}

/// <summary>Parameters for <see cref="AnnounceMcp"/>.</summary>
public sealed record AnnounceMcpParameters
{
    [Positional]
    public required string Url { get; init; }

    public string? Token { get; init; }
}
