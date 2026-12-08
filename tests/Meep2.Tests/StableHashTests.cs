using Meep2.Modules;
using Meep2.SDK.Hashing;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// StableHash and how Distribute routes by it (Q486–Q489). The values are pinned, so a change of algorithm, seed or
/// encoding fails here rather than quietly sending keys somewhere else in another process or after an upgrade.
/// </summary>
public class StableHashTests
{
    [Test]
    public async Task No_bytes_hash_to_XXH3s_published_value()
    {
        // XXH3_64bits("") with seed 0, from xxHash's own test vectors.
        await Assert.That(StableHash.Of(ReadOnlySpan<byte>.Empty)).IsEqualTo(0x2D06800538D394C2UL);
        await Assert.That(StableHash.Of("")).IsEqualTo(0x2D06800538D394C2UL);
    }

    [Test]
    [Arguments("customer-42", 0xF40925AC7F7B5E61UL)]
    [Arguments("1", 0x65CD25028F98F158UL)]
    [Arguments("héllo wörld", 0xCA5AEB8DA2D76864UL)]
    public async Task Strings_hash_the_same_in_every_process(string text, ulong expected) =>
        await Assert.That(StableHash.Of(text)).IsEqualTo(expected);

    [Test]
    public async Task Long_strings_hash_as_their_UTF8()
    {
        var text = string.Concat(Enumerable.Repeat("ünïcödé ", 100));
        await Assert.That(StableHash.Of(text)).IsEqualTo(StableHash.Of(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    [Test]
    public async Task A_guid_hashes_by_its_bytes_in_the_order_of_its_text()
    {
        var id = Guid.Parse("0193a5c4-7e2b-7c3d-8f1e-2a4b6c8d0e1f");
        await Assert.That(StableHash.Of(id)).IsEqualTo(0x31D16961BCF5194FUL);
        await Assert.That(StableHash.Of(id)).IsEqualTo(StableHash.Of(Convert.FromHexString("0193a5c47e2b7c3d8f1e2a4b6c8d0e1f")));
    }

    [Test]
    [Arguments(0UL, new[] { 0, 0, 0, 0, 0, 0, 0, 0 })]
    [Arguments(1UL, new[] { 0, 0, 0, 0, 6, 6, 55, 549 })]
    [Arguments(ulong.MaxValue, new[] { 0, 1, 2, 2, 2, 10, 92, 313 })]
    [Arguments(0x0123456789ABCDEFUL, new[] { 0, 0, 0, 0, 0, 13, 57, 194 })]
    public async Task Buckets_are_jump_consistent_hashing(ulong hash, int[] expected)
    {
        // Worked out by a separate copy of Lamping and Veach's code, for 1, 2, 3, 4, 7, 16, 100 and 1000 buckets.
        int[] counts = [1, 2, 3, 4, 7, 16, 100, 1000];
        await Assert.That(counts.Select(n => StableHash.Bucket(hash, n))).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Distribute_sends_each_key_to_the_same_copy_in_every_process()
    {
        var distribute = new Distribute(new DistributeParameters { Copies = 4, By = Computed<object?>.From(m => ((Number)m).Value) });
        var lanes = Enumerable.Range(1, 12).Select(i => distribute.LaneOf(new Number(i)));
        await Assert.That(lanes).IsEquivalentTo([2, 2, 2, 3, 2, 0, 2, 3, 3, 0, 3, 0]);
    }

    [Test]
    public async Task Without_a_key_Distribute_spreads_by_the_messages_id()
    {
        var message = new Number(1);
        message.Restore(Guid.Parse("0193a5c4-7e2b-7c3d-8f1e-2a4b6c8d0e1f"), DateTime.UtcNow);
        int[] copies = [2, 3, 4, 5, 8];
        var lanes = copies.Select(n => new Distribute(new DistributeParameters { Copies = n }).LaneOf(message));
        await Assert.That(lanes).IsEquivalentTo([1, 2, 2, 2, 7]);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(7)]
    [Arguments(16)]
    public async Task Keys_spread_evenly_across_copies(int copies)
    {
        const int keys = 160_000;
        var byText = new int[copies];
        var byNumber = new int[copies];
        for (var i = 0; i < keys; i++)
        {
            byText[StableHash.Bucket(StableHash.OfKey($"customer-{i}"), copies)]++;
            byNumber[StableHash.Bucket(StableHash.OfKey(i), copies)]++;
        }

        // Within 4% of an even share: at 16 copies that's about four standard deviations.
        var share = (double)keys / copies;
        await Assert.That(byText.Max() / share).IsLessThan(1.04);
        await Assert.That(byText.Min() / share).IsGreaterThan(0.96);
        await Assert.That(byNumber.Max() / share).IsLessThan(1.04);
        await Assert.That(byNumber.Min() / share).IsGreaterThan(0.96);
    }

    [Test]
    [Arguments(2)]
    [Arguments(4)]
    [Arguments(8)]
    public async Task One_more_copy_moves_only_its_share_of_keys_and_only_to_itself(int copies)
    {
        const int keys = 100_000;
        var moved = 0;
        var elsewhere = 0;
        for (var i = 0; i < keys; i++)
        {
            var hash = StableHash.OfKey($"customer-{i}");
            var after = StableHash.Bucket(hash, copies + 1);
            if (after == StableHash.Bucket(hash, copies))
                continue;
            moved++;
            if (after != copies)
                elsewhere++;
        }

        await Assert.That(elsewhere).IsEqualTo(0);
        await Assert.That(Math.Abs(((double)moved / keys) - (1.0 / (copies + 1)))).IsLessThan(0.01);
    }

    [Test]
    public async Task Equal_keys_have_the_same_text()
    {
        string[] ones = [.. new object[] { 1, 1L, "1", 1.0, 1.0f, 1.00m, BigDecimal.Parse("1.000") }.Select(StableHash.KeyText)];
        await Assert.That(ones.Distinct()).IsEquivalentTo(["1"]);
        await Assert.That(StableHash.KeyText(1.50m)).IsEqualTo(StableHash.KeyText(BigDecimal.Parse("1.5")));
        await Assert.That(StableHash.KeyText(1500m)).IsEqualTo("1500");
        await Assert.That(StableHash.KeyText(-0.0)).IsEqualTo(StableHash.KeyText(0));
        await Assert.That(StableHash.KeyText(null)).IsEqualTo("");

        var noon = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        await Assert.That(StableHash.KeyText(noon.ToOffset(TimeSpan.FromHours(-5)))).IsEqualTo(StableHash.KeyText(noon));
    }

    [Test]
    public async Task Bucket_needs_at_least_one() =>
        await Assert.That(() => StableHash.Bucket(1, 0)).Throws<ArgumentOutOfRangeException>();
}
