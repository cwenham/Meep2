using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Reads what a line's <c>@expose</c> names: members of ancestors, in quotes and separated by spaces, as in
/// <c>"fam.Transcript.project fam.Transcript.file"</c> (sensitivity.md, Q843).
/// </summary>
internal static class ExposedNames
{
    private const string Needs = "@expose needs the members of earlier messages that are fit to use here, in quotes, as in @expose=\"fam.Transcript.project fam.Transcript.file\".";

    /// <summary>Each member named: the module's name, then the member's, and any inside it. Mistakes are reported, and left out.</summary>
    public static IEnumerable<IReadOnlyList<string>> Read(ModifierSyntax modifier, CompileScope scope, Diagnostics diagnostics)
    {
        var words = modifier.Value is LiteralSyntax { Value: string text } ? text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        if (words.Length == 0)
            diagnostics.Error(Needs, modifier.Value?.Span ?? modifier.Span);
        foreach (var word in words)
        {
            if (WhyNot(word, modifier.Value!.Span, scope) is { } why)
                diagnostics.Error(why, modifier.Value.Span);
            else
                yield return [.. word.Split('.').Skip(1)];
        }
    }

    // Why a word isn't a member of an ancestor, or null if it is one: it's read as an expression would read it, so one
    // that can't be there, such as a misspelling, is found now.
    private static string? WhyNot(string word, SourceSpan span, CompileScope scope)
    {
        var names = word.Split('.');
        if (names[0] != "fam" || names.Any(name => name.Length == 0 || !name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')))
            return $"{word} isn't a member of an earlier message. {Needs}";
        if (names.Length == 2)
            return $"@expose=\"{word}\" would expose everything in {names[1]}'s messages. Name the members that are fit to use, as in @expose=\"{word}.Member\".";
        ExpressionSyntax member = new NameSyntax("fam", span);
        foreach (var name in names.Skip(1))
            member = new MemberSyntax(member, name, span, span);
        try
        {
            ExpressionCompiler.Compile<object>(member, scope, typeof(Message));
            return null;
        }
        catch (BindException exception)
        {
            return exception.Message;
        }
    }
}
