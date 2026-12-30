using Meep2.Meeplang.Syntax;
using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Compilation;

/// <summary>
/// Works out whether a condition can be true for messages of a level of sensitivity, from its tests of
/// <c>msg.Sensitivity</c> alone, as <see cref="TypeTests"/> does for tests of msg's type: nothing compromising gets past
/// <c>Where msg.Sensitivity &lt; compromising</c> (sensitivity.md, Q852).
/// </summary>
/// <param name="constants">The pipeline's constants, whose names come before a level's.</param>
internal sealed class LevelTests(IReadOnlyDictionary<string, ConstantValue> constants)
{
    /// <summary>Whether the condition can come out as <paramref name="whenTrue"/> says for a message of this level.</summary>
    public bool CanBe(ExpressionSyntax condition, Sensitivity level, bool whenTrue) => condition switch
    {
        UnarySyntax { Operator: "not" } not => CanBe(not.Operand, level, !whenTrue),
        // For a and b to be true, both are, as for a or b to be false. Otherwise either side can settle it.
        BinarySyntax { Operator: "and" } both when whenTrue => CanBe(both.Left, level, true) && CanBe(both.Right, level, true),
        BinarySyntax { Operator: "or" } both when !whenTrue => CanBe(both.Left, level, false) && CanBe(both.Right, level, false),
        BinarySyntax { Operator: "and" or "or" } either => CanBe(either.Left, level, whenTrue) || CanBe(either.Right, level, whenTrue),
        BinarySyntax test when IsLevel(test.Left) && Named(test.Right) is { } right => Compare(test.Operator, level, right) is not { } result || result == whenTrue,
        BinarySyntax test when IsLevel(test.Right) && Named(test.Left) is { } left => Compare(test.Operator, left, level) is not { } result || result == whenTrue,
        _ => true,
    };

    private static bool IsLevel(ExpressionSyntax syntax) =>
        syntax is MemberSyntax { Target: NameSyntax { Name: "msg" }, Member: nameof(Message.Sensitivity) };

    // The level an expression names, bare or in quotes; or null if it isn't one.
    private Sensitivity? Named(ExpressionSyntax syntax)
    {
        var name = syntax switch
        {
            NameSyntax bare when !constants.ContainsKey(bare.Name) => bare.Name,
            LiteralSyntax { Value: string text } => text,
            _ => null,
        };
        return name is not null && Choices.TryRead(typeof(Sensitivity), name, out var level) ? (Sensitivity)level : null;
    }

    private static bool? Compare(string op, Sensitivity left, Sensitivity right) => op switch
    {
        "==" => left == right,
        "!=" => left != right,
        "<" => left < right,
        "<=" => left <= right,
        ">" => left > right,
        ">=" => left >= right,
        _ => null,
    };
}
