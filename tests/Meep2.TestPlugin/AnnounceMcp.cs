using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.TestPlugin;

/// <summary>Reports an MCP endpoint so tests can exercise the daemon's discovery route.</summary>
[Verb("AnnounceMcp")]
[ChecksPermission("meep.secrets.read", "the token it announces")]
public sealed class AnnounceMcp(AnnounceMcpParameters parameters) : ASource
{
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        // As Serve.MCP does, it reads its token before saying it takes one, unless read=false; the runtime lists only a
        // token the module has read (Q679).
        if (parameters.Token is { } token && parameters.Read)
        {
            using var lease = await context.ReadSecretAsync(new Meep2.SDK.Secrets.SecretName(token), message: null, writtenInFull: true, cancellationToken);
        }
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

    public bool Read { get; init; } = true;
}
