using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Machines;

/// <summary>
/// A state machine's model, compiled from a <c>machine</c> block (change-check.md): its states, which may hold states
/// of their own, the moves allowed between them, the scripts that pick a move, and the actions run on entering and
/// leaving each. One model is shared by every machine of it, each known by its name, as rows of a table share columns.
/// </summary>
/// <remarks>
/// The root is the machine itself. It's never entered or left, so its <c>entry</c> and <c>exit</c> actions never run,
/// and it's never in a machine's value: a machine of <c>RadioCD</c> is in <c>radio:station2</c>, not
/// <c>RadioCD:radio:station2</c>.
/// </remarks>
public sealed class MachineModel
{
    private readonly Dictionary<string, MachineState> _byChain;
    private readonly ILookup<string, MachineState> _byName;

    /// <summary>Makes a model of a root whose states are all made and linked.</summary>
    /// <param name="name">The model's name, as <c>Change</c> and <c>Check</c> name it.</param>
    /// <param name="hash">What it hashes to, so daemons can tell whether they run the same model (Q540).</param>
    /// <param name="root">The machine itself, holding its states.</param>
    /// <param name="unhandled">What a message no state picks a move for does (Q536, Q551).</param>
    public MachineModel(string name, string hash, MachineState root, Unhandled unhandled = Unhandled.Ignore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(root);
        if (root.Children.Count == 0)
            throw new ArgumentException($"{name} has no states.", nameof(root));
        Name = name;
        Hash = hash;
        Root = root;
        Unhandled = unhandled;
        root.Link(null, this);
        var all = root.Descendants().ToList();
        _byChain = all.ToDictionary(s => s.Chain, StringComparer.Ordinal);
        _byName = all.ToLookup(s => s.Name, StringComparer.Ordinal);
        root.ResolveNames(this);
        Start = root.Settle(new Dictionary<string, string>());
    }

    /// <summary>The model's name.</summary>
    public string Name { get; }

    /// <summary>A hash of everything the model says, so a change to any of it gives another.</summary>
    public string Hash { get; }

    /// <summary>The machine itself, which holds its states.</summary>
    public MachineState Root { get; }

    /// <summary>What a message no state picks a move for does.</summary>
    public Unhandled Unhandled { get; }

    /// <summary>The state a machine starts in: the root's <c>start</c>, and its <c>start</c>, down to a state with none.</summary>
    public MachineState Start { get; }

    /// <summary>Every state, outermost first, in the order they're written.</summary>
    public IEnumerable<MachineState> States => Root.Descendants();

    /// <summary>The state with this chain of names from the root, as <c>radio:station2</c>, or null.</summary>
    public MachineState? Find(string chain) => _byChain.GetValueOrDefault(chain);

    /// <summary>
    /// The state a move names: a chain of names from the root, as <c>radio:station2</c>, or the name of a state no
    /// other has, as <c>station2</c> (Q548). Null, with <paramref name="why"/>, for a name that's no state or more than one.
    /// </summary>
    public MachineState? Resolve(string target, out string? why)
    {
        ArgumentNullException.ThrowIfNull(target);
        why = null;
        if (target.Contains(':', StringComparison.Ordinal))
        {
            if (Find(target) is { } found)
                return found;
            why = $"{Name} has no state {target}.";
            return null;
        }
        var named = _byName[target].ToList();
        switch (named.Count)
        {
            case 1:
                return named[0];
            case 0:
                why = $"{Name} has no state called {target}.";
                return null;
            default:
                why = $"{Name} has {named.Count} states called {target} ({string.Join(", ", named.Select(s => s.Chain))}): name one by its chain.";
                return null;
        }
    }

    /// <summary>The scripts its states pick moves with.</summary>
    public IEnumerable<EmbeddedScript> Scripts => States.Prepend(Root).Select(s => s.Script).OfType<EmbeddedScript>();

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>What a message no state picks a move for does.</summary>
public enum Unhandled
{
    /// <summary><c>State</c> comes out unchanged, with <c>Changed</c> false (Q536).</summary>
    Ignore,

    /// <summary>An error says no state handles it, as a model asks with <c>unhandled error</c> on its root.</summary>
    Error,
}

/// <summary>
/// A state of a model: its name, the states it holds, which of them it starts in, whether it remembers the last it was
/// in, its actions, and the moves it picks.
/// </summary>
public sealed class MachineState
{
    private readonly List<MachineState> _children = [];
    private readonly List<MachineOn> _moves = [];
    private readonly List<MachineAction> _entry = [];
    private readonly List<MachineAction> _exit = [];
    private readonly List<string> _allowed = [];
    private readonly List<MachineState> _allowedStates = [];
    private MachineModel? _model;

    /// <summary>Makes a state; <see cref="MachineModel"/> links it to its parent and model.</summary>
    /// <param name="name">Its name, which can't hold a colon (Q542).</param>
    public MachineState(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Contains(':', StringComparison.Ordinal))
            throw new ArgumentException($"A state's name can't hold a colon: {name}.", nameof(name));
        Name = name;
    }

    /// <summary>Its name.</summary>
    public string Name { get; }

    /// <summary>The state that holds it; null for the root.</summary>
    public MachineState? Parent { get; private set; }

    /// <summary>The model it's in.</summary>
    public MachineModel Model => _model ?? throw new InvalidOperationException($"{Name} isn't in a model yet.");

    /// <summary>The names from the root's child down to it, joined by colons, as <c>radio:station2</c>; empty for the root.</summary>
    public string Chain { get; private set; } = "";

    /// <summary>How deep it is: 0 for the root, 1 for its states.</summary>
    public int Depth { get; private set; }

    /// <summary>The states it holds, in the order they're written.</summary>
    public IReadOnlyList<MachineState> Children => _children;

    /// <summary>Whether it holds states.</summary>
    public bool IsComposite => _children.Count > 0;

    /// <summary>The name of the state it holds that it starts in; its first if it doesn't say (Q549).</summary>
    public string? StartName { get; set; }

    /// <summary>Its start substate, or null if it holds none.</summary>
    public MachineState? Start => _children.Count == 0 ? null : StartName is { } name ? _children.First(c => c.Name == name) : _children[0];

    /// <summary>Whether entering it again goes to the substate it was last in (<c>remember</c>, Q534).</summary>
    public bool Remember { get; set; }

    /// <summary>Its moves, tried in the order they're written.</summary>
    public IReadOnlyList<MachineOn> Moves => _moves;

    /// <summary>The script that picks a move when none of <see cref="Moves"/> does, or null.</summary>
    public EmbeddedScript? Script { get; set; }

    /// <summary>Whether its script may pick any state (<c>to *</c>).</summary>
    public bool AllowsAny { get; set; }

    /// <summary>The states its script may pick besides its moves' targets (<c>to</c>), as written.</summary>
    public IReadOnlyList<string> AllowedNames => _allowed;

    /// <summary>Actions emitted on entering it.</summary>
    public IReadOnlyList<MachineAction> Entry => _entry;

    /// <summary>Actions emitted on leaving it.</summary>
    public IReadOnlyList<MachineAction> Exit => _exit;

    /// <summary>Adds a state it holds.</summary>
    public MachineState Add(MachineState child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (_children.Any(c => c.Name == child.Name))
            throw new ArgumentException($"{(Name.Length == 0 ? "The machine" : Name)} already holds a state called {child.Name}.", nameof(child));
        _children.Add(child);
        return child;
    }

    /// <summary>Adds a move, tried after those added before it.</summary>
    public void Add(MachineOn move) => _moves.Add(move ?? throw new ArgumentNullException(nameof(move)));

    /// <summary>Adds an action emitted on entering it.</summary>
    public void AddEntry(MachineAction action) => _entry.Add(action ?? throw new ArgumentNullException(nameof(action)));

    /// <summary>Adds an action emitted on leaving it.</summary>
    public void AddExit(MachineAction action) => _exit.Add(action ?? throw new ArgumentNullException(nameof(action)));

    /// <summary>Lets its script pick a state its moves don't name.</summary>
    public void Allow(string target) => _allowed.Add(target ?? throw new ArgumentNullException(nameof(target)));

    /// <summary>Whether its script may pick <paramref name="target"/>: a state one of its moves names, or <c>to</c> lists.</summary>
    public bool Allows(MachineState target) =>
        AllowsAny || _moves.Any(m => ReferenceEquals(m.Target, target)) || _allowedStates.Any(s => ReferenceEquals(s, target));

    /// <summary>Whether it's <paramref name="other"/> or holds it, at any depth.</summary>
    public bool Contains(MachineState other)
    {
        for (var at = other; at is not null; at = at.Parent)
        {
            if (ReferenceEquals(at, this))
                return true;
        }
        return false;
    }

    /// <summary>The states from the root's child down to it.</summary>
    public IReadOnlyList<MachineState> Line()
    {
        var line = new List<MachineState>();
        for (var at = this; at.Parent is not null; at = at.Parent)
            line.Add(at);
        line.Reverse();
        return line;
    }

    /// <summary>
    /// The state entering this one ends in: itself if it holds none, or else the one it remembers, if it remembers and
    /// <paramref name="remembered"/> has one that still exists, or its start; and so on down (Q534).
    /// </summary>
    public MachineState Settle(IReadOnlyDictionary<string, string> remembered)
    {
        ArgumentNullException.ThrowIfNull(remembered);
        var at = this;
        while (at.IsComposite)
        {
            MachineState? next = null;
            if (at.Remember && remembered.TryGetValue(at.Chain, out var last))
                next = at._children.FirstOrDefault(c => c.Name == last);
            at = next ?? at.Start!;
        }
        return at;
    }

    internal IEnumerable<MachineState> Descendants()
    {
        foreach (var child in _children)
        {
            yield return child;
            foreach (var below in child.Descendants())
                yield return below;
        }
    }

    // Links the state into its model, giving it its chain and depth, and checks what it names.
    internal void Link(MachineState? parent, MachineModel model)
    {
        Parent = parent;
        _model = model;
        Depth = parent is null ? 0 : parent.Depth + 1;
        Chain = parent is null ? "" : parent.Parent is null ? Name : $"{parent.Chain}:{Name}";
        if (StartName is { } start && _children.All(c => c.Name != start))
            throw new ArgumentException($"{Describe()} starts in {start}, but holds no state called {start}.");
        foreach (var child in _children)
            child.Link(this, model);
    }

    // Resolves the names its moves and to lines give, once every state is linked.
    internal void ResolveNames(MachineModel model)
    {
        _allowedStates.Clear();
        foreach (var name in _allowed)
            _allowedStates.Add(model.Resolve(name, out var why) ?? throw new ArgumentException($"{Describe()}: to {name}: {why}"));
        foreach (var child in _children)
            child.ResolveNames(model);
    }

    internal string Describe() => Parent is null ? $"The machine {Model.Name}" : $"{Model.Name}'s {Chain}";

    /// <inheritdoc/>
    public override string ToString() => Parent is null ? Model.Name : Chain;
}

/// <summary>A move a state picks when its condition holds for a message: <c>on "next" -&gt; station2</c>.</summary>
/// <param name="Text">The condition, as written, for errors.</param>
/// <param name="When">Whether it holds for a message. A message it can't be worked out for doesn't match.</param>
/// <param name="Target">The state it moves to.</param>
public sealed record MachineOn(string Text, Func<Message, bool> When, MachineState Target);

/// <summary>
/// An action, emitted on entering or leaving a state as an <c>Action</c> message: <c>entry Tune frequency=88.1</c>, with
/// fields written as a module's parameters are, which can read the message that caused the move (Q546).
/// </summary>
/// <param name="Name">The action's name, which <c>Where msg.Name == "Tune"</c> sorts by.</param>
/// <param name="Fields">Its fields, in the order written, each worked out for the message.</param>
public sealed record MachineAction(string Name, IReadOnlyList<KeyValuePair<string, Computed<object?>>> Fields);
