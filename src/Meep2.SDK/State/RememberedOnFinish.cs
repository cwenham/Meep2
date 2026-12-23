using System.Diagnostics.CodeAnalysis;
using Meep2.SDK.Modules;

namespace Meep2.SDK.State;

/// <summary>
/// What a module remembers of each thing it has sent on, such as a file's size and time, kept only once the message it
/// sent has finished: <c>Changed</c> and <c>Watch existing=changed</c> use it (changed.md, Q695). A message that failed,
/// or that the pipeline stopped before it was done with, isn't remembered, so the thing it was for is sent again.
/// </summary>
/// <remarks>
/// <para>
/// Send a message with <see cref="ModuleContext.EmitTracked"/> and give its outcome to <see cref="Passing"/>. Until it
/// finishes, <see cref="TryGetLatest"/> gives the value it's for, so the same value isn't sent twice meanwhile; if it
/// doesn't finish as it should, that goes back to what was remembered before (Q703). Only
/// <see cref="MessageOutcome.Completed"/> counts as finished, so an error counts against it, handled or not.
/// </para>
/// <para>It can be used from the store's thread and the module's own at once, as a source's is.</para>
/// </remarks>
/// <typeparam name="TKey">What the things are told apart by.</typeparam>
/// <typeparam name="TValue">What's remembered of each. It shouldn't change in place.</typeparam>
public sealed class RememberedOnFinish<TKey, TValue>
    where TKey : notnull
{
    private readonly ModuleState _state;
    private readonly IStateMap<TKey, TValue> _remembered;
    private readonly Ledger _ledger;

    /// <summary>Remembers in <paramref name="remembered"/>, one of <paramref name="state"/>'s containers.</summary>
    /// <param name="state">The module's state.</param>
    /// <param name="remembered">The container.</param>
    /// <param name="carryOn">
    /// Whether to go on following the messages the module this one replaces sent, when a running pipeline is edited, so
    /// what they're for isn't sent again. Only for values that mean the same to both: not when an edit changes what's
    /// compared.
    /// </param>
    /// <remarks>It takes the state's <see cref="ModuleState.Writing"/>, so what has finished is written at each flush.</remarks>
    public RememberedOnFinish(ModuleState state, IStateMap<TKey, TValue> remembered, bool carryOn = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(remembered);
        _state = state;
        _remembered = remembered;
        _ledger = carryOn && state.Writing?.Target is RememberedOnFinish<TKey, TValue> replaced && ReferenceEquals(replaced._remembered, remembered)
            ? replaced._ledger
            : new Ledger();
        state.Writing = Settle;
    }

    /// <summary>
    /// The latest value for a key: that of the last message sent for it, if it hasn't failed, or else what's
    /// remembered. False if there's none, or the last message was for its removal.
    /// </summary>
    public bool TryGetLatest(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_ledger.Lock)
        {
            if (SettleKey(key) is { } last)
            {
                value = last.Value;
                return !last.Removes;
            }
            return _remembered.TryGetValue(key, out value);
        }
    }

    /// <summary>A message for a key's new value was sent: the value is remembered once it finishes.</summary>
    public void Passing(TKey key, TValue value, Task<MessageOutcome> outcome) => Add(key, value, removes: false, outcome);

    /// <summary>A message saying a key is gone was sent: the key is forgotten once it finishes.</summary>
    public void Removing(TKey key, Task<MessageOutcome> outcome) => Add(key, default, removes: true, outcome);

    /// <summary>Changes the latest value of a key at once, without a message, such as when it was last seen.</summary>
    public void Update(TKey key, TValue value)
    {
        lock (_ledger.Lock)
        {
            if (SettleKey(key) is { } last)
                last.Value = value;
            else
                _remembered.Set(key, value);
        }
    }

    /// <summary>Remembers a value at once, whatever is still being done for the key.</summary>
    public void Remember(TKey key, TValue value)
    {
        lock (_ledger.Lock)
        {
            _ledger.Unfinished.Remove(key);
            _remembered.Set(key, value);
        }
    }

    /// <summary>Forgets a key at once, whatever is still being done for it. Returns whether anything was known of it.</summary>
    public bool Forget(TKey key)
    {
        lock (_ledger.Lock)
        {
            var sent = _ledger.Unfinished.Remove(key);
            return _remembered.Remove(key) || sent;
        }
    }

    /// <summary>How many keys are remembered, or have a message still being done for them.</summary>
    public int Count
    {
        get
        {
            lock (_ledger.Lock)
                return _remembered.Count + _ledger.Unfinished.Keys.Count(key => !_remembered.ContainsKey(key));
        }
    }

    /// <summary>What's remembered now, by key, once what has finished is counted.</summary>
    public IReadOnlyList<KeyValuePair<TKey, TValue>> Remembered()
    {
        lock (_ledger.Lock)
        {
            SettleAll();
            return [.. _remembered];
        }
    }

    /// <summary>Remembers the values whose messages have finished. The store asks for it before it writes the state.</summary>
    public void Settle()
    {
        lock (_ledger.Lock)
            SettleAll();
    }

    private void Add(TKey key, TValue? value, bool removes, Task<MessageOutcome> outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        lock (_ledger.Lock)
        {
            SettleKey(key);
            if (!_ledger.Unfinished.TryGetValue(key, out var unfinished))
                _ledger.Unfinished[key] = unfinished = new Unfinished();
            unfinished.Sent.Add(new Sent(++_ledger.Number, removes, outcome) { Value = value! });
            if (_ledger.Unfinished.Count >= _ledger.SweepAt)
            {
                // Those finished since, which nothing has asked about: looked for now and then, so they don't pile up
                // when there's no store to flush them.
                SettleAll();
                _ledger.SweepAt = Math.Max(64, 2 * _ledger.Unfinished.Count);
            }
        }
        // The outcome comes on another thread, so it's only noted here, and taken at the next flush or question.
        _ = outcome.ContinueWith(_ => _state.Pending(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void SettleAll()
    {
        foreach (var key in _ledger.Unfinished.Keys.ToList())
            SettleKey(key);
    }

    // Takes the outcomes that have come for a key, and gives the last message still being done for it, or null.
    private Sent? SettleKey(TKey key)
    {
        if (!_ledger.Unfinished.TryGetValue(key, out var unfinished))
            return null;

        // Whether each is done is asked once: an outcome can come at any moment, and one that came between two askings
        // would be let go without being taken.
        var done = unfinished.Sent.Where(sent => sent.Outcome.IsCompleted).ToList();
        foreach (var sent in done)
        {
            if (!sent.Outcome.IsCompletedSuccessfully || sent.Outcome.Result != MessageOutcome.Completed || sent.Number < unfinished.Taken)
                continue; // failed, or older than one that finished before it
            unfinished.Taken = sent.Number;
            if (sent.Removes)
                _remembered.Remove(key);
            else
                _remembered.Set(key, sent.Value);
        }
        unfinished.Sent.RemoveAll(done.Contains);
        if (unfinished.Sent.Count > 0)
            return unfinished.Sent[^1].Number > unfinished.Taken ? unfinished.Sent[^1] : null;
        _ledger.Unfinished.Remove(key);
        return null;
    }

    // The messages still being done for every key, shared with the module that takes this one's place.
    private sealed class Ledger
    {
        public Dictionary<TKey, Unfinished> Unfinished { get; } = [];
        public Lock Lock { get; } = new();
        public long Number { get; set; }
        public int SweepAt { get; set; } = 64;
    }

    // The messages still being done for a key, in the order they were sent, and the number of the last that finished.
    private sealed class Unfinished
    {
        public List<Sent> Sent { get; } = [];
        public long Taken { get; set; }
    }

    private sealed class Sent(long number, bool removes, Task<MessageOutcome> outcome)
    {
        public long Number { get; } = number;
        public bool Removes { get; } = removes;
        public Task<MessageOutcome> Outcome { get; } = outcome;
        public required TValue Value { get; set; }
    }
}
