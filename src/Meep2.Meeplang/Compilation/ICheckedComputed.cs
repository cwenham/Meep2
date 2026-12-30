using Meep2.Meeplang.Syntax;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Compilation;

/// <summary>A compiled expression the loader can check against message types before the pipeline runs.</summary>
internal interface ICheckedComputed
{
    /// <summary>The expression as written.</summary>
    string Text { get; }

    /// <summary>Whether the expression fits messages of this type.</summary>
    bool AppliesTo(Type messageType);

    /// <summary>Why the expression doesn't fit messages of this type, and where, or null if it does.</summary>
    ExpressionProblem? ProblemWith(Type messageType);

    /// <summary>
    /// The types a message of this type can have when the expression comes out true, from its tests of msg's type:
    /// none if it never can, or the type itself, or narrower types, as <c>msg is JsonMessage</c> finds (Q479).
    /// </summary>
    IReadOnlyList<Type> NarrowedFrom(Type messageType);

    /// <summary>
    /// Whether the expression can come out true for a message of this type at this level, from its tests of
    /// <c>msg.Sensitivity</c>: false if it never can, as below <c>Where msg.Sensitivity &lt; compromising</c> (Q852).
    /// </summary>
    bool CanBeTrueAt(Type messageType, SDK.Messages.Sensitivity level);

    /// <summary>
    /// Which messages the parameter is worked out for: null for all, true for errors only, false for the rest
    /// (<see cref="ForErrorsAttribute"/>).
    /// </summary>
    bool? ForErrors { get; set; }

    /// <summary>
    /// Whether it's a filter's condition (<see cref="FilterConditionAttribute"/>), so the module drops the messages it
    /// doesn't fit rather than letting them skip it.
    /// </summary>
    bool IsFilter { get; set; }

    /// <summary>
    /// Whether a message needn't have a value for it (<see cref="WhenGivenAttribute"/>), so one it doesn't fit goes into
    /// the module all the same.
    /// </summary>
    bool WhenGiven { get; set; }
}
