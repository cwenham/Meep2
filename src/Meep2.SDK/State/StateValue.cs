namespace Meep2.SDK.State;

/// <summary>
/// One value of a module's state that the store saves (state-store.md). Setting it counts as a change; a value changed
/// in place must be marked with <see cref="Changed"/>.
/// </summary>
/// <remarks>
/// It's written and read as a map of one entry with the empty key, so a map and a value of the same name read each
/// other's files, but it keeps its value in a field of its own: a module such as Enumerate sets it for every message.
/// </remarks>
/// <typeparam name="T">The value: a type <see cref="StateWriter.Write{T}"/> knows.</typeparam>
public sealed class StateValue<T> : StateContainer
{
    private T _value = default!;
    private bool _has;
    private bool _changed;

    // When it was last written (UTC ticks), for its time limit and for the file.
    private long _written;

    internal StateValue(ModuleState owner, string name, StateOptions options)
        : base(owner, name, options)
    {
    }

    /// <summary>Whether it holds a value.</summary>
    public bool HasValue => _has;

    /// <summary>Its value, or the type's default if it holds none. Setting it counts as a change.</summary>
    public T Value
    {
        get => _value;
        set
        {
            if (!Tracking)
            {
                // Kept in memory only: nothing else reads it.
                _value = value;
                _has = true;
                return;
            }
            lock (Owner.Sync)
            {
                _value = value;
                _has = true;
                if (Options.Ttl is not null)
                    _written = Owner.Time.GetUtcNow().UtcTicks;
                Mark();
            }
        }
    }

    /// <inheritdoc/>
    public override int Count => _has ? 1 : 0;

    internal override bool HasChanges => _changed;

    internal override Type ValueType => typeof(T);

    public override string Kind => "value";

    /// <summary>Marks a value that changed in place as changed, so the store writes it again.</summary>
    public void Changed()
    {
        if (!Tracking || !_has)
            return;
        lock (Owner.Sync)
            Mark();
    }

    /// <summary>Forgets the value, counting it as a change.</summary>
    public void Clear() => RemoveAll();

    internal override int WriteEntries(StateWriter writer, bool all, long now)
    {
        lock (Owner.Sync)
        {
            ExpireLocked(now);
            var changed = _changed;
            _changed = false;
            if (!(all ? _has : changed))
                return 0;
            writer.BeginEntry();
            StateCodec<string>.Write(writer, "");
            if (!_has)
            {
                writer.WriteNull();
                writer.WriteInt64(now);
                writer.EndEntry();
                Bytes = 0;
                return 1;
            }
            StateCodec<T>.Write(writer, _value);
            if (changed && Options.Ttl is null)
                _written = now;
            writer.WriteInt64(_written == 0 ? now : _written);
            Bytes = writer.EndEntry();
            return 1;
        }
    }

    internal override void ReadEntry(StateReader reader)
    {
        reader.BeginEntry();
        _ = StateCodec<string>.Read(reader);
        if (reader.IsNull)
        {
            reader.Skip();
            reader.EndEntry();
            lock (Owner.Sync)
            {
                _has = false;
                _value = default!;
                Bytes = 0;
            }
            return;
        }
        var value = StateCodec<T>.Read(reader);
        var written = reader.ReadInt64();
        var bytes = reader.EndEntry();
        lock (Owner.Sync)
        {
            _value = value;
            _has = true;
            _written = written;
            Bytes = bytes;
        }
    }

    internal override void RemoveAll()
    {
        lock (Owner.Sync)
        {
            if (_has)
                Mark();
            _has = false;
            _value = default!;
            Bytes = 0;
        }
    }

    internal override void Expire()
    {
        lock (Owner.Sync)
            ExpireLocked(Owner.Time.GetUtcNow().UtcTicks);
    }

    // Forgets the value if it wasn't set within its time limit.
    private void ExpireLocked(long now)
    {
        if (Options.Ttl is not { } ttl || !_has || _written >= now - ttl.Ticks)
            return;
        _has = false;
        _value = default!;
        Bytes = 0;
        Mark();
    }

    private void Mark()
    {
        if (!Tracking || _changed)
            return;
        _changed = true;
        NoteChange();
    }
}
