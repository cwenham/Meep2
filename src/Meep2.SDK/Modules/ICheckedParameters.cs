namespace Meep2.SDK.Modules;

/// <summary>
/// For a parameters record whose parameters must make sense together, such as Expect's <c>every</c>, which can't go
/// with <c>within</c>. The pipeline's loader asks once all of them are set, so a mistake is reported when it loads,
/// whether or not the parameters are worked out for each message. Check a single parameter in its own setter instead.
/// </summary>
public interface ICheckedParameters
{
    /// <summary>
    /// Why the parameters don't make sense together, written to follow the verb's name, as in "needs every=, as in
    /// Expect every=15m"; or null if they do.
    /// </summary>
    string? WhyNot();
}
