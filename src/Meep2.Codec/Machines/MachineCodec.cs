using System.Formats.Cbor;
using Meep2.Codec.State;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;

namespace Meep2.Codec.Machines;

/// <summary>
/// Machines' moves and tables as CBOR (change-check.md): what a daemon's machine log, its snapshots, and the Raft
/// group's <c>change</c> topic hold.
/// </summary>
/// <remarks>
/// A command is an array whose first item says what it is: <c>[1, model, name, fromVersion, from, to, {remembered},
/// hash, transition, at]</c> for a move, with how sensitive its message was after that if anyone said, <c>[2, model, hash, by]</c> for a model declared, <c>[3, model, name|null]</c>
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
        writer.WriteStartArray(move.Sensitivity > Sensitivity.Unmarked ? 11 : 10);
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
        WriteLevel(writer, move.Sensitivity);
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
                case MoveKind when count is 10 or 11:
                    var key = new MachineKey(reader.ReadTextString(), reader.ReadTextString());
                    var fromVersion = reader.ReadInt64();
                    var from = reader.ReadTextString();
                    var to = reader.ReadTextString();
                    var remembered = ReadRemembered(reader);
                    var hash = reader.ReadTextString();
                    var transition = new Guid(reader.ReadByteString());
                    var at = Time(reader.ReadInt64());
                    return table.Apply(new MachineMove(key, fromVersion, from, to, remembered, hash, transition, at) { Sensitivity = ReadLevel(reader, count > 10) });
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
            writer.WriteStartArray(record.Sensitivity > Sensitivity.Unmarked ? 9 : 8);
            writer.WriteTextString(key.Model);
            writer.WriteTextString(key.Name);
            writer.WriteTextString(record.Value);
            WriteRemembered(writer, record.Remembered);
            writer.WriteTextString(record.Hash);
            writer.WriteInt64(record.Version);
            writer.WriteInt64(Millis(record.Changed));
            writer.WriteByteString(record.Transition.ToByteArray());
            WriteLevel(writer, record.Sensitivity);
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
                var items = reader.ReadStartArray();
                var key = new MachineKey(reader.ReadTextString(), reader.ReadTextString());
                var value = reader.ReadTextString();
                var remembered = ReadRemembered(reader);
                var hash = reader.ReadTextString();
                var version = reader.ReadInt64();
                var changed = Time(reader.ReadInt64());
                var transition = new Guid(reader.ReadByteString());
                var level = ReadLevel(reader, items > 8);
                reader.ReadEndArray();
                table.Restore(key, new MachineRecord(value, remembered, hash, version, changed, transition) { Sensitivity = level });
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

    /// <summary>How many machines a <c>Forget</c> command forgot, as a topic's result: <c>[count]</c>.</summary>
    public static byte[] Forgotten(int count)
    {
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(1);
        writer.WriteInt32(count);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>Reads how many a <c>Forget</c> command forgot, or null if the result isn't one.</summary>
    public static int? ReadForgotten(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
            return null;
        try
        {
            var reader = new CborReader(bytes, CborConformanceMode.Lax);
            return reader.ReadStartArray() == 1 ? reader.ReadInt32() : null;
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Applies a command to a table, giving its result as a topic's: what became of a move, how many a <c>Forget</c>
    /// forgot, or nothing for a model declared or a command that can't be read.
    /// </summary>
    public static ReadOnlyMemory<byte> Execute(MachineTable table, ReadOnlyMemory<byte> command)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (IsForget(command, out var model, out var name))
            return Forgotten(table.Forget(model, name));
        return Apply(table, command) is { } commit ? Result(commit) : default;
    }

    private static bool IsForget(ReadOnlyMemory<byte> command, out string model, out string? name)
    {
        model = "";
        name = null;
        try
        {
            var reader = new CborReader(command, CborConformanceMode.Lax);
            if (reader.ReadStartArray() != 3 || reader.ReadInt32() != ForgetKind)
                return false;
            model = reader.ReadTextString();
            if (reader.PeekState() == CborReaderState.Null)
                reader.ReadNull();
            else
                name = reader.ReadTextString();
            return true;
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException)
        {
            return false;
        }
    }

    // ───── Asking the leader (Q558) ─────

    private const int AskKind = 1;
    private const int AnswerKind = 2;

    /// <summary>
    /// A request to a group's leader to move a machine for this daemon: <c>[1, id, model, hash, name, message]</c>, the
    /// message as a frame carries messages.
    /// </summary>
    public static byte[] Ask(MachineAsk ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(6);
        writer.WriteInt32(AskKind);
        writer.WriteInt64(ask.Id);
        writer.WriteTextString(ask.Model);
        writer.WriteTextString(ask.Hash);
        writer.WriteTextString(ask.Name);
        writer.WriteByteString(ask.Message.Span);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>The leader's answer: <c>[2, id, status, outcome|null, why|null]</c>.</summary>
    public static byte[] Answer(MachineAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteStartArray(5);
        writer.WriteInt32(AnswerKind);
        writer.WriteInt64(answer.Id);
        writer.WriteInt32((int)answer.Status);
        if (answer.Outcome is { } outcome)
            WriteOutcome(writer, outcome);
        else
            writer.WriteNull();
        WriteText(writer, answer.Why);
        writer.WriteEndArray();
        return writer.Encode();
    }

    /// <summary>Reads an ask or an answer.</summary>
    /// <exception cref="FormatException">It's neither.</exception>
    public static object ReadAskOrAnswer(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            var reader = new CborReader(bytes, CborConformanceMode.Lax);
            var count = reader.ReadStartArray();
            switch (reader.ReadInt32())
            {
                case AskKind when count == 6:
                    return new MachineAsk(reader.ReadInt64(), reader.ReadTextString(), reader.ReadTextString(), reader.ReadTextString(), reader.ReadByteString());
                case AnswerKind when count == 5:
                    var id = reader.ReadInt64();
                    var status = (MachineAnswerStatus)reader.ReadInt32();
                    var outcome = ReadOutcome(reader);
                    return new MachineAnswer(id, status, outcome, ReadText(reader));
                default:
                    throw new FormatException("It's neither a request to move a machine nor an answer to one.");
            }
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException($"A request to move a machine can't be read: {exception.Message}", exception);
        }
    }

    private static void WriteOutcome(CborWriter writer, MachineOutcome outcome)
    {
        writer.WriteStartArray(7);
        writer.WriteInt32((int)outcome.Kind);
        WriteRecord(writer, outcome.Before);
        WriteRecord(writer, outcome.After);
        WriteText(writer, outcome.Target);
        WriteText(writer, outcome.Named);
        WriteText(writer, outcome.Why);
        if (outcome.Rehomed is { } rehomed)
            WriteOutcome(writer, rehomed);
        else
            writer.WriteNull();
        writer.WriteEndArray();
    }

    private static MachineOutcome? ReadOutcome(CborReader reader)
    {
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
            return null;
        }
        reader.ReadStartArray();
        var kind = (MachineOutcomeKind)reader.ReadInt32();
        var before = ReadRecord(reader);
        var after = ReadRecord(reader);
        var target = ReadText(reader);
        var named = ReadText(reader);
        var why = ReadText(reader);
        var rehomed = ReadOutcome(reader);
        reader.ReadEndArray();
        return new MachineOutcome(kind, before, after, target, named, why) { Rehomed = rehomed };
    }

    private static void WriteRecord(CborWriter writer, MachineRecord? record)
    {
        if (record is null)
        {
            writer.WriteNull();
            return;
        }
        writer.WriteStartArray(record.Sensitivity > Sensitivity.Unmarked ? 7 : 6);
        writer.WriteTextString(record.Value);
        WriteRemembered(writer, record.Remembered);
        writer.WriteTextString(record.Hash);
        writer.WriteInt64(record.Version);
        writer.WriteInt64(Millis(record.Changed));
        writer.WriteByteString(record.Transition.ToByteArray());
        WriteLevel(writer, record.Sensitivity);
        writer.WriteEndArray();
    }

    private static MachineRecord? ReadRecord(CborReader reader)
    {
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
            return null;
        }
        var items = reader.ReadStartArray();
        var record = new MachineRecord(reader.ReadTextString(), ReadRemembered(reader), reader.ReadTextString(), reader.ReadInt64(), Time(reader.ReadInt64()), new Guid(reader.ReadByteString()));
        record = record with { Sensitivity = ReadLevel(reader, items > 6) };
        reader.ReadEndArray();
        return record;
    }

    // How sensitive the messages were, only if anyone said, so the rest take no more room.
    private static void WriteLevel(CborWriter writer, Sensitivity level)
    {
        if (level > Sensitivity.Unmarked)
            writer.WriteInt32((int)level);
    }

    private static Sensitivity ReadLevel(CborReader reader, bool isThere) => isThere ? StateChunks.LevelOf(reader.ReadInt32()) : Sensitivity.Unmarked;

    private static void WriteText(CborWriter writer, string? text)
    {
        if (text is null)
            writer.WriteNull();
        else
            writer.WriteTextString(text);
    }

    private static string? ReadText(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadTextString();
        reader.ReadNull();
        return null;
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

/// <summary>A request to a group's leader to move a machine for the daemon that sent it (Q558).</summary>
/// <param name="Id">The sender's number for it, which the answer carries.</param>
/// <param name="Model">The model's name.</param>
/// <param name="Hash">The model's hash: the leader must run the same.</param>
/// <param name="Name">The machine's name.</param>
/// <param name="Message">The message, as a frame carries messages.</param>
public sealed record MachineAsk(long Id, string Model, string Hash, string Name, ReadOnlyMemory<byte> Message);

/// <summary>The leader's answer to a <see cref="MachineAsk"/>.</summary>
/// <param name="Id">The ask's number.</param>
/// <param name="Status">Whether it made the move, or why not.</param>
/// <param name="Outcome">What became of the message, if it was worked out.</param>
/// <param name="Why">Why it wasn't, in words.</param>
public sealed record MachineAnswer(long Id, MachineAnswerStatus Status, MachineOutcome? Outcome, string? Why = null);

/// <summary>Whether a leader made a move it was asked for.</summary>
public enum MachineAnswerStatus
{
    /// <summary>It worked it out: the outcome says what became of it.</summary>
    Done = 0,

    /// <summary>It doesn't run a model with that hash, so the asker carries on itself.</summary>
    UnknownModel = 1,

    /// <summary>It isn't the leader.</summary>
    NotLeader = 2,

    /// <summary>It couldn't, for the reason given.</summary>
    Failed = 3,
}
