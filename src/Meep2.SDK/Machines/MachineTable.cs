using Meep2.SDK.Messages;

namespace Meep2.SDK.Machines;

/// <summary>
/// Where every machine is, and which model each model's name means now: what a store keeps, and what applies its moves.
/// Applying is deterministic, so every member of a Raft group that applies the same moves in the same order agrees.
/// </summary>
/// <remarks>Not thread-safe: a store applies on one thread at a time.</remarks>
public sealed class MachineTable
{
    private readonly Dictionary<MachineKey, MachineRecord> _machines = [];
    private readonly Dictionary<string, ModelDeclared> _models = new(StringComparer.Ordinal);

    /// <summary>How many machines have moved.</summary>
    public int Count => _machines.Count;

    /// <summary>Every machine that has moved, with where it is.</summary>
    public IEnumerable<KeyValuePair<MachineKey, MachineRecord>> Machines => _machines;

    /// <summary>Each model's name, with the model it means now.</summary>
    public IEnumerable<KeyValuePair<string, ModelDeclared>> Models => _models;

    /// <summary>Where a machine is, or null for one no move has reached.</summary>
    public MachineRecord? Read(MachineKey key) => _machines.GetValueOrDefault(key);

    /// <summary>The model a model's name means now, or null if no one has said.</summary>
    public ModelDeclared? Declared(string model) => _models.GetValueOrDefault(model);

    /// <summary>
    /// Commits a move if the machine is still at the version it was worked out from, and the model it was worked out
    /// under is the one its name means now (Q539, Q540).
    /// </summary>
    public MachineCommit Apply(MachineMove move)
    {
        ArgumentNullException.ThrowIfNull(move);
        _machines.TryGetValue(move.Key, out var now);
        if (_models.TryGetValue(move.Key.Model, out var declared) && declared.Hash != move.Hash)
        {
            return new MachineCommit(MoveOutcome.Refused, now,
                $"{move.Key.Model} was changed by {declared.By}, so this one's model isn't the one in use; load the pipeline again with the same {move.Key.Model}");
        }
        if ((now?.Version ?? 0) != move.FromVersion)
            return new MachineCommit(MoveOutcome.Moved, now);
        var next = new MachineRecord(move.To, move.Remembered, move.Hash, move.FromVersion + 1, move.At, move.Transition)
        {
            Sensitivity = SensitivityLevels.Highest(now?.Sensitivity ?? Sensitivity.Unmarked, move.Sensitivity),
        };
        _machines[move.Key] = next;
        return new MachineCommit(MoveOutcome.Committed, next);
    }

    /// <summary>Says which model a model's name means from now on: the last to say wins (Q550).</summary>
    public void Declare(string model, string hash, string by)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(hash);
        _models[model] = new ModelDeclared(hash, by ?? "");
    }

    /// <summary>Forgets a machine, or with no name, every machine of a model; gives how many it forgot.</summary>
    public int Forget(string model, string? name)
    {
        if (name is not null)
            return _machines.Remove(new MachineKey(model, name)) ? 1 : 0;
        var keys = _machines.Keys.Where(k => k.Model == model).ToList();
        foreach (var key in keys)
            _machines.Remove(key);
        return keys.Count;
    }

    /// <summary>Puts a machine back as it was saved.</summary>
    public void Restore(MachineKey key, MachineRecord record) => _machines[key] = record ?? throw new ArgumentNullException(nameof(record));

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        _machines.Clear();
        _models.Clear();
    }
}

/// <summary>Which model a model's name means: its hash, and who said so.</summary>
/// <param name="Hash">The model's hash.</param>
/// <param name="By">Who said so: a daemon's ID, or a pipeline's name.</param>
public sealed record ModelDeclared(string Hash, string By);
