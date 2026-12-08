using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Meep2.SDK.State;

/// <summary>
/// A map of a module's state, by key, that the store saves (state-store.md). Setting or removing a key counts as a
/// change; a value changed in place, such as a mutable class's field, must be marked with <see cref="Changed"/>.
/// </summary>
/// <remarks>
/// Use it from the module's own turn: a module that handles messages, while it handles them, flushes or starts; a
/// source, from its own loop. The store writes it on the module's turn, or for a source under a lock, so a source should
/// keep values that don't change in place.
/// </remarks>
/// <typeparam name="TKey">The key: text, a whole number or a GUID.</typeparam>
/// <typeparam name="TValue">The value: a type <see cref="StateWriter.Write{T}"/> knows.</typeparam>
public sealed class StateMap<TKey, TValue> : StateContainer, IReadOnlyDictionary<TKey, TValue>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Slot> _slots = [];
    private readonly HashSet<TKey> _changed = [];
    private Queue<(TKey Key, long Written)>? _ages;
    private int _sinceSweep;

    internal StateMap(ModuleState owner, string name, StateOptions options)
        : base(owner, name, options)
    {
        if (typeof(TKey) != typeof(string) && typeof(TKey) != typeof(long) && typeof(TKey) != typeof(int) && typeof(TKey) != typeof(Guid))
            throw new NotSupportedException($"A state map's key is text, a whole number or a GUID, not {typeof(TKey).Name}.");
        if (StateCodec<TValue>.WhyNot is { } why)
            throw new NotSupportedException(why);
    }

    /// <summary>Called with each entry removed for its age (<see cref="StateOptions.Ttl"/>), on the module's turn.</summary>
    public Action<TKey, TValue>? Expired { get; set; }

    /// <inheritdoc/>
    public override int Count => _slots.Count;

    /// <inheritdoc/>
    public TValue this[TKey key]
    {
        get => _slots[key].Value;
        set => Set(key, value);
    }

    /// <inheritdoc/>
    public IEnumerable<TKey> Keys => _slots.Keys;

    /// <inheritdoc/>
    public IEnumerable<TValue> Values => _slots.Values.Select(slot => slot.Value);

    internal override bool HasChanges => _changed.Count > 0;

    internal override Type ValueType => typeof(TValue);

    /// <inheritdoc/>
    public bool ContainsKey(TKey key) => _slots.ContainsKey(key);

    /// <inheritdoc/>
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (_slots.TryGetValue(key, out var slot))
        {
            value = slot.Value;
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Sets a key's value, counting it as a change.</summary>
    public void Set(TKey key, TValue value)
    {
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out _);
            slot.Value = value;
            if (Options.Ttl is not null)
                Stamp(key, ref slot);
            Mark(key);
        }
    }

    /// <summary>Marks a key whose value changed in place as changed, so the store writes it again. A key not held is ignored.</summary>
    public void Changed(TKey key)
    {
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, key);
            if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref slot))
                return;
            if (Options.Ttl is not null)
                Stamp(key, ref slot);
            Mark(key);
        }
    }

    /// <summary>Removes a key, counting it as a change. Returns whether it was there.</summary>
    public bool Remove(TKey key)
    {
        lock (Owner.Sync)
        {
            if (!_slots.Remove(key, out var slot))
                return false;
            Bytes -= slot.Bytes;
            Mark(key);
            return true;
        }
    }

    /// <summary>Removes every key, counting each as a change.</summary>
    public void Clear() => RemoveAll();

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        foreach (var (key, slot) in _slots)
            yield return new KeyValuePair<TKey, TValue>(key, slot.Value);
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
            _ages?.Clear();
            Bytes = 0;
        }
    }

    internal override int WriteEntries(StateWriter writer, bool all, long now)
    {
        lock (Owner.Sync)
        {
            ExpireLocked(now);
            var written = 0;
            if (all)
            {
                foreach (var key in _slots.Keys.ToList())
                {
                    WriteEntry(writer, key, now, changed: _changed.Contains(key));
                    written++;
                }
            }
            else
            {
                foreach (var key in _changed)
                {
                    WriteEntry(writer, key, now, changed: true);
                    written++;
                }
            }
            _changed.Clear();
            return written;
        }
    }

    // Writes one entry: its value, or nothing if it was removed.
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
        StateCodec<TValue>.Write(writer, slot.Value);
        if (changed && Options.Ttl is null)
            slot.Written = now;
        writer.WriteInt64(slot.Written == 0 ? now : slot.Written);
        var bytes = writer.EndEntry();
        Bytes += bytes - slot.Bytes;
        slot.Bytes = bytes;
    }

    internal override void ReadEntry(StateReader reader)
    {
        reader.BeginEntry();
        var key = StateCodec<TKey>.Read(reader);
        if (reader.IsNull)
        {
            reader.Skip();
            reader.EndEntry();
            lock (Owner.Sync)
            {
                if (_slots.Remove(key, out var gone))
                    Bytes -= gone.Bytes;
            }
            return;
        }
        var value = StateCodec<TValue>.Read(reader);
        var written = reader.ReadInt64();
        var bytes = reader.EndEntry();
        lock (Owner.Sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, key, out _);
            Bytes += bytes - slot.Bytes;
            slot = new Slot { Value = value, Bytes = bytes, Written = written };
            if (Options.Ttl is not null)
                (_ages ??= new()).Enqueue((key, written));
        }
    }

    internal override void Expire()
    {
        lock (Owner.Sync)
            ExpireLocked(Owner.Time.GetUtcNow().UtcTicks);
    }

    // Stamps an entry with when it was written, for its time limit, now rather than at the next flush.
    private void Stamp(TKey key, ref Slot slot)
    {
        slot.Written = Owner.Time.GetUtcNow().UtcTicks;
        (_ages ??= new()).Enqueue((key, slot.Written));
        if (++_sinceSweep >= 256)
        {
            _sinceSweep = 0;
            ExpireLocked(slot.Written);
        }
    }

    // Removes entries not written within the time limit. An entry written again since it was queued is passed by.
    private void ExpireLocked(long now)
    {
        if (Options.Ttl is not { } ttl || _ages is not { } ages)
            return;
        var before = now - ttl.Ticks;
        List<(TKey, TValue)>? expired = null;
        while (ages.TryPeek(out var next) && next.Written < before)
        {
            ages.Dequeue();
            if (_slots.TryGetValue(next.Key, out var slot) && slot.Written == next.Written)
            {
                _slots.Remove(next.Key);
                Bytes -= slot.Bytes;
                Mark(next.Key);
                (expired ??= []).Add((next.Key, slot.Value));
            }
        }
        if (ages.Count > 2 * _slots.Count + 64)
        {
            var live = ages.Where(a => _slots.TryGetValue(a.Key, out var s) && s.Written == a.Written).ToList();
            ages.Clear();
            foreach (var age in live)
                ages.Enqueue(age);
        }
        if (expired is not null && Expired is { } tell)
        {
            foreach (var (key, value) in expired)
                tell(key, value);
        }
    }

    private void Mark(TKey key)
    {
        if (!Tracking)
            return;
        _changed.Add(key);
        NoteChange();
    }

    // A value, what it took to write, and when it was written (UTC ticks), for its time limit and for the file.
    private struct Slot
    {
        public TValue Value;
        public int Bytes;
        public long Written;
    }
}
