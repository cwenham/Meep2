using Meep2.SDK.Hashing;

namespace Meep2.SDK.State;

/// <summary>
/// Which daemon owns each key of a merged pipeline's state, and so acts on it, as by reporting it missing (merging.md,
/// Q592, Q593): the group's voter with the highest rendezvous score for the key. While the owner can't be reached from
/// here, the next in line that can stands in for it, so a key's owner may act twice during a partition, but never not
/// at all.
/// </summary>
public sealed class StateOwners
{
    private readonly (string Id, ulong Hash)[] _members;
    private readonly Func<string, bool>? _reachable;

    /// <summary>
    /// Owners among <paramref name="members"/>, as seen from <paramref name="self"/>, which may or may not be one of them
    /// (a witness owns nothing, Q602). <paramref name="reachable"/> says whether another member has been heard from
    /// lately; without it every member is taken to be.
    /// </summary>
    public StateOwners(string self, IEnumerable<string> members, Func<string, bool>? reachable = null)
    {
        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(members);
        Self = self;
        _members = [.. members.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(m => (m, StableHash.Of(m)))];
        _reachable = reachable;
    }

    /// <summary>A daemon on its own, which owns every key (Q603).</summary>
    public static StateOwners Alone(string self) => new(self, [self]);

    /// <summary>This daemon's ID.</summary>
    public string Self { get; }

    /// <summary>The members that own keys, in order of ID.</summary>
    public IReadOnlyList<string> Members => [.. _members.Select(m => m.Id)];

    /// <summary>Whether this daemon owns no keys at all, as a witness doesn't, or one in a group with no voters.</summary>
    public bool OwnsNothing => !_members.Any(m => m.Id == Self);

    /// <summary>The member that owns <paramref name="key"/>, by the group's configuration alone; null if there are no members.</summary>
    public string? OwnerOf(object? key) => Ranked(key).FirstOrDefault();

    /// <summary>
    /// The member that acts on <paramref name="key"/> as seen from here: its owner if it can be reached, otherwise the
    /// next in line that can, this daemon included. Null if no member can be.
    /// </summary>
    public string? ActingFor(object? key)
    {
        foreach (var member in Ranked(key))
        {
            if (member == Self || _reachable is null || _reachable(member))
                return member;
        }
        return null;
    }

    /// <summary>Whether this daemon acts on <paramref name="key"/> (<see cref="ActingFor"/>).</summary>
    public bool Owns(object? key) => _members.Length == 0 ? true : ActingFor(key) == Self;

    /// <summary>The members in order of their score for <paramref name="key"/>, highest first.</summary>
    public IEnumerable<string> Ranked(object? key)
    {
        var hash = StableHash.OfKey(key);
        return _members
            .Select(m => (m.Id, Score: StableHash.Rendezvous(hash, m.Hash)))
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Select(m => m.Id);
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Self} of [{string.Join(", ", _members.Select(m => m.Id))}]";
}
