using System.Collections.Concurrent;
using System.Globalization;
using Meep2.SDK.Hashing;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// Passes a message on only when a value differs from the last one that went through for its key. In Meeplang:
/// <c>Changed msg.Size by msg.Path</c>; <c>Changed by msg.Path</c> compares whole messages, and <c>Changed msg.Size</c>
/// keeps one value for them all. See changed.md.
/// </summary>
/// <remarks>
/// <para>
/// A value is remembered only once everything made from its message has finished without an error, handled or not
/// (Q695), so one whose work failed goes through again the next time it comes. Until then, the same value for the same
/// key doesn't go through twice (Q703). It's remembered as a 64-bit hash (Q702), with the pipeline's state, so it
/// carries on through restarts when that's saved.
/// </para>
/// <para>
/// What goes on is a copy whose parent is the message that came, so what's made from it can be followed without
/// following everything else made from the original. It has a new <c>Id</c>.
/// </para>
/// <para>
/// With <c>per fam.Tick</c>, each message of <c>Tick</c>'s brings the whole set, and when everything made from it has
/// finished, each key remembered that it didn't bring is reported with a <see cref="Gone"/> (Q747). A round in which a
/// message was dropped or expired, or that had an error before it reached here, isn't a whole set, so nothing is
/// reported gone; nor is it for a round that brought nothing at all, as this module never hears of it.
/// </para>
/// </remarks>
[Verb("Changed", Usage = "takes a value and a key, both optional, as in Changed msg.Size by msg.Path")]
[KeepsState]
[Role(VerbRole.Filter)]
[EmitsInput]
[Emits(typeof(Gone))]
[StateMerges(false)]
[Sensitivity(Sensitivity.Benign)]
public sealed class Changed(ChangedParameters parameters) : AInflection<Message>, IReconfigurable<ChangedParameters>, IEmitsByParameters<ChangedParameters>
{
    // The key of every message when there's no by.
    private const string OneKey = "";

    private ChangedParameters _parameters = parameters;
    private RememberedOnFinish<string, ChangedKey>? _known;
    private bool _overLimit;

    // For per: which message each key last came in, counting from 1, and the rounds being gathered and finished. A key
    // remembered from before a restart hasn't come yet, so it's 0.
    private readonly Dictionary<string, long> _came = new(StringComparer.Ordinal);
    private readonly Dictionary<Message, Round> _rounds = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<(Round Round, MessageOutcome Outcome, IDisposable Hold)> _finished = new();
    private long _number;
    private bool _saidNotFrom;

    // A round: what came from one message of the module per names.
    private sealed class Round(Message origin, long start)
    {
        public Message Origin { get; } = origin;

        // The number of the first message it brought. A key that came since then isn't gone, whichever round brought it.
        public long Start { get; } = start;

        // The outcomes of the messages that went on from here.
        public List<Task<MessageOutcome>> Passed { get; } = [];
    }

    /// <summary>Only <c>per</c> makes messages of its own.</summary>
    public static IReadOnlyList<Type>? Emitted(ChangedParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Per is null ? [] : null;
    }

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Known(context); // opened now, so what was saved is found
        return ValueTask.CompletedTask;
    }

    private RememberedOnFinish<string, ChangedKey> Known(ModuleContext context) =>
        _known ??= Open(context);

    private RememberedOnFinish<string, ChangedKey> Open(ModuleContext context)
    {
        var values = context.State.Map<string, ChangedKey>("values", new StateOptions { Shape = _parameters.Shape, Ttl = _parameters.Forget });
        values.Expired = (key, _) => _came.Remove(key);
        return new RememberedOnFinish<string, ChangedKey>(context.State, values);
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        string key;
        long hash;
        try
        {
            key = _parameters.By is { } by ? StableHash.KeyText(by.Evaluate(message)) : OneKey;
            hash = unchecked((long)StableHash.OfValue(_parameters.Value is { } value ? value.Evaluate(message) : message));
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }

        var round = RoundOf(message, context);
        var known = Known(context);
        var now = context.Time.GetUtcNow().UtcDateTime;
        var isKnown = known.TryGetLatest(key, out var latest) && !(_parameters.Forget is { } forget && now - latest.Seen > forget);
        if (isKnown && latest!.Hash == hash)
        {
            Came(key, round);
            // When it was last seen matters only to what forgets a key or says it's gone, so it's kept only for those.
            if (_parameters.Forget is not null || _parameters.Per is not null)
                known.Update(key, latest with { Seen = now });
            return ValueTask.CompletedTask;
        }

        var outcome = context.EmitTracked(message with { });
        round?.Passed.Add(outcome);
        if (isKnown || Room(known, key, context))
        {
            Came(key, round);
            known.Passing(key, new ChangedKey(hash, now, now), outcome);
        }
        return ValueTask.CompletedTask;
    }

    private void Came(string key, Round? round)
    {
        if (round is not null)
            _came[key] = ++_number;
    }

    // Whether there's room to remember another key, saying once if there isn't. Its messages still go through, as
    // nothing says they haven't changed.
    private bool Room(RememberedOnFinish<string, ChangedKey> known, string key, ModuleContext context)
    {
        var limit = _parameters.Limit ?? context.KeyLimit;
        if (known.Count < limit && context.State.Bytes < context.State.Limit)
        {
            _overLimit = false;
            return true;
        }
        if (!_overLimit)
        {
            _overLimit = true;
            context.EmitError(known.Count >= limit
                ? string.Create(CultureInfo.InvariantCulture, $"Changed already remembers {limit:N0} keys, its limit, so it isn't remembering {key}, or any other new key, and passes on every message for them. Set limit= to remember more, or forget= to let old ones go.")
                : string.Create(CultureInfo.InvariantCulture, $"Changed's keys already take {context.State.Bytes:N0} bytes, its limit, so it isn't remembering {key}, or any other new key, and passes on every message for them."));
        }
        return false;
    }

    // The round a message belongs to, or null without per, or if the message didn't come from the module it names.
    private Round? RoundOf(Message message, ModuleContext context)
    {
        if (_parameters.Per is not { } per)
            return null;
        if (per.Of(message) is { } origin)
        {
            if (_rounds.TryGetValue(origin, out var round))
                return round;
            round = new Round(origin, _number + 1);
            if (context.WhenDone(message, origin, outcome => Finished(round, outcome, context)))
            {
                _rounds[origin] = round;
                return round;
            }
        }
        if (!_saidNotFrom)
        {
            _saidNotFrom = true;
            context.Notice($"was given a message that didn't come from {per.Module}, so it can't tell which round it belongs to, and won't say when its key is gone.", quotesMessages: false);
        }
        return null;
    }

    // Everything made from a round's origin has finished. Called on another thread, so it's dealt with at a flush, and
    // the pipeline is held open until then, as this may have been the last thing it was doing.
    private void Finished(Round round, MessageOutcome outcome, ModuleContext context)
    {
        _finished.Enqueue((round, outcome, context.HoldOpen()));
        context.FlushAfter(TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        while (_finished.TryDequeue(out var finished))
        {
            using (finished.Hold)
            {
                _rounds.Remove(finished.Round.Origin);
                if (IsWhole(finished.Round, finished.Outcome))
                    ReportGone(finished.Round, context);
            }
        }
        return ValueTask.CompletedTask;
    }

    // Whether a round brought all it should have. An error from something made of what went on from here doesn't count
    // against it: the set came whole, whatever happened to it afterwards.
    private static bool IsWhole(Round round, MessageOutcome outcome)
    {
        if ((outcome & (MessageOutcome.Dropped | MessageOutcome.Expired | MessageOutcome.Abandoned)) != 0)
            return false;
        return (outcome & MessageOutcome.Errored) == 0
            || round.Passed.Any(passed => !passed.IsCompletedSuccessfully || (passed.Result & MessageOutcome.Errored) != 0);
    }

    private void ReportGone(Round round, ModuleContext context)
    {
        var known = Known(context);
        foreach (var (key, _) in known.Remembered())
        {
            if (_came.GetValueOrDefault(key) >= round.Start || !known.TryGetLatest(key, out var latest))
                continue; // it came, or its last round already said it's gone
            _came.Remove(key);
            known.Removing(key, context.EmitLaterTracked(new Gone { Key = key, LastSeen = latest.Seen, Parents = [round.Origin] }));
        }
    }

    /// <summary>Takes a new <c>limit</c> as it runs. Anything else makes a new instance, which remembers the same unless the value or key changed.</summary>
    public bool ParametersChanged(ChangedParameters old, ChangedParameters next)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(next);
        if (old.Shape != next.Shape || old.Per?.ToString() != next.Per?.ToString() || old.Forget != next.Forget)
            return false;
        _parameters = next;
        _overLimit = false;
        return true;
    }
}

/// <summary>What <see cref="Changed"/> remembers of a key.</summary>
/// <param name="Hash">The hash of the value that last went through (<see cref="StableHash.OfValue"/>).</param>
/// <param name="At">When it went through, in UTC.</param>
/// <param name="Seen">When a message for the key last came, changed or not, in UTC; kept up to date only with <c>forget</c> or <c>per</c>.</param>
internal sealed record ChangedKey(long Hash, DateTime At, DateTime Seen) : IStateEntry<ChangedKey>
{
    public static ChangedKey Read(StateReader reader) => new(reader.ReadInt64(), reader.ReadUtc() ?? default, reader.ReadUtc() ?? default);

    public void Write(StateWriter writer)
    {
        writer.WriteInt64(Hash);
        writer.WriteUtc(At);
        writer.WriteUtc(Seen);
    }
}

/// <summary>Parameters for <see cref="Changed"/>.</summary>
public sealed record ChangedParameters : ICheckedParameters
{
    /// <summary>The value to compare, as in <c>Changed msg.Size</c>. Without it, the whole message, but for its <c>Id</c>, <c>Created</c> and family.</summary>
    [Positional]
    public Computed<object?>? Value { get; init; }

    /// <summary>The key to keep a value for each of, as in <c>by msg.Path</c>. Without it, one value for every message.</summary>
    public Computed<object?>? By { get; init; }

    /// <summary>
    /// The module each of whose messages brings the whole set, as in <c>per fam.Tick</c>, so a key that doesn't come is
    /// reported <see cref="Gone"/> (Q747).
    /// </summary>
    public OriginReference? Per { get; init; }

    /// <summary>How long after its last message to forget a key, without a word. Without it, keys are kept (Q705).</summary>
    public TimeSpan? Forget
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Forget), "forget must be longer than zero.");
    }

    /// <summary>How many keys to remember. Without it, the pipeline's <c>key-limit</c>, 10,000 unless it's set.</summary>
    public int? Limit
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Limit), "limit needs room for at least 1 key.");
    }

    /// <summary>What decides whether saved keys still fit: the value and the key. A change starts afresh.</summary>
    internal string Shape => $"value={Value}; by={By}";

    /// <summary>Needs a key with <c>per</c>.</summary>
    public string? WhyNot() =>
        Per is not null && By is null ? "needs by with per, to say which keys each round brings, as in Changed msg.Revoked by msg.Thumbprint per fam.Tick" : null;
}
