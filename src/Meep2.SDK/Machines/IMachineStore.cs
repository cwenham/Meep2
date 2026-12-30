using Meep2.SDK.Security;

namespace Meep2.SDK.Machines;

/// <summary>
/// Where machines are kept: in memory, on this daemon's disk, or in a Raft group's log. <c>Change</c> reads a machine,
/// works out its move, and asks the store to commit it only if the machine hasn't moved meanwhile (Q539); <c>Check</c>
/// only reads.
/// </summary>
public interface IMachineStore
{
    /// <summary>What the store is, in words, for errors and <c>meep machines</c>: "memory", "this daemon", "group g1".</summary>
    string Describe { get; }

    /// <summary>
    /// Where what's put in it goes, which decides how sensitive a message may move a machine (sensitivity.md, Q854): what
    /// Meep keeps for itself, unless it's copied to other daemons.
    /// </summary>
    Exit KeptIn => Exit.State;

    /// <summary>Where a machine is, as this store's copy has it, or null for one no move has reached.</summary>
    MachineRecord? Read(MachineKey key);

    /// <summary>
    /// Where a machine is, seeing every move committed before it was asked: in a Raft group, as of an index the leader
    /// confirmed it still leads at, at the cost of a round trip (<c>Check consistency=leader</c>, Q560). A store with
    /// only one copy reads it.
    /// </summary>
    /// <exception cref="MachineStoreException">The group has no leader that could confirm it.</exception>
    ValueTask<MachineRecord?> ReadLatestAsync(MachineKey key, CancellationToken cancellationToken) => ValueTask.FromResult(Read(key));

    /// <summary>The model a model's name means now, as this store's copy has it, or null if no one has said.</summary>
    ModelDeclared? Declared(string model);

    /// <summary>
    /// Commits a move if the machine is still at the version it was worked out from: once this returns
    /// <see cref="MoveOutcome.Committed"/>, the move is saved, and its actions may go out (Q538).
    /// </summary>
    /// <exception cref="MachineStoreException">The store couldn't be reached or couldn't save, as with a group that has no leader.</exception>
    ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken);

    /// <summary>Says which model a model's name means from now on (Q540, Q550).</summary>
    /// <exception cref="MachineStoreException">The store couldn't be reached or couldn't save.</exception>
    ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken);
}

/// <summary>A store couldn't be reached, or couldn't save; the message says why, in words.</summary>
public sealed class MachineStoreException : Exception
{
    /// <summary>Makes one.</summary>
    public MachineStoreException(string message)
        : base(message)
    {
    }

    /// <summary>Makes one with the exception behind it.</summary>
    public MachineStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Machines kept in memory only: those of <c>meep run</c> without <c>--state</c>, and of tests. One is shared by the
/// whole process, so a <c>Check</c> in one pipeline sees what a <c>Change</c> in another did.
/// </summary>
public sealed class MemoryMachines : IMachineStore
{
    private readonly MachineTable _table = new();
    private readonly Lock _lock = new();

    /// <summary>The process's own.</summary>
    public static MemoryMachines Shared { get; } = new();

    /// <inheritdoc/>
    public string Describe => "memory";

    /// <inheritdoc/>
    public MachineRecord? Read(MachineKey key)
    {
        lock (_lock)
            return _table.Read(key);
    }

    /// <inheritdoc/>
    public ModelDeclared? Declared(string model)
    {
        lock (_lock)
            return _table.Declared(model);
    }

    /// <inheritdoc/>
    public ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken)
    {
        lock (_lock)
            return ValueTask.FromResult(_table.Apply(move));
    }

    /// <inheritdoc/>
    public ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken)
    {
        lock (_lock)
            _table.Declare(model, hash, by);
        return ValueTask.CompletedTask;
    }

    /// <summary>Forgets every machine and model, for tests.</summary>
    public void Clear()
    {
        lock (_lock)
            _table.Clear();
    }
}
