using System.Collections.Concurrent;
using Meep2.Codec;
using Meep2.Codec.Machines;
using Meep2.Daemon.Raft;
using Meep2.Modules.Machines;
using Meep2.Runtime.Machines;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Daemon;

/// <summary>
/// A daemon's machines (change-check.md): in its Raft group's log while it's in one, so every member agrees where each
/// is (Q539), and on its own disk, in <c>machines</c> under its Meep folder, when it's in none. The two are kept apart:
/// a daemon's own machines aren't carried into a group it joins, nor a group's left behind when it leaves (Q556).
/// </summary>
/// <remarks>
/// It knows the models this daemon's pipelines run, so that when it leads its group it can move machines for members
/// whose own moves keep being found stale (Q558).
/// </remarks>
internal sealed class DaemonMachines : IMachineStore, IMachineLeader, IDisposable
{
    // Messages go to the leader whole: it's a member of the group, and conditions may read any header.
    private static readonly WriteOptions s_toLeader = WriteOptions.Default with { Redact = new HashSet<string>() };

    private readonly RaftHost raft;
    private readonly LocalMachinesWhenUsed _local;
    private readonly ConcurrentDictionary<string, (MachineModel Model, ModuleContext Context)> _known = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<MachineKey, SemaphoreSlim> _moving = new();

    public DaemonMachines(RaftHost raft, string meepFolder)
    {
        this.raft = raft;
        _local = new LocalMachinesWhenUsed(LocalMachines.For(meepFolder));
        raft.MoveFor = MoveForAsync;
    }

    /// <inheritdoc/>
    public string Describe => raft.InGroupNow ? $"group {raft.GroupId}" : "this daemon";

    /// <inheritdoc/>
    public Exit KeptIn => raft.InGroupNow ? Exit.OtherDaemons : Exit.State;

    /// <summary>The daemon's own machines, opened when first used.</summary>
    /// <exception cref="MachineStoreException">They couldn't be opened; the message says why.</exception>
    public LocalMachines Local => _local.Opened;

    /// <inheritdoc/>
    public MachineRecord? Read(MachineKey key) => raft.InGroupNow ? raft.ReadMachine(key) : Local.Read(key);

    /// <inheritdoc/>
    public ModelDeclared? Declared(string model) => raft.InGroupNow ? raft.DeclaredModel(model) : Local.Declared(model);

    /// <summary>Every machine where this daemon keeps them now.</summary>
    public IReadOnlyList<KeyValuePair<MachineKey, MachineRecord>> All() => raft.InGroupNow ? raft.Machines() : Local.All();

    /// <summary>Each model's name with the model it means, where this daemon keeps its machines now.</summary>
    public IReadOnlyList<KeyValuePair<string, ModelDeclared>> Models() => raft.InGroupNow ? raft.MachineModels() : Local.Models();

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
    public async ValueTask<MachineRecord?> ReadLatestAsync(MachineKey key, CancellationToken cancellationToken)
    {
        if (!raft.InGroupNow)
            return Local.Read(key);
        try
        {
            return await raft.ReadMachineLatestAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DaemonException or TimeoutException)
        {
            throw new MachineStoreException($"group {raft.GroupId} couldn't say where it is now: {e.Message}", e);
        }
    }

    /// <summary>
    /// Forgets a machine, or with no name, every machine of a model, where this daemon keeps them now; gives how many
    /// (<c>meep machines forget</c>, Q561).
    /// </summary>
    /// <exception cref="DaemonException">The group couldn't apply it in time.</exception>
    public async Task<int> ForgetAsync(string model, string? name, CancellationToken cancellationToken) =>
        raft.InGroupNow ? await raft.ForgetMachinesAsync(model, name, cancellationToken).ConfigureAwait(false) : Local.Forget(model, name);

    /// <inheritdoc/>
    public void Learn(MachineModel model, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        _known[model.Hash] = (model, context);
    }

    /// <summary>The model of a name this daemon's pipelines last ran, or null: for tests.</summary>
    internal MachineModel? Learned(string name) => _known.Values.Select(k => k.Model).LastOrDefault(m => m.Name == name);

    /// <inheritdoc/>
    public async ValueTask<MachineOutcome?> AskLeaderAsync(MachineModel model, MachineKey key, Message message, CancellationToken cancellationToken)
    {
        if (!raft.InGroupNow)
            return null;
        var ask = new MachineAsk(0, model.Name, model.Hash, key.Name, PeerMessages.Write([message], s_toLeader));
        var answer = await raft.AskLeaderAsync(ask, cancellationToken).ConfigureAwait(false);
        return answer is { Status: MachineAnswerStatus.Done, Outcome: { } outcome } ? outcome : null;
    }

    // As leader: moves a machine for a member that asked, one move of a machine at a time, from the latest place, so
    // it can't lose to another member's (Q558).
    private async Task<MachineAnswer> MoveForAsync(MachineAsk ask, CancellationToken cancellationToken)
    {
        if (!_known.TryGetValue(ask.Hash, out var known) || known.Model.Name != ask.Model)
            return new MachineAnswer(ask.Id, MachineAnswerStatus.UnknownModel, null, $"this daemon doesn't run that {ask.Model}");
        Message message;
        try
        {
            var read = PeerMessages.Read(ask.Message, CodecLimits.Default, BuildOptions.Default).Messages;
            if (read.Count != 1)
                return new MachineAnswer(ask.Id, MachineAnswerStatus.Failed, null, $"the request held {read.Count} messages, not one");
            message = read[0].Message;
        }
        catch (RecordingFormatException exception)
        {
            return new MachineAnswer(ask.Id, MachineAnswerStatus.Failed, null, $"its message can't be read: {exception.Message}");
        }

        var key = new MachineKey(ask.Model, ask.Name);
        var gate = _moving.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var outcome = await MachineMover.MoveAsync(this, known.Model, key, message, known.Context, known.Context.Time, Change.MaxTries, cancellationToken).ConfigureAwait(false);
            return new MachineAnswer(ask.Id, MachineAnswerStatus.Done, outcome);
        }
        catch (MachineStoreException exception)
        {
            return new MachineAnswer(ask.Id, MachineAnswerStatus.Failed, null, exception.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        raft.MoveFor = null;
        _local.Dispose();
    }
}
