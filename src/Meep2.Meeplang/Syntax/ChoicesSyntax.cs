namespace Meep2.Meeplang.Syntax;

/// <summary>A <c>choices Name = first, second, third</c> declaration: an enumeration of the pipeline's own (enums.md, Q927).</summary>
/// <param name="Name">What the set is called.</param>
/// <param name="Choices">Its choices, in order from the lowest.</param>
/// <param name="NameSpan">Where the name is.</param>
public sealed record ChoicesSyntax(string Name, IReadOnlyList<ChoiceSyntax> Choices, SourceSpan NameSpan);

/// <summary>One of the choices a <c>choices</c> line declares.</summary>
/// <param name="Name">The choice, without any quotes.</param>
/// <param name="Span">Where it is, quotes included.</param>
public sealed record ChoiceSyntax(string Name, SourceSpan Span)
{
    /// <summary>Whether it was written in quotes, as one with a space in it has to be.</summary>
    public bool IsQuoted => Span.Length != Name.Length;
}
