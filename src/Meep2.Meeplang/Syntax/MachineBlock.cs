namespace Meep2.Meeplang.Syntax;

/// <summary>
/// A <c>machine Name</c> block: a state machine's model, which <c>Change</c> and <c>Check</c> name (change-check.md).
/// Its lines have a grammar of their own, read by <c>MachineParser</c>: states, each with the lines under it.
/// </summary>
public sealed class MachineBlock
{
    private readonly IReadOnlySet<int> _scriptLines;

    internal MachineBlock(string name, SourceSpan nameSpan, string path, ScriptBody body, MachineStateSyntax root, IReadOnlySet<int> scriptLines)
    {
        _scriptLines = scriptLines;
        Name = name;
        NameSpan = nameSpan;
        Path = path;
        Body = body;
        Root = root;
    }

    /// <summary>The model's name.</summary>
    public string Name { get; }

    /// <summary>Where the name is written.</summary>
    public SourceSpan NameSpan { get; }

    /// <summary>The file it's written in.</summary>
    public string Path { get; }

    /// <summary>Its lines, as written, which its hash is made from.</summary>
    public ScriptBody Body { get; }

    /// <summary>The machine itself, holding its states and what's written for the machine as a whole.</summary>
    public MachineStateSyntax Root { get; }

    /// <summary>The lines of its file under its first that are Meeplang, leaving out its states' scripts' own.</summary>
    internal IEnumerable<int> MeeplangLines =>
        Enumerable.Range(Body.FirstCovered, Body.LastCovered - Body.FirstCovered + 1).Where(line => !_scriptLines.Contains(line));
}

/// <summary>A state as written: its name, the states under it, and its lines.</summary>
public sealed class MachineStateSyntax
{
    private readonly List<MachineStateSyntax> _children = [];
    private readonly List<MachineOnSyntax> _moves = [];
    private readonly List<MachineActionSyntax> _entry = [];
    private readonly List<MachineActionSyntax> _exit = [];
    private readonly List<(string Name, SourceSpan Span)> _allowed = [];

    internal MachineStateSyntax(string name, SourceSpan span)
    {
        Name = name;
        Span = span;
    }

    /// <summary>Its name.</summary>
    public string Name { get; }

    /// <summary>Where its name is written.</summary>
    public SourceSpan Span { get; }

    /// <summary>The states under it.</summary>
    public IReadOnlyList<MachineStateSyntax> Children => _children;

    /// <summary>Its <c>start</c> line's state, and where it's written, or null.</summary>
    public (string Name, SourceSpan Span)? Start { get; internal set; }

    /// <summary>Whether it says <c>remember</c>.</summary>
    public bool Remember { get; internal set; }

    /// <summary>Its <c>on</c> lines.</summary>
    public IReadOnlyList<MachineOnSyntax> Moves => _moves;

    /// <summary>Its <c>entry</c> lines.</summary>
    public IReadOnlyList<MachineActionSyntax> Entry => _entry;

    /// <summary>Its <c>exit</c> lines.</summary>
    public IReadOnlyList<MachineActionSyntax> Exit => _exit;

    /// <summary>The states its <c>to</c> lines name.</summary>
    public IReadOnlyList<(string Name, SourceSpan Span)> Allowed => _allowed;

    /// <summary>Whether a <c>to *</c> line lets its script pick any state.</summary>
    public bool AllowsAny { get; internal set; }

    /// <summary>Its script: written under <c>script = lua:</c>, on one line, or named; or null.</summary>
    public ExpressionSyntax? Script { get; internal set; }

    /// <summary>For the machine itself: what <c>unhandled</c> says, and where, or null.</summary>
    public (string Value, SourceSpan Span)? Unhandled { get; internal set; }

    internal void Add(MachineStateSyntax child) => _children.Add(child);

    internal void Add(MachineOnSyntax move) => _moves.Add(move);

    internal void AddEntry(MachineActionSyntax action) => _entry.Add(action);

    internal void AddExit(MachineActionSyntax action) => _exit.Add(action);

    internal void Allow(string name, SourceSpan span) => _allowed.Add((name, span));
}

/// <summary>An <c>on condition -&gt; target</c> line.</summary>
/// <param name="Condition">The condition: a string alone matches a message whose text is that string.</param>
/// <param name="Text">The condition as written.</param>
/// <param name="Target">The state it moves to, as written: a name, or a chain from the root.</param>
/// <param name="TargetSpan">Where the target is written.</param>
public sealed record MachineOnSyntax(ExpressionSyntax Condition, string Text, string Target, SourceSpan TargetSpan);

/// <summary>An <c>entry</c> or <c>exit</c> line: an action's name and its fields.</summary>
/// <param name="Name">The action's name.</param>
/// <param name="Span">Where the name is written.</param>
/// <param name="Fields">Its fields, written as a module's parameters are.</param>
public sealed record MachineActionSyntax(string Name, SourceSpan Span, IReadOnlyList<ArgumentSyntax> Fields);
