using Meep2.Codec.Machines;
using Meep2.Raft;
using Meep2.SDK.Machines;

namespace Meep2.Daemon.Raft;

/// <summary>
/// The <c>change</c> topic: where every machine of a Raft group is (change-check.md, Q539). A move is a
/// compare-and-set, checked as each member applies it, so all agree whether it took: one that finds the machine has
/// moved since it was worked out changes nothing, and its result says so, for the daemon that proposed it to work the
/// message out again. Only results go in the log, never messages or scripts, so members apply moves without running
/// anything, and only the proposer emits.
/// </summary>
/// <remarks>Applied on the Raft loop; read by pipelines on their own threads, so it locks.</remarks>
internal sealed class RaftMachinesTopic : IRaftTopic
{
    /// <summary>The topic's name.</summary>
    public const string TopicName = "change";

    private readonly MachineTable _table = new();
    private readonly Lock _lock = new();

    public string Name => TopicName;

    /// <summary>Where a machine is, as this member has applied it.</summary>
    public MachineRecord? Read(MachineKey key)
    {
        lock (_lock)
            return _table.Read(key);
    }

    /// <summary>Which model a model's name means, as this member has applied it.</summary>
    public ModelDeclared? Declared(string model)
    {
        lock (_lock)
            return _table.Declared(model);
    }

    /// <summary>Every machine, in order of model and name.</summary>
    public IReadOnlyList<KeyValuePair<MachineKey, MachineRecord>> All()
    {
        lock (_lock)
            return [.. _table.Machines.OrderBy(m => m.Key.Model, StringComparer.Ordinal).ThenBy(m => m.Key.Name, StringComparer.Ordinal)];
    }

    /// <summary>Each model's name, with the model it means now, in order of name.</summary>
    public IReadOnlyList<KeyValuePair<string, ModelDeclared>> Models()
    {
        lock (_lock)
            return [.. _table.Models.OrderBy(m => m.Key, StringComparer.Ordinal)];
    }

    public ReadOnlyMemory<byte> Apply(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_lock)
            return MachineCodec.Execute(_table, entry.Data);
    }

    public byte[] Save()
    {
        lock (_lock)
            return MachineCodec.Save(_table);
    }

    public void Restore(ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
            MachineCodec.Restore(_table, bytes.ToArray());
    }
}
