using System.Buffers.Binary;
using System.Text;

namespace Meep2.Raft;

/// <summary>
/// One part of the replicated state machine, which applies committed commands of its topic, as <c>change</c> will for
/// step 5's machines, or <c>note</c> does now (raft.md, "Room for steps 5 and 6"). Every member applies the same commands
/// in the same order, so <see cref="Apply"/> must give the same result from the same state everywhere: no clocks, no
/// random numbers, no order of a hash table.
/// </summary>
public interface IRaftTopic
{
    /// <summary>The topic it applies, as entries name it.</summary>
    string Name { get; }

    /// <summary>Applies a committed command, giving its result for the client that proposed it.</summary>
    ReadOnlyMemory<byte> Apply(Entry entry);

    /// <summary>All its state, for a snapshot.</summary>
    byte[] Save();

    /// <summary>Replaces its state with a snapshot's; nothing, if the snapshot had none for it.</summary>
    void Restore(ReadOnlySpan<byte> bytes);
}

/// <summary>What applying an entry did.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="Check">Whether it was new, or a retry whose first result is given again, and so on.</param>
/// <param name="Result">Its result, from its topic, or the first time it was applied.</param>
public readonly record struct AppliedEntry(Entry Entry, SessionCheck Check, ReadOnlyMemory<byte> Result);

/// <summary>
/// The replicated state machine: committed entries applied in order to the topics that take them, with each client's
/// commands applied once (<see cref="ClientSessions"/>), and saved whole into snapshots and restored from them.
/// </summary>
public sealed class ReplicatedState
{
    private static ReadOnlySpan<byte> Magic => "MRS1"u8;

    private readonly Dictionary<string, IRaftTopic> _topics = new(StringComparer.Ordinal);

    /// <summary>Makes a state machine of these topics.</summary>
    public ReplicatedState(IEnumerable<IRaftTopic> topics, ClientSessions? sessions = null)
    {
        ArgumentNullException.ThrowIfNull(topics);
        foreach (var topic in topics)
            _topics.Add(topic.Name, topic);
        Sessions = sessions ?? new ClientSessions();
    }

    /// <summary>Which clients' commands have been applied.</summary>
    public ClientSessions Sessions { get; }

    /// <summary>The last index applied.</summary>
    public long Index { get; private set; }

    /// <summary>The last applied entry's term.</summary>
    public long Term { get; private set; }

    /// <summary>A topic, by name.</summary>
    public IRaftTopic? Topic(string name) => _topics.GetValueOrDefault(name);

    /// <summary>Applies the next committed entry.</summary>
    /// <exception cref="InvalidOperationException">It isn't the next.</exception>
    public AppliedEntry Apply(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Index != Index + 1)
            throw new InvalidOperationException($"Entry {entry.Index} applied after {Index}: entries are applied in order, without gaps.");
        Index = entry.Index;
        Term = entry.Term;
        if (entry.Kind != EntryKind.Command)
            return new AppliedEntry(entry, SessionCheck.New, default);
        if (entry.Client is { } stamp)
        {
            var check = Sessions.Check(stamp, out var earlier);
            if (check != SessionCheck.New)
                return new AppliedEntry(entry, check, earlier);
        }
        // A topic no member knows of is skipped by all alike, so their states still agree.
        var result = _topics.TryGetValue(entry.Topic, out var topic) ? topic.Apply(entry) : default;
        if (entry.Client is { } applied)
            Sessions.Record(applied, entry.Index, result);
        return new AppliedEntry(entry, SessionCheck.New, result);
    }

    /// <summary>Everything, as a snapshot's data.</summary>
    public byte[] Save()
    {
        using var stream = new MemoryStream();
        stream.Write(Magic);
        WriteBlock(stream, Sessions.Save());
        WriteLong(stream, _topics.Count);
        foreach (var (name, topic) in _topics.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            WriteBlock(stream, Encoding.UTF8.GetBytes(name));
            WriteBlock(stream, topic.Save());
        }
        return stream.ToArray();
    }

    /// <summary>Replaces everything with a snapshot's.</summary>
    /// <exception cref="FormatException">Its data isn't a state machine's.</exception>
    public void Restore(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var bytes = snapshot.Data.Span;
        Index = snapshot.Meta.Index;
        Term = snapshot.Meta.Term;
        if (bytes.IsEmpty)
        {
            Sessions.Restore(new byte[8]); // no sessions
            foreach (var topic in _topics.Values)
                topic.Restore([]);
            return;
        }
        if (!bytes.StartsWith(Magic))
            throw new FormatException("A snapshot's data isn't a Meep state machine's.");
        var at = Magic.Length;
        Sessions.Restore(ReadBlock(bytes, ref at));
        var count = ReadLong(bytes, ref at);
        var restored = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var name = Encoding.UTF8.GetString(ReadBlock(bytes, ref at));
            var data = ReadBlock(bytes, ref at);
            if (_topics.TryGetValue(name, out var topic))
            {
                topic.Restore(data);
                restored.Add(name);
            }
        }
        foreach (var (name, topic) in _topics)
        {
            if (!restored.Contains(name))
                topic.Restore([]);
        }
    }

    private static void WriteLong(Stream stream, long value)
    {
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(number, value);
        stream.Write(number);
    }

    private static void WriteBlock(Stream stream, ReadOnlySpan<byte> bytes)
    {
        WriteLong(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static long ReadLong(ReadOnlySpan<byte> bytes, ref int at)
    {
        if (at + 8 > bytes.Length)
            throw new FormatException("A snapshot's data is cut short.");
        var value = BinaryPrimitives.ReadInt64BigEndian(bytes[at..]);
        at += 8;
        return value;
    }

    private static ReadOnlySpan<byte> ReadBlock(ReadOnlySpan<byte> bytes, ref int at)
    {
        var length = ReadLong(bytes, ref at);
        if (length < 0 || at + length > bytes.Length)
            throw new FormatException("A snapshot's data is cut short.");
        var block = bytes.Slice(at, (int)length);
        at += (int)length;
        return block;
    }
}
