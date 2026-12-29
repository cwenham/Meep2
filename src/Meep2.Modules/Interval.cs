using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Scheduling;
using Meep2.SDK.State;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Emits a <see cref="Tick"/> every period, or at the times a schedule names, until stopped or until it has emitted
/// <c>count</c> ticks. In Meeplang: <c>Interval 1m</c>, <c>Interval 500ms count=3</c>, or
/// <c>Interval "07:00 on weekdays"</c> (interval-calendar.md). Ticks are numbered from 1, or from <c>count-start</c>,
/// as in <c>Interval 1s count-start=0</c>.
/// </summary>
/// <remarks>
/// A period ticks straight away, then every period. A schedule waits for the first time it names (Q736), in the
/// daemon's time zone unless <c>zone=</c> names one (Q738). Its last tick's number and time are saved with the
/// pipeline's state. After a restart it carries on the same schedule: <c>missed=one</c> (the default) emits one tick at
/// once for the times it missed, numbered as if none were; <c>skip</c> carries on with the next tick due; <c>all</c>
/// emits every tick missed, at once, up to 1,000 (Q420). A missed time longer ago than <c>missed-within=</c> is skipped
/// (Q737). One that reached its <c>count</c> stays finished (Q508).
/// </remarks>
[Verb("Interval")]
[StateMerges(false)]
[Emits(typeof(Tick))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Interval(IntervalParameters parameters) : ASource, IReconfigurable<IntervalParameters>
{
    // The longest a schedule waits before looking at the clock again, so a machine that slept, or a clock set right
    // after boot, doesn't leave it waiting for a time that has passed. It's also the step a period too long for .NET's
    // timers is waited in.
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    private volatile IntervalParameters _parameters = parameters;
    private volatile PeriodWait? _wait;
    private volatile CancellationTokenSource? _changed;

    /// <inheritdoc/>
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken) =>
        _parameters.Schedule.IsPeriod ? RunPeriodAsync(context, cancellationToken) : RunScheduleAsync(context, cancellationToken);

    private async Task RunPeriodAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var time = context.Time;
        var mark = context.State.Value<IntervalMark>("tick");
        long count;
        if (mark.HasValue)
        {
            // Restarted: carry on from the last tick saved, once the clock can be believed (Q419, Q420).
            await context.State.ClockReady.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (CatchUp(context, mark, _parameters.Schedule.In(TimeZoneInfo.Utc, mark.Value.Last)) is not { } carried)
                return;
            count = carried;
            // Keep the old schedule's phase: the next tick is due a period after the last one was.
            var dueAt = mark.Value.Last + Period;
            var due = dueAt - time.GetUtcNow().UtcDateTime;
            if (due > TimeSpan.Zero)
                await LongTimer.DelayAsync(due, time, LongestWait, cancellationToken).ConfigureAwait(false);
            EmitTick(context, ++count, dueAt);
            mark.Value = new IntervalMark(count, time.GetUtcNow().UtcDateTime);
        }
        else
        {
            count = 1;
            var now = time.GetUtcNow().UtcDateTime;
            EmitTick(context, count, now);
            mark.Value = new IntervalMark(count, now);
        }
        if (count >= _parameters.Count)
            return;

        using var wait = new PeriodWait(Period, time, LongestWait);
        _wait = wait;
        while (true)
        {
            await wait.NextAsync(cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow().UtcDateTime;
            EmitTick(context, ++count, now);
            mark.Value = new IntervalMark(count, now);
            if (count >= _parameters.Count)
                return;
        }
    }

    private TimeSpan Period => _parameters.Schedule.Period!.Value;

    private async Task RunScheduleAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var time = context.Time;
        var mark = context.State.Value<IntervalMark>("tick");
        var anchor = context.State.Value<DateTime>("anchor");
        if (mark.HasValue)
            await context.State.ClockReady.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!anchor.HasValue)
            anchor.Value = time.GetUtcNow().UtcDateTime; // where "every other" counts from without from= (Q740)

        var timetable = TimetableOf(_parameters, context, anchor.Value);
        long count = 0;
        var last = time.GetUtcNow().UtcDateTime;
        if (mark.HasValue)
        {
            if (CatchUp(context, mark, timetable) is not { } carried)
                return;
            count = carried;
            last = mark.Value.Last > last ? mark.Value.Last : last;
        }

        var announce = true;
        while (true)
        {
            using var changed = new CancellationTokenSource();
            _changed = changed;
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, changed.Token);
            var parameters = _parameters;
            if (timetable.Next(last) is not { } next)
            {
                // Past its until=, or no day fits.
                context.Notice(parameters.Schedule.Until is { } until
                    ? $"won't tick again: its last day was {until.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}"
                    : "won't tick again: no day fits its schedule", quotesMessages: false);
                return;
            }
            if (announce)
            {
                // A schedule can be silent for days, which looks like it isn't working: say what it waits for (Q790).
                var now = time.GetUtcNow().UtcDateTime;
                context.Notice($"waits until {timetable.Describe(next, now)} ({Schedule.ZoneName(timetable.Zone)})", quotesMessages: false);
                announce = false;
            }
            try
            {
                // Look at the clock at least once a minute, so a long wait isn't thrown off by sleep or a clock set right.
                for (var now = time.GetUtcNow().UtcDateTime; now < next; now = time.GetUtcNow().UtcDateTime)
                {
                    var wait = next - now;
                    await Task.Delay(wait < LongestWait ? wait : LongestWait, time, either.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Reconfigured (Q746): work out the next time afresh from now, carrying on the count.
                if (!ReferenceEquals(parameters.Schedule, _parameters.Schedule) || !ReferenceEquals(parameters.Zone, _parameters.Zone))
                    timetable = TimetableOf(_parameters, context, anchor.Value);
                var now = time.GetUtcNow().UtcDateTime;
                last = now > last ? now : last;
                if (count >= _parameters.Count)
                    return;
                announce = true;
                continue;
            }
            EmitTick(context, ++count, next);
            mark.Value = new IntervalMark(count, next);
            last = next;
            if (count >= _parameters.Count)
                return;
        }
    }

    private static Timetable TimetableOf(IntervalParameters parameters, ModuleContext context, DateTime anchor) =>
        parameters.Schedule.In(parameters.TimeZone ?? context.Time.LocalTimeZone, anchor, context.WeekStart);

    private void EmitTick(ModuleContext context, long count, DateTime due)
    {
        var current = _parameters;
        var payload = current.Payload?.Resolve(context.Time.GetUtcNow().UtcDateTime);
        context.Emit(new Tick(current.CountStart + count - 1) { Payload = payload, Due = due });
    }

    // After a restart: ticks for the times missed, as missed= says. Returns the count, or null if count= is reached.
    private long? CatchUp(ModuleContext context, StateValue<IntervalMark> mark, Timetable times)
    {
        var parameters = _parameters;
        var (count, last) = mark.Value;
        if (count >= parameters.Count)
            return null; // finished before the restart, and stays finished (Q508)
        var now = context.Time.GetUtcNow().UtcDateTime;
        var missed = times.Count(last, now, parameters.Count is { } most ? most - count : long.MaxValue);
        if (missed == 0)
            return count;
        var lastMissed = times.Skip(last, missed) ?? now;
        var oldest = parameters.MissedWithin is { } within ? now - within : DateTime.MinValue;
        switch (parameters.Missed)
        {
            case IntervalMissed.One when lastMissed >= oldest:
                EmitTick(context, count + missed, lastMissed);
                break;
            case IntervalMissed.All:
                // Those due within missed-within=, the first 1,000 of them.
                var skipped = oldest > last ? times.Count(last, oldest.AddTicks(-1), missed) : 0;
                var emit = Math.Min(missed - skipped, MostMissed);
                var at = times.Skip(last, skipped) ?? last;
                for (var i = 1; i <= emit && times.Next(at) is { } due; i++)
                {
                    at = due;
                    EmitTick(context, count + skipped + i, due);
                }
                if (missed - skipped > MostMissed)
                    context.Notice($"missed {missed - skipped:N0} ticks while it wasn't running, and emitted the first {MostMissed:N0} of them", quotesMessages: false);
                break;
        }
        count += missed;
        mark.Value = new IntervalMark(count, lastMissed);
        return count >= parameters.Count ? null : count;
    }

    // The most missed ticks missed=all emits at once.
    private const int MostMissed = 1000;

    /// <summary>
    /// Takes a new period or schedule, count, count start, payload and zone while it runs, carrying on its count
    /// (Q121, Q746). A new schedule or zone works out its next time afresh from now. A new count it has already reached
    /// ends it at the next tick, and a new count start numbers the ticks after it from there. Changing between a
    /// period and a schedule starts it again.
    /// </summary>
    public bool ParametersChanged(IntervalParameters old, IntervalParameters next)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(next);
        if (old.Schedule.IsPeriod != next.Schedule.IsPeriod)
            return false;
        _parameters = next;
        if (next.Schedule.Period is { } period && period != old.Schedule.Period)
            _wait?.Change(period);
        if (!next.Schedule.IsPeriod)
        {
            try
            {
                _changed?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Between waits: the next wait reads the new parameters.
            }
        }
        return true;
    }
}

/// <summary>Parameters for <see cref="Interval"/>.</summary>
public sealed record IntervalParameters : ICheckedParameters, IDescribedParameters
{
    /// <summary>
    /// How long between ticks, as in <c>5m</c>, or when to tick, as in <c>"07:00 on weekdays"</c> (interval-calendar.md).
    /// </summary>
    [Positional]
    public required Schedule Schedule { get; init; }

    /// <summary>How many ticks to emit before finishing. Without it, Interval runs until stopped.</summary>
    public long? Count
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Count), "The count must be at least 1.");
    }

    /// <summary>
    /// The number of the first tick, such as 0 to match Enumerate's index (Q163). 1 unless set. It doesn't change how
    /// many ticks <see cref="Count"/> emits.
    /// </summary>
    public long CountStart { get; init; } = 1;

    /// <summary>
    /// Text to put in each tick, for telling intervals apart, or a UUID keyword: <c>UUID</c> for a new UUID version 7
    /// in each tick, or <c>UUIDv1</c>, <c>UUIDv4</c>, <c>UUIDv6</c> or <c>UUIDv7</c> for another version.
    /// </summary>
    public IntervalPayload? Payload { get; init; }

    /// <summary>What a restart does about the ticks missed while the pipeline wasn't running (Q420). <see cref="IntervalMissed.One"/> unless set.</summary>
    public IntervalMissed Missed { get; init; }

    /// <summary>
    /// How long ago a missed tick can have been due and still be emitted after a restart, so a pipeline stopped for a
    /// week doesn't turn the lights on at 15:00 on a Sunday when it comes back (Q737). Unset, any can be.
    /// </summary>
    public TimeSpan? MissedWithin
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(MissedWithin), "missed-within must be longer than zero.");
    }

    /// <summary>
    /// The time zone a schedule's times and days are in, such as <c>zone=UTC</c> or <c>zone="Europe/London"</c>
    /// (Q738). The daemon's own zone unless set.
    /// </summary>
    public Zone? Zone { get; init; }

    /// <summary>The zone <see cref="Zone"/> names, or null for the daemon's own.</summary>
    internal TimeZoneInfo? TimeZone => Zone?.Info;

    /// <inheritdoc/>
    public string? WhyNot() => null;

    /// <inheritdoc/>
    public IEnumerable<string> Warnings()
    {
        if (Schedule.IsPeriod && Zone is not null)
            yield return $"zone= only changes a schedule of times, such as \"07:00 on weekdays\"; every {Schedule.Text} ticks the same in any zone.";
    }

    /// <inheritdoc/>
    public string? Summary => Schedule.IsPeriod ? null : Schedule.Summary() + (Zone is null ? "" : $" ({Zone})");

    /// <inheritdoc/>
    public IEnumerable<string> Notes(DescriptionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Schedule.IsPeriod)
            yield break;
        var zone = TimeZone ?? context.Time.LocalTimeZone;
        var now = context.Time.GetUtcNow().UtcDateTime;
        var table = Schedule.In(zone, now, context.WeekStart);
        var next = table.After(now).Take(3).ToList();
        if (next.Count == 0)
        {
            yield return $"It won't tick again in {Schedule.ZoneName(zone)}: {(Schedule.Until is { } until && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone)) > until ? $"its last day was {until.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}" : "no day fits")}.";
            yield break;
        }
        var times = next.Select(t => table.Describe(t, now));
        yield return $"Next: {string.Join(", ", times)} ({Schedule.ZoneName(zone)}{(Zone is null ? ", the daemon's zone" : "")}).";
        if (Schedule.DependsOnWeekStart)
        {
            var start = context.WeekStart;
            var end = (DayOfWeek)(((int)start + 6) % 7);
            yield return $"Which days tick together every {Schedule.Every} weeks depends on where weeks start: here, {start} to {end}" +
                (start == DayOfWeek.Monday ? ". To change it, write week-start under defaults, as in week-start = sunday." : ", as week-start under defaults says.");
        }
        if (Schedule.Every > 1 && Schedule.From is null)
            yield return $"Every {Schedule.Every} {Schedule.Unit.ToString().ToLowerInvariant()}s counts from its first tick after it first starts, so these times count from now. To fix where it counts from, write from and a date in the phrase, as in \"{Schedule.Text} from {now.Year + 1}-01-04\".";
    }
}

/// <summary>
/// The value of Interval's <c>payload=</c>: text to put in each tick, or a UUID made anew for each tick when written
/// as a keyword: <c>UUID</c> (version 7), <c>UUIDv1</c>, <c>UUIDv4</c>, <c>UUIDv6</c> or <c>UUIDv7</c>. Keywords are
/// case-insensitive; any other text, even one that starts with UUID, is put in each tick as written.
/// </summary>
/// <remarks>
/// Versions 2, 3, 5 and 8 can't be chosen this way: version 2 is obsolete, versions 3 and 5 need a namespace and a
/// name, and version 8 is for a layout of the maker's own.
/// </remarks>
public readonly record struct IntervalPayload : IParsable<IntervalPayload>
{
    // 100 ns ticks from 15 October 1582, the Gregorian epoch UUIDs count time from, to 1 January 0001, where DateTime counts from.
    private const long GregorianEpochTicks = 0x01B21DD213814000;

    private readonly string? _text;

    private IntervalPayload(string? text, int version)
    {
        _text = text;
        Version = version;
    }

    /// <summary>The UUID version made for each tick, or 0 when this is text.</summary>
    public int Version { get; }

    /// <summary>The text put in each tick, or null when a UUID is made for each tick.</summary>
    public string? Text => _text;

    /// <summary>Whether a new UUID is made for each tick.</summary>
    public bool IsUuid => Version != 0;

    /// <summary>Reads a UUID keyword as the version it names, and any other text as itself.</summary>
    /// <exception cref="FormatException">The keyword names a UUID version that can't be made from a keyword alone.</exception>
    public static IntervalPayload Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (string.Equals(s, "UUID", StringComparison.OrdinalIgnoreCase))
            return new IntervalPayload(null, 7);
        if (s.Length > 5 && s.StartsWith("UUIDv", StringComparison.OrdinalIgnoreCase) && s[5..].All(char.IsAsciiDigit))
        {
            if (int.TryParse(s.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version is 1 or 4 or 6 or 7)
                return new IntervalPayload(null, version);
            throw new FormatException($"payload={s} isn't a UUID that can be made here. Write UUID (version 7), UUIDv1, UUIDv4, UUIDv6 or UUIDv7.");
        }
        return new IntervalPayload(s, 0);
    }

    /// <inheritdoc/>
    public static bool TryParse(string? s, IFormatProvider? provider, out IntervalPayload result)
    {
        result = default;
        if (s is null)
            return false;
        try
        {
            result = Parse(s, provider);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The text for a tick made at <paramref name="now"/>, in UTC: the text, or a new UUID of the version asked for.</summary>
    internal string Resolve(DateTime now) => IsUuid ? NewUuid(Version, now) : _text ?? "";

    /// <summary>The keyword for a UUID, or the text.</summary>
    public override string ToString() => IsUuid ? (Version == 7 ? "UUID" : $"UUIDv{Version}") : _text ?? "";

    private static string NewUuid(int version, DateTime utc)
    {
        if (version == 4)
            return Guid.NewGuid().ToString();
        Span<byte> bytes = stackalloc byte[16];
        if (version == 7)
        {
            var milliseconds = (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
            BinaryPrimitives.WriteUInt64BigEndian(bytes, milliseconds <= 0 ? 0UL : (ulong)milliseconds << 16);
            RandomNumberGenerator.Fill(bytes[6..]);
            bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        }
        else
        {
            // Versions 1 and 6 share the 60-bit Gregorian timestamp, laid out differently (RFC 9562 §5.1, §5.6).
            var sinceEpoch = utc.Ticks - GregorianEpochTicks;
            var time = sinceEpoch <= 0 ? 0UL : (ulong)sinceEpoch & 0x0FFF_FFFF_FFFF_FFFFUL;
            if (version == 1)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)time);
                BinaryPrimitives.WriteUInt16BigEndian(bytes[4..], (ushort)(time >> 32));
                BinaryPrimitives.WriteUInt16BigEndian(bytes[6..], (ushort)(((time >> 48) & 0x0FFF) | 0x1000));
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)(time >> 28));
                BinaryPrimitives.WriteUInt16BigEndian(bytes[4..], (ushort)((time >> 12) & 0xFFFF));
                BinaryPrimitives.WriteUInt16BigEndian(bytes[6..], (ushort)((time & 0x0FFF) | 0x6000));
            }
            RandomNumberGenerator.Fill(bytes[8..]);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            bytes[10] |= 0x01; // a random node, its multicast bit set so it isn't taken for a MAC address (RFC 9562 §6.10)
        }
        return new Guid(bytes, bigEndian: true).ToString();
    }
}

/// <summary>What <see cref="Interval"/> does about ticks missed while its pipeline wasn't running.</summary>
public enum IntervalMissed
{
    /// <summary>One tick at once, numbered as if none were missed, then on schedule, as <c>anacron</c> does.</summary>
    One,

    /// <summary>Carry on with the next tick due.</summary>
    Skip,

    /// <summary>Every tick missed, at once, up to 1,000.</summary>
    All,
}

/// <summary>Interval's saved state: how many ticks it has counted, and when the last was due, in UTC.</summary>
/// <param name="Count">How many periods it has counted, ticks it skipped included.</param>
/// <param name="Last">When the last tick was due, in UTC.</param>
public readonly record struct IntervalMark(long Count, DateTime Last) : IStateEntry<IntervalMark>
{
    /// <inheritdoc/>
    public static IntervalMark Read(StateReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new(reader.ReadInt64(), reader.ReadUtc() ?? DateTime.UnixEpoch);
    }

    /// <inheritdoc/>
    public void Write(StateWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt64(Count);
        writer.WriteUtc(Last);
    }
}
