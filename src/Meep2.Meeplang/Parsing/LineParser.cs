using Meep2.Meeplang.Syntax;
using Meep2.SDK.Security;

namespace Meep2.Meeplang.Parsing;

internal sealed class LineParser(SourceFile source, bool isInclude = false)
{
    private const int TabWidth = 4;

    // An included file's spans name it, so its templates still point at it once copied into a pipeline.
    private readonly Diagnostics _diagnostics = new(source.Path) { SpanFile = isInclude ? source.Path : null };
    private readonly List<TemplateBlock> _templates = [];
    private readonly List<IncludeDirective> _includes = [];
    private readonly List<ArgumentSyntax> _defaults = [];
    private readonly List<ConstantSyntax> _constants = [];
    private readonly List<ChoicesSyntax> _choices = [];
    private readonly List<PluginDirective> _plugins = [];
    private readonly List<PermissionDirective> _permissions = [];
    private List<HoldsDirective>? _holds;
    private readonly List<ModuleSyntax> _modules = [];
    private readonly List<ScriptBlock> _scripts = [];
    private readonly List<LibraryBlock> _libraries = [];
    private readonly List<MachineBlock> _machines = [];

    // A script whose header was on the line just parsed, waiting for its lines, which follow it.
    private PendingScript? _pendingScript;

    // Open blocks, outermost first. Null owner means the left margin.
    private readonly List<(int Indent, object? Owner)> _levels = [(0, null)];

    // The last line that can have lines indented under it: a module, or the defaults header.
    private object? _lastOpener;
    private bool _seenModule;

    public PipelineSyntax Parse()
    {
        var lines = source.Text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        for (var i = 0; i < lines.Length; i++)
        {
            ParseLine(lines[i], i + 1);
            if (_pendingScript is { } pending)
            {
                // A script's lines are taken as they are, never lexed as Meeplang: // is Lua's floor division.
                _pendingScript = null;
                i = TakeScript(lines, i, pending);
            }
        }

        CheckFeeders(_modules);
        foreach (var template in _templates)
            CheckFeeders(template.Body);
        return new PipelineSyntax(source, _defaults, _constants, _plugins, _modules, _diagnostics.Items, _templates, _includes)
        {
            Choices = _choices,
            Permissions = _permissions,
            Holds = _holds,
            Scripts = _scripts,
            Libraries = _libraries,
            Machines = _machines,
        };
    }

    /// <summary>
    /// A script file brought in by an <c>#include</c> line, as a library whose scripts are the functions the file's
    /// module returns (Q346). Its text is kept whole, for its language to read.
    /// </summary>
    internal static PipelineSyntax ScriptFile(SourceFile file, string language, IncludeDirective include)
    {
        var diagnostics = new Diagnostics(file.Path) { SpanFile = file.Path };
        var lines = file.Text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var name = include.Alias ?? ScriptLanguages.LibraryName(file.Path) ?? "Library";
        var library = new LibraryBlock(name, include.Span, file.Path);
        var script = new ScriptBlock(null, include.Span, language, include.Span, library, file.Path)
        {
            Settings = include.Settings,
            Modifiers = include.Modifiers,
            Body = new ScriptBody(lines, 1, new int[lines.Length], file.Path, 1, lines.Length),
        };
        List<ScriptBlock> scripts = [];
        if (string.IsNullOrWhiteSpace(file.Text))
            diagnostics.Error($"{file.Path} has nothing in it. A {language} file included as a library returns a table of its functions.", new SourceSpan(1, 1, 0, file.Path));
        else
            scripts.Add(script);
        return new PipelineSyntax(file, [], [], [], [], diagnostics.Items) { Scripts = scripts, Libraries = [library] };
    }

    // A script header waiting for its lines: the header's indent, the script's language, where to report a problem,
    // and what to do with the lines once they're read. A header with a mistake in it still owns the lines under it,
    // which are passed over quietly rather than read as Meeplang.
    private sealed record PendingScript(int Indent, string? Language, SourceSpan Header, Action<ScriptBody>? Complete)
    {
        public static PendingScript PassOver(int indent) => new(indent, null, default, null);
    }

    // Reads a script's lines after its header at lines[header]: fenced with ``` on the line after it, or every line
    // indented deeper than the header, blank lines among them. Returns the index of the last line it took.
    private int TakeScript(string[] lines, int header, PendingScript pending)
    {
        var next = header + 1;
        if (next < lines.Length && Fence(lines[next]) is var (fenceIndent, fenceLanguage) && fenceIndent > pending.Indent)
            return TakeFenced(lines, next, fenceIndent, fenceLanguage, pending);

        var last = header;
        for (var i = next; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            if (MeasureIndent(lines[i]).Indent <= pending.Indent)
                break;
            last = i;
        }
        if (last == header)
        {
            if (pending.Complete is null)
                return header;
            _diagnostics.Error(pending.Language == "machine"
                ? "This machine has no states. Indent them under it, each on a line of its own."
                : "This script has no lines. Indent them under it, or put them between ``` lines under it.", pending.Header);
            return header;
        }
        var taken = lines[next..(last + 1)];
        var common = taken.Where(line => !string.IsNullOrWhiteSpace(line)).Min(line => MeasureIndent(line).Indent);
        Complete(pending, taken, common, next + 1, next + 1, last + 1);
        return last;
    }

    // A fenced script: its lines run from the one after the opening ``` to the next line that is only ``` at the same
    // indent, which is taken off every line, as C#'s raw strings do. Indentation inside means nothing to Meeplang.
    private int TakeFenced(string[] lines, int open, int indent, string? language, PendingScript pending)
    {
        var fence = new SourceSpan(open + 1, MeasureIndent(lines[open]).ContentStart + 1, lines[open].Trim().Length, _diagnostics.SpanFile);
        if (language is not null && pending.Language is not null && language != pending.Language)
            _diagnostics.Error($"This fence says {language}, but the script is in {pending.Language}.", fence);
        for (var close = open + 1; close < lines.Length; close++)
        {
            if (lines[close].Trim() == "```" && MeasureIndent(lines[close]).Indent == indent)
            {
                Complete(pending, lines[(open + 1)..close], indent, open + 2, open + 1, close + 1);
                return close;
            }
        }
        if (pending.Complete is not null)
            _diagnostics.Error("This ``` isn't closed. End the script with ``` on a line of its own, lined up with this one.", fence);
        return lines.Length - 1;
    }

    // Gives a pending script its lines, with up to indent columns of each line's indentation taken off.
    private void Complete(PendingScript pending, string[] taken, int indent, int firstLine, int firstCovered, int lastCovered)
    {
        if (pending.Complete is null)
            return;
        var stripped = new int[taken.Length];
        var text = new string[taken.Length];
        for (var i = 0; i < taken.Length; i++)
        {
            var line = taken[i];
            var (at, width) = (0, 0);
            // A fenced line further left than the fence keeps its indentation, as text in a long string may need.
            var keep = MeasureIndent(line).Indent < indent;
            while (!keep && at < line.Length && width < indent && line[at] is ' ' or '\t')
            {
                width += line[at] == '\t' ? TabWidth : 1;
                at++;
            }
            stripped[i] = at;
            text[i] = line[at..];
        }
        pending.Complete(new ScriptBody(text, firstLine, stripped, _diagnostics.SpanFile, firstCovered, lastCovered));
    }

    // A line that opens a fence: its indent and the language after the ```, if any. Null if it isn't one.
    private static (int Indent, string? Language)? Fence(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return null;
        var language = trimmed[3..].Trim();
        if (language.Contains('`'))
            return null;
        return (MeasureIndent(line).Indent, language.Length == 0 ? null : language);
    }

    private void ParseLine(string text, int lineNumber)
    {
        var (indent, contentStart) = MeasureIndent(text);
        if (contentStart < text.Length && text[contentStart] == '#')
        {
            // Directives have a grammar of their own: addresses and versions, not Meeplang expressions.
            ParseDirective(text, contentStart, indent, lineNumber);
            return;
        }

        // on-error's value has a grammar of its own (log, stop-branch after 5 in 1s, …), so under defaults it's
        // kept as written. Problems lexing it as Meeplang only count if the line turns out to be something else.
        var setting = RawSetting(text, contentStart, lineNumber, _diagnostics.SpanFile);
        var lexing = setting is null ? _diagnostics : new Diagnostics(source.Path) { SpanFile = _diagnostics.SpanFile };
        var tokens = Lexer.Lex(text[contentStart..], lineNumber, contentStart + 1, lexing);
        if (tokens[0].Kind == TokenKind.End)
            return; // a blank line or a comment

        var owner = FindOwner(indent, tokens[0]);
        if (owner is NotPlaced)
            return;
        if (setting is not null && owner is List<ArgumentSyntax> defaults)
        {
            _lastOpener = null;
            defaults.Add(new ArgumentSyntax("on-error", setting, tokens[0].Span));
            return;
        }
        if (!ReferenceEquals(lexing, _diagnostics))
        {
            foreach (var diagnostic in lexing.Items)
                _diagnostics.Add(diagnostic);
        }

        var first = tokens[0];
        if (owner is LibraryBlock && !(first.IsWord("script") && tokens[1].Kind == TokenKind.Identifier))
        {
            _lastOpener = null;
            _diagnostics.Error("Only scripts go in a library, each starting with a line such as script Name lua.", first.Span);
            return;
        }
        if (first.Kind == TokenKind.Identifier && tokens[1].Kind != TokenKind.Symbol)
        {
            switch (first.Text)
            {
                case "template":
                    ParseTemplateHeader(tokens, owner);
                    return;
                case "script":
                    ParseScriptHeader(tokens, owner, indent);
                    return;
                case "library":
                    ParseLibraryHeader(tokens, owner);
                    return;
                case "machine":
                    ParseMachineHeader(tokens, owner, indent);
                    return;
            }
        }
        if (first.IsWord("defaults") && tokens[1].Kind == TokenKind.End)
        {
            ParseDefaultsHeader(first, owner);
            return;
        }
        if (first.IsWord("const"))
        {
            ParseConstant(tokens, owner);
            return;
        }
        if (first.IsWord("choices") && tokens[1].Kind == TokenKind.Identifier)
        {
            ParseChoices(tokens, owner);
            return;
        }
        if (first.Kind == TokenKind.Identifier && tokens[1].Is("=") && tokens[2].Kind == TokenKind.Identifier && tokens[3].Is(":"))
        {
            ParseInlineScript(tokens, owner, indent);
            return;
        }
        if (first.Kind == TokenKind.Identifier && tokens[1].Is("="))
        {
            ParseParameterLine(tokens, owner);
            return;
        }
        ParseModuleLine(tokens, owner);
    }

    // The value of an on-error line, as written: everything after the = up to any comment. Null for other lines,
    // and when the value is in quotes, which parses as an ordinary string.
    private static LiteralSyntax? RawSetting(string text, int contentStart, int lineNumber, string? file)
    {
        const string Name = "on-error";
        var content = text.AsSpan(contentStart);
        if (!content.StartsWith(Name, StringComparison.Ordinal))
            return null;
        var afterName = content[Name.Length..];
        var equals = afterName.Length - afterName.TrimStart(' ').Length;
        if (equals >= afterName.Length || afterName[equals] != '=' || (equals + 1 < afterName.Length && afterName[equals + 1] == '='))
            return null;

        var valueStart = contentStart + Name.Length + equals + 1;
        var value = text[valueStart..];
        var comment = value.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0)
            value = value[..comment];
        var lead = value.Length - value.TrimStart().Length;
        value = value.Trim();
        if (value.Length == 0 || value[0] is '"' or '\'')
            return null;
        return new LiteralSyntax(value, new SourceSpan(lineNumber, valueStart + lead + 1, value.Length, file));
    }

    private static (int Indent, int ContentStart) MeasureIndent(string text)
    {
        var indent = 0;
        var i = 0;
        for (; i < text.Length; i++)
        {
            if (text[i] == ' ')
                indent++;
            else if (text[i] == '\t')
                indent += TabWidth;
            else
                break;
        }
        return (indent, i);
    }

    private sealed class NotPlaced
    {
        public static readonly NotPlaced Instance = new();
    }

    // Works out which block a line belongs to from its indentation: its owner is a module, the defaults header, or
    // null for the left margin.
    private object? FindOwner(int indent, Token first)
    {
        var current = _levels[^1];
        if (indent > current.Indent)
        {
            if (_lastOpener is null)
            {
                _diagnostics.Error("This line is indented, but the line above can't have anything under it.", first.Span);
                return NotPlaced.Instance;
            }
            _levels.Add((indent, _lastOpener));
            return _lastOpener;
        }

        while (indent < _levels[^1].Indent)
            _levels.RemoveAt(_levels.Count - 1);
        if (indent != _levels[^1].Indent)
        {
            _diagnostics.Error("This line's indentation doesn't line up with any line above it.", first.Span);
            return NotPlaced.Instance;
        }
        return _levels[^1].Owner;
    }

    private const string PluginUsage =
        "Write a plugin as #plugin github.com/owner/repo 1.2.0 sha256:…, #plugin nuget:Package.Id 1.2.0, or #plugin \"path/to/Plugin.dll\" for one on this machine. Any of them can end with 'as Name'.";

    // #plugin github.com/owner/repo 1.2.0 sha256:… | #plugin nuget:Id 1.2.0 [sha256:…] | #plugin "path", then [as Name]
    private void ParseDirective(string text, int start, int indent, int lineNumber)
    {
        _lastOpener = null;
        var words = DirectiveWords(text, start, lineNumber);
        var name = words[0];
        if (name.Text == "#include")
            ParseInclude(words, indent);
        else if (name.Text == "#plugin")
            ParsePlugin(words, indent);
        else if (name.Text == Permission.Directive)
            ParsePermission(text, start, words, indent);
        else if (name.Text == HoldsDirective.Directive)
            ParseHolds(words, indent);
        else
            _diagnostics.Error($"There's no {name.Text} directive. Meeplang has #plugin, #include, #permission and #holds.", name.Span);
    }

    // #permission Name[:scope] [authority=name] [requires=permission]: at the margin, in the pipeline's own file, before
    // its modules, once for each name. Read as the trust store's permissions file reads it.
    private void ParsePermission(string text, int start, List<DirectiveWord> words, int indent)
    {
        var name = words[0];
        if (isInclude)
        {
            _diagnostics.Error("An included file holds templates and constants; #permission goes in the pipeline's own file.", name.Span);
            return;
        }
        if (!AtMarginBeforeModules(name, indent))
            return;
        var span = SourceSpan.Between(name.Span, words[^1].Span);
        Permission permission;
        try
        {
            permission = Permission.ParseDirective(text[start..]);
        }
        catch (FormatException exception)
        {
            _diagnostics.Error(exception.Message, span);
            return;
        }
        if (_permissions.Any(p => p.Permission.Name.Name == permission.Name.Name))
        {
            _diagnostics.Error($"This pipeline already narrows {permission.Name.Name}. Write everything for it on one #permission line.", span);
            return;
        }
        _permissions.Add(new PermissionDirective(permission, span));
    }

    // #holds meep.files.read "meep.files.write:~/notes/**" …, or #holds none: what the pipeline's own credential keeps
    // of Meep's permissions (Q252 C). At the margin, in the pipeline's own file, before its modules; lines add up.
    private void ParseHolds(List<DirectiveWord> words, int indent)
    {
        var name = words[0];
        if (isInclude)
        {
            _diagnostics.Error("An included file holds templates and constants; #holds goes in the pipeline's own file.", name.Span);
            return;
        }
        if (!AtMarginBeforeModules(name, indent))
            return;
        const string Usage = "#holds lists which of Meep's own permissions the pipeline starts with, as in #holds meep.files.read \"meep.files.write:~/notes/**\", or #holds none for none of them.";
        if (words.Count == 1)
        {
            _diagnostics.Error(Usage, name.Span);
            return;
        }
        var listed = new List<PermissionName>();
        if (words.Count == 2 && words[1] is { Quoted: false, Text: "none" })
        {
            (_holds ??= []).Add(new HoldsDirective(listed, SourceSpan.Between(name.Span, words[1].Span)));
            return;
        }
        foreach (var word in words.Skip(1))
        {
            if (!PermissionName.TryParse(word.Text, out var permission))
            {
                _diagnostics.Error($"{word.Text} isn't a permission's name. {Usage}", word.Span);
                return;
            }
            if (MeepPermissions.WhyNotKnown(permission.Name) is { } unknown)
            {
                _diagnostics.Error(unknown, word.Span);
                return;
            }
            if (!MeepPermissions.IsMeeps(permission.Name))
            {
                _diagnostics.Error($"{permission.Name} isn't one of Meep's own permissions, and a pipeline's own credential holds only those, so #holds can't list it. Gate a module with @permission={permission.Name} instead.", word.Span);
                return;
            }
            listed.Add(permission);
        }
        (_holds ??= []).Add(new HoldsDirective(listed, SourceSpan.Between(name.Span, words[^1].Span)));
    }

    // Whether a directive is at the margin and before the modules, reporting why not.
    private bool AtMarginBeforeModules(DirectiveWord name, int indent)
    {
        if (indent > 0)
        {
            _diagnostics.Error($"{name.Text} goes at the left margin.", name.Span);
            return false;
        }
        while (_levels.Count > 1)
            _levels.RemoveAt(_levels.Count - 1);
        if (_seenModule)
        {
            _diagnostics.Error($"{name.Text} goes before the pipeline's modules.", name.Span);
            return false;
        }
        return true;
    }

    // #plugin github.com/owner/repo 1.2.0 sha256:…, #plugin nuget:Package.Id 1.2.0 [sha256:…], or #plugin "path",
    // each optionally followed by 'as' and a name: at the margin, in the pipeline's own file, before its modules.
    private void ParsePlugin(List<DirectiveWord> words, int indent)
    {
        var name = words[0];
        if (!PluginLineAllowed(name, indent))
            return;
        if (words.Count < 2)
        {
            _diagnostics.Error(PluginUsage, name.Span);
            return;
        }
        var span = SourceSpan.Between(name.Span, words[^1].Span);
        if (!TryAlias(words, out var alias))
            return;

        var reference = words[1];
        if (reference.Quoted)
        {
            if (words.Count > 2)
                _diagnostics.Error("A plugin on this machine takes just its path, with no version or SHA.", words[2].Span);
            else
                _plugins.Add(new PluginDirective(PluginOrigin.Local, reference.Text, null, null, span) { Alias = alias });
            return;
        }
        if (PluginSourceOf(reference) is not var (origin, id) || PluginVersionOf(words, reference) is not { } version || !TrySha(words, out var sha))
            return;
        if (origin == PluginOrigin.GitHub && sha is null)
        {
            _diagnostics.Error(
                $"{reference.Text} {version} needs the SHA-256 of its release asset, as in sha256:3f9a…, so the release can't change under you.",
                span);
            return;
        }
        _plugins.Add(new PluginDirective(origin, id, version, sha, span) { Alias = alias });
    }

    // Whether a #plugin line is where one can be: at the margin, in the pipeline's own file, before its modules.
    private bool PluginLineAllowed(DirectiveWord name, int indent)
    {
        if (isInclude)
        {
            _diagnostics.Error("An included file holds templates and constants; #plugin goes in the pipeline's own file.", name.Span);
            return false;
        }
        if (indent > 0)
        {
            _diagnostics.Error("#plugin goes at the left margin.", name.Span);
            return false;
        }
        while (_levels.Count > 1)
            _levels.RemoveAt(_levels.Count - 1);
        if (_seenModule)
        {
            _diagnostics.Error("#plugin goes before the pipeline's modules.", name.Span);
            return false;
        }
        return true;
    }

    // The name after 'as', taken off the end of the words, or null if there's none. False if it isn't a name.
    private bool TryAlias(List<DirectiveWord> words, out string? alias)
    {
        alias = null;
        if (words.Count > 2 && words[^2] is { Text: "as", Quoted: false })
        {
            alias = words[^1].Text;
            if (words[^1].Quoted || !IsIdentifier(alias))
            {
                _diagnostics.Error($"A plugin's name after 'as' is a word of letters and digits, such as Transit, not {words[^1].Text}.", words[^1].Span);
                return false;
            }
            words.RemoveRange(words.Count - 2, 2);
        }
        else if (words.Count > 1 && words[^1] is { Text: "as", Quoted: false })
        {
            _diagnostics.Error("Expected a name for the plugin after 'as'.", words[^1].Span);
            return false;
        }
        return true;
    }

    // Where a plugin comes from, GitHub or NuGet, and its name there, or null if the reference isn't one.
    private PluginSource? PluginSourceOf(DirectiveWord reference)
    {
        if (reference.Text.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var id = reference.Text["github.com/".Length..];
            if (id.Split('/') is not [{ Length: > 0 } owner, { Length: > 0 } repo])
            {
                _diagnostics.Error($"A plugin on GitHub is named as github.com/owner/repo, not {reference.Text}.", reference.Span);
                return null;
            }
            if (!PluginNames.IsGitHubOwner(owner) || !PluginNames.IsGitHubRepo(repo))
            {
                _diagnostics.Error(
                    $"{reference.Text} isn't a name GitHub allows: an owner is letters, digits and '-', and a repository letters, digits, '-', '_' and '.', but not '.' or '..'.",
                    reference.Span);
                return null;
            }
            return new PluginSource(PluginOrigin.GitHub, id);
        }
        if (reference.Text.StartsWith("nuget:", StringComparison.OrdinalIgnoreCase))
        {
            var id = reference.Text["nuget:".Length..];
            if (PluginNames.IsNuGetId(id))
                return new PluginSource(PluginOrigin.NuGet, id);
            _diagnostics.Error(
                $"A plugin on NuGet is named as nuget:Package.Id, with letters, digits and '_' joined by '.' or '-', not {reference.Text}.",
                reference.Span);
            return null;
        }
        _diagnostics.Error(PluginUsage, reference.Span);
        return null;
    }

    // The version after the reference, or null if there's none or it isn't one.
    private string? PluginVersionOf(List<DirectiveWord> words, DirectiveWord reference)
    {
        if (words.Count < 3 || words[2].Text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            _diagnostics.Error($"{reference.Text} needs a version, as in {reference.Text} 1.2.0.", reference.Span);
            return null;
        }
        var version = words[2].Text;
        if (PluginNames.IsVersion(version))
            return version;
        _diagnostics.Error(
            $"{version} isn't a version: write it with letters, digits, '.', '+' and '-', as in 1.2.0 or 2.0.0-beta.1.",
            words[2].Span);
        return null;
    }

    // The SHA after the version, lower-cased, or null if there's none. False if it isn't one, or more follows it.
    private bool TrySha(List<DirectiveWord> words, out string? sha)
    {
        sha = null;
        if (words.Count <= 3)
            return true;
        var hash = words[3];
        if (!hash.Text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || hash.Text.Length != "sha256:".Length + 64
            || !hash.Text["sha256:".Length..].All(char.IsAsciiHexDigit))
        {
            _diagnostics.Error("A plugin's SHA is written as sha256: and 64 hex digits.", hash.Span);
            return false;
        }
        sha = hash.Text["sha256:".Length..].ToLowerInvariant();
        if (words.Count > 4)
        {
            _diagnostics.Error("A #plugin line ends after the SHA, or after 'as' and a name.", words[4].Span);
            return false;
        }
        return true;
    }

    // Where a plugin from the web comes from, and its name there.
    private sealed record PluginSource(PluginOrigin Origin, string Id);

    // A word of a directive line, and whether it was in quotes.
    private sealed record DirectiveWord(string Text, SourceSpan Span, bool Quoted);

    private static bool IsIdentifier(string text) =>
        text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_');

    // Splits a directive line into words at spaces, keeping quoted strings whole and stopping at a // comment.
    private List<DirectiveWord> DirectiveWords(string text, int start, int lineNumber)
    {
        var words = new List<DirectiveWord>();
        var i = start;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
                break;
            var wordStart = i;
            if (text[i] is '"' or '\'')
            {
                var quote = text[i];
                var end = text.IndexOf(quote, i + 1);
                if (end < 0)
                {
                    _diagnostics.Error($"This string isn't closed with a {quote}.", new SourceSpan(lineNumber, i + 1, text.Length - i, _diagnostics.SpanFile));
                    end = text.Length - 1;
                }
                words.Add(new DirectiveWord(text[(i + 1)..end], new SourceSpan(lineNumber, wordStart + 1, end + 1 - wordStart, _diagnostics.SpanFile), true));
                i = end + 1;
                continue;
            }
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                // A quoted value straight after '=', as in holds="a b", runs to its closing quote, spaces and all.
                if (text[i] is '"' or '\'' && i > wordStart && text[i - 1] == '=')
                {
                    var end = text.IndexOf(text[i], i + 1);
                    if (end < 0)
                    {
                        _diagnostics.Error($"This string isn't closed with a {text[i]}.", new SourceSpan(lineNumber, i + 1, text.Length - i, _diagnostics.SpanFile));
                        i = text.Length;
                        break;
                    }
                    i = end;
                }
                i++;
            }
            words.Add(new DirectiveWord(text[wordStart..i], new SourceSpan(lineNumber, wordStart + 1, i - wordStart, _diagnostics.SpanFile), false));
        }
        return words;
    }

    // #include "file.meep" [sha256:…]: at the margin, before the modules, like #plugin. A script file takes
    // [as Name] [holds="…"] [@permission=Name] [@proof=…] too, in any order after the file (Q346).
    private void ParseInclude(List<DirectiveWord> words, int indent)
    {
        var name = words[0];
        if (indent > 0)
        {
            _diagnostics.Error("#include goes at the left margin.", name.Span);
            return;
        }
        while (_levels.Count > 1)
            _levels.RemoveAt(_levels.Count - 1);
        if (_seenModule)
        {
            _diagnostics.Error("#include goes before the templates and modules.", name.Span);
            return;
        }
        if (words.Count < 2 || !words[1].Quoted)
        {
            _diagnostics.Error("Write an include as #include \"file.meep\", with the file in quotes, and sha256: and its SHA-256 after it to pin it.", name.Span);
            return;
        }
        var file = words[1];
        var language = ScriptLanguages.OfFile(file.Text);
        string? sha = null;
        string? alias = null;
        List<ArgumentSyntax> settings = [];
        List<ModifierSyntax> modifiers = [];
        for (var i = 2; i < words.Count; i++)
        {
            var word = words[i];
            if (!word.Quoted && word.Text.StartsWith("sha256:", StringComparison.Ordinal) && sha is null)
            {
                sha = word.Text["sha256:".Length..].ToLowerInvariant();
                if (sha is not { Length: 64 } || !sha.All(char.IsAsciiHexDigit))
                {
                    _diagnostics.Error("A pin is written as sha256: and the file's SHA-256, 64 hexadecimal digits, as in #include \"shared.meep\" sha256:3f9a….", word.Span);
                    return;
                }
                continue;
            }
            if (language is null)
            {
                _diagnostics.Error("An include of a Meeplang file takes only its file and a pin, as in #include \"shared.meep\" sha256:3f9a…. 'as', holds= and @ are for a script file, such as \"conversions.lua\".", word.Span);
                return;
            }
            if (word is { Quoted: false, Text: "as" } && alias is null)
            {
                if (i + 1 >= words.Count || words[i + 1].Quoted || !IsIdentifier(words[i + 1].Text))
                {
                    _diagnostics.Error("A library's name after 'as' is a word of letters and digits, such as Conversions.", i + 1 < words.Count ? words[i + 1].Span : word.Span);
                    return;
                }
                alias = words[++i].Text;
                continue;
            }
            if (!word.Quoted && word.Text.StartsWith("holds=", StringComparison.Ordinal) && settings.Count == 0)
            {
                var value = Unquoted(word.Text["holds=".Length..]);
                var valueSpan = new SourceSpan(word.Span.Line, word.Span.Column + "holds=".Length, word.Span.Length - "holds=".Length, word.Span.File);
                settings.Add(new ArgumentSyntax("holds", new LiteralSyntax(value, valueSpan), word.Span with { Length = "holds".Length }) { Span = word.Span });
                continue;
            }
            if (!word.Quoted && word.Text.StartsWith('@'))
            {
                var equals = word.Text.IndexOf('=');
                var modifier = equals < 0 ? word.Text[1..] : word.Text[1..equals];
                if (modifier is not ("permission" or "proof"))
                {
                    _diagnostics.Error($"A script file takes @permission and @proof, not @{modifier}, which goes on the module that uses it.", word.Span);
                    return;
                }
                ExpressionSyntax? value = equals < 0
                    ? null
                    : new LiteralSyntax(Unquoted(word.Text[(equals + 1)..]), new SourceSpan(word.Span.Line, word.Span.Column + equals + 1, word.Span.Length - equals - 1, word.Span.File));
                modifiers.Add(new ModifierSyntax(modifier, value, word.Span));
                continue;
            }
            _diagnostics.Error($"Unexpected {word.Text}. An include of a script file is written as #include \"conversions.lua\" as Conversions, then sha256:… to pin it, holds=\"…\", @permission=Name or @proof=….", word.Span);
            return;
        }
        if (language is not null && alias is null && ScriptLanguages.LibraryName(file.Text) is null)
        {
            _diagnostics.Error($"{Path.GetFileName(file.Text)} isn't a name Meeplang can give a library. Name it with 'as', as in #include \"{file.Text}\" as Conversions.", file.Span);
            return;
        }
        _includes.Add(new IncludeDirective(file.Text, SourceSpan.Between(name.Span, words[^1].Span), sha) { Alias = alias, Settings = settings, Modifiers = modifiers });
    }

    // A directive's value without the quotes around it, if it has them.
    private static string Unquoted(string text) =>
        text.Length >= 2 && text[0] is '"' or '\'' && text[^1] == text[0] ? text[1..^1] : text;

    // template Name or template Name(Parameter, Parameter = default): the modules indented under it are its body.
    private void ParseTemplateHeader(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var first = tokens[0];
        if (owner is not null)
        {
            _diagnostics.Error("'template' goes at the left margin.", first.Span);
            return;
        }
        var name = tokens[1];
        if (name.Kind != TokenKind.Identifier)
        {
            _diagnostics.Error("Write a template as: template Name(Parameter, Parameter = default)", first.Span);
            return;
        }
        var parameters = new List<TemplateParameter>();
        var position = 2;
        if (tokens[position].Is("("))
        {
            position++;
            while (!tokens[position].Is(")"))
            {
                var parameter = tokens[position];
                if (parameter.Kind != TokenKind.Identifier)
                {
                    _diagnostics.Error($"Expected a parameter's name, not {parameter}.", parameter.Span);
                    return;
                }
                if (parameter.Text is "msg" or "fam" or "library")
                {
                    _diagnostics.Error($"{parameter.Text} is reserved, so it can't be a parameter's name.", parameter.Span);
                    return;
                }
                if (parameters.Any(p => p.Name == parameter.Text))
                {
                    _diagnostics.Error($"{name.Text} already has a parameter called {parameter.Text}.", parameter.Span);
                    return;
                }
                position++;
                ExpressionSyntax? fallback = null;
                if (tokens[position].Is("="))
                {
                    var parser = new ExpressionParser(tokens, position + 1, _diagnostics);
                    fallback = parser.Parse();
                    if (fallback is null)
                        return;
                    position = parser.Position;
                }
                else if (parameters.Count > 0 && parameters[^1].Default is not null)
                {
                    _diagnostics.Error($"{parameter.Text} needs a default, since the parameter before it has one.", parameter.Span);
                    return;
                }
                parameters.Add(new TemplateParameter(parameter.Text, fallback, parameter.Span));
                if (tokens[position].Is(","))
                    position++;
                else if (!tokens[position].Is(")"))
                {
                    _diagnostics.Error($"Expected ',' or ')' after the parameter {parameter.Text}, not {tokens[position]}.", tokens[position].Span);
                    return;
                }
            }
            position++;
        }
        if (!ExpectEnd(tokens[position]))
            return;
        if (_templates.Any(t => t.Name == name.Text))
        {
            _diagnostics.Error($"There's already a template called {name.Text}.", name.Span);
            return;
        }
        var template = new TemplateBlock(name.Text, name.Span, parameters, source.Path);
        _templates.Add(template);
        _seenModule = true;
        _lastOpener = template;
    }

    // machine Name: a state machine's model, whose lines under it have a grammar of their own (MachineParser).
    private void ParseMachineHeader(List<Token> tokens, object? owner, int indent)
    {
        _lastOpener = null;
        _pendingScript = PendingScript.PassOver(indent);
        var first = tokens[0];
        if (owner is not null)
        {
            _diagnostics.Error("'machine' goes at the left margin.", first.Span);
            return;
        }
        var name = tokens[1];
        if (name.Kind != TokenKind.Identifier || tokens[2].Kind != TokenKind.End)
        {
            _diagnostics.Error("Write a machine as: machine Name, with its states indented under it.", first.Span);
            return;
        }
        if (_machines.Any(m => m.Name == name.Text))
        {
            _diagnostics.Error($"There's already a machine called {name.Text}.", name.Span);
            return;
        }
        _pendingScript = new PendingScript(indent, "machine", name.Span, body =>
        {
            var parser = new MachineParser(body, _diagnostics);
            var root = parser.Parse(name.Text, name.Span);
            _machines.Add(new MachineBlock(name.Text, name.Span, source.Path, body, root, parser.ScriptLines));
        });
    }

    // library Name: the scripts indented under it are its own, used as Name.Script.
    private void ParseLibraryHeader(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var first = tokens[0];
        if (owner is not null)
        {
            _diagnostics.Error("'library' goes at the left margin.", first.Span);
            return;
        }
        var name = tokens[1];
        if (name.Kind != TokenKind.Identifier || !ExpectEnd(tokens[2]))
        {
            if (name.Kind != TokenKind.Identifier)
                _diagnostics.Error("Write a library as: library Name, with its scripts indented under it.", first.Span);
            return;
        }
        if (_libraries.Any(l => l.Name == name.Text))
        {
            _diagnostics.Error($"There's already a library called {name.Text}.", name.Span);
            return;
        }
        var library = new LibraryBlock(name.Text, name.Span, source.Path);
        _libraries.Add(library);
        _lastOpener = library;
    }

    // script Name lua [holds="…"] [@permission=Name] [@proof=…]: at the left margin or in a library, with its lines
    // indented under it or fenced with ``` (Q338). Its modifiers apply wherever it's used.
    private void ParseScriptHeader(List<Token> tokens, object? owner, int indent)
    {
        _lastOpener = null;
        _pendingScript = PendingScript.PassOver(indent);
        var first = tokens[0];
        if (owner is not (null or LibraryBlock))
        {
            _diagnostics.Error("'script' goes at the left margin, or in a library.", first.Span);
            return;
        }
        var name = tokens[1];
        var language = tokens[2];
        if (language.Kind != TokenKind.Identifier)
        {
            _diagnostics.Error("Write a script as: script Name lua, with its lines indented under it.", language.Kind == TokenKind.End ? name.Span : language.Span);
            return;
        }
        if (ScriptLanguages.IsTemplate(language.Text))
        {
            _diagnostics.Error($"A template can't be named yet. Put it in a file, as {name.Text}.txt.{language.Text}, and name the file on Render's line, or write it there as {language.Text}'…'.", language.Span);
            return;
        }
        if (ScriptLanguages.WhyNotKnown(language.Text) is { } unknown)
        {
            _diagnostics.Error(unknown, language.Span);
            return;
        }
        List<ArgumentSyntax> settings = [];
        List<ModifierSyntax> modifiers = [];
        var position = 3;
        while (tokens[position].Kind != TokenKind.End)
        {
            var token = tokens[position];
            int? next;
            if (token.Is("@"))
                next = ParseModifier(tokens, position, modifiers.Add);
            else if (token.IsWord("holds") && tokens[position + 1].Is("="))
                next = ParseArgument(tokens, position, token.Text, position + 2, settings.Add);
            else
            {
                _diagnostics.Error($"Unexpected {token}. A script's line takes holds=\"…\", which of Meep's permissions it may use, and @permission or @proof.", token.Span);
                return;
            }
            if (next is null)
                return;
            position = next.Value;
        }
        foreach (var modifier in modifiers.Where(m => m.Name is not ("permission" or "proof")))
        {
            _diagnostics.Error($"A script takes @permission and @proof, not @{modifier.Name}, which goes on the module that uses it.", modifier.Span);
            return;
        }
        var library = owner as LibraryBlock;
        if (_scripts.Any(s => s.Library == library && s.Name == name.Text))
        {
            _diagnostics.Error(library is null ? $"There's already a script called {name.Text}." : $"{library.Name} already has a script called {name.Text}.", name.Span);
            return;
        }
        var script = new ScriptBlock(name.Text, name.Span, language.Text, language.Span, library, source.Path) { Settings = settings, Modifiers = modifiers };
        _pendingScript = new PendingScript(indent, language.Text, name.Span, body =>
        {
            script.Body = body;
            _scripts.Add(script);
        });
    }

    // name = lua: under a module, with the script's lines under it: a script only that module uses.
    private void ParseInlineScript(List<Token> tokens, object? owner, int indent)
    {
        _lastOpener = null;
        _pendingScript = PendingScript.PassOver(indent);
        var name = tokens[0];
        var language = tokens[2];
        var colon = tokens[3];
        if (tokens[4].Kind != TokenKind.End)
        {
            _diagnostics.Error($"Put the script's lines under {name.Text} = {language.Text}:, indented. For a script of one line, write {language.Text}'…'.", tokens[4].Span);
            return;
        }
        if (ScriptLanguages.WhyNotKnownInline(language.Text) is { } unknown)
        {
            _diagnostics.Error(unknown, language.Span);
            return;
        }
        if (owner is not ModuleSyntax module)
        {
            _diagnostics.Error(owner is List<ArgumentSyntax>
                ? "Settings under 'defaults' don't take scripts."
                : $"The parameter {name.Text} needs to be indented under the module it belongs to.", name.Span);
            return;
        }
        if (module.Children.Count > 0)
        {
            _diagnostics.Error($"Write {module.Verb}'s parameters before the modules under it.", name.Span);
            return;
        }
        var header = SourceSpan.Between(language.Span, colon.Span);
        _pendingScript = new PendingScript(indent, language.Text, header, body =>
        {
            module.AddArgument(new ArgumentSyntax(name.Text, new ScriptSyntax(language.Text, body, header), name.Span) { Span = SourceSpan.Between(name.Span, colon.Span) });
            module.Extent = module.Extent.To(new SourceSpan(body.LastCovered, 1, 0, body.File));
        });
    }

    private void ParseDefaultsHeader(Token first, object? owner)
    {
        _lastOpener = null;
        if (isInclude)
        {
            _diagnostics.Error("An included file holds templates and constants; 'defaults' goes in the pipeline's own file.", first.Span);
            return;
        }
        if (owner is not null)
        {
            _diagnostics.Error("'defaults' goes at the left margin.", first.Span);
            return;
        }
        if (_seenModule)
        {
            _diagnostics.Error("'defaults' goes before the pipeline's modules.", first.Span);
            return;
        }
        _lastOpener = _defaults;
    }

    private void ParseConstant(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var first = tokens[0];
        if (owner is not null)
        {
            _diagnostics.Error("'const' goes at the left margin.", first.Span);
            return;
        }
        if (_seenModule)
        {
            _diagnostics.Error("Constants go before the pipeline's modules.", first.Span);
            return;
        }
        if (tokens[1].Kind != TokenKind.Identifier || !tokens[2].Is("="))
        {
            _diagnostics.Error("Write a constant as: const Name = value", first.Span);
            return;
        }
        var parser = new ExpressionParser(tokens, 3, _diagnostics);
        var value = parser.Parse();
        if (value is null || !ExpectEnd(parser.Current))
            return;
        _constants.Add(new ConstantSyntax(tokens[1].Text, value, tokens[1].Span));
    }

    private const string ChoicesUsage = "Write choices in order, with a comma between them, and quotes round any that aren't one word: choices Stage = draft, 'in review', final";

    // Words that already mean something in an expression, so a choice called one has to be written in quotes.
    private static readonly HashSet<string> s_reserved = ["and", "or", "not", "is", "as", "by", "true", "false", "null", "msg", "fam", "item", "library"];

    // choices Stage = draft, 'in review', final (enums.md, Q927).
    private void ParseChoices(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var first = tokens[0];
        if (owner is not null)
        {
            _diagnostics.Error("'choices' goes at the left margin.", first.Span);
            return;
        }
        if (_seenModule)
        {
            _diagnostics.Error("Choices go before the pipeline's modules.", first.Span);
            return;
        }
        List<ChoiceSyntax> choices = [];
        for (var at = 2; tokens[at].Kind != TokenKind.End || choices.Count == 0; at += 2)
        {
            if (!tokens[at].Is(choices.Count == 0 ? "=" : ","))
            {
                _diagnostics.Error(ChoicesUsage, tokens[at].Span);
                return;
            }
            if (Choice(tokens[at + 1]) is not { } choice)
                return;
            if (choices.Any(c => string.Equals(c.Name, choice.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _diagnostics.Error($"{tokens[1].Text} already has {choice.Name}, and case doesn't tell choices apart.", choice.Span);
                return;
            }
            choices.Add(choice);
        }
        _choices.Add(new ChoicesSyntax(tokens[1].Text, choices, tokens[1].Span));
    }

    // A choice's name: a word, or text in quotes, which one with a space in it or that Meeplang already uses needs.
    private ChoiceSyntax? Choice(Token token)
    {
        if (token.Kind == TokenKind.Identifier)
        {
            if (!s_reserved.Contains(token.Text))
                return new ChoiceSyntax(token.Text, token.Span);
            _diagnostics.Error($"{token.Text} means something else in Meeplang, so put it in quotes: '{token.Text}'.", token.Span);
            return null;
        }
        if (token.Kind is not (TokenKind.String or TokenKind.RawString))
        {
            _diagnostics.Error(ChoicesUsage, token.Span);
            return null;
        }
        if ((token.Kind == TokenKind.RawString ? token.Value : (TemplateParser.Parse(token, _diagnostics) as LiteralSyntax)?.Value) is string { Length: > 0 } text)
            return new ChoiceSyntax(text, token.Span);
        _diagnostics.Error("A choice's name is plain text, with no values in it.", token.Span);
        return null;
    }

    private void ParseParameterLine(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var name = tokens[0];
        if (name.IsWord("by"))
        {
            _diagnostics.Error("Write by on the module's line, without =, as in Zip by msg.Key.", name.Span);
            return;
        }
        var parser = new ExpressionParser(tokens, 2, _diagnostics);
        var value = parser.Parse();
        if (value is null || !ExpectEnd(parser.Current))
            return;
        var argument = new ArgumentSyntax(name.Text, value, name.Span) { Span = SourceSpan.Between(name.Span, tokens[parser.Position - 1].Span) };
        switch (owner)
        {
            case ModuleSyntax module when module.Children.Count > 0:
                // Otherwise the module's lines would be split around its children, and its span would take them in.
                _diagnostics.Error($"Write {module.Verb}'s parameters before the modules under it.", name.Span);
                break;
            case ModuleSyntax module:
                module.AddArgument(argument);
                module.Extent = module.Extent.To(tokens[parser.Position - 1].Span);
                break;
            case List<ArgumentSyntax> defaults:
                defaults.Add(argument);
                break;
            default:
                _diagnostics.Error($"The parameter {name.Text} needs to be indented under the module it belongs to.", name.Span);
                break;
        }
    }

    private void ParseModuleLine(List<Token> tokens, object? owner)
    {
        _lastOpener = null;
        var position = 0;
        var isFeeder = tokens[0].Is("+");
        if (isFeeder)
            position++;

        var verb = tokens[position];
        if (verb.Kind != TokenKind.Identifier)
        {
            _diagnostics.Error($"Expected a module, such as Fetch or Where, not {verb}.", verb.Span);
            return;
        }
        var module = ParseVerb(tokens, ref position, isFeeder);
        if (!AtArgumentBoundary(tokens, position))
        {
            var parser = new ExpressionParser(tokens, position, _diagnostics);
            module.Positional = parser.Parse();
            if (module.Positional is null)
                return;
            module.PositionalSpan = SourceSpan.Between(tokens[position].Span, tokens[parser.Position - 1].Span);
            position = parser.Position;
        }
        while (tokens[position].Kind != TokenKind.End)
        {
            if (ParseModulePart(tokens, position, module) is not { } next)
                return;
            position = next;
        }

        module.Extent = SourceRange.Between(tokens[0].Span, tokens[position - 1].Span);
        if (!Attach(module, owner, verb))
            return;
        _seenModule = true;
        _lastOpener = module;
    }

    // Verb, Verb.Inflection or Plugin.Verb.Inflection, from the verb's token, leaving position after it.
    private static ModuleSyntax ParseVerb(List<Token> tokens, ref int position, bool isFeeder)
    {
        var verb = tokens[position];
        position++;
        var module = new ModuleSyntax(isFeeder, verb.Text, verb.Span);
        if (tokens[position].Is(".") && tokens[position + 1].Kind == TokenKind.Identifier)
        {
            module.Inflection = tokens[position + 1].Text;
            position += 2;
            if (tokens[position].Is(".") && tokens[position + 1].Kind == TokenKind.Identifier)
            {
                // Plugin.Verb.Inflection
                module = new ModuleSyntax(isFeeder, module.Inflection, SourceSpan.Between(verb.Span, tokens[position - 1].Span))
                {
                    Plugin = verb.Text,
                    Inflection = tokens[position + 1].Text,
                };
                position += 2;
            }
        }
        return module;
    }

    // One of the parts after a module's value: as Name, @modifier[=value], by key, or name=value. Returns where the
    // next part starts, or null, having reported why, if it isn't one.
    private int? ParseModulePart(List<Token> tokens, int position, ModuleSyntax module)
    {
        var token = tokens[position];
        if (token.IsWord("as"))
            return ParseName(tokens, position, module);
        if (token.Is("@"))
            return ParseModifier(tokens, position, module.AddModifier);
        if (token.IsWord("by"))
        {
            // A key, as in Zip by msg.OrderId (Q130): the by parameter, written as a keyword.
            if (tokens[position + 1].Is("="))
            {
                _diagnostics.Error("Write by without =, as in by msg.Key.", token.Span);
                return null;
            }
            return ParseArgument(tokens, position, "by", position + 1, module.AddArgument, keyword: true);
        }
        if (IsKeywordArgument(tokens, position))
        {
            // A table or a condition, as SQL writes them (sql.md, Q761): Insert into Orders, Delete from Orders,
            // Update Orders where "…". Followed by =, it's an ordinary parameter, as Verify's from= is.
            return ParseArgument(tokens, position, token.Text, position + 1, module.AddArgument, keyword: true);
        }
        if (token.Kind == TokenKind.Identifier && tokens[position + 1].Is("="))
            return ParseArgument(tokens, position, token.Text, position + 2, module.AddArgument);
        _diagnostics.Error($"Unexpected {token}. After a module's value, write name=value, by key, into, from, where or per, as Name, or @modifier.", token.Span);
        return null;
    }

    private int? ParseName(List<Token> tokens, int position, ModuleSyntax module)
    {
        var name = tokens[position + 1];
        if (name.Kind != TokenKind.Identifier)
        {
            _diagnostics.Error("Expected a name after 'as'.", name.Span);
            return null;
        }
        if (module.Name is not null)
        {
            _diagnostics.Error("This module already has a name.", tokens[position].Span);
            return null;
        }
        module.Name = name.Text;
        module.NameSpan = name.Span;
        return position + 2;
    }

    private int? ParseModifier(List<Token> tokens, int position, Action<ModifierSyntax> add)
    {
        var at = tokens[position];
        var name = tokens[position + 1];
        if (name.Kind != TokenKind.Identifier)
        {
            _diagnostics.Error("Expected a modifier name after '@', such as @bypass.", name.Span);
            return null;
        }
        position += 2;
        ExpressionSyntax? value = null;
        if (tokens[position].Is("="))
        {
            var parser = new ExpressionParser(tokens, position + 1, _diagnostics);
            value = parser.Parse();
            if (value is null)
                return null;
            position = parser.Position;
        }
        add(new ModifierSyntax(name.Text, value, SourceSpan.Between(at.Span, tokens[position - 1].Span)));
        return position;
    }

    // name=value, or a keyword and its value, as in by key: the name's token at position, and its value from valueAt.
    private int? ParseArgument(List<Token> tokens, int position, string name, int valueAt, Action<ArgumentSyntax> add, bool keyword = false)
    {
        var token = tokens[position];
        if (keyword && tokens[valueAt].Kind == TokenKind.End)
        {
            _diagnostics.Error($"Expected a value after {name}.", token.Span);
            return null;
        }
        var parser = new ExpressionParser(tokens, valueAt, _diagnostics);
        var value = parser.Parse();
        if (value is null)
            return null;
        add(new ArgumentSyntax(name, value, token.Span) { Span = SourceSpan.Between(token.Span, tokens[parser.Position - 1].Span), IsKeyword = keyword });
        return parser.Position;
    }

    // The words that name a parameter without =: into a table, from a table and where a condition, as SQL writes them,
    // and per a module, whose messages each bring a whole set (changed.md, Q747).
    private static readonly string[] s_keywordArguments = ["into", "from", "where", "per"];

    private static bool IsKeywordArgument(List<Token> tokens, int position) =>
        tokens[position].Kind == TokenKind.Identifier && s_keywordArguments.Contains(tokens[position].Text) && !tokens[position + 1].Is("=");

    // Puts a module where it was written: at the top, under the module above it, or in a template. False, having
    // said why, if it can't go there.
    private bool Attach(ModuleSyntax module, object? owner, Token verb)
    {
        switch (owner)
        {
            case null when isInclude:
                _diagnostics.Error("An included file holds templates and constants, not a pipeline's modules. Put these under a template.", verb.Span);
                return false;
            case null:
                _modules.Add(module);
                break;
            case ModuleSyntax parent:
                parent.AddChild(module);
                break;
            case TemplateBlock template:
                template.AddModule(module);
                break;
            default:
                _diagnostics.Error("Only settings, written as name = value, go under 'defaults'.", verb.Span);
                return false;
        }
        return true;
    }

    // Where a module's value ends and its named parts begin.
    private static bool AtArgumentBoundary(List<Token> tokens, int position)
    {
        var token = tokens[position];
        return token.Kind == TokenKind.End
            || token.Is("@")
            || token.IsWord("as")
            || token.IsWord("by")
            || IsKeywordArgument(tokens, position)
            || (token.Kind == TokenKind.Identifier && tokens[position + 1].Is("="));
    }

    private bool ExpectEnd(Token token)
    {
        if (token.Kind == TokenKind.End)
            return true;
        _diagnostics.Error($"Unexpected {token}.", token.Span);
        return false;
    }

    // + lines must be followed, at the same indentation, by a line for them to feed.
    private void CheckFeeders(IReadOnlyList<ModuleSyntax> siblings)
    {
        ModuleSyntax? waiting = null;
        foreach (var module in siblings)
        {
            waiting = module.IsFeeder ? module : null;
            CheckFeeders(module.Children);
        }
        if (waiting is not null)
            _diagnostics.Error("Nothing follows this + line for it to feed. Put the module it feeds on the next line, at the same indentation.", waiting.VerbSpan);
    }
}
