using Meep2.Meeplang.Syntax;

namespace Meep2.Meeplang.Compilation;

/// <summary>
/// What a condition's tests of msg's type, such as <c>msg is Tick</c>, say about the messages it can come out true or
/// false for. A message of one type may turn out to be of a narrower one, or of none that could pass, as when
/// <c>msg is JsonMessage</c> meets a Tick. It answers as the runtime's <c>is</c> would, minding types made from others
/// and interfaces, and says only what's certain: anything else it can't tell leaves the type as it was (Q479).
/// </summary>
/// <param name="messageType">Message types by name, as <c>is</c> finds them.</param>
internal sealed class TypeTests(Func<string, Type?> messageType)
{
    /// <summary>
    /// The types a message of this type can have when the condition comes out as <paramref name="whenTrue"/> says:
    /// none if it never can, or the type itself, or narrower types that the condition's tests of msg's type find.
    /// </summary>
    public IReadOnlyList<Type> Narrow(ExpressionSyntax condition, Type type, bool whenTrue) => condition switch
    {
        IsSyntax { Operand: NameSyntax { Name: "msg" } } test when messageType(test.TypeName) is { } tested =>
            test.Negated == whenTrue ? Outside(type, tested) : Inside(type, tested),
        UnarySyntax { Operator: "not" } not => Narrow(not.Operand, type, !whenTrue),
        // For a and b to be true, both are, and b is only worked out for what a lets through; so too for a or b to be
        // false. Otherwise it's whichever side settles it.
        BinarySyntax { Operator: "and" } both when whenTrue => Both(both, type, whenTrue),
        BinarySyntax { Operator: "or" } both when !whenTrue => Both(both, type, whenTrue),
        BinarySyntax { Operator: "and" or "or" } either => [.. Narrow(either.Left, type, whenTrue).Union(Narrow(either.Right, type, whenTrue))],
        _ => [type],
    };

    /// <summary>
    /// Whether the condition is true or false for every message of this type, from its tests of msg's type alone, or
    /// null if that can't be told.
    /// </summary>
    public bool? Settled(ExpressionSyntax condition, Type type) =>
        Narrow(condition, type, whenTrue: true).Count == 0 ? false
        : Narrow(condition, type, whenTrue: false).Count == 0 ? true
        : null;

    private IReadOnlyList<Type> Both(BinarySyntax both, Type type, bool whenTrue) =>
        [.. Narrow(both.Left, type, whenTrue).SelectMany(narrowed => Narrow(both.Right, narrowed, whenTrue)).Distinct()];

    // A message of this type that is also one of tested: of this type, if every one is; of tested, if it's made from
    // this type; of neither, if nothing can be both.
    private static IReadOnlyList<Type> Inside(Type type, Type tested) =>
        tested.IsAssignableFrom(type) ? [type]
        : type.IsAssignableFrom(tested) ? [tested]
        : Apart(type, tested) ? []
        : [type];

    // A message of this type that isn't one of tested: none, if every one is.
    private static IReadOnlyList<Type> Outside(Type type, Type tested) =>
        tested.IsAssignableFrom(type) ? [] : [type];

    // Whether nothing can be of both of two types, neither made from the other: true when either is sealed, so no
    // type is made from it, or both are classes, since a class is made from only one.
    private static bool Apart(Type a, Type b) => a.IsSealed || b.IsSealed || (!a.IsInterface && !b.IsInterface);
}
