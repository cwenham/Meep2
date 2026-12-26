using System.Buffers.Binary;
using Meep2.Modules;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Interval's payload= taking UUID keywords, and the UUIDs it makes (RFC 9562).</summary>
public class IntervalPayloadTests
{
    private static IReadOnlyList<Tick> Ticks(TestRun run) => [.. run.At("Sink").OfType<Tick>()];

    private static byte[] Bytes(Guid id)
    {
        var bytes = new byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return bytes;
    }

    private static Guid Uuid(string payload) => Guid.Parse(payload);

    [Test]
    public async Task A_UUID_payload_is_made_anew_for_each_tick_in_the_version_named()
    {
        var defaulted = await TestRun.Start("Interval 5ms count=3 payload=UUID\n    Sink");
        var defaultIds = Ticks(defaulted).Select(t => Uuid(t.Payload!)).ToList();
        await Assert.That(defaultIds.Count).IsEqualTo(3);
        await Assert.That(defaultIds.All(id => id.Version == 7)).IsTrue();
        await Assert.That(defaultIds.All(id => id.Variant >> 2 == 0b10)).IsTrue(); // RFC 9562 variant
        await Assert.That(defaultIds.Distinct().Count()).IsEqualTo(3);

        foreach (var (keyword, version) in new[] { ("UUIDv1", 1), ("UUIDv4", 4), ("UUIDv6", 6), ("UUIDv7", 7) })
        {
            var run = await TestRun.Start($"Interval 5ms count=2 payload={keyword}\n    Sink");
            var ids = Ticks(run).Select(t => Uuid(t.Payload!)).ToList();
            await Assert.That(ids.All(id => id.Version == version)).IsTrue().Because(keyword);
            await Assert.That(ids.All(id => id.Variant >> 2 == 0b10)).IsTrue().Because(keyword);
            await Assert.That(ids.Distinct().Count()).IsEqualTo(2).Because(keyword);
        }
    }

    [Test]
    public async Task UUID_payloads_take_their_time_from_the_pipeline_clock()
    {
        var time = new FakeTime();
        await using var running = TestRun.Begin("Interval 1m count=2 payload=UUIDv7\n    Sink", time: time);
        await Wait.Until(() => Ticks(running.Run).Count >= 1);
        await Wait.Until(() => time.TimerCount >= 1);
        time.Advance(TimeSpan.FromMinutes(1));
        await Wait.Until(() => Ticks(running.Run).Count >= 2);

        var first = Uuid(Ticks(running.Run)[0].Payload!);
        var second = Uuid(Ticks(running.Run)[1].Payload!);
        await Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(UnixMilliseconds(first)).UtcDateTime).IsEqualTo(FakeTime.Start.UtcDateTime);
        await Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(UnixMilliseconds(second)).UtcDateTime).IsEqualTo(FakeTime.Start.UtcDateTime.AddMinutes(1));

        // Versions 1 and 6 sort by text in time order too, when the clock moves on.
        var v6Now = IntervalPayload.Parse("UUIDv6", null).Resolve(FakeTime.Start.UtcDateTime);
        var v6Later = IntervalPayload.Parse("UUIDv6", null).Resolve(FakeTime.Start.UtcDateTime.AddMinutes(1));
        await Assert.That(string.CompareOrdinal(v6Now, v6Later)).IsLessThan(0);
    }

    [Test]
    public async Task UUID_versions_1_6_and_7_put_the_time_where_RFC_9562_says()
    {
        var now = FakeTime.Start.UtcDateTime;
        var sinceGregorian = (ulong)(now.Ticks - 0x01B21DD213814000L);

        var v1 = Bytes(Uuid(IntervalPayload.Parse("UUIDv1", null).Resolve(now)));
        var v1Time = (((ulong)BinaryPrimitives.ReadUInt16BigEndian(v1.AsSpan(6, 2)) & 0x0FFFUL) << 48)
            | ((ulong)BinaryPrimitives.ReadUInt16BigEndian(v1.AsSpan(4, 2)) << 32)
            | BinaryPrimitives.ReadUInt32BigEndian(v1);
        await Assert.That(v1Time).IsEqualTo(sinceGregorian);

        var v6 = Bytes(Uuid(IntervalPayload.Parse("UUIDv6", null).Resolve(now)));
        var v6Time = ((ulong)BinaryPrimitives.ReadUInt32BigEndian(v6) << 28)
            | ((ulong)BinaryPrimitives.ReadUInt16BigEndian(v6.AsSpan(4, 2)) << 12)
            | ((ulong)BinaryPrimitives.ReadUInt16BigEndian(v6.AsSpan(6, 2)) & 0x0FFFUL);
        await Assert.That(v6Time).IsEqualTo(sinceGregorian);

        var v7 = Bytes(Uuid(IntervalPayload.Parse("UUID", null).Resolve(now)));
        var v7Time = BinaryPrimitives.ReadUInt64BigEndian(v7) >> 16;
        await Assert.That(v7Time).IsEqualTo((ulong)(now - DateTime.UnixEpoch).Ticks / (ulong)TimeSpan.TicksPerMillisecond);

        await Assert.That((v1[10] & 0x01) == 0x01).IsTrue(); // random node, multicast bit set
        await Assert.That((v6[10] & 0x01) == 0x01).IsTrue();
    }

    [Test]
    public async Task Payload_text_that_merely_starts_with_UUID_is_text()
    {
        var run = await TestRun.Start("Interval 5ms count=2 payload=\"UUID card\"\n    Sink");

        await Assert.That(Ticks(run).Select(t => t.Payload!)).IsEquivalentTo(new[] { "UUID card", "UUID card" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Payload_refuses_a_UUID_version_it_cannot_make()
    {
        var v3 = await TestRun.Start("Interval 1m payload=UUIDv3\n    Sink", run: false);
        await Assert.That(v3.Diagnostics).Contains("payload=UUIDv3 isn't a UUID that can be made here. Write UUID (version 7), UUIDv1, UUIDv4, UUIDv6 or UUIDv7.");

        var v9 = await TestRun.Start("Interval 1m payload=UUIDv9\n    Sink", run: false);
        await Assert.That(v9.Diagnostics).Contains("payload=UUIDv9 isn't a UUID that can be made here.");
    }

    private static long UnixMilliseconds(Guid id) =>
        (long)(BinaryPrimitives.ReadUInt64BigEndian(Bytes(id)) >> 16);
}
