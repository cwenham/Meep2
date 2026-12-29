using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>
/// A module's place in a pipeline: its number, its verb, its inflection, and the name it was given, if any.
/// Every message records the module that emitted it, which is how <c>fam</c> finds ancestors.
/// </summary>
/// <remarks>
/// A module whose verb routes between several inflections has one of these for each inflection, all with the same
/// number, verb and name, so a message records which inflection made it.
/// </remarks>
public sealed class ModuleInfo
{
    internal ModuleInfo(int number, string verb, string? name, string? inflection = null, ModuleTrust? trust = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verb);
        Number = number;
        Verb = verb;
        Name = name;
        Inflection = inflection;
        Trust = trust;
    }

    /// <summary>The module's position in its pipeline, counting from 1.</summary>
    public int Number { get; }

    /// <summary>The verb the module is an instance of, such as <c>Fetch</c>.</summary>
    public string Verb { get; }

    /// <summary>The name given with <c>as Name</c>, or null.</summary>
    public string? Name { get; }

    /// <summary>The inflection that did the work, such as <c>HTTP</c> for a <c>Fetch</c>, or null if the module has only one and it has no name of its own.</summary>
    public string? Inflection { get; }

    /// <summary>
    /// What the messages this module makes are trusted with of what was verified before them (<c>@trust</c>, or the
    /// narrowing an <see cref="UntrustedAttribute"/> inflection has by default), or null if it doesn't narrow it. Kept here, rather
    /// than on each message, so it costs nothing per message, and a message keeps the narrowing in force when it was
    /// made, whatever a live change does later. Gates read it as they walk a family.
    /// </summary>
    internal ModuleTrust? Trust { get; }

    /// <summary>
    /// How sensitive what this module makes is by its own nature, as its line's <c>@sensitivity</c> and its verb's
    /// <see cref="SensitivityAttribute"/> say, before counting what it's made from; or
    /// <see cref="Messages.Sensitivity.Unmarked"/> if neither says.
    /// </summary>
    internal Messages.Sensitivity Sensitivity { get; init; }

    /// <summary>
    /// The key tools know the module by in its own pipeline, such as <c>m3</c>, or null if nothing gave it one, or it
    /// isn't known. Unlike its number, it never changes and is never used again, so it still tells which module made a
    /// message after the module has been changed or taken out. Copies that share a name each have their own.
    /// </summary>
    public string? Key { get; internal set; }

    /// <summary>Where the module is, if it's in another pipeline or a recording rather than the pipeline that has its messages now.</summary>
    public ModuleOrigin? Origin { get; private init; }

    /// <summary>This module as one from elsewhere, with the key it had there, if that's known.</summary>
    internal ModuleInfo From(ModuleOrigin origin, string? key) =>
        new(Number, Verb, Name, Inflection, Trust) { Origin = origin, Key = key, Sensitivity = Sensitivity };

    /// <summary>
    /// Whether <paramref name="name"/> refers to this module: its own name if it has one, otherwise its verb or its
    /// inflection (Q74). Names are case-sensitive.
    /// </summary>
    public bool IsCalled(string name) =>
        Name is not null
            ? string.Equals(Name, name, StringComparison.Ordinal)
            : string.Equals(Verb, name, StringComparison.Ordinal) || string.Equals(Inflection, name, StringComparison.Ordinal);

    /// <summary>The module's name, or its verb and number if it has no name.</summary>
    public override string ToString() => Name ?? $"{Verb} #{Number}";
}

/// <summary>
/// What the messages a module makes, and everything made from them, are trusted with of what was verified before them:
/// what they may choose a target for or pass a gate on (lineage-holds.md, Q372).
/// </summary>
/// <param name="Permissions">The permissions they're trusted with, each perhaps with a narrower scope; empty for none.</param>
/// <param name="ByDefault">
/// Whether it's the narrowing an inflection that brings in text from outside has when its line doesn't write
/// <c>@trust</c> (Q368), rather than one the line wrote, so a refusal can say which.
/// </param>
internal sealed record ModuleTrust(IReadOnlyList<PermissionName> Permissions, bool ByDefault);
