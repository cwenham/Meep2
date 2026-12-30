using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>
/// For an inflection that makes messages from files: it says which, going by its parameters, so the loader can tell before
/// anything runs how sensitive those messages are, from the marks on the files (<c>meep mark</c>; sensitivity.md, Q841,
/// Q937).
/// </summary>
/// <remarks>
/// It's only for the loader. While the pipeline runs, <see cref="ModuleContext.DemandFile"/> looks up each file's mark as the
/// module asks to read it, and what the module then makes is at least that sensitive, whether or not it implements this.
/// </remarks>
/// <typeparam name="TParameters">The inflection's parameters record.</typeparam>
public interface IReadsFiles<in TParameters>
    where TParameters : class
{
    /// <summary>The files it reads with these parameters, or <see cref="FilePlace.Unknown"/> if they don't say.</summary>
    static abstract FilePlace FilesWith(TParameters parameters);
}
