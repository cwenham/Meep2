using Meep2.Codec.Machines;
using Meep2.Raft;
using Meep2.SDK.Machines;

namespace Meep2.Tests.Raft;

/// <summary>
/// A simulated daemon running <c>Change</c>: it reads a machine where it is, as the member it asks has applied the log
/// (so perhaps behind), works out a move, and proposes it as a compare-and-set (Q539). A move the group finds stale
/// comes back as moved, and it reads again and works out another; one whose answer is lost it sends again under the same
/// serial, which the group must not apply twice.
/// </summary>
internal sealed class SimMover(RaftSimulation sim, Guid id)
{
    /// <summary>The model every mover's machines follow.</summary>
    public const string Model = "sim";

    private static readonly string[] Names = ["door", "lamp"];
    private static readonly string[] States = ["s0", "s1", "s2", "s3"];

    private long _serial;
    private long _acked;
    private long _attempt;
    private Pending? _pending;

    private sealed record Pending(long Serial, MachineMove Move, string Via);

    public void Act()
    {
        if (_pending is not null)
            return;
        Work(new MachineKey(Model, Names[sim.Random.Next(Names.Length)]));
    }

    // Reads the machine where some member has it, and proposes a move from there under a new serial.
    private void Work(MachineKey key)
    {
        var via = Pick();
        if (via is null)
        {
            sim.At(200, () => Work(key));
            return;
        }
        var record = via.Change.Read(key);
        var from = record?.Value ?? States[0];
        var to = States.Where(s => s != from).ElementAt(sim.Random.Next(States.Length - 1));
        var move = new MachineMove(key, record?.Version ?? 0, from, to, MachineRecord.NoneRemembered, "h1", RaftSimulation.Guid(sim.Random), new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));
        _pending = new Pending(++_serial, move, via.Id);
        Send(via);
    }

    private SimMember? Pick()
    {
        var up = sim.Machines.Where(m => m.IsUp && m.Node!.Configuration.Contains(m.Id)).ToList();
        if (up.Count == 0)
            return null;
        var leader = up.FirstOrDefault(m => m.Node!.Role == RaftRole.Leader);
        return leader is not null && sim.Random.Next(4) != 0 ? leader : up[sim.Random.Next(up.Count)];
    }

    private void Send(SimMember via)
    {
        var pending = _pending!;
        var attempt = ++_attempt;
        _pending = pending with { Via = via.Id };
        var stamp = new ClientStamp(id, pending.Serial, _acked);
        via.Do(() =>
        {
            var outcome = via.Node!.Propose(Entry.Command(Meep2.Daemon.Raft.RaftMachinesTopic.TopicName, MachineCodec.Move(pending.Move), stamp));
            sim.Note($"mover {id.ToString()[..4]} {pending.Move.Key.Name} v{pending.Move.FromVersion} {pending.Move.From}->{pending.Move.To} serial {pending.Serial} via {via.Id}: {outcome.Outcome} {outcome.Index}");
        });
        sim.At(1000, () => Resend(attempt));
    }

    // No answer: the same move again, under the same serial, through whoever seems to lead now.
    private void Resend(long attempt)
    {
        if (attempt != _attempt || _pending is null)
            return;
        if (Pick() is { } via)
            Send(via);
        else
            sim.At(200, () => Resend(attempt));
    }

    public void Applied(SimMember member, AppliedEntry applied)
    {
        if (applied.Entry.Client is not { } stamp || stamp.Client != id || _pending is not { } pending || stamp.Serial != pending.Serial || member.Id != pending.Via)
            return;
        if (applied.Check == SessionCheck.Stale)
            return;
        var result = MachineCodec.ReadResult(applied.Result)
            ?? throw new SimulationFailure($"move serial {stamp.Serial} of mover {id} was applied at {applied.Entry.Index} without a result");
        _attempt++;
        _acked = Math.Max(_acked, stamp.Serial);
        _pending = null;
        switch (result.Outcome)
        {
            case MoveOutcome.Committed:
                sim.Moves.Acked(pending.Move, result.Version);
                sim.At(sim.Random.Next(20, 400), Act);
                break;
            case MoveOutcome.Moved:
                sim.Moves.Conflicted(member, pending.Move);
                sim.At(sim.Random.Next(1, 20), () => Work(pending.Move.Key));
                break;
            default:
                throw new SimulationFailure($"move {pending.Move.Transition} was refused: {result.Why}");
        }
    }
}

/// <summary>
/// The checks on moves (change-check.md, Q539): every member gives each move the same result; no two moves are committed
/// from the same version of a machine; and a move found stale really was.
/// </summary>
internal sealed class MoveChecker
{
    private readonly Dictionary<long, string> _results = [];
    private readonly Dictionary<(MachineKey, long), Guid> _versions = [];

    /// <summary>Moves acknowledged as committed.</summary>
    public int Committed { get; private set; }

    /// <summary>Moves found stale and worked out again.</summary>
    public int Conflicts { get; private set; }

    public void Applied(SimMember member, AppliedEntry applied)
    {
        if (applied.Check != SessionCheck.New)
            return;
        var result = Convert.ToHexString(applied.Result.Span);
        if (_results.TryGetValue(applied.Entry.Index, out var known) && known != result)
            throw new SimulationFailure($"members disagree on the move at {applied.Entry.Index}: {member.Id} has {result}, another {known}");
        _results[applied.Entry.Index] = result;
    }

    public void Acked(MachineMove move, long version)
    {
        if (version != move.FromVersion + 1)
            throw new SimulationFailure($"move {move.Transition} from version {move.FromVersion} was committed as version {version}");
        if (_versions.TryGetValue((move.Key, version), out var other) && other != move.Transition)
            throw new SimulationFailure($"two moves of {move.Key.Name} were committed as version {version}: {other} and {move.Transition}");
        _versions[(move.Key, version)] = move.Transition;
        Committed++;
    }

    public void Conflicted(SimMember member, MachineMove move)
    {
        Conflicts++;
        if (member.Change.Read(move.Key) is not { } now || now.Version <= move.FromVersion)
            throw new SimulationFailure($"move {move.Transition} of {move.Key.Name} from version {move.FromVersion} was found stale, but {member.Id} has it at {member.Change.Read(move.Key)?.Version ?? 0}");
    }
}
