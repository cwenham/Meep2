namespace Meep2.SDK.Modules;

/// <summary>
/// For an inflection whose parameters say which message types it emits, more closely than its <see cref="EmitsAttribute"/>s
/// can: Enumerate emits the item type of the book it's given (library-expansion.md, Q714), so <c>msg.Length</c> under
/// <c>Enumerate "Rivers"</c> is checked when the pipeline loads. The loader asks this instead of the attributes.
/// </summary>
/// <typeparam name="TParameters">The inflection's parameters record.</typeparam>
public interface IEmitsByParameters<in TParameters>
    where TParameters : class
{
    /// <summary>The message types it emits with these parameters, or null to go by its attributes.</summary>
    static abstract IReadOnlyList<Type>? Emitted(TParameters parameters);
}
