using System.Globalization;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Raft;

namespace Meep2.Daemon.Raft;

/// <summary>A Raft folder whose files are damaged: Raft stops on this daemon until it leaves the group with --force (Q528).</summary>
internal sealed class RaftDamagedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Raft's own folder, on the state store's machinery (raft.md, "Storage"): a generation is a snapshot, written whole,
/// and a log of blocks after it. Each <see cref="Ready"/> is one write and one sync, its entries and its hard state
/// together, so a member never answers for what it hasn't saved. A batch of entries that starts at or before the end
/// of the log replaces what's after it there, as Raft's truncation does.
/// </summary>
internal sealed class RaftDisk : IDisposable
{
    private const byte HardBlock = 1;
    private const byte EntriesBlock = 2;
    private const byte MetaBlock = 3;
    private const byte DataBlock = 4;

    /// <summary>The most a block of a snapshot's data holds; a bigger snapshot takes several.</summary>
    private const int DataPiece = 1024 * 1024;

    /// <summary>The most a block of entries holds, near enough; a bigger batch takes several.</summary>
    private const int EntriesPiece = 4 * 1024 * 1024;

    private static readonly CodecLimits s_limits = CodecLimits.Default with { MaxBlockBytes = 16 * 1024 * 1024 };

    private readonly string _folder;
    private readonly bool _sync;
    private readonly FileStream _lock;
    private StateLog _log;
    private long _snapshotBytes;

    private RaftDisk(string folder, bool sync, FileStream lockFile, StateLog log, int generation, RaftStart start, long snapshotBytes)
    {
        _folder = folder;
        _sync = sync;
        _lock = lockFile;
        _log = log;
        Generation = generation;
        Start = start;
        Hard = start.HardState;
        _snapshotBytes = snapshotBytes;
    }

    /// <summary>What was on disk when it opened, for the node to start from.</summary>
    public RaftStart Start { get; }

    /// <summary>The term, vote and commit saved last.</summary>
    public HardState Hard { get; private set; }

    /// <summary>The generation written now.</summary>
    public int Generation { get; private set; }

    /// <summary>How long the log of this generation is, in bytes.</summary>
    public long LogBytes => _log.End;

    /// <summary>How big the last snapshot was, in bytes.</summary>
    public long SnapshotBytes => _snapshotBytes;

    /// <summary>How many syncs it has done, for measuring.</summary>
    public long Syncs { get; private set; }

    /// <summary>
    /// Whether the log has outgrown its snapshot, as the store's rule has it (Q523): bigger than the snapshot and
    /// than 1 MB.
    /// </summary>
    public bool WantsCompaction => _log.End > Math.Max(1024 * 1024, _snapshotBytes);

    /// <summary>Whether a folder holds a group's files.</summary>
    public static bool Exists(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.snapshot").Any();

    /// <summary>Opens a group's folder, locking it, and reads what it holds.</summary>
    /// <exception cref="RaftDamagedException">Its files are damaged.</exception>
    /// <exception cref="StateFolderLockedException">Another process has it open.</exception>
    /// <exception cref="InvalidOperationException">It holds no group.</exception>
    public static RaftDisk Open(string folder, bool sync)
    {
        var lockFile = StateFolder.Lock(folder);
        try
        {
            var generation = Generations(folder).LastOrDefault();
            if (generation == 0)
                throw new InvalidOperationException($"{folder} holds no Raft group.");
            var (meta, hard, data) = ReadSnapshot(SnapshotPath(folder, generation));
            var entries = new List<Entry>();
            var logPath = LogPath(folder, generation);
            long whole = 0;
            if (File.Exists(logPath))
            {
                var blocks = StateFile.Read(logPath, s_limits);
                if (blocks.Damage is { } damage)
                    throw new RaftDamagedException($"{logPath} is damaged: {damage}.");
                whole = blocks.Whole;
                foreach (var block in blocks.Read)
                {
                    switch (block.Kind)
                    {
                        case HardBlock:
                            hard = RaftWire.ReadHardState(block.Payload);
                            break;
                        case EntriesBlock:
                            Replace(entries, RaftWire.ReadEntries(block.Payload), meta.Index);
                            break;
                        default:
                            throw new RaftDamagedException($"{logPath} has a block of kind {block.Kind}, which a Raft log doesn't.");
                    }
                }
            }
            var log = StateLog.Open(logPath, whole, sync);
            // The commit index saved may be past what's left, if the log's end was lost: it can't be, since entries
            // and hard state are saved in one write, but a member's commit is only ever a hint, so hold it in.
            var last = entries.Count > 0 ? entries[^1].Index : meta.Index;
            hard = hard with { Commit = Math.Clamp(hard.Commit, meta.Index, last) };
            DeleteOlder(folder, generation);
            return new RaftDisk(folder, sync, lockFile, log, generation, new RaftStart(hard, new Snapshot(meta, data), entries), data.Length);
        }
        catch (RecordingFormatException exception)
        {
            lockFile.Dispose();
            throw new RaftDamagedException($"{folder} can't be read: {exception.Message}", exception);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <summary>Makes a group's folder for a member starting from <paramref name="start"/>, and opens it.</summary>
    /// <exception cref="InvalidOperationException">It holds a group already.</exception>
    public static RaftDisk Create(string folder, RaftStart start, bool sync)
    {
        ArgumentNullException.ThrowIfNull(start);
        Meep2.Shared.PrivateFolders.Create(folder);
        using (StateFolder.Lock(folder))
        {
            if (Generations(folder).Count > 0)
                throw new InvalidOperationException($"{folder} holds a Raft group already.");
            WriteGeneration(folder, 1, start.Snapshot, start.HardState, start.Entries, sync);
        }
        return Open(folder, sync);
    }

    /// <summary>
    /// Saves what a <see cref="Ready"/> asks to: a snapshot that came from the leader starts a new generation; entries
    /// and the hard state go on the log, in one write, synced if <see cref="Ready.MustSync"/> says so.
    /// </summary>
    public void Save(Ready ready)
    {
        ArgumentNullException.ThrowIfNull(ready);
        if (ready.HardState is { } changed)
            Hard = changed;
        if (ready.Snapshot is { } snapshot)
        {
            // What the log had is all before the snapshot, or not to be kept: the new generation starts with nothing
            // after it but what this Ready brings.
            NewGeneration(snapshot, ready.Entries);
            return;
        }
        var blocks = new List<byte[]>();
        foreach (var piece in Pieces(ready.Entries))
            blocks.Add(StateFile.Block(EntriesBlock, RaftWire.WriteEntries(piece)));
        if (ready.HardState is { } state)
            blocks.Add(StateFile.Block(HardBlock, RaftWire.WriteHardState(state)));
        if (blocks.Count == 0)
            return;
        // A change of commit index alone needn't be synced: a member that loses it learns it again from the leader.
        _log.Add(blocks, ready.MustSync);
        if (ready.MustSync)
            Syncs++;
    }

    /// <summary>
    /// Starts a new generation from a snapshot the host has just written, with the entries after it that have been
    /// saved, and lets the old one go.
    /// </summary>
    public void NewGeneration(Snapshot snapshot, IReadOnlyList<Entry> after)
    {
        var hard = Hard with { Commit = Math.Max(Hard.Commit, snapshot.Meta.Index) };
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(after);
        var next = Generation + 1;
        WriteGeneration(_folder, next, snapshot, hard, after.Where(e => e.Index > snapshot.Meta.Index).ToList(), _sync);
        Syncs += 2;
        var blocks = StateFile.Read(LogPath(_folder, next), s_limits);
        var log = StateLog.Open(LogPath(_folder, next), blocks.Whole, _sync);
        _log.Dispose();
        _log = log;
        Generation = next;
        _snapshotBytes = snapshot.Data.Length;
        DeleteOlder(_folder, next);
    }

    // Writes a generation: its log first, then its snapshot, whose arrival makes it the one read, so a crash between
    // leaves the last generation whole.
    private static void WriteGeneration(string folder, int generation, Snapshot snapshot, HardState hard, IReadOnlyList<Entry> entries, bool sync)
    {
        var log = new List<byte[]>();
        foreach (var piece in Pieces(entries))
            log.Add(StateFile.Block(EntriesBlock, RaftWire.WriteEntries(piece)));
        log.Add(StateFile.Block(HardBlock, RaftWire.WriteHardState(hard)));
        StateFile.WriteWhole(LogPath(folder, generation), log, sync);

        var blocks = new List<byte[]>
        {
            StateFile.Block(MetaBlock, RaftWire.WriteMeta(snapshot.Meta)),
            StateFile.Block(HardBlock, RaftWire.WriteHardState(hard)),
        };
        for (var at = 0; at < snapshot.Data.Length; at += DataPiece)
            blocks.Add(StateFile.Block(DataBlock, snapshot.Data.Span.Slice(at, Math.Min(DataPiece, snapshot.Data.Length - at))));
        StateFile.WriteWhole(SnapshotPath(folder, generation), blocks, sync);
    }

    private static (SnapshotMeta Meta, HardState Hard, byte[] Data) ReadSnapshot(string path)
    {
        var blocks = StateFile.Read(path, s_limits);
        if (blocks.Damage is { } damage || blocks.Read.Count < 2 || blocks.Read[0].Kind != MetaBlock || blocks.Read[1].Kind != HardBlock)
            throw new RaftDamagedException($"{path} is damaged: {blocks.Damage ?? "it doesn't start with a snapshot's description and hard state"}.");
        var meta = RaftWire.ReadMeta(blocks.Read[0].Payload);
        var hard = RaftWire.ReadHardState(blocks.Read[1].Payload);
        var data = new MemoryStream();
        foreach (var block in blocks.Read.Skip(2))
        {
            if (block.Kind != DataBlock)
                throw new RaftDamagedException($"{path} has a block of kind {block.Kind} among its data.");
            data.Write(block.Payload);
        }
        return (meta, hard, data.ToArray());
    }

    // Adds a batch to the entries read so far: one that starts at or before their end replaces what's after it.
    private static void Replace(List<Entry> entries, IReadOnlyList<Entry> batch, long snapshotIndex)
    {
        foreach (var entry in batch)
        {
            if (entry.Index <= snapshotIndex)
                continue;
            var first = entries.Count > 0 ? entries[0].Index : snapshotIndex + 1;
            var keep = (int)Math.Max(0, entry.Index - first);
            if (keep < entries.Count)
                entries.RemoveRange(keep, entries.Count - keep);
            if (entries.Count > 0 ? entries[^1].Index + 1 != entry.Index : entry.Index != snapshotIndex + 1)
                throw new RaftDamagedException($"The Raft log skips from {(entries.Count > 0 ? entries[^1].Index : snapshotIndex)} to entry {entry.Index}.");
            entries.Add(entry);
        }
    }

    // A batch of entries in pieces of no more than EntriesPiece bytes each, near enough.
    private static IEnumerable<List<Entry>> Pieces(IReadOnlyList<Entry> entries)
    {
        var piece = new List<Entry>();
        var bytes = 0;
        foreach (var entry in entries)
        {
            if (piece.Count > 0 && bytes + entry.Size > EntriesPiece)
            {
                yield return piece;
                piece = [];
                bytes = 0;
            }
            piece.Add(entry);
            bytes += entry.Size;
        }
        if (piece.Count > 0)
            yield return piece;
    }

    // The generations a folder holds whole, oldest first: those with a snapshot.
    private static List<int> Generations(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*.snapshot")
            .Select(p => int.TryParse(Path.GetFileNameWithoutExtension(p), NumberStyles.None, CultureInfo.InvariantCulture, out var g) ? g : 0)
            .Where(g => g > 0)
            .Order()];

    private static void DeleteOlder(string folder, int generation)
    {
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0 || !int.TryParse(name[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var g))
                continue;
            // Older generations go; a newer log with no snapshot is one whose writing was cut short.
            if (g < generation || (g > generation && name.EndsWith(".log", StringComparison.Ordinal)) || name.EndsWith(".tmp", StringComparison.Ordinal))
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

    private static string SnapshotPath(string folder, int generation) => Path.Combine(folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".snapshot");

    private static string LogPath(string folder, int generation) => Path.Combine(folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".log");

    public void Dispose()
    {
        _log.Dispose();
        _lock.Dispose();
    }
}
