using Meep2.Daemon.Raft;
using Meep2.Runtime.Machines;
using Meep2.SDK.Machines;

namespace Meep2.Daemon;

/// <summary>
/// A daemon's machines (change-check.md): in its Raft group's log while it's in one, so every member agrees where each
/// is (Q539), and on its own disk, in <c>machines</c> under its Meep folder, when it's in none. The two are kept apart:
/// a daemon's own machines aren't carried into a group it joins, nor a group's left behind when it leaves (Q556).
/// </summary>
internal sealed class DaemonMachines(RaftHost raft, string meepFolder) : IMachineStore, IDisposable
{
    private readonly LocalMachinesWhenUsed _local = new(LocalMachines.For(meepFolder));

    /// <inheritdoc/>
    public string Describe => raft.InGroupNow ? $"group {raft.GroupId}" : "this daemon";

    /// <summary>The daemon's own machines, opened when first used.</summary>
    /// <exception cref="MachineStoreException">They couldn't be opened; the message says why.</exception>
    public LocalMachines Local => _local.Opened;

    /// <inheritdoc/>
    public MachineRecord? Read(MachineKey key) => raft.InGroupNow ? raft.ReadMachine(key) : Local.Read(key);

    /// <inheritdoc/>
    public ModelDeclared? Declared(string model) => raft.InGroupNow ? raft.DeclaredModel(model) : Local.Declared(model);

    /// <summary>Every machine where this daemon keeps them now.</summary>
    public IReadOnlyList<KeyValuePair<MachineKey, MachineRecord>> All() => raft.InGroupNow ? raft.Machines() : Local.All();

    /// <inheritdoc/>
    public async ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken)
    {
        if (!raft.InGroupNow)
            return await Local.MoveAsync(move, cancellationToken).ConfigureAwait(false);
        try
        {
            return await raft.MoveMachineAsync(move, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DaemonException or TimeoutException)
        {
            throw new MachineStoreException($"group {raft.GroupId} didn't take the move: {e.Message}", e);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken)
    {
        if (!raft.InGroupNow)
        {
            await Local.DeclareAsync(model, hash, by, cancellationToken).ConfigureAwait(false);
            return;
        }
        try
        {
            await raft.DeclareModelAsync(model, hash, by, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DaemonException or TimeoutException)
        {
            throw new MachineStoreException($"group {raft.GroupId} didn't take the model {model}: {e.Message}", e);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _local.Dispose();
}
