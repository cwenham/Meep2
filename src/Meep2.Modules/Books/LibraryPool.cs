namespace Meep2.Modules.Books;

/// <summary>
/// What's been decompressed from the library's books, kept a while after it was last used in case another
/// <c>Enumerate</c> or lookup wants it, then let go (library-expansion.md, Q730). It holds blocks of items, not whole
/// books, and what's worked out from a whole book, such as the items under each key or a sorted view.
/// </summary>
/// <remarks>
/// Each entry is dropped <see cref="IdleTime"/> after it was last asked for, and the least recently used go first
/// whenever the pool holds more than <see cref="MaxBytes"/>, so a Pi Zero isn't asked to keep a large book. What a
/// module is using right now is safe: it holds its own reference, and the pool only stops keeping it.
/// </remarks>
public sealed class LibraryPool : IDisposable
{
    private readonly Dictionary<object, Entry> _entries = [];
    private readonly Lock _changing = new();
    private readonly TimeProvider _time;
    private ITimer? _sweeper;
    private long _bytes;

    /// <summary>A pool on <paramref name="time"/>'s clock.</summary>
    public LibraryPool(TimeProvider time, TimeSpan idleTime, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        IdleTime = idleTime;
        MaxBytes = maxBytes;
    }

    /// <summary>The pool every book uses: two minutes and 16 MB unless the daemon's settings say otherwise.</summary>
    public static LibraryPool Shared { get; } = new(TimeProvider.System, TimeSpan.FromMinutes(2), 16L << 20);

    /// <summary>How long an entry nothing has asked for is kept (<c>library-idle</c> in the daemon's settings).</summary>
    public TimeSpan IdleTime { get; set; }

    /// <summary>About how many bytes it keeps before letting the least recently used go (<c>library-memory</c>).</summary>
    public long MaxBytes { get; set; }

    /// <summary>How many entries it holds, for tests.</summary>
    public int Count
    {
        get
        {
            lock (_changing)
                return _entries.Count;
        }
    }

    /// <summary>About how many bytes it holds.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>
    /// The value under <paramref name="key"/>, made by <paramref name="make"/> if the pool doesn't hold it, with about
    /// how many bytes it takes. Two callers asking at once may both make it; the first kept wins.
    /// </summary>
    public T Get<T>(object key, Func<(T Value, long Bytes)> make)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(make);
        var now = _time.GetTimestamp();
        lock (_changing)
        {
            if (_entries.TryGetValue(key, out var held))
            {
                held.Used = now;
                return (T)held.Value;
            }
        }
        var (value, bytes) = make();
        lock (_changing)
        {
            if (_entries.TryGetValue(key, out var held))
            {
                held.Used = now;
                return (T)held.Value;
            }
            _entries[key] = new Entry(value, bytes) { Used = now };
            _bytes += bytes;
            TrimToSize(key);
            _sweeper ??= _time.CreateTimer(_ => Sweep(), null, Half(), Half());
        }
        return value;
    }

    /// <summary>Lets go of every entry whose key <paramref name="owns"/> says is its, as a book does when it's dropped.</summary>
    public void Forget(Func<object, bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        lock (_changing)
        {
            foreach (var key in _entries.Keys.Where(owns).ToList())
                Remove(key);
        }
    }

    /// <summary>Lets go of what's been idle for <see cref="IdleTime"/>. The pool's timer calls it; tests may too.</summary>
    public void Sweep()
    {
        var now = _time.GetTimestamp();
        lock (_changing)
        {
            foreach (var (key, entry) in _entries.ToList())
            {
                if (_time.GetElapsedTime(entry.Used, now) >= IdleTime)
                    Remove(key);
            }
            if (_entries.Count == 0)
            {
                _sweeper?.Dispose();
                _sweeper = null;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_changing)
        {
            _sweeper?.Dispose();
            _sweeper = null;
            _entries.Clear();
            _bytes = 0;
        }
    }

    // Over the limit, the least recently used go first, but never what was just made.
    private void TrimToSize(object keep)
    {
        if (_bytes <= MaxBytes)
            return;
        foreach (var (key, _) in _entries.Where(e => !Equals(e.Key, keep)).OrderBy(e => e.Value.Used).ToList())
        {
            Remove(key);
            if (_bytes <= MaxBytes)
                return;
        }
    }

    private void Remove(object key)
    {
        if (_entries.Remove(key, out var entry))
            _bytes -= entry.Bytes;
    }

    private TimeSpan Half() => IdleTime > TimeSpan.FromSeconds(2) ? IdleTime / 2 : TimeSpan.FromSeconds(1);

    private sealed class Entry(object value, long bytes)
    {
        public object Value { get; } = value;

        public long Bytes { get; } = bytes;

        public long Used { get; set; }
    }
}
