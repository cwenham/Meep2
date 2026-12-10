using Meep2.SDK.State;

namespace Meep2.Tests;

/// <summary>Which daemon owns each key of a merged pipeline (merging.md, Q592, Q593): rendezvous hashing over the voters.</summary>
public class StateOwnersTests
{
    private static readonly string[] Five = ["0f5c2a", "3b9d41", "7e18c6", "a4d07f", "d2e953"];
    private static readonly string[] Keys = [.. Enumerable.Range(0, 10_000).Select(i => $"sensor-{i}")];

    private static Dictionary<string, string> OwnersOf(IEnumerable<string> members)
    {
        var owners = new StateOwners("x", members);
        return Keys.ToDictionary(k => k, k => owners.OwnerOf(k)!);
    }

    [Test]
    public async Task A_member_that_leaves_moves_only_its_own_keys()
    {
        var before = OwnersOf(Five);
        foreach (var leaving in Five)
        {
            var after = OwnersOf(Five.Where(m => m != leaving));
            var moved = Keys.Where(k => before[k] != after[k]).ToList();
            await Assert.That(moved.All(k => before[k] == leaving)).IsTrue();
            await Assert.That(moved.Count).IsEqualTo(before.Values.Count(o => o == leaving));
        }
    }

    [Test]
    public async Task A_member_that_joins_takes_keys_only_for_itself()
    {
        var before = OwnersOf(Five[..4]);
        var after = OwnersOf(Five);
        var moved = Keys.Where(k => before[k] != after[k]).ToList();
        await Assert.That(moved.All(k => after[k] == Five[4])).IsTrue();
        await Assert.That(moved.Count).IsGreaterThan(Keys.Length / 5 * 9 / 10);
    }

    [Test]
    public async Task Each_member_owns_about_an_even_share()
    {
        foreach (var count in new[] { 2, 3, 5 })
        {
            var owners = OwnersOf(Five[..count]);
            var even = Keys.Length / (double)count;
            foreach (var member in Five[..count])
                await Assert.That(Math.Abs(owners.Values.Count(o => o == member) - even) / even).IsLessThan(0.1);
        }
    }

    [Test]
    public async Task The_same_keys_have_the_same_owners_in_any_order_of_members()
    {
        var one = new StateOwners("x", Five);
        var other = new StateOwners("y", Five.Reverse());
        foreach (var key in Keys.Take(500))
            await Assert.That(other.OwnerOf(key)).IsEqualTo(one.OwnerOf(key));
    }

    [Test]
    public async Task The_next_in_line_stands_in_for_an_owner_that_cant_be_reached()
    {
        var away = new HashSet<string>(StringComparer.Ordinal);
        var views = Five.ToDictionary(m => m, m => new StateOwners(m, Five, other => !away.Contains(other)));
        var key = Keys.First(k => views[Five[0]].OwnerOf(k) == Five[2]);
        await Assert.That(Five.Count(m => views[m].Owns(key))).IsEqualTo(1);
        await Assert.That(views[Five[2]].Owns(key)).IsTrue();

        away.Add(Five[2]);
        var next = views[Five[0]].Ranked(key).ElementAt(1);
        await Assert.That(views[next].Owns(key)).IsTrue();
        // The owner still acts on it from its own side: at least once while it can't be reached (Q593).
        await Assert.That(views[Five[2]].Owns(key)).IsTrue();
    }

    [Test]
    public async Task A_witness_owns_nothing_and_a_daemon_alone_owns_everything()
    {
        var witness = new StateOwners("w", Five);
        await Assert.That(witness.OwnsNothing).IsTrue();
        await Assert.That(Keys.Take(100).Any(witness.Owns)).IsFalse();
        var alone = StateOwners.Alone("solo");
        await Assert.That(Keys.Take(100).All(alone.Owns)).IsTrue();
    }
}
