namespace Meep2.SDK.Modules;

/// <summary>
/// For an inflection whose parameters say whether it brings in text from outside the pipeline, as
/// <see cref="UntrustedAttribute"/> says for one that always does: Enumerate does when its book is fetched from outside
/// Meep (library-expansion.md, Q750). The loader asks this as well as the attribute.
/// </summary>
/// <typeparam name="TParameters">The inflection's parameters record.</typeparam>
public interface IUntrustedByParameters<in TParameters>
    where TParameters : class
{
    /// <summary>Whether, with these parameters, what it makes comes from outside the pipeline.</summary>
    static abstract bool BringsInOutsideText(TParameters parameters);
}
