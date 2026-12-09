using System.Formats.Cbor;
using Meep2.SDK.Machines;

namespace Meep2.Codec.Machines;

/// <summary>
/// Machines' moves and tables as CBOR (change-check.md): what a daemon's machine log, its snapshots, and the Raft
/// group's <c>change</c> topic hold.
/// </summary>
/// <remarks>
/// A command is an array whose first item says what it is: <c>[1, model, name, fromVersion, from, to, {remembered},
/// hash, transition, at]</c> for a move, <c>[2, model, hash, by]</c> for a model declared, <c>[3, model, name|null]</c>
/// for machines forgotten.
/// </remarks>
public static class MachineCodec
{
    private const int MoveKind = 1;
    private const int DeclareKind = 2;
    private const int ForgetKind = 3;
    private const int TableVersion = 1;

    /// <summary>A move, as a command.</summary>
    public static byte[] Move(MachineMove move)
    {
        ArgumentNullException.ThrowIfNull(move);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(10);
        writer.WriteInt32(MoveKind);
        writer.WriteTextString(move.Key.Model);
        writer.WriteTextString(move.Key.Name);
        writer.WriteInt64(move.FromVersion);
        writer.WriteTextString(move.From);
        writer.WriteTextString(move.To);
        WriteRemembered(writer, move.Remembered);
        writer.WriteTextString(move.Hash);
        writer.WriteByteString(move.Transition.ToByteArray());
        writer.WriteInt64(Millis(move.At));
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>A model declared, as a command.</summary>
    public static byte[] Declare(string model, string hash, string by)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(4);
        writer.WriteInt32(DeclareKind);
        writer.WriteTextString(model);
        writer.WriteTextString(hash);
        writer.WriteTextString(by);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>A machine forgotten, or with no name, every machine of a model, as a command.</summary>
    public static byte[] Forget(string model, string? name)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(3);
        writer.WriteInt32(ForgetKind);
        writer.WriteTextString(model);
        if (name is null)
            writer.WriteNull();
        else
            writer.WriteTextString(name);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>
    /// Applies a command to a table, giving what became of a move, or null for any other command. One that can't be
    /// read is skipped, so every member that applies it alike still agrees.
    /// </summary>
    public static MachineCommit? Apply(MachineTable table, ReadOnlyMemory<byte> command)
    {
        ArgumentNullException.ThrowIfNull(table);
        try
        {
            var reader = new CborReader(command, CborConformanceMode.Lax);
            var count = reader.ReadStartArray();
            switch (reader.ReadInt32())
            {
                case MoveKind when count == 10:
                    var key = new MachineKey(reader.ReadTextString(), reader.ReadTextString());
                    var fromVersion = reader.ReadInt64();
                    var from = reader.ReadTextString();
                    var to = reader.ReadTextString();
                    var remembered = ReadRemembered(reader);
                    var hash = reader.ReadTextString();
                    var transition = new Guid(reader.ReadByteString());
                    var at = Time(reader.ReadInt64());
                    return table.Apply(new MachineMove(key, fromVersion, from, to, remembered, hash, transition, at));
                case DeclareKind when count == 4:
                    table.Declare(reader.ReadTextString(), reader.ReadTextString(), reader.ReadTextString());
                    return null;
                case ForgetKind when count == 3:
                    var model = reader.ReadTextString();
                    string? name = null;
                    if (reader.PeekState() == CborReaderState.Null)
                        reader.ReadNull();
                    else
                        name = reader.ReadTextString();
                    table.Forget(model, name);
                    return null;
                default:
                    return null;
            }
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>What became of a move, as a topic's result: <c>[outcome, version, value, why]</c>.</summary>
    public static byte[] Result(MachineCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(3);
        writer.WriteInt32((int)commit.Outcome);
        writer.WriteInt64(commit.Now?.Version ?? 0);
        if (commit.Why is null)
            writer.WriteNull();
        else
            writer.WriteTextString(commit.Why);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>Reads a topic's result: the outcome, the machine's version after it, and why it was refused.</summary>
    public static (MoveOutcome Outcome, long Version, string? Why)? ReadResult(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
            return null;
        try
        {
            var reader = new CborReader(bytes, CborConformanceMode.Lax);
            reader.ReadStartArray();
            var outcome = (MoveOutcome)reader.ReadInt32();
            var version = reader.ReadInt64();
            string? why = null;
            if (reader.PeekState() == CborReaderState.Null)
                reader.ReadNull();
            else
                why = reader.ReadTextString();
            return (outcome, version, why);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A whole table, for a snapshot: machines in order of key, so every member writes the same bytes.</summary>
    public static byte[] Save(MachineTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(3);
        writer.WriteInt32(TableVersion);
        var models = table.Models.OrderBy(m => m.Key, StringComparer.Ordinal).ToList();
        writer.WriteStartArray(models.Count);
        foreach (var (model, declared) in models)
        {
            writer.WriteStartArray(3);
            writer.WriteTextString(model);
            writer.WriteTextString(declared.Hash);
            writer.WriteTextString(declared.By);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        var machines = table.Machines.OrderBy(m => m.Key.Model, StringComparer.Ordinal).ThenBy(m => m.Key.Name, StringComparer.Ordinal).ToList();
        writer.WriteStartArray(machines.Count);
        foreach (var (key, record) in machines)
        {
            writer.WriteStartArray(8);
            writer.WriteTextString(key.Model);
            writer.WriteTextString(key.Name);
            writer.WriteTextString(record.Value);
            WriteRemembered(writer, record.Remembered);
            writer.WriteTextString(record.Hash);
            writer.WriteInt64(record.Version);
            writer.WriteInt64(Millis(record.Changed));
            writer.WriteByteString(record.Transition.ToByteArray());
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>Replaces a table's contents with a snapshot's; an empty snapshot leaves it empty.</summary>
    /// <exception cref="FormatException">The bytes aren't a table.</exception>
    public static void Restore(MachineTable table, ReadOnlyMemory<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(table);
        table.Clear();
        if (bytes.IsEmpty)
            return;
        try
        {
            var reader = new CborReader(bytes, CborConformanceMode.Lax);
            reader.ReadStartArray();
            if (reader.ReadInt32() != TableVersion)
                throw new FormatException("The machines were saved by a newer Meep.");
            var models = reader.ReadStartArray() ?? 0;
            for (var i = 0; i < models; i++)
            {
                reader.ReadStartArray();
                table.Declare(reader.ReadTextString(), reader.ReadTextString(), reader.ReadTextString());
                reader.ReadEndArray();
            }
            reader.ReadEndArray();
            var machines = reader.ReadStartArray() ?? 0;
            for (var i = 0; i < machines; i++)
            {
                reader.ReadStartArray();
                var key = new MachineKey(reader.ReadTextString(), reader.ReadTextString());
                var value = reader.ReadTextString();
                var remembered = ReadRemembered(reader);
                var hash = reader.ReadTextString();
                var version = reader.ReadInt64();
                var changed = Time(reader.ReadInt64());
                var transition = new Guid(reader.ReadByteString());
                reader.ReadEndArray();
                table.Restore(key, new MachineRecord(value, remembered, hash, version, changed, transition));
            }
            reader.ReadEndArray();
            reader.ReadEndArray();
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or ArgumentException)
        {
            table.Clear();
            throw new FormatException($"The machines saved can't be read: {exception.Message}", exception);
        }
    }

    private static void WriteRemembered(CborWriter writer, IReadOnlyDictionary<string, string> remembered)
    {
        writer.WriteStartMap(remembered.Count);
        foreach (var (state, child) in remembered.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            writer.WriteTextString(state);
            writer.WriteTextString(child);
        }
        writer.WriteEndMap();
    }

    private static IReadOnlyDictionary<string, string> ReadRemembered(CborReader reader)
    {
        var count = reader.ReadStartMap() ?? 0;
        if (count == 0)
        {
            reader.ReadEndMap();
            return MachineRecord.NoneRemembered;
        }
        var remembered = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
            remembered[reader.ReadTextString()] = reader.ReadTextString();
        reader.ReadEndMap();
        return remembered;
    }

    private static long Millis(DateTime time) => new DateTimeOffset(DateTime.SpecifyKind(time.ToUniversalTime(), DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static DateTime Time(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime;
}
