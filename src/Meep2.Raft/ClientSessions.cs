using System.Buffers.Binary;

namespace Meep2.Raft;

/// <summary>What <see cref="ClientSessions.Check"/> found of a command.</summary>
public enum SessionCheck
{
    /// <summary>Not applied before: apply it.</summary>
    New,

    /// <summary>Applied before: its result is kept, so give that and don't apply it again.</summary>
    Duplicate,

    /// <summary>Applied, answered, and the client said it had the answer: ignore it.</summary>
    Stale,

    /// <summary>The client's session was forgotten, so it can't be told whether this was applied (Q522).</summary>
    Expired,
}

/// <summary>
/// Which commands each client has had applied, and their results, so a command sent again after a timeout or a change of
/// leader isn't applied twice (thesis §6.3, raft.md Q522). Part of the replicated state machine: every member applies
/// the same entries to it, so every member's copy agrees, and it goes into snapshots. Deterministic: nothing in it
/// depends on a clock or the order of a hash table.
/// </summary>
/// <param name="maxClients">How many clients are remembered; the one heard from least recently is forgotten first.</param>
/// <param name="maxResults">How many unacknowledged results each client may have kept.</param>
public sealed class ClientSessions(int maxClients = 1000, int maxResults = 4096)
{
    private readonly Dictionary<Guid, Session> _sessions = [];

    /// <summary>How many clients are remembered.</summary>
    public int Count => _sessions.Count;

    /// <summary>Whether a command with this stamp should be applied; for a duplicate, its result.</summary>
    public SessionCheck Check(ClientStamp stamp, out ReadOnlyMemory<byte> result)
    {
        result = default;
        if (!_sessions.TryGetValue(stamp.Client, out var session))
        {
            // A client's first commands say they've had nothing back yet. One that says otherwise was forgotten.
            return stamp.Acked == 0 ? SessionCheck.New : SessionCheck.Expired;
        }
        if (stamp.Serial <= session.Acked)
            return SessionCheck.Stale;
        if (session.Results.TryGetValue(stamp.Serial, out result))
            return SessionCheck.Duplicate;
        return session.Results.Count >= maxResults ? SessionCheck.Expired : SessionCheck.New;
    }

    /// <summary>Remembers a command applied at <paramref name="index"/>, with its result.</summary>
    public void Record(ClientStamp stamp, long index, ReadOnlyMemory<byte> result)
    {
        if (!_sessions.TryGetValue(stamp.Client, out var session))
        {
            session = _sessions[stamp.Client] = new Session();
            if (_sessions.Count > maxClients)
            {
                var oldest = _sessions.Where(s => s.Key != stamp.Client).MinBy(s => (s.Value.LastIndex, s.Key));
                _sessions.Remove(oldest.Key);
            }
        }
        session.LastIndex = index;
        if (stamp.Acked > session.Acked)
        {
            session.Acked = stamp.Acked;
            foreach (var serial in session.Results.Keys.Where(s => s <= stamp.Acked).ToList())
                session.Results.Remove(serial);
        }
        if (stamp.Serial > session.Acked)
            session.Results[stamp.Serial] = result.ToArray();
    }

    /// <summary>The sessions as bytes, for a snapshot.</summary>
    public byte[] Save()
    {
        using var stream = new MemoryStream();
        var number = new byte[8];
        void Long(long value)
        {
            BinaryPrimitives.WriteInt64BigEndian(number, value);
            stream.Write(number);
        }
        Long(_sessions.Count);
        foreach (var (client, session) in _sessions.OrderBy(s => s.Key))
        {
            stream.Write(client.ToByteArray());
            Long(session.Acked);
            Long(session.LastIndex);
            Long(session.Results.Count);
            foreach (var (serial, result) in session.Results.OrderBy(r => r.Key))
            {
                Long(serial);
                Long(result.Length);
                stream.Write(result.Span);
            }
        }
        return stream.ToArray();
    }

    /// <summary>Replaces the sessions with those from a snapshot.</summary>
    /// <exception cref="FormatException">The bytes aren't sessions.</exception>
    public void Restore(ReadOnlySpan<byte> bytes)
    {
        _sessions.Clear();
        var at = 0;
        long Long(ReadOnlySpan<byte> b)
        {
            if (at + 8 > b.Length)
                throw new FormatException("The client sessions are cut short.");
            var value = BinaryPrimitives.ReadInt64BigEndian(b[at..]);
            at += 8;
            return value;
        }
        var count = Long(bytes);
        for (var i = 0; i < count; i++)
        {
            if (at + 16 > bytes.Length)
                throw new FormatException("The client sessions are cut short.");
            var client = new Guid(bytes.Slice(at, 16));
            at += 16;
            var session = new Session { Acked = Long(bytes), LastIndex = Long(bytes) };
            var results = Long(bytes);
            for (var j = 0; j < results; j++)
            {
                var serial = Long(bytes);
                var length = Long(bytes);
                if (length < 0 || at + length > bytes.Length)
                    throw new FormatException("A client's result is cut short.");
                session.Results[serial] = bytes.Slice(at, (int)length).ToArray();
                at += (int)length;
            }
            _sessions[client] = session;
        }
    }

    private sealed class Session
    {
        public long Acked { get; set; }

        public long LastIndex { get; set; }

        public Dictionary<long, ReadOnlyMemory<byte>> Results { get; } = [];
    }
}
