namespace Meep2.SDK.Messages;

/// <summary>
/// The headers whose values Meep leaves out of what it keeps (recording.md, Q431; sql.md, Q779): a recording, unless
/// <c>redact=none</c>, and a value a SQL verb stores as JSON. Matched without regard to case, in any dictionary with
/// text for keys.
/// </summary>
public static class SecretHeaders
{
    /// <summary><c>Authorization</c>, <c>Proxy-Authorization</c>, <c>Cookie</c> and <c>Set-Cookie</c>.</summary>
    public static IReadOnlySet<string> Names { get; } =
        new HashSet<string>(["Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie"], StringComparer.OrdinalIgnoreCase);

    /// <summary>What a left-out value is replaced with: <c>[left out]</c>.</summary>
    public const string LeftOut = "[left out]";
}
