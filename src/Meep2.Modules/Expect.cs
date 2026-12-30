using System.Globalization;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// Emits a <see cref="Missing"/> message when a message it expected doesn't come, and a <see cref="Late"/> one when it
/// comes after all. In Meeplang, for a key that goes quiet: <c>Expect by msg.Topic every=15m</c>; for a message that
/// should be followed by another with its key: <c>Expect by msg.OrderId after=Orders within=48h</c>.
/// </summary>
/// <remarks>
/// <para>
/// Expect remembers the last message for each key, but doesn't keep it in flight (expect.md): a heartbeat sent over
/// HTTP gets its reply at once. A <see cref="Missing"/> is made from that message later (<see cref="ModuleContext.EmitLater"/>),
/// so it carries its family and what it's trusted with, but not its leases or deadline. Nothing else Expect receives
/// goes on, except errors, which pass through.
/// </para>
/// <para>
/// The keys it watches are saved with the pipeline's state, each with its last message, so a restart carries on
/// timing them from when they were last seen. One that went missing while the pipeline wasn't running is reported once
/// the restarted pipeline's clock can be believed (Q419). A new <c>by</c> or <c>after</c>, or a change of form, starts
/// afresh. When the pipeline finishes, nothing is reported missing (Q385).
/// </para>
/// </remarks>
[Verb("Expect")]
[KeepsState]
[Emits(typeof(Missing))]
[Emits(typeof(Late))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Expect(ExpectParameters parameters) : AInflection<Message>, IReconfigurable<ExpectParameters>
{
    // The key of every message when there's no by=.
    private const string OneKey = "";

    // How soon a daemon that doesn't own a key looks again at one that's due, in a merged pipeline.
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, Watch> _keys = new(StringComparer.Ordinal);
    private readonly DueQueue<Ticket> _due = new();
    private readonly List<Late> _announcing = [];
    private ExpectParameters _parameters = parameters;

    // The context, once Expect has been started or given a message, for re-timing its keys when its parameters change.
    private ModuleContext? _context;

    // The keys as saved with the pipeline's state, and whether the ones saved before a restart wait to be taken back.
    private IStateMap<string, ExpectedKey>? _saved;
    private bool _restoring;

    // Keys whose saved form is out of date, written into _saved once a flush rather than at every message.
    private readonly List<Watch> _unsaved = [];

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        _context = context;
        if (context.State.IsSaved)
            _restoring = Saved(context).Count > 0; // opened now, so what was saved is found

        TakeBackSaved(context);
        ExpectFromTheStart(context);
        return ValueTask.CompletedTask;
    }

    // The keys as saved, opened with a shape that changes when a new by=, after= or form would start afresh. In a
    // merged pipeline, they're latest values, ranked by the last thing that happened to each key, so they merge with
    // other daemons' (merging.md, Q595): when it was seen, or reported missing. A key only expected so far ranks lowest,
    // so a daemon that starts later, expecting it afresh, doesn't undo another's report and have it reported again.
    private IStateMap<string, ExpectedKey> Saved(ModuleContext context)
    {
        if (_saved is null)
        {
            if (context.State.Merges)
            {
                var latest = context.State.Latest<string, ExpectedKey>("keys", new StateOptions { Shape = _parameters.Shape + "; merged" });
                latest.Rank = static key => Math.Max(key.Seen?.Ticks ?? 0, key.ReportedAt?.Ticks ?? 0);
                latest.Merged = key => MergedIn(key, context);
                _saved = latest;
            }
            else
            {
                _saved = context.State.Map<string, ExpectedKey>("keys", new StateOptions { Shape = _parameters.Shape });
            }
            context.State.Writing = () => WriteUnsaved(context);
        }
        return _saved;
    }

    // Another daemon's record of a key won (merging.md, Q595): take it, and time the key from it. A key that's back
    // after this daemon reported it missing is said to be late here, where its Missing went.
    private void MergedIn(string key, ModuleContext context)
    {
        _keys.TryGetValue(key, out var watch);
        if (_saved is null || !_saved.TryGetValue(key, out var record))
        {
            if (watch is null)
                return;
            var came = watch.Times > 0 && _parameters.Every is null && context.State.Owners.Owns(key) ? LateFor(watch) : null;
            ForgetHere(watch);
            if (watch.Listed && _parameters.Every is not null)
                ExpectFromTheStart(context); // a listed key is never forgotten
            if (came is not null)
                Announce(came, context); // the follow-up came, elsewhere; last, so no later FlushAfter replaces its flush
            return;
        }
        if (watch?.Unsaved == true)
            return; // changed here since: the next flush writes it, and the later of the two wins
        var late = watch is { Times: > 0 } && record.Times == 0 && context.State.Owners.Owns(key) ? LateFor(watch) : null;
        if (watch is null)
        {
            watch = new Watch(key);
            _keys[key] = watch;
        }
        var listed = _parameters.ListedKeys().Contains(key, StringComparer.Ordinal);
        watch.Last = null;
        watch.Saved = record.Last;
        watch.SeenUtc = record.Seen;
        watch.SeenAt = record.Seen is { } seen ? DueQueue<Ticket>.At(context, seen) : null;
        watch.Since = DueQueue<Ticket>.At(context, record.Since);
        watch.Listed = record.Listed && listed;
        watch.Times = record.Times;
        watch.ReportedAt = record.ReportedAt is { } reported ? DueQueue<Ticket>.At(context, reported) : 0;
        watch.MissingSince = record.MissingSince;
        Schedule(watch, context);
        if (late is not null)
            Announce(late with { LastSeen = record.Seen }, context);
    }

    // Takes back the keys saved before a restart, once the clock can be believed, timing each from when it was last seen.
    private void TakeBackSaved(ModuleContext context)
    {
        if (!_restoring || !context.State.ClockReady.IsCompleted)
            return;
        _restoring = false;
        var listed = _parameters.ListedKeys().ToHashSet(StringComparer.Ordinal);
        foreach (var (key, saved) in Saved(context).ToList())
        {
            if (_keys.ContainsKey(key) && _keys[key].SeenAt is not null)
                continue; // seen again before the clock was ready
            if (_keys.TryGetValue(key, out var fresh))
                Forget(fresh);
            if (_keys.Count >= (_parameters.Limit ?? context.KeyLimit))
            {
                Saved(context).Remove(key);
                continue;
            }
            var watch = new Watch(key)
            {
                Saved = saved.Last,
                SeenUtc = saved.Seen,
                SeenAt = saved.Seen is { } seen ? DueQueue<Ticket>.At(context, seen) : null,
                Since = DueQueue<Ticket>.At(context, saved.Since),
                Listed = saved.Listed && listed.Contains(key),
                Times = saved.Times,
                ReportedAt = saved.ReportedAt is { } reported ? DueQueue<Ticket>.At(context, reported) : 0,
                MissingSince = saved.MissingSince,
            };
            _keys[key] = watch;
            Schedule(watch, context);
        }
    }

    // Saves what Expect knows about a key, if the pipeline's state is saved: marks it to be written at the next flush,
    // which takes only its latest.
    private void Save(Watch watch, ModuleContext context)
    {
        if (_saved is null)
            return;
        if (!watch.Unsaved)
        {
            watch.Unsaved = true;
            _unsaved.Add(watch);
        }
        context.State.Pending();
    }

    // At a flush, on Expect's turn: writes each key marked since the last, unless it was forgotten meanwhile.
    private void WriteUnsaved(ModuleContext context)
    {
        if (_saved is not { } saved)
            return;
        foreach (var watch in _unsaved)
        {
            watch.Unsaved = false;
            if (_keys.TryGetValue(watch.Key, out var held) && ReferenceEquals(held, watch))
                saved[watch.Key] = Record(watch, context);
        }
        _unsaved.Clear();
    }

    // What's saved of a key, in UTC. A key seen last has its clock started then, whose time in UTC is known already.
    private static ExpectedKey Record(Watch watch, ModuleContext context)
    {
        var since = watch.SeenAt == watch.Since && watch.SeenUtc is { } seen ? seen : DueQueue<Ticket>.TimeAt(context, watch.Since);
        return new ExpectedKey(
            watch.Last is { } last ? new StateMessage(last) : watch.Saved,
            watch.SeenUtc,
            since,
            watch.Listed,
            watch.Times,
            watch.Times > 0 ? DueQueue<Ticket>.TimeAt(context, watch.ReportedAt) : null,
            watch.MissingSince);
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        _context ??= context;
        TakeBackSaved(context);
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return ValueTask.CompletedTask;
        }

        string? key;
        bool first, stop;
        try
        {
            key = KeyOf(message);
            if (key is null)
                return ValueTask.CompletedTask; // nothing to expect (Q390)
            first = _parameters.After?.Matches(message) == true;
            stop = _parameters.Until?.Evaluate(message) == true;
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }

        _keys.TryGetValue(key, out var watch);
        if (stop)
        {
            if (watch is not null)
                Forget(watch);
        }
        else if (_parameters.Every is not null)
        {
            Seen(watch, key, message, context);
        }
        else if (first)
        {
            Started(watch, key, message, context);
        }
        else if (watch is not null)
        {
            // The follow-up came.
            if (watch.Times > 0 && context.State.Owners.Owns(key))
                context.Emit(LateFor(watch));
            Forget(watch);
        }
        return ValueTask.CompletedTask;
    }

    // A Late found while merging another daemon's keys, which happens on the module's turn but not while it handles a
    // message, so it's emitted at a flush asked for at once.
    private void Announce(Late late, ModuleContext context)
    {
        _announcing.Add(late);
        context.FlushAfter(TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var late in _announcing)
            context.Emit(late);
        _announcing.Clear();

        // A pipeline that's finishing had no chance to see what didn't come (Q385).
        if (context.Finishing)
            return ValueTask.CompletedTask;

        TakeBackSaved(context);
        while (_due.TakeDue(context) is { } ticket)
        {
            var watch = ticket.Watch;
            ticket.Gone = true;
            watch.Ticket = null;
            if (watch.NextMissing <= ticket.Due && context.State.QuietUntil is { } quiet && quiet > context.Time.GetUtcNow().UtcDateTime)
            {
                // Just after a standby takeover (standby-grace, Q576): looked at again when the grace ends, and reported
                // as due when it was, unless it's seen first.
                watch.Ticket = new Ticket(watch, DueQueue<Ticket>.At(context, quiet));
                _due.Add(watch.Ticket, context);
            }
            else if (watch.NextMissing <= ticket.Due && !context.State.Owners.Owns(watch.Key))
            {
                // Another daemon owns it, and reports it (merging.md, Q595): looked at again shortly, in case that
                // daemon can't be reached by then, when this one stands in (Q593).
                watch.Ticket = new Ticket(watch, DueQueue<Ticket>.After(context, DueQueue<Ticket>.Now(context), LookAgain));
                _due.Add(watch.Ticket, context);
            }
            else if (watch.NextMissing <= ticket.Due)
            {
                Report(watch, context);
                Schedule(watch, context);
                Save(watch, context);
            }
            else
            {
                Forget(watch); // forget= has passed
            }
        }
        _due.Compact(_keys.Count);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Takes new times, repeats, limits, <c>until</c> and <c>keys</c>, keeping the keys it watches and timing each again
    /// from when it was last seen (Q386). A new <c>by</c> or <c>after</c>, or a change of form, starts afresh.
    /// </summary>
    public bool ParametersChanged(ExpectParameters old, ExpectParameters next)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(next);
        if (old.By?.ToString() != next.By?.ToString()
            || old.After?.ToString() != next.After?.ToString()
            || old.After?.Condition?.ToString() != next.After?.Condition?.ToString()
            || (old.Every is null) != (next.Every is null))
        {
            return false;
        }

        _parameters = next;
        var listed = next.ListedKeys().ToHashSet(StringComparer.Ordinal);
        foreach (var watch in _keys.Values.ToList())
        {
            if (!watch.Listed || listed.Contains(watch.Key))
                continue;
            watch.Listed = false; // learned like any other from now on, or forgotten if it never came
            if (watch.SeenAt is null)
                Forget(watch);
            else if (_context is { } known)
                Save(watch, known);
        }
        if (_context is { } context)
        {
            _due.Clear();
            foreach (var watch in _keys.Values)
            {
                watch.Ticket = null;
                Schedule(watch, context);
            }
            ExpectFromTheStart(context);
        }
        return true;
    }

    // Starts the clock for the keys expected from the start: those in keys=, or without by=, the one key (Q380).
    private void ExpectFromTheStart(ModuleContext context)
    {
        if (_parameters.Every is null)
            return;
        var now = DueQueue<Ticket>.Now(context);
        foreach (var key in _parameters.ListedKeys())
        {
            if (_keys.TryGetValue(key, out var known))
            {
                known.Listed = true;
                continue;
            }
            var watch = new Watch(key) { Listed = true, Since = now };
            _keys[key] = watch;
            Schedule(watch, context);
            Save(watch, context);
        }
    }

    // The message's key, or null if it has none (Q390).
    private string? KeyOf(Message message)
    {
        if (_parameters.By is not { } by)
            return OneKey;
        var key = Convert.ToString(by.Evaluate(message), CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(key) ? null : key;
    }

    // A message for a key that should keep coming: says it's back if it was missing, and starts its clock again.
    private void Seen(Watch? watch, string key, Message message, ModuleContext context)
    {
        if (watch is null)
        {
            if (!Room(key, context))
                return;
            watch = new Watch(key);
            _keys[key] = watch;
        }
        else if (watch.Times > 0 && context.State.Owners.Owns(key))
        {
            context.Emit(LateFor(watch));
        }
        SeenNow(watch, message, context);
        watch.Times = 0;
        Schedule(watch, context);
        Save(watch, context);
    }

    // A message that should be followed by another with its key. A second one before the follow-up changes nothing (Q378).
    private void Started(Watch? watch, string key, Message message, ModuleContext context)
    {
        if (watch is not null || !Room(key, context))
            return;
        watch = new Watch(key);
        _keys[key] = watch;
        SeenNow(watch, message, context);
        Schedule(watch, context);
        Save(watch, context);
    }

    private static void SeenNow(Watch watch, Message message, ModuleContext context)
    {
        watch.Last = message;
        watch.Saved = null;
        watch.SeenAt = watch.Since = DueQueue<Ticket>.Now(context);
        watch.SeenUtc = context.Time.GetUtcNow().UtcDateTime;
    }

    // Whether there's room for another key; if not, says so with an error made from the message (Q384).
    private bool Room(string key, ModuleContext context)
    {
        var limit = _parameters.Limit ?? context.KeyLimit;
        if (_keys.Count >= limit)
        {
            context.EmitError(string.Create(CultureInfo.InvariantCulture, $"Expect is already watching {limit:N0} keys, its limit, so it isn't watching {key}."));
            return false;
        }
        var bytes = Math.Min(_parameters.LimitBytes ?? long.MaxValue, context.State.Limit);
        if (context.State.Bytes < bytes)
            return true;
        context.EmitError(string.Create(CultureInfo.InvariantCulture, $"Expect's saved keys already take {context.State.Bytes:N0} bytes, its limit, so it isn't watching {key}."));
        return false;
    }

    // Works out when the key is next due to be reported missing, or forgotten, and queues that.
    private void Schedule(Watch watch, ModuleContext context)
    {
        var parameters = _parameters;
        var nextMissing = long.MaxValue;
        if (watch.Times == 0)
            nextMissing = DueQueue<Ticket>.After(context, watch.Since, parameters.Every ?? parameters.Within!.Value);
        else if (parameters.Again is { } again)
            nextMissing = DueQueue<Ticket>.After(context, watch.ReportedAt, again);
        var forgetAt = parameters.Forget is { } forget && !watch.Listed ? DueQueue<Ticket>.After(context, watch.Since, forget) : long.MaxValue;

        watch.NextMissing = nextMissing;
        if (watch.Ticket is { } old)
            old.Gone = true;
        var due = Math.Min(nextMissing, forgetAt);
        watch.Ticket = due == long.MaxValue ? null : new Ticket(watch, due);
        if (watch.Ticket is { } ticket)
            _due.Add(ticket, context);
    }

    private void Report(Watch watch, ModuleContext context)
    {
        watch.Times++;
        var due = DueQueue<Ticket>.TimeAt(context, watch.NextMissing);
        if (watch.Times == 1)
            watch.MissingSince = due;
        watch.ReportedAt = watch.NextMissing;
        if (_parameters.Again is { } again && DueQueue<Ticket>.After(context, watch.ReportedAt, again) < DueQueue<Ticket>.Now(context))
            watch.ReportedAt = DueQueue<Ticket>.Now(context); // one report for all those missed while the pipeline wasn't running
        context.EmitLater(new Missing
        {
            Key = watch.Key,
            LastSeen = watch.SeenUtc,
            Due = due,
            Times = watch.Times,
            Parents = (watch.Last ?? watch.Saved?.Value) is { } last ? [last] : [],
        });
    }

    private static Late LateFor(Watch watch) => new()
    {
        Key = watch.Key,
        LastSeen = watch.SeenUtc,
        MissingSince = watch.MissingSince,
        Times = watch.Times,
    };

    private void Forget(Watch watch)
    {
        _saved?.Remove(watch.Key);
        ForgetHere(watch);
    }

    // Forgets a key without saving that it's gone: it's gone from the saved keys already.
    private void ForgetHere(Watch watch)
    {
        _keys.Remove(watch.Key);
        if (watch.Ticket is { } ticket)
            ticket.Gone = true;
        watch.Ticket = null;
        watch.Unsaved = false;
    }

    // What Expect knows about one key.
    private sealed class Watch(string key)
    {
        public string Key { get; } = key;

        // The last message seen for the key; for a follow-up, the one that started its clock.
        public Message? Last { get; set; }

        // The last message as it was saved before a restart, made only if it's reported: a restored Expect of many keys
        // then opens without making a message for each.
        public StateMessage? Saved { get; set; }

        // Whether it changed since it was last written to the saved keys.
        public bool Unsaved { get; set; }

        // When it was seen, as a timestamp and in UTC; null for a key from keys= never seen.
        public long? SeenAt { get; set; }

        public DateTime? SeenUtc { get; set; }

        // When its clock started: when it was last seen, or when Expect started for a key never seen.
        public long Since { get; set; }

        // Whether keys= names it, so it's expected from the start and never forgotten.
        public bool Listed { get; set; }

        // How many Missing messages have gone out since it was last seen, when the last was due, and when the first was due.
        public int Times { get; set; }

        public long ReportedAt { get; set; }

        public DateTime MissingSince { get; set; }

        // When it's next due to be reported missing; long.MaxValue for never.
        public long NextMissing { get; set; } = long.MaxValue;

        // Its place in the queue of what's due, if it has one.
        public Ticket? Ticket { get; set; }
    }

    // A time something is due for a key. A new one replaces the old, which is marked gone.
    private sealed class Ticket(Watch watch, long due) : Scheduled(due)
    {
        public Watch Watch { get; } = watch;
    }
}

/// <summary>What <see cref="Expect"/> saves for a key, with its times in UTC.</summary>
internal sealed record ExpectedKey(StateMessage? Last, DateTime? Seen, DateTime Since, bool Listed, int Times, DateTime? ReportedAt, DateTime MissingSince)
    : IStateEntry<ExpectedKey>
{
    public static ExpectedKey Read(StateReader reader) => new(
        reader.ReadStateMessage(),
        reader.ReadUtc(),
        reader.ReadUtc() ?? DateTime.UnixEpoch,
        reader.ReadBoolean(),
        reader.ReadInt32(),
        reader.ReadUtc(),
        reader.ReadUtc() ?? default);

    public void Write(StateWriter writer)
    {
        writer.WriteStateMessage(Last);
        writer.WriteUtc(Seen);
        writer.WriteUtc(Since);
        writer.WriteBoolean(Listed);
        writer.WriteInt32(Times);
        writer.WriteUtc(ReportedAt);
        writer.WriteUtc(MissingSince);
    }
}

/// <summary>Parameters for <see cref="Expect"/>.</summary>
public sealed record ExpectParameters : ICheckedParameters
{
    /// <summary>The key messages are expected by. Without it, every message has the same key, expected from the start.</summary>
    public Computed<object?>? By { get; init; }

    /// <summary>For a key that goes quiet: how often a message for each key should come.</summary>
    public TimeSpan? Every
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Every), "every must be longer than zero.");
    }

    /// <summary>
    /// For a follow-up: the module whose messages start the clock (found through their family), as in
    /// <c>after=Orders</c>, or a condition true for them, as in <c>after=msg.Body.Type == "order"</c>. Every other
    /// message with the key is its follow-up.
    /// </summary>
    public ModuleOrCondition? After { get; init; }

    /// <summary>For a follow-up: how long after the first message its follow-up should come.</summary>
    public TimeSpan? Within
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Within), "within must be longer than zero.");
    }

    /// <summary>
    /// Keys to expect from the start, before any message for them has come, separated by commas, as in
    /// <c>keys="bed-1, bed-2, greenhouse"</c>. Only with <c>every</c> and <c>by</c>. They're never forgotten.
    /// </summary>
    public string? Keys { get; init; }

    /// <summary>How often to say a key is still missing, after the first <see cref="Missing"/>. Without it, once per silence.</summary>
    public TimeSpan? Again
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Again), "again must be longer than zero.");
    }

    /// <summary>How long after its last message to forget a key, after any <see cref="Missing"/> it was due. Without it, keys are kept.</summary>
    public TimeSpan? Forget
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Forget), "forget must be longer than zero.");
    }

    /// <summary>A condition that stops a key being expected, for the message it's true for, which emits nothing.</summary>
    public Computed<bool>? Until { get; init; }

    /// <summary>How many keys to watch at once. Without it, the pipeline's <c>key-limit</c>, 10,000 unless it's set.</summary>
    public int? Limit
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Limit), "limit needs room for at least 1 key.");
    }

    /// <summary>
    /// How many bytes its saved keys may take, last messages included, as in <c>limit-bytes=8MB</c>. Without it, the
    /// pipeline's <c>state-memory</c>, 64 MB unless it's set (Q503).
    /// </summary>
    public long? LimitBytes
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(LimitBytes), "limit-bytes must be more than zero.");
    }

    /// <summary>What decides whether saved keys still fit: <c>by</c>, <c>after</c> and the form. A change starts afresh.</summary>
    internal string Shape => $"by={By}; after={After}{(After?.Condition is { } condition ? $" if {condition}" : "")}; {(Every is null ? "follow-up" : "quiet")}";

    /// <summary>The keys expected from the start: those in <see cref="Keys"/>, or the one key when there's no <see cref="By"/>.</summary>
    public IEnumerable<string> ListedKeys()
    {
        if (Every is null)
            return [];
        if (By is null)
            return [""];
        return (Keys ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal);
    }

    /// <summary>Needs <c>every</c>, or <c>after</c> and <c>within</c>, and takes <c>keys</c> only with <c>every</c> and <c>by</c>.</summary>
    public string? WhyNot()
    {
        if (Every is not null && (After is not null || Within is not null))
            return "takes every= for a key that goes quiet, or after= and within= for a follow-up, not both";
        if (Every is null && After is null && Within is null)
            return "needs every=, as in Expect by msg.Topic every=15m, or after= and within=, as in Expect by msg.OrderId after=Orders within=48h";
        if (After is not null && Within is null)
            return "needs within= with after=, as in after=Orders within=48h";
        if (Within is not null && After is null)
            return "needs after= with within=, to say which messages start the clock, as in after=Orders within=48h; for a key that goes quiet, use every=";
        if (Keys is not null && Every is null)
            return "takes keys= only with every=: a follow-up has nothing to follow until its first message comes";
        if (Keys is not null && By is null)
            return "takes keys= only with by: without it, every message has the same key, which is expected from the start";
        return null;
    }
}
