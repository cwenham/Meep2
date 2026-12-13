namespace Meep2.SDK.Modules;

/// <summary>
/// What a module serves at the address it reports with <see cref="ModuleContext.Listening(string?, ListeningService?)"/>:
/// a protocol another program can speak, and the vault secret that gates it.
/// </summary>
/// <remarks>
/// This is metadata, not a credential: <see cref="Token"/> is a secret's name. The daemon may show it to clients so a
/// gateway can ask the vault for the value itself, and it never travels as the value.
/// </remarks>
/// <param name="Protocol">The protocol served, such as <c>mcp</c>.</param>
/// <param name="Token">The vault secret a client must present as a bearer token, or null when the address needs none.</param>
public sealed record ListeningService(string Protocol, string? Token = null);
