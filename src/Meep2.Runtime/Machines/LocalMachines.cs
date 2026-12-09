using System.Globalization;
using Meep2.Codec;
using Meep2.Codec.Machines;
using Meep2.Codec.State;
using Meep2.SDK.Machines;

namespace Meep2.Runtime.Machines;

/// <summary>
/// Machines kept on this machine's disk, for a daemon in no Raft group, or <c>meep run --state</c> (change-check.md):
/// a snapshot of every machine, and a log of each move after it, synced before the move counts as committed, so no
/// action goes out for a move a crash could lose (Q538). The state store's files are used, as Raft's are: a generation
/// is a snapshot written whole and a log after it; a new one starts when the log outgrows its snapshot.
/// </summary>
/// <remarks>
/// <para>
/// One process has the folder at a time; a second is refused with <see cref="StateFolderLockedException"/>.
/// </para>
/// <para>
/// Every move takes a sync of its own: about 1 ms on a Pi's SD card, more on a Mac, whose full sync takes 20 ms or so.
/// Fine for buttons and orders; a machine moved hundreds of times a second would want moves saved in batches.
/// </para>
/// </remarks>
public sealed class LocalMachines : IMachineStore, IDisposable
{
    private const byte TableBlock = 1;
    private const byte CommandBlock = 2;

    private static readonly CodecLimits s_limits = CodecLimits.Default with { MaxBlockBytes = 64 * 1024 * 1024 };

    private readonly string _folder;
    private readonly bool _sync;
    private readonly FileStream _lock;
    private readonly MachineTable _table = new();
    private readonly Lock _writing = new();
    private StateLog _log;
    private int _generation;
    private long _snapshotBytes;
    private bool _disposed;

    private LocalMachines(string folder, bool sync, FileStream lockFile)
    {
        _folder = folder;
        _sync = sync;
        _lock = lockFile;
        _log = null!;
    }

    /// <summary>The folder it keeps its files in.</summary>
    public string Folder => _folder;

    /// <summary>What was found damaged when it opened, and set aside, or null.</summary>
    public string? Damage { get; private set; }

    /// <inheritdoc/>
    public string Describe => "this daemon";

    /// <summary>How many generations it has started, for tests.</summary>
    public int Generation => _generation;

    /// <summary>
    /// Opens the machines kept in a folder, making it if it isn't there. A log damaged in the middle is read up to the
    /// damage and set aside, as the state store does with <c>state-damaged = carry-on</c>.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Another process has it open.</exception>
    /// <exception cref="IOException">It can't be read or made.</exception>
    public static LocalMachines Open(string folder, bool sync = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Meep2.Shared.PrivateFolders.Create(folder);
        var lockFile = StateFolder.Lock(folder);
        var machines = new LocalMachines(folder, sync, lockFile);
        try
        {
            machines.Load();
            return machines;
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <summary>The folder a Meep folder keeps its machines in.</summary>
    public static string For(string meepFolder) => Path.Combine(meepFolder, "machines");

    /// <inheritdoc/>
    public MachineRecord? Read(MachineKey key)
    {
        lock (_writing)
            return _table.Read(key);
    }

    /// <inheritdoc/>
    public ModelDeclared? Declared(string model)
    {
        lock (_writing)
            return _table.Declared(model);
    }

    /// <summary>Every machine, with where it is, in order of model and name.</summary>
    public IReadOnlyList<KeyValuePair<MachineKey, MachineRecord>> All()
    {
        lock (_writing)
            return [.. _table.Machines.OrderBy(m => m.Key.Model, StringComparer.Ordinal).ThenBy(m => m.Key.Name, StringComparer.Ordinal)];
    }

    /// <summary>Each model's name, with the model it means now, in order of name.</summary>
    public IReadOnlyList<KeyValuePair<string, ModelDeclared>> Models()
    {
        lock (_writing)
            return [.. _table.Models.OrderBy(m => m.Key, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    public ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(move);
        lock (_writing)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var commit = _table.Apply(move);
            if (commit.Outcome == MoveOutcome.Committed)
                Write(MachineCodec.Move(move));
            return ValueTask.FromResult(commit);
        }
    }

    /// <inheritdoc/>
    public ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken)
    {
        lock (_writing)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var before = _table.Declared(model);
            if (before?.Hash == hash && before.By == by)
                return ValueTask.CompletedTask;
            _table.Declare(model, hash, by);
            Write(MachineCodec.Declare(model, hash, by));
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Forgets a machine, or with no name, every machine of a model; gives how many.</summary>
    public int Forget(string model, string? name)
    {
        lock (_writing)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var forgotten = _table.Forget(model, name);
            if (forgotten > 0)
                Write(MachineCodec.Forget(model, name));
            return forgotten;
        }
    }

    // Saves a command already applied in memory, then compacts if the log has outgrown its snapshot. A write that fails
    // puts the table back as it's saved, and is given back as the store's own failure.
    private void Write(byte[] command)
    {
        try
        {
            _log.Add(StateFile.Block(CommandBlock, command));
        }
        catch (IOException exception)
        {
            try
            {
                Load();
            }
            catch (IOException)
            {
                // Left as it is; the next write will fail as this one did.
            }
            throw new MachineStoreException($"The machines in {_folder} couldn't be saved: {exception.Message}", exception);
        }
        if (_log.End > Math.Max(1024 * 1024, _snapshotBytes))
        {
            try
            {
                NewGeneration();
            }
            catch (IOException)
            {
                // The log still holds everything; compaction is tried again after the next move.
            }
        }
    }

    // Reads the newest generation: its snapshot, then each command in its log.
    private void Load()
    {
        _log?.Dispose();
        _table.Clear();
        var generations = Generations();
        _generation = generations.LastOrDefault();
        if (_generation == 0)
        {
            _generation = 1;
            WriteGeneration(_generation);
        }

        var snapshot = StateFile.Read(SnapshotPath(_generation), s_limits);
        if (snapshot.Damage is { } damaged || snapshot.Read.Count != 1 || snapshot.Read[0].Kind != TableBlock)
            throw new IOException($"{SnapshotPath(_generation)} is damaged: {snapshot.Damage ?? "it doesn't hold one table of machines"}.");
        try
        {
            MachineCodec.Restore(_table, snapshot.Read[0].Payload);
        }
        catch (FormatException exception)
        {
            throw new IOException($"{SnapshotPath(_generation)} can't be read: {exception.Message}", exception);
        }
        _snapshotBytes = snapshot.Read[0].Payload.Length;

        var logPath = LogPath(_generation);
        long whole = 0;
        if (File.Exists(logPath))
        {
            var blocks = StateFile.Read(logPath, s_limits);
            foreach (var block in blocks.Read.Where(b => b.Kind == CommandBlock))
                MachineCodec.Apply(_table, block.Payload);
            whole = blocks.Whole;
            if (blocks.Damage is { } damage)
            {
                // Keep what was read, set the file aside, and start a generation from it.
                Damage = $"{logPath}: {damage}";
                File.Copy(logPath, logPath + ".damaged", overwrite: true);
                _generation++;
                WriteGeneration(_generation);
                logPath = LogPath(_generation);
                whole = StateFile.Read(logPath, s_limits).Whole;
            }
        }
        _log = StateLog.Open(logPath, whole, _sync);
        DeleteOlder();
    }

    private void NewGeneration()
    {
        var next = _generation + 1;
        WriteGeneration(next);
        var log = StateLog.Open(LogPath(next), StateFile.Read(LogPath(next), s_limits).Whole, _sync);
        _log.Dispose();
        _log = log;
        _generation = next;
        DeleteOlder();
    }

    // Writes a generation from the table: an empty log first, then the snapshot, whose arrival makes it the one read.
    private void WriteGeneration(int generation)
    {
        StateFile.WriteWhole(LogPath(generation), [], _sync);
        var table = MachineCodec.Save(_table);
        StateFile.WriteWhole(SnapshotPath(generation), [StateFile.Block(TableBlock, table)], _sync);
        _snapshotBytes = table.Length;
    }

    private List<int> Generations() =>
        [.. Directory.EnumerateFiles(_folder, "*.snapshot")
            .Select(p => int.TryParse(Path.GetFileNameWithoutExtension(p), NumberStyles.None, CultureInfo.InvariantCulture, out var g) ? g : 0)
            .Where(g => g > 0)
            .Order()];

    private void DeleteOlder()
    {
        foreach (var path in Directory.EnumerateFiles(_folder))
        {
            var name = Path.GetFileName(path);
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0 || !int.TryParse(name[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var g) || name.EndsWith(".damaged", StringComparison.Ordinal))
                continue;
            if (g < _generation || (g > _generation && name.EndsWith(".log", StringComparison.Ordinal)) || name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // Tried again next time.
                }
            }
        }
    }

    private string SnapshotPath(int generation) => Path.Combine(_folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".snapshot");

    private string LogPath(int generation) => Path.Combine(_folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".log");

    /// <summary>Closes its files and lets the folder go.</summary>
    public void Dispose()
    {
        lock (_writing)
        {
            if (_disposed)
                return;
            _disposed = true;
            _log?.Dispose();
            _lock.Dispose();
        }
    }
}
