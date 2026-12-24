using Meep2.Meeplang.Syntax;

namespace Meep2.Meeplang.Parsing;

/// <summary>
/// Reads the lines of a <c>machine</c> block (change-check.md). Each line is one of:
/// <list type="bullet">
/// <item><c>name</c> or <c>"a name"</c> alone: a state, with its own lines indented under it;</item>
/// <item><c>start name</c>: the state it starts in, if not its first;</item>
/// <item><c>remember</c>: entering it again goes to the state it was last in;</item>
/// <item><c>on condition -&gt; target</c>: a move, where a string alone matches a message whose text it is;</item>
/// <item><c>entry Name field=value …</c> and <c>exit Name field=value …</c>: actions;</item>
/// <item><c>script = lua:</c> with lines under it, <c>script = lua'…'</c>, or <c>script = Name</c>: a script that
/// picks the next state;</item>
/// <item><c>to a, b</c> or <c>to *</c>: the states its script may pick besides its moves' targets;</item>
/// <item><c>unhandled error</c>, on the machine itself: an error for a message no state picks a move for.</item>
/// </list>
/// A word alone on its line is a state, even one of these keywords, as a lamp's <c>on</c>; but <c>remember</c> alone is
/// the keyword, so a state called that is written in quotes.
/// </summary>
internal sealed class MachineParser(ScriptBody body, Diagnostics diagnostics)
{
    private static readonly HashSet<string> s_keywords = ["start", "remember", "on", "entry", "exit", "to", "unhandled", "script"];

    private readonly string[] _lines = body.Text.Split('\n');
    private readonly HashSet<int> _scriptLines = [];

    /// <summary>The lines of the file that are its states' scripts' own text, once it's been read.</summary>
    public IReadOnlySet<int> ScriptLines => _scriptLines;

    /// <summary>Whether a line of a block starts with one of its keywords, rather than being a state or a mistake.</summary>
    internal static bool StartsWithKeyword(List<Token> tokens) =>
        tokens[0].Kind == TokenKind.Identifier && s_keywords.Contains(tokens[0].Text) && !IsStateLine(tokens);

    /// <summary>Reads the block into its root, which is named after the model.</summary>
    public MachineStateSyntax Parse(string name, SourceSpan nameSpan)
    {
        var root = new MachineStateSyntax(name, nameSpan);
        var open = new List<(int Indent, MachineStateSyntax State)> { (-1, root) };
        for (var i = 0; i < _lines.Length; i++)
        {
            var text = _lines[i];
            if (string.IsNullOrWhiteSpace(text))
                continue;
            var indent = Indent(text);
            var chars = text.Length - text.TrimStart(' ', '\t').Length;
            var at = body.At(i + 1, chars + 1);
            var tokens = Lexer.Lex(text[chars..], at.Line, at.Column, diagnostics);
            if (tokens[0].Kind == TokenKind.End)
                continue; // a comment
            while (open[^1].Indent >= indent)
                open.RemoveAt(open.Count - 1);
            var owner = open[^1].State;
            var first = tokens[0];

            if (IsStateLine(tokens))
            {
                var state = new MachineStateSyntax(first.Text, first.Span);
                if (first.Text.Contains(':', StringComparison.Ordinal))
                    diagnostics.Error($"A state's name can't hold a colon: {first.Text}. Colons join a state's name to its parent's, as in radio:station2.", first.Span);
                else if (owner.Children.Any(c => c.Name == first.Text))
                    diagnostics.Error($"{Owner(owner, root)} already has a state called {first.Text}.", first.Span);
                else
                    owner.Add(state);
                open.Add((indent, state));
                continue;
            }
            switch (first.Text)
            {
                case "start" when first.Kind == TokenKind.Identifier:
                    ParseStart(tokens, owner);
                    break;
                case "remember" when first.Kind == TokenKind.Identifier:
                    if (tokens[1].Kind != TokenKind.End)
                        diagnostics.Error("remember is a line of its own.", tokens[1].Span);
                    owner.Remember = true;
                    break;
                case "on" when first.Kind == TokenKind.Identifier:
                    ParseOn(text, chars, tokens, owner);
                    break;
                case "entry" or "exit" when first.Kind == TokenKind.Identifier:
                    ParseAction(tokens, owner, first.Text == "entry");
                    break;
                case "to" when first.Kind == TokenKind.Identifier:
                    ParseTo(text, chars, tokens, owner);
                    break;
                case "unhandled" when first.Kind == TokenKind.Identifier:
                    ParseUnhandled(tokens, owner, root);
                    break;
                case "script" when first.Kind == TokenKind.Identifier:
                    var last = ParseScript(tokens, owner, i, indent);
                    for (var line = i + 1; line <= last; line++)
                        _scriptLines.Add(body.At(line + 1).Line);
                    i = last;
                    break;
                default:
                    diagnostics.Error(
                        $"A machine's lines are states, each a name alone, and start, remember, on, entry, exit, script, to and unhandled lines; not {first}.",
                        first.Span);
                    break;
            }
        }
        if (root.Children.Count == 0)
            diagnostics.Error($"The machine {name} has no states. Write each on a line of its own under it.", nameSpan);
        return root;
    }

    private static string Owner(MachineStateSyntax owner, MachineStateSyntax root) => owner == root ? $"The machine {root.Name}" : owner.Name;

    // A state: a name, or a quoted name, alone. Every keyword but remember takes more after it, so a lamp's on and
    // off can be states (Q553).
    private static bool IsStateLine(List<Token> tokens) =>
        tokens[1].Kind == TokenKind.End
        && (tokens[0].Kind == TokenKind.String || (tokens[0].Kind == TokenKind.Identifier && tokens[0].Text != "remember"));

    private void ParseStart(List<Token> tokens, MachineStateSyntax owner)
    {
        if (tokens[1].Kind is not (TokenKind.Identifier or TokenKind.String) || tokens[2].Kind != TokenKind.End)
        {
            diagnostics.Error("Write start and the name of one of the states under it: start radio.", tokens[0].Span);
            return;
        }
        if (owner.Start is not null)
            diagnostics.Error("A state starts in one state; this one says start twice.", tokens[0].Span);
        owner.Start = (tokens[1].Text, tokens[1].Span);
    }

    // on condition -> target. indent: the characters before the line's text, so a token's column gives its place in it.
    private void ParseOn(string text, int indent, List<Token> tokens, MachineStateSyntax owner)
    {
        var arrow = -1;
        for (var t = 1; t + 1 < tokens.Count; t++)
        {
            if (tokens[t].Is("-") && tokens[t + 1].Is(">") && tokens[t + 1].Column == tokens[t].Column + 1)
            {
                arrow = t;
                break;
            }
        }
        if (arrow < 0)
        {
            diagnostics.Error("Write a move as: on \"next\" -> station2, or on msg.Button == \"next\" -> station2.", tokens[0].Span);
            return;
        }
        if (arrow == 1)
        {
            diagnostics.Error("A move needs a condition before its ->.", tokens[1].Span);
            return;
        }
        List<Token> condition = [.. tokens.Take(arrow), new Token(TokenKind.End, "", tokens[arrow].Line, tokens[arrow].Column, 0, null, tokens[arrow].File)];
        var parser = new ExpressionParser(condition, 1, diagnostics);
        var expression = parser.Parse();
        if (expression is null)
            return;
        if (parser.Current.Kind != TokenKind.End)
        {
            diagnostics.Error($"Expected -> after the condition, not {parser.Current}.", parser.Current.Span);
            return;
        }
        var conditionText = text[(tokens[1].Column - tokens[0].Column + indent)..(tokens[arrow].Column - tokens[0].Column + indent)].Trim();
        var targetStart = tokens[arrow + 1].Column - tokens[0].Column + indent + 1;
        var (target, span) = Target(text, targetStart, tokens[arrow + 1]);
        if (target.Length == 0)
        {
            diagnostics.Error("A move needs a state after its ->.", tokens[arrow + 1].Span);
            return;
        }
        owner.Add(new MachineOnSyntax(expression, conditionText, target, span));
    }

    // The state a line names from a place in it to its end or its comment, unquoted.
    private static (string Target, SourceSpan Span) Target(string text, int from, Token after)
    {
        var rest = text[Math.Min(from, text.Length)..];
        var comment = rest.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0)
            rest = rest[..comment];
        var lead = rest.Length - rest.TrimStart().Length;
        var target = rest.Trim();
        var span = new SourceSpan(after.Line, after.Column + after.Length + lead, target.Length, after.File);
        return (Unquote(target), span);
    }

    private static string Unquote(string text) =>
        text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')) ? text[1..^1] : text;

    // entry Name field=value …
    private void ParseAction(List<Token> tokens, MachineStateSyntax owner, bool entry)
    {
        var keyword = tokens[0];
        if (tokens[1].Kind != TokenKind.Identifier)
        {
            diagnostics.Error($"Write {keyword.Text} and the action's name, then its fields: {keyword.Text} Tune frequency=88.1.", keyword.Span);
            return;
        }
        var name = tokens[1];
        var fields = new List<ArgumentSyntax>();
        var position = 2;
        while (tokens[position].Kind != TokenKind.End)
        {
            if (tokens[position].Kind != TokenKind.Identifier || !tokens[position + 1].Is("="))
            {
                diagnostics.Error($"An action's fields are written name=value, as a module's parameters are; not {tokens[position]}.", tokens[position].Span);
                return;
            }
            var field = tokens[position];
            var parser = new ExpressionParser(tokens, position + 2, diagnostics);
            var value = parser.Parse();
            if (value is null)
                return;
            if (fields.Any(f => f.Name == field.Text))
                diagnostics.Error($"{name.Text} has {field.Text} twice.", field.Span);
            fields.Add(new ArgumentSyntax(field.Text, value, field.Span));
            position = parser.Position;
        }
        var action = new MachineActionSyntax(name.Text, name.Span, fields);
        if (entry)
            owner.AddEntry(action);
        else
            owner.AddExit(action);
    }

    // to a, b, "c d" | to *
    private void ParseTo(string text, int indent, List<Token> tokens, MachineStateSyntax owner)
    {
        if (tokens[1].Kind == TokenKind.End)
        {
            diagnostics.Error("Write to and the states this state's script may pick: to cd, radio:station2; or to * for any.", tokens[0].Span);
            return;
        }
        var from = tokens[1].Column - tokens[0].Column + indent;
        var span = tokens[1].Span;
        var raw = text[from..];
        var comment = raw.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0)
            raw = raw[..comment];
        if (raw.Trim() == "*")
        {
            owner.AllowsAny = true;
            return;
        }
        var column = tokens[1].Column;
        foreach (var part in raw.Split(','))
        {
            var name = Unquote(part.Trim());
            var lead = part.Length - part.TrimStart().Length;
            if (name.Length == 0)
                diagnostics.Error("A to line lists states separated by commas; one is empty.", span);
            else
                owner.Allow(name, new SourceSpan(tokens[1].Line, column + lead, part.Trim().Length, tokens[1].File));
            column += part.Length + 1;
        }
    }

    private void ParseUnhandled(List<Token> tokens, MachineStateSyntax owner, MachineStateSyntax root)
    {
        if (owner != root)
        {
            diagnostics.Error("unhandled goes on the machine itself, before its states.", tokens[0].Span);
            return;
        }
        if (tokens[1] is not { Kind: TokenKind.Identifier, Text: "error" or "ignore" } value || tokens[2].Kind != TokenKind.End)
        {
            diagnostics.Error("Write unhandled error, for an error when no state picks a move for a message, or unhandled ignore, the default.", tokens[0].Span);
            return;
        }
        root.Unhandled = (value.Text, value.Span);
    }

    // script = lua: with its lines under it; script = lua'…'; script = Name. Returns the last line it took.
    private int ParseScript(List<Token> tokens, MachineStateSyntax owner, int line, int indent)
    {
        if (!tokens[1].Is("="))
        {
            diagnostics.Error("Write a state's script as script = lua: with its lines under it, script = lua'…', or script = Name.", tokens[0].Span);
            return line;
        }
        if (owner.Script is not null)
            diagnostics.Error("A state has one script; this one has two.", tokens[0].Span);
        if (tokens[2].Kind == TokenKind.Identifier && tokens[3].Is(":") && tokens[4].Kind == TokenKind.End)
        {
            var language = tokens[2];
            if (ScriptLanguages.WhyNotKnown(language.Text) is { } unknown)
            {
                diagnostics.Error(unknown, language.Span);
                return SkipUnder(line, indent);
            }
            var last = SkipUnder(line, indent);
            if (last == line)
            {
                diagnostics.Error("This script has no lines. Indent them under it.", SourceSpan.Between(language.Span, tokens[3].Span));
                return line;
            }
            owner.Script = new ScriptSyntax(language.Text, ScriptOf(line + 1, last), SourceSpan.Between(language.Span, tokens[3].Span));
            return last;
        }
        var parser = new ExpressionParser(tokens, 2, diagnostics);
        var value = parser.Parse();
        if (value is null)
            return line;
        if (parser.Current.Kind != TokenKind.End)
            diagnostics.Error($"Unexpected {parser.Current} after the script.", parser.Current.Span);
        owner.Script = value;
        return line;
    }

    // The last line indented deeper than a line, blank lines among them.
    private int SkipUnder(int line, int indent)
    {
        var last = line;
        for (var i = line + 1; i < _lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(_lines[i]))
                continue;
            if (Indent(_lines[i]) <= indent)
                break;
            last = i;
        }
        return last;
    }

    // A script's lines, from first to last (counting from 0 in the block), with their common indentation taken off.
    private ScriptBody ScriptOf(int first, int last)
    {
        var taken = _lines[first..(last + 1)];
        var common = taken.Where(l => !string.IsNullOrWhiteSpace(l)).Min(Indent);
        var lines = new string[taken.Length];
        var stripped = new int[taken.Length];
        for (var i = 0; i < taken.Length; i++)
        {
            var cut = string.IsNullOrWhiteSpace(taken[i]) ? Math.Min(common, taken[i].Length) : common;
            lines[i] = taken[i][Math.Min(cut, taken[i].Length)..];
            stripped[i] = body.At(first + i + 1).Column - 1 + cut;
        }
        var start = body.At(first + 1).Line;
        var end = body.At(last + 1).Line;
        return new ScriptBody(lines, start, stripped, body.File, start, end);
    }

    // Spaces before a line's text; the block's own indentation is already taken off, and tabs are four columns.
    private static int Indent(string text)
    {
        var width = 0;
        foreach (var c in text)
        {
            if (c == ' ')
                width++;
            else if (c == '\t')
                width += 4;
            else
                break;
        }
        return width;
    }
}
