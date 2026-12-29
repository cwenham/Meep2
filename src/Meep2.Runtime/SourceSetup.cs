using Meep2.SDK.Modules;

namespace Meep2.Runtime;

/// <summary>How to make a source, with a record of its parameters so it can be offered new ones while it runs.</summary>
/// <param name="Create">Makes the source.</param>
public sealed record SourceSetup(Func<ASource> Create)
{
    /// <summary>The parameters it's made with, if it has a record of them.</summary>
    public object? Parameters { get; init; }

    /// <summary>Offers a running instance new parameters, returning whether it took them. Null if it can't take any.</summary>
    public Func<AModule, object?, object?, bool>? Reconfigure { get; init; }

    /// <summary>
    /// Whether it brings in text from outside the pipeline (<see cref="UntrustedAttribute"/>), so what it makes is
    /// trusted with nothing verified before it unless <see cref="NodeOptions.Trust"/> or <see cref="NodeOptions.TrustAll"/> says otherwise.
    /// </summary>
    public bool Untrusted { get; init; }

    /// <summary>
    /// How sensitive what it makes is by its own nature (<see cref="SensitivityAttribute"/>), or
    /// <see cref="SDK.Messages.Sensitivity.Unmarked"/> if it doesn't say. <see cref="NodeOptions.Sensitivity"/> can raise it.
    /// </summary>
    public SDK.Messages.Sensitivity Sensitivity { get; init; }
}
