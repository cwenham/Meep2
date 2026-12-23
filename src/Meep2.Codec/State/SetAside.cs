using Meep2.Shared;

namespace Meep2.Codec.State;

/// <summary>
/// The text of a pipeline that numbered some state set aside from it, so modules put back later can be matched to it
/// (changed.md, Q796).
/// </summary>
/// <param name="Text">The pipeline's text while it still had the modules.</param>
/// <param name="Includes">The files that text included, by path, with their text.</param>
/// <param name="Since">When the state was set aside, in UTC.</param>
/// <param name="Kept">How long it's kept from then, as the pipeline's settings said when it was last written.</param>
public sealed record StateOrigin(string Text, IReadOnlyDictionary<string, string> Includes, DateTime Since, TimeSpan Kept)
{
    /// <summary>When it's forgotten, in UTC.</summary>
    public DateTime Until => Kept < DateTime.MaxValue - Since ? Since + Kept : DateTime.MaxValue;

    /// <summary>The text as a snapshot's header has it, for matching.</summary>
    public StateHeader Header => new() { Text = Text, Includes = Includes };
}

/// <summary>Which module of the running text a module of a saved text is.</summary>
/// <param name="Number">Its number in the running text.</param>
/// <param name="AsItWas">Whether it's surely the same one: called the same, or with the parameters it had.</param>
public readonly record struct StateMatch(int Number, bool AsItWas);

/// <summary>How the modules of a saved text match those of the running one, by number.</summary>
/// <param name="Modules">Each module of the saved text that's still there.</param>
/// <param name="Local">The modules of the saved text that said <c>@state=local</c>, whose state never leaves the daemon.</param>
public sealed record StateMatches(IReadOnlyDictionary<int, StateMatch> Modules, IReadOnlySet<int> Local)
{
    /// <summary>Nothing matches.</summary>
    public static StateMatches None { get; } = new(new Dictionary<int, StateMatch>(), new HashSet<int>());
}

/// <summary>State set aside when its modules went from the pipeline's text: containers by the numbers that text gave them.</summary>
public sealed class SetAside(StateOrigin origin)
{
    /// <summary>The text it came from, and until when it's kept.</summary>
    public StateOrigin Origin { get; internal set; } = origin;

    /// <summary>Its containers.</summary>
    public Dictionary<ContainerId, SavedContainer> Containers { get; } = [];
}

/// <summary>A set-aside container whose module has come back: where it waits, and the module's number now.</summary>
public sealed record StateReturn(SetAside From, ContainerId Was, SavedContainer Container, int Number)
{
    /// <summary>The container's identity now.</summary>
    public ContainerId Id => Was with { Number = Number };
}

/// <summary>
/// The state of modules taken out of a pipeline, kept for a while in case they're put back (changed.md, Q796). It's
/// written in each snapshot after the pipeline's own state, and counts towards none of its limits.
/// </summary>
public sealed class SetAsideStates
{
    private readonly List<SetAside> _groups = [];

    /// <summary>What was set aside, oldest first, one for each time modules went.</summary>
    public IReadOnlyList<SetAside> Groups => _groups;

    /// <summary>The texts it came from, for a snapshot's header. <see cref="Chunks"/> refer to them by place.</summary>
    public IReadOnlyList<StateOrigin> Origins => [.. _groups.Select(g => g.Origin)];

    /// <summary>The containers, as a snapshot's chunks.</summary>
    public IEnumerable<byte[]> Chunks() =>
        _groups.SelectMany((group, place) => group.Containers.Select(c => StateChunks.Rewrite(c.Key, c.Value, place)));

    /// <summary>Keeps what <paramref name="group"/> holds, if it holds anything.</summary>
    public void Add(SetAside group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Containers.Count > 0)
            _groups.Add(group);
    }

    /// <summary>
    /// The containers whose modules are back in a new text: those matched, as they were, to a module that text has
    /// added. What was set aside last comes first, and a module takes up the state of only one. Nothing is changed
    /// until each is given to <see cref="Take"/>.
    /// </summary>
    /// <param name="match">Matches a text's modules to the new one's.</param>
    /// <param name="added">Whether the new text's module with a number is new to it, so has no state of its own.</param>
    /// <param name="now">The time, as what's past its time doesn't come back.</param>
    public IReadOnlyList<StateReturn> Returning(Func<StateHeader, StateMatches> match, Func<int, bool> added, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(added);
        var returning = new List<StateReturn>();
        var taken = new HashSet<int>();
        foreach (var group in _groups.AsEnumerable().Reverse().Where(g => g.Origin.Until > now))
        {
            var modules = match(group.Origin.Header).Modules;
            var here = group.Containers
                .Where(c => modules.TryGetValue(c.Key.Number, out var to) && to.AsItWas && added(to.Number) && !taken.Contains(to.Number))
                .Select(c => new StateReturn(group, c.Key, c.Value, modules[c.Key.Number].Number))
                .ToList();
            taken.UnionWith(here.Select(r => r.Number));
            returning.AddRange(here);
        }
        return returning;
    }

    /// <summary>Lets go of a container its module has taken up again.</summary>
    public void Take(StateReturn returned)
    {
        ArgumentNullException.ThrowIfNull(returned);
        returned.From.Containers.Remove(returned.Was);
        _groups.RemoveAll(g => g.Containers.Count == 0);
    }

    /// <summary>
    /// Forgets what has been kept for longer than <paramref name="keep"/>, which is how long everything is kept from
    /// now on. Returns what it forgot.
    /// </summary>
    public IReadOnlyList<SetAside> Expire(TimeSpan keep, DateTime now)
    {
        foreach (var group in _groups)
            group.Origin = group.Origin with { Kept = keep };
        var gone = _groups.Where(g => g.Origin.Until <= now).ToList();
        _groups.RemoveAll(gone.Contains);
        return gone;
    }

    /// <summary>Forgets it all.</summary>
    public void Clear() => _groups.Clear();

    // As a snapshot is read: the group at a place in its header, and those that hold nothing left out.
    internal void Fill(IReadOnlyList<StateOrigin> origins)
    {
        _groups.Clear();
        _groups.AddRange(origins.Select(o => new SetAside(o)));
    }

    internal void Tidy() => _groups.RemoveAll(g => g.Containers.Count == 0);

    /// <summary>What a notice says when state is set aside.</summary>
    public static string Note(ContainerId id, TimeSpan keep) =>
        $"{id.Verb} #{id.Number}'s saved {id.Name} is kept for {DurationText.Write(keep)}, as the pipeline no longer has it: put it back as it was in that time, and it carries on from there";

    /// <summary>What a notice says when state set aside is forgotten.</summary>
    public static string Note(SetAside forgotten)
    {
        ArgumentNullException.ThrowIfNull(forgotten);
        return $"forgot what was set aside {forgotten.Origin.Since:yyyy-MM-dd HH:mm:ss}Z from modules taken out: {string.Join(", ", forgotten.Containers.Keys)}";
    }

    /// <summary>What a notice says when state is taken up again.</summary>
    public static string Note(StateReturn returned)
    {
        ArgumentNullException.ThrowIfNull(returned);
        return $"{returned.Was.Verb} #{returned.Number} is back, so it carries on with its saved {returned.Was.Name}, set aside {returned.From.Origin.Since:yyyy-MM-dd HH:mm:ss}Z";
    }
}
