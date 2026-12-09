using System.Formats.Cbor;
using System.Globalization;

namespace Meep2.Codec.State;

/// <summary>How a pipeline's state folder is opened and written.</summary>
public sealed record StateFolderOptions
{
    /// <summary>Whether each frame and snapshot is synced to the disk before it counts as written (Q422).</summary>
    public bool Sync { get; init; } = true;

    /// <summary>Limits on what's read.</summary>
    public CodecLimits Limits { get; init; } = CodecLimits.Default;

    /// <summary>How the messages entries hold are made again.</summary>
    public BuildOptions Build { get; init; } = BuildOptions.Default;

    /// <summary>The clock frames and snapshots are stamped by.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The version of Meep writing, for headers.</summary>
    public string MeepVersion { get; init; } = typeof(StateFolder).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>
    /// What the empty first snapshot of a new folder says of its pipeline: its name, text and includes. Frames written
    /// after it are matched to the next text's modules through it, if the process is killed before it writes another.
    /// </summary>
    public StateHeader About { get; init; } = new();

    /// <summary>What opening does when a snapshot or log is damaged (<c>state-damaged</c>, Q500): carries on unless set.</summary>
    public StateDamaged Damaged { get; init; } = StateDamaged.CarryOn;
}

/// <summary>What opening a state folder does when a snapshot or log in it is damaged (<c>state-damaged</c>, Q500).</summary>
public enum StateDamaged
{
    /// <summary>
    /// Carries on with what could be read, keeping the damaged rest beside it, and falls back to the generation before
    /// a damaged snapshot, with a notice for each.
    /// </summary>
    CarryOn,

    /// <summary>
    /// Leaves the folder as it is and refuses to open it, until <c>meep state clear</c> clears it or the setting is
    /// changed. A write a crash cut short at the end isn't damage: it's cut off either way.
    /// </summary>
    Stop,
}

/// <summary>The state folder is open in another process, or another store in this one.</summary>
public sealed class StateFolderLockedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// The state folder has a damaged snapshot or log, and <see cref="StateFolderOptions.Damaged"/> says to stop: it's left as
/// it was found.
/// </summary>
/// <param name="message">What was damaged, and what to do.</param>
/// <param name="damage">What was found damaged, one line for each file.</param>
public sealed class StateDamagedException(string message, IReadOnlyList<string> damage) : IOException(message)
{
    /// <summary>What was found damaged, one line for each file.</summary>
    public IReadOnlyList<string> Damage { get; } = damage;
}

/// <summary>
/// A pipeline's state folder (state-store.md, "The files"): snapshots and logs by generation, kept whole through crashes,
/// open in one process at a time. It knows nothing of modules: it writes and reads chunks that
/// <see cref="StateChunks"/> makes, and <see cref="SavedState"/> holds what it read.
/// </summary>
public sealed class StateFolder : IDisposable
{
    /// <summary>A file's first block: its <see cref="StateHeader"/>.</summary>
    public const byte HeaderBlock = 1;

    /// <summary>A snapshot's block for one container.</summary>
    public const byte ContainerBlock = 2;

    /// <summary>A snapshot's last block, which counts its containers.</summary>
    public const byte EndBlock = 3;

    /// <summary>A log's block for one flush.</summary>
    public const byte FrameBlock = 4;

    private readonly StateFolderOptions _options;
    private readonly FileStream _lock;
    private StateLog _log;
    private readonly List<byte[]> _pending = [];

    private StateFolder(string path, StateFolderOptions options, FileStream lockFile, StateLog log, Recovered recovered)
    {
        Path = path;
        _options = options;
        _lock = lockFile;
        _log = log;
        Saved = recovered.Saved;
        Generation = recovered.Generation;
        SnapshotBytes = recovered.SnapshotBytes;
        Epoch = recovered.Saved.Epoch + 1;
        Sequence = recovered.Saved.Sequence;
    }

    /// <summary>The folder.</summary>
    public string Path { get; }

    /// <summary>What was saved when it was opened. Containers are taken out of it as modules open theirs.</summary>
    public SavedState Saved { get; }

    /// <summary>The generation being written: its snapshot is the newest, and frames go to its log.</summary>
    public int Generation { get; private set; }

    /// <summary>This opening's epoch, which every frame it writes carries.</summary>
    public long Epoch { get; }

    /// <summary>The sequence number of the last frame written.</summary>
    public long Sequence { get; private set; }

    /// <summary>How long the newest snapshot is.</summary>
    public long SnapshotBytes { get; private set; }

    /// <summary>How long the log is, not counting room made ahead of its frames.</summary>
    public long LogBytes => _log.End;

    /// <summary>Frames that couldn't be written yet, as when the disk was full, to be written before the next.</summary>
    public int Pending => _pending.Count;

    /// <summary>The folder for a pipeline's state, in <paramref name="meepFolder"/>'s <c>state</c> folder, with its name made safe for a file system.</summary>
    public static string For(string meepFolder, string pipeline)
    {
        ArgumentNullException.ThrowIfNull(meepFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeline);
        var name = new System.Text.StringBuilder();
        foreach (var c in pipeline)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || (c == '.' && name.Length > 0))
                name.Append(c);
            else
                foreach (var b in System.Text.Encoding.UTF8.GetBytes(c.ToString()))
                    name.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return System.IO.Path.Combine(meepFolder, "state", name.ToString());
    }

    /// <summary>
    /// Opens a pipeline's state folder, making it if it isn't there, and reads what it holds, mending what a crash left:
    /// a write cut short is cut off, a damaged block and what follows it are kept aside, and a damaged snapshot gives
    /// way to the one before (state-store.md, "Opening a store"). With <see cref="StateDamaged.Stop"/>, damage is left
    /// as it is and the folder isn't opened.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Another process, or another store in this one, has it open.</exception>
    /// <exception cref="StateDamagedException">It's damaged, and the options say to stop.</exception>
    /// <exception cref="IOException">It can't be read or written.</exception>
    public static StateFolder Open(string path, StateFolderOptions? options = null)
    {
        options ??= new StateFolderOptions();
        Meep2.Shared.PrivateFolders.Create(path);
        var lockFile = Lock(path);
        try
        {
            foreach (var temporary in Directory.GetFiles(path, "*.tmp"))
                File.Delete(temporary);
            var recovered = Recover(path, options, mend: true);
            if (options.Damaged == StateDamaged.Stop && recovered.Saved.Damage.Count > 0)
            {
                var damage = recovered.Saved.Damage;
                throw new StateDamagedException(
                    $"The state in {path} is damaged, and state-damaged = stop, so it's left as it is: {string.Join("; ", damage)}. " +
                    "Run meep state clear to start without it, or set state-damaged = carry-on to start with what can be read, keeping the damaged rest beside it.",
                    damage);
            }
            StateLog log;
            if (recovered.Generation == 0)
            {
                // Nothing saved yet: an empty first generation, so every log has a snapshot before it.
                recovered = recovered with { Generation = 1 };
                var header = options.About with { Snapshot = true, Generation = 1, Epoch = recovered.Saved.Epoch + 1, Written = options.Clock.GetUtcNow().UtcDateTime, MeepVersion = options.MeepVersion };
                StateFile.WriteWhole(SnapshotPath(path, 1), [StateFile.Block(HeaderBlock, header.Encode()), StateFile.Block(EndBlock, End(0))], options.Sync);
                recovered = recovered with { SnapshotBytes = new FileInfo(SnapshotPath(path, 1)).Length };
                log = NewLog(path, 1, recovered.Saved.Epoch + 1, options);
            }
            else
            {
                log = StateLog.Open(LogPath(path, recovered.Generation), recovered.LogWhole, options.Sync);
                if (recovered.LogWhole < StateFile.Magic.Length)
                    log.Add(StateFile.Block(HeaderBlock, new StateHeader { Generation = recovered.Generation, Epoch = recovered.Saved.Epoch + 1, Written = options.Clock.GetUtcNow().UtcDateTime, MeepVersion = options.MeepVersion }.Encode()));
            }
            return new StateFolder(path, options, lockFile, log, recovered);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <summary>Reads what a pipeline's state folder holds without opening it to write, or mending anything: for <c>meep state show</c>.</summary>
    public static SavedState Read(string path, StateFolderOptions? options = null) =>
        Directory.Exists(path) ? Recover(path, options ?? new StateFolderOptions(), mend: false).Saved : new SavedState();

    /// <summary>
    /// Forgets everything a pipeline's state folder holds, if nothing has it open.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Something has it open.</exception>
    public static void Clear(string path)
    {
        if (!Directory.Exists(path))
            return;
        using (Lock(path))
        {
            foreach (var file in Directory.GetFiles(path))
            {
                var name = System.IO.Path.GetFileName(file);
                if (name is not ("lock" or "owner"))
                    File.Delete(file);
            }
        }
    }

    /// <summary>
    /// Forgets the containers <paramref name="which"/> chooses, if nothing has the folder open, by writing a frame that
    /// deletes their entries. Returns the containers it forgot.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Something has it open.</exception>
    public static IReadOnlyList<ContainerId> Forget(string path, Func<ContainerId, bool> which, StateFolderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(which);
        if (!Directory.Exists(path))
            return [];
        using var folder = Open(path, options);
        var now = folder._options.Clock.GetUtcNow().UtcDateTime;
        var gone = folder.Saved.Containers.Where(c => c.Value.Count > 0 && which(c.Key)).ToList();
        if (gone.Count > 0)
            folder.Append([.. gone.Select(c => StateChunks.Forget(c.Key, c.Value, now))]);
        return [.. gone.Select(c => c.Key)];
    }

    /// <summary>
    /// Writes a frame of <paramref name="chunks"/>, after any frames that couldn't be written before, and syncs it. If the
    /// write fails, as on a full disk, the frame is kept to write next time, and the log cut back to what was whole.
    /// </summary>
    /// <exception cref="IOException">It couldn't be written; it's kept.</exception>
    public void Append(IReadOnlyList<byte[]> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Count > 0)
        {
            var frame = new CborWriter(CborConformanceMode.Lax);
            frame.WriteStartArray(4);
            frame.WriteInt64(Epoch);
            frame.WriteInt64(++Sequence);
            frame.WriteInt64(_options.Clock.GetUtcNow().UtcTicks);
            frame.WriteStartArray(chunks.Count);
            foreach (var chunk in chunks)
                frame.WriteEncodedValue(chunk);
            frame.WriteEndArray();
            frame.WriteEndArray();
            _pending.Add(StateFile.Block(FrameBlock, frame.Encode()));
        }
        if (_pending.Count == 0)
            return;
        _log.Add(_pending);
        _pending.Clear();
    }

    /// <summary>
    /// Writes a new generation: a snapshot of every container in <paramref name="chunks"/>, then an empty log after it.
    /// The generation before is kept as a fallback, and the one before that deleted. Frames not yet written are dropped,
    /// as the snapshot holds what they did.
    /// </summary>
    /// <exception cref="IOException">It couldn't be written; the generation before is still whole.</exception>
    public void Snapshot(StateHeader about, IReadOnlyList<byte[]> chunks)
    {
        ArgumentNullException.ThrowIfNull(about);
        ArgumentNullException.ThrowIfNull(chunks);
        var next = Generation + 1;
        var header = about with { Snapshot = true, Generation = next, Epoch = Epoch, Through = Sequence, Written = _options.Clock.GetUtcNow().UtcDateTime, MeepVersion = _options.MeepVersion };
        var blocks = new List<byte[]>(chunks.Count + 2) { StateFile.Block(HeaderBlock, header.Encode()) };
        blocks.AddRange(chunks.Select(chunk => StateFile.Block(ContainerBlock, chunk)));
        blocks.Add(StateFile.Block(EndBlock, End(chunks.Count)));
        var path = SnapshotPath(Path, next);
        StateFile.WriteWhole(path, blocks, _options.Sync);
        var log = NewLog(Path, next, Epoch, _options);
        var old = _log;
        _log = log;
        old.Dispose();
        _pending.Clear();
        Generation = next;
        SnapshotBytes = new FileInfo(path).Length;
        foreach (var gone in new[] { SnapshotPath(Path, next - 2), LogPath(Path, next - 2) })
        {
            if (File.Exists(gone))
                File.Delete(gone);
        }
        if (_options.Sync)
            StateFile.SyncFolder(Path);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _log.Dispose();
        _lock.Dispose();
    }

    private static string SnapshotPath(string folder, int generation) => System.IO.Path.Combine(folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".snapshot");

    private static string LogPath(string folder, int generation) => System.IO.Path.Combine(folder, generation.ToString("D8", CultureInfo.InvariantCulture) + ".log");

    private static byte[] End(int containers)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteStartArray(1);
        w.WriteInt32(containers);
        w.WriteEndArray();
        return w.Encode();
    }

    /// <summary>
    /// Takes a folder's lock, which the operating system lets go of if the process dies, and writes this process's ID
    /// beside it to say who has it. Raft's folder is locked the same way.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Another process, or this one, has it already.</exception>
    public static FileStream Lock(string folder)
    {
        var path = System.IO.Path.Combine(folder, "lock");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = Meep2.Shared.PrivateFolders.File;
            var stream = new FileStream(path, options);
            try
            {
                File.WriteAllText(System.IO.Path.Combine(folder, "owner"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            }
            catch (IOException)
            {
                // Only for saying who has it.
            }
            return stream;
        }
        catch (IOException exception)
        {
            var owner = File.Exists(System.IO.Path.Combine(folder, "owner")) ? File.ReadAllText(System.IO.Path.Combine(folder, "owner")).Trim() : null;
            var who = owner == Environment.ProcessId.ToString(CultureInfo.InvariantCulture) ? "this process" : owner is { Length: > 0 } ? $"process {owner}" : "another process";
            throw new StateFolderLockedException($"{folder} is in use by {who}, so its state can't be opened here too.", exception);
        }
    }

    private static StateLog NewLog(string folder, int generation, long epoch, StateFolderOptions options)
    {
        var log = StateLog.Open(LogPath(folder, generation), 0, options.Sync);
        try
        {
            log.Add(StateFile.Block(HeaderBlock, new StateHeader { Generation = generation, Epoch = epoch, Written = options.Clock.GetUtcNow().UtcDateTime, MeepVersion = options.MeepVersion }.Encode()));
            return log;
        }
        catch
        {
            log.Dispose();
            throw;
        }
    }

    // What opening found: the saved state, its generation, and how much of its log is whole.
    private sealed record Recovered(SavedState Saved, int Generation, long LogWhole, long SnapshotBytes);

    // With mend, cuts off a write a crash cut short; and, unless the options say to stop at damage, keeps damaged files
    // and blocks aside.
    private static Recovered Recover(string folder, StateFolderOptions options, bool mend)
    {
        var aside = mend && options.Damaged == StateDamaged.CarryOn;
        var generations = Directory.GetFiles(folder, "*.snapshot")
            .Select(f => int.TryParse(System.IO.Path.GetFileNameWithoutExtension(f), NumberStyles.None, CultureInfo.InvariantCulture, out var g) ? g : 0)
            .Where(g => g > 0)
            .OrderDescending()
            .ToList();
        var problems = new List<string>();
        foreach (var generation in generations)
        {
            var saved = new SavedState();
            var snapshot = SnapshotPath(folder, generation);
            if (ReadSnapshot(snapshot, saved, options) is { } why)
            {
                problems.Add($"the snapshot {System.IO.Path.GetFileName(snapshot)} {why}");
                if (aside)
                {
                    Aside(snapshot, 0);
                    if (File.Exists(LogPath(folder, generation)))
                        Aside(LogPath(folder, generation), 0);
                }
                continue;
            }
            var whole = ReadLog(LogPath(folder, generation), saved, options, mend, aside);
            foreach (var problem in problems)
                saved.Damaged(problem + ", so the generation before it was read instead");
            return new Recovered(saved, generation, whole, new FileInfo(snapshot).Length);
        }
        var empty = new SavedState();
        foreach (var problem in problems)
            empty.Damaged(problem + ", and there was nothing older, so the pipeline starts without its state");
        return new Recovered(empty, 0, 0, 0);
    }

    // Reads a snapshot into saved, or says why it can't be used.
    private static string? ReadSnapshot(string path, SavedState saved, StateFolderOptions options)
    {
        Blocks blocks;
        try
        {
            blocks = StateFile.Read(path, options.Limits);
        }
        catch (IOException exception)
        {
            return $"can't be read ({exception.Message})";
        }
        if (blocks.Damage is { } damage)
            return $"is damaged: {damage}";
        var read = blocks.Read;
        if (read.Count < 2 || read[0].Kind != HeaderBlock || read[^1].Kind != EndBlock || blocks.Whole != new FileInfo(path).Length)
            return "isn't whole";
        try
        {
            var header = StateHeader.Decode(read[0].Payload);
            var end = new CborReader(read[^1].Payload, CborConformanceMode.Lax);
            end.ReadStartArray();
            var count = end.ReadInt32();
            var containers = read.Skip(1).SkipLast(1).Where(b => b.Kind == ContainerBlock).Select(b => (ReadOnlyMemory<byte>)b.Payload).ToList();
            if (count != containers.Count)
                return $"says it holds {count} containers, and holds {containers.Count}";
            saved.Apply(containers, whole: true, header.Written, options.Build, options.Limits);
            saved.Header = header with { Containers = count };
            saved.Epoch = header.Epoch;
            saved.Sequence = header.Through;
            return null;
        }
        catch (Exception exception) when (exception is RecordingFormatException or CborContentException or InvalidOperationException)
        {
            return $"can't be read: {exception.Message}";
        }
    }

    // Applies a log's frames to saved, as far as they're whole and follow on. Returns how many bytes of it are whole.
    // With mend, a write cut short at the end is cut off; with aside, damage and what follows it are kept beside it.
    private static long ReadLog(string path, SavedState saved, StateFolderOptions options, bool mend, bool aside)
    {
        if (!File.Exists(path))
            return 0;
        Blocks blocks;
        try
        {
            blocks = StateFile.Read(path, options.Limits);
        }
        catch (IOException exception)
        {
            saved.Damaged($"the log {System.IO.Path.GetFileName(path)} can't be read ({exception.Message}), so what changed after the snapshot is lost");
            return 0;
        }
        var whole = blocks.Whole;
        var damage = blocks.Damage;
        var read = blocks.Read;
        if (read.Count == 0 && damage is null)
            whole = 0; // its header was cut short as it was made: it's made again
        var epoch = saved.Epoch;
        for (var i = 0; i < read.Count; i++)
        {
            var block = read[i];
            try
            {
                if (i == 0)
                {
                    if (block.Kind != HeaderBlock)
                        throw new RecordingFormatException("it doesn't start with a header");
                    epoch = Math.Max(epoch, StateHeader.Decode(block.Payload).Epoch);
                    continue;
                }
                if (block.Kind != FrameBlock)
                    throw new RecordingFormatException($"it has a block of kind {block.Kind} where a frame should be");
                var frame = new CborReader(block.Payload, CborConformanceMode.Lax);
                frame.ReadStartArray();
                var frameEpoch = frame.ReadInt64();
                var sequence = frame.ReadInt64();
                var written = new DateTime(Math.Clamp(frame.ReadInt64(), 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
                if (frameEpoch < epoch)
                    throw new RecordingFormatException($"frame {sequence} is from epoch {frameEpoch}, after one from {epoch}: a writer that had lost the folder");
                if (sequence != saved.Sequence + 1)
                    throw new RecordingFormatException($"frame {sequence} follows frame {saved.Sequence}");
                var count = frame.ReadStartArray() ?? throw new RecordingFormatException("a frame's changes have no count");
                var chunks = new List<ReadOnlyMemory<byte>>(count);
                for (var c = 0; c < count; c++)
                {
                    var at = block.Payload.Length - frame.BytesRemaining;
                    frame.SkipValue();
                    chunks.Add(block.Payload.AsMemory(at, block.Payload.Length - frame.BytesRemaining - at));
                }
                saved.Apply(chunks, whole: false, written, options.Build, options.Limits);
                epoch = frameEpoch;
                saved.Sequence = sequence;
                saved.FramesApplied++;
            }
            catch (Exception exception) when (exception is RecordingFormatException or CborContentException or InvalidOperationException)
            {
                damage = $"{exception.Message} (at byte {block.Position})";
                whole = block.Position;
                break;
            }
        }
        saved.Epoch = epoch;
        var length = new FileInfo(path).Length;
        if (damage is not null)
        {
            saved.Damaged($"the log {System.IO.Path.GetFileName(path)} is damaged: {damage}. What it held after that is lost{(aside ? ", and kept aside" : "")}");
            if (aside)
                Aside(path, whole);
        }
        else if (whole < length && mend)
        {
            using var cut = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            cut.SetLength(whole); // a write a crash cut short
            cut.Flush(options.Sync);
        }
        return whole;
    }

    // Keeps a damaged file's bytes from a point on beside it, and cuts it back to that point (or deletes it, from 0).
    private static void Aside(string path, long from)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var aside = $"{path}.damaged-{stamp}";
        using (var source = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using (var copy = new FileStream(aside, FileMode.Create, FileAccess.Write))
            {
                source.Position = from;
                source.CopyTo(copy);
            }
            source.SetLength(from);
        }
        if (from == 0)
            File.Delete(path);
    }
}
