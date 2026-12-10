using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Meep2.SDK.State;

/// <summary>
/// A counter for each key, which every daemon running a merged pipeline adds to, and whose counts merge (merging.md,
/// Q588): each daemon keeps its own part of each counter (<see cref="PnCounter"/>), and a key's value is the sum of
/// every daemon's. Outside a merged pipeline it's a map of numbers like any other.
/// </summary>
/// <remarks>Safe to use from several threads: every change takes the module's state lock, as merging does.</remarks>
/// <typeparam name="TKey">The key: text, a whole number or a GUID.</typeparam>
public sealed class StateCounters<TKey> : StateContainer, IReadOnlyDictionary<TKey, long>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Slot> _slots = [];
    private readonly HashSet<TKey> _changed = [];

    internal StateCounters(ModuleState owner, string name, StateOptions options)
        : base(owner, name, options)
    {
        CheckKey(typeof(TKey));
    }

    /// <summary>
    /// Called when merging changed a key's value, with its value before and after, under the module's state lock: it
    /// must be quick, and mustn't wait on anything that waits on the module's state.
    /// </summary>
    public Action<TKey, long, long>? Merged { get; set; }

    /// <inheritdoc/>
    public override int Count
    {
        get
        {
            lock (Owner.Sync)
                return _slots.Count;
        }
    }

    /// <summary>A key's value, or 0 for a key never counted.</summary>
    public long this[TKey key]
    {
        get
        {
            lock (Owner.Sync)
                return _slots.TryGetValue(key, out var slot) ? slot.Counter.Value : 0;
        }
    }

    /// <inheritdoc/>
    public IEnumerable<TKey> Keys
    {
        get
        {
            lock (Owner.Sync)
                return [.. _slots.Keys];
        }
    }

    /// <inheritdoc/>
    public IEnumerable<long> Values
    {
        get
        {
            lock (Owner.Sync)
                return [.. _slots.Values.Select(s => s.Counter.Value)];
        }
    }

    public override bool Merges => true;

    public override string Kind => "counters";

    internal override bool HasChanges => _changed.Count > 0;

    private protected override IEnumerable<object> EntryKeys() => _slots.Keys.Select(k => (object)k);

    internal override Type ValueType => typeof(long);

    public override int Writers
    {
        get
        {
            lock (Owner.Sync)
                return _slots.Values.SelectMany(s => s.Counter.Parts).Select(p => p.Replica).Distinct(StringComparer.Ordinal).Count();
        }
    }

    /// <inheritdoc/>
    public bool ContainsKey(TKey key)
    {
        lock (Owner.Sync)
            return _slots.ContainsKey(key);
    }

    /// <inheritdoc/>
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out long value)
    {
        lock (Owner.Sync)
        {
            if (_slots.TryGetValue(key, out var slot))
            {
                value = slot.Counter.Value;
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>Each daemon's part of a key's counter, or none for a key never counted.</summary>
    public IReadOnlyList<CounterPart> PartsOf(TKey key)
    {
        lock (Owner.Sync)
            return _slots.TryGetValue(key, out var slot) ? [.. slot.Counter.Parts] : [];
    }

    /// <summary>
    /// Adds <paramref name="amount"/> to a key's counter, as this daemon, or takes it away if it's below zero. Returns
    /// its value after.
    /// </summary>
    public long Add(TKey key, long amount)
    {
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out var existed);
            slot.Counter ??= new PnCounter();
            if (amount == 0)
            {
                if (!existed)
                    _slots.Remove(key);
                return existed ? slot.Counter.Value : 0;
            }
            slot.Counter.Add(Owner.Replica, amount);
            Mark(key);
            return slot.Counter.Value;
        }
    }

    /// <summary>
    /// Brings a key's counter back to zero as far as this daemon has seen: what another daemon added that hasn't been
    /// merged here yet stays, once it is (Q597). Returns what it took away.
    /// </summary>
    public long Reset(TKey key)
    {
        lock (Owner.Sync)
        {
            if (!_slots.TryGetValue(key, out var slot) || slot.Counter.Value == 0)
                return 0;
            var taken = slot.Counter.Value;
            slot.Counter.Reset(Owner.Replica);
            Mark(key);
            return taken;
        }
    }

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<TKey, long>> GetEnumerator()
    {
        List<KeyValuePair<TKey, long>> all;
        lock (Owner.Sync)
            all = [.. _slots.Select(s => new KeyValuePair<TKey, long>(s.Key, s.Value.Counter.Value))];
        return all.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal override void RemoveAll()
    {
        lock (Owner.Sync)
        {
            if (Tracking)
            {
                foreach (var key in _slots.Keys)
                    _changed.Add(key);
                if (_slots.Count > 0)
                    NoteChange();
            }
            _slots.Clear();
            Bytes = 0;
        }
    }

    internal override void Expire()
    {
    }

    internal override int WriteEntries(StateWriter writer, bool all, long now)
    {
        lock (Owner.Sync)
        {
            var written = 0;
            foreach (var key in all ? [.. _slots.Keys] : (IEnumerable<TKey>)_changed)
            {
                WriteEntry(writer, key, now, changed: _changed.Contains(key));
                written++;
            }
            _changed.Clear();
            return written;
        }
    }

    // [key, [[daemon, added, taken], …], when written], or [key, nothing, when] for a key removed by clearing.
    private void WriteEntry(StateWriter writer, TKey key, long now, bool changed)
    {
        writer.BeginEntry();
        StateCodec<TKey>.Write(writer, key);
        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, key);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot))
        {
            writer.WriteNull();
            writer.WriteInt64(now);
            writer.EndEntry();
            return;
        }
        var parts = slot.Counter.Parts;
        writer.StartList(parts.Count);
        foreach (var part in parts)
        {
            writer.StartList(3);
            writer.WriteString(part.Replica);
            writer.WriteInt64(part.Added);
            writer.WriteInt64(part.Taken);
            writer.EndList();
        }
        writer.EndList();
        if (changed || slot.Written == 0)
            slot.Written = now;
        writer.WriteInt64(slot.Written);
        var bytes = writer.EndEntry();
        Bytes += bytes - slot.Bytes;
        slot.Bytes = bytes;
    }

    internal override void ReadEntry(StateReader reader) => Take(reader, merging: false);

    internal override void MergeEntry(StateReader reader) => Take(reader, merging: true);

    // Reads an entry and merges it in: restored state quietly; another daemon's as a change, telling the module.
    private void Take(StateReader reader, bool merging)
    {
        reader.BeginEntry();
        var key = StateCodec<TKey>.Read(reader);
        if (reader.IsNull)
        {
            // Removed by clearing: on restore, gone; from another daemon, nothing (its clearing is its own).
            reader.Skip();
            reader.EndEntry();
            if (!merging)
            {
                lock (Owner.Sync)
                {
                    if (_slots.Remove(key, out var gone))
                        Bytes -= gone.Bytes;
                }
            }
            return;
        }
        var count = reader.StartList();
        var parts = new CounterPart[count];
        for (var i = 0; i < count; i++)
        {
            var fields = reader.StartList();
            var replica = reader.ReadString() ?? "";
            var added = reader.ReadInt64();
            var taken = reader.ReadInt64();
            for (var f = 3; f < fields; f++)
                reader.Skip();
            reader.EndList();
            if (added < 0 || taken < 0)
                throw new FormatException("A counter's part is below zero.");
            parts[i] = new CounterPart(replica, added, taken);
        }
        reader.EndList();
        var written = reader.ReadInt64();
        var bytes = reader.EndEntry();
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out var existed);
            slot.Counter ??= new PnCounter();
            var before = slot.Counter.Value;
            var changed = false;
            foreach (var part in parts)
                changed |= slot.Counter.Merge(part);
            if (!merging)
            {
                Bytes += bytes - slot.Bytes;
                slot.Bytes = bytes;
                slot.Written = Math.Max(slot.Written, written);
                return;
            }
            if (!changed)
            {
                if (!existed)
                    _slots.Remove(key);
                return;
            }
            Mark(key);
            Merged?.Invoke(key, before, slot.Counter.Value);
        }
    }

    private void Mark(TKey key)
    {
        if (!Tracking)
            return;
        _changed.Add(key);
        NoteChange();
    }

    private struct Slot
    {
        public PnCounter Counter;
        public int Bytes;
        public long Written;
    }
}
