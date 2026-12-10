using System.Formats.Cbor;
using Meep2.SDK.Messages;
using Meep2.SDK.State;

namespace Meep2.Codec.State;

/// <summary>Which container a saved entry belongs to: its module's number and verb, its inflection, and its name.</summary>
public readonly record struct ContainerId(int Number, string Verb, string? Inflection, string Name)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Verb}{(Inflection is null ? "" : "." + Inflection)} #{Number} {Name}";
}

/// <summary>
/// A container as written for the store (state-store.md): its identity, shape and version, then its entries, each
/// <c>[key, value or nothing for a deletion, when written]</c>. A message an entry holds is a codec segment of its own
/// inside it, so it can be read when it's needed and not before.
/// </summary>
public static class StateChunks
{
    /// <summary>
    /// Writes a container's changes, or all of it, as a chunk; or returns null if <paramref name="all"/> is false and
    /// nothing changed. The container forgets what changed, and its version goes up by one if anything did.
    /// </summary>
    public static byte[]? Write(ContainerId id, StateContainer container, bool all, DateTime now, WriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (!all && !container.HasChanges)
            return null;
        var writer = new CborStateWriter(options);
        var cbor = writer.Cbor;
        cbor.WriteStartArray(7);
        cbor.WriteInt32(id.Number);
        cbor.WriteTextString(id.Verb);
        Text(cbor, id.Inflection);
        cbor.WriteTextString(id.Name);
        Text(cbor, container.Shape);
        var changed = container.HasChanges;
        cbor.WriteInt64(changed && !all ? container.Version + 1 : container.Version);
        cbor.WriteStartArray(null);
        container.WriteEntries(writer, all, now.ToUniversalTime().Ticks);
        cbor.WriteEndArray();
        cbor.WriteEndArray();
        if (changed && !all)
            container.Version++;
        return cbor.Encode();
    }

    /// <summary>
    /// A saved container written whole again, as a snapshot carries what no module has opened yet: its entries as they
    /// were, messages and all, none of them made.
    /// </summary>
    public static byte[] Rewrite(ContainerId id, SavedContainer saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var cbor = new CborWriter(CborConformanceMode.Lax);
        cbor.WriteStartArray(7);
        cbor.WriteInt32(id.Number);
        cbor.WriteTextString(id.Verb);
        Text(cbor, id.Inflection);
        cbor.WriteTextString(id.Name);
        Text(cbor, saved.Shape);
        cbor.WriteInt64(saved.Version);
        cbor.WriteStartArray(null);
        foreach (var entry in saved.Entries.Values)
            cbor.WriteEncodedValue(entry.Span);
        cbor.WriteEndArray();
        cbor.WriteEndArray();
        return cbor.Encode();
    }

    /// <summary>A chunk that deletes every entry a saved container holds, at the version after it: for <c>meep state clear --module</c>.</summary>
    public static byte[] Forget(ContainerId id, SavedContainer saved, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var cbor = new CborWriter(CborConformanceMode.Lax);
        cbor.WriteStartArray(7);
        cbor.WriteInt32(id.Number);
        cbor.WriteTextString(id.Verb);
        Text(cbor, id.Inflection);
        cbor.WriteTextString(id.Name);
        Text(cbor, saved.Shape);
        cbor.WriteInt64(saved.Version + 1);
        cbor.WriteStartArray(null);
        foreach (var key in saved.Entries.Keys)
        {
            cbor.WriteStartArray(3);
            switch (key)
            {
                case string text:
                    cbor.WriteTextString(text);
                    break;
                case Guid guid:
                    cbor.WriteTag((CborTag)Tags.Uuid);
                    cbor.WriteByteString(guid.ToByteArray(bigEndian: true));
                    break;
                default:
                    cbor.WriteInt64(Convert.ToInt64(key, System.Globalization.CultureInfo.InvariantCulture));
                    break;
            }
            cbor.WriteNull();
            cbor.WriteInt64(now.ToUniversalTime().Ticks);
            cbor.WriteEndArray();
        }
        cbor.WriteEndArray();
        cbor.WriteEndArray();
        return cbor.Encode();
    }

    private static void Text(CborWriter cbor, string? text)
    {
        if (text is null)
            cbor.WriteNull();
        else
            cbor.WriteTextString(text);
    }
}

/// <summary>A container's saved state, as read from a snapshot and the frames after it.</summary>
public sealed class SavedContainer
{
    internal SavedContainer(string? shape, long version, SavedMessages messages)
    {
        Shape = shape;
        Version = version;
        Messages = messages;
    }

    // How the messages its entries hold are made, when they're needed.
    internal SavedMessages Messages { get; }

    /// <summary>What shaped it.</summary>
    public string? Shape { get; internal set; }

    /// <summary>Its version, as last written.</summary>
    public long Version { get; internal set; }

    /// <summary>When it last changed, in UTC.</summary>
    public DateTime Changed { get; internal set; }

    /// <summary>How many entries it holds.</summary>
    public int Count => Entries.Count;

    /// <summary>What its entries took to write.</summary>
    public long Bytes => Entries.Values.Sum(e => (long)e.Length);

    /// <summary>Each entry by its key (text, a whole number or a GUID), as written.</summary>
    internal Dictionary<object, ReadOnlyMemory<byte>> Entries { get; } = [];

    /// <summary>
    /// Each entry's key, its value as JSON, with each message it holds made again and written by
    /// <paramref name="message"/>, and when it was written: for <c>meep state show --json</c>.
    /// </summary>
    public IEnumerable<(object Key, System.Text.Json.JsonElement Value, DateTime Written)> DescribeJson(Action<System.Text.Json.Utf8JsonWriter, Message> message)
    {
        ArgumentNullException.ThrowIfNull(message);
        foreach (var (key, entry) in Entries)
        {
            var reader = new CborReader(entry, CborConformanceMode.Lax);
            reader.ReadStartArray();
            reader.SkipValue();
            var value = StateJson.Of(reader, Messages, message);
            var written = new DateTime(Math.Clamp(reader.ReadInt64(), 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
            yield return (key, value, written);
        }
    }

    /// <summary>
    /// Merges what another daemon wrote into a running container that merges (merging.md), counting what changed as
    /// changes. With <paramref name="whole"/>, these are that daemon's whole state, so what's too old to have a tombstone
    /// there and isn't here is forgotten (Q596).
    /// </summary>
    /// <returns>How many entries it took.</returns>
    /// <exception cref="RecordingFormatException">An entry can't be read as the container's type.</exception>
    public int MergeInto(StateContainer container, bool whole)
    {
        ArgumentNullException.ThrowIfNull(container);
        try
        {
            foreach (var entry in Entries.Values)
            {
                var reader = new CborReader(entry, CborConformanceMode.Lax);
                container.MergeEntry(new CborStateReader(reader, Messages));
            }
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or InvalidCastException or OverflowException or FormatException or NotSupportedException)
        {
            throw new RecordingFormatException($"another daemon's entries can't be merged as {container.ValueType.Name}: {exception.Message}", exception);
        }
        if (whole)
            container.ForgetUnseen(Entries.Keys.ToHashSet());
        return Entries.Count;
    }

    /// <summary>A container as a chunk holds it whole, as <see cref="StateChunks.Write"/> made it.</summary>
    /// <exception cref="RecordingFormatException">The chunk can't be read.</exception>
    public static SavedContainer Read(byte[] chunk, BuildOptions build, CodecLimits? limits = null)
    {
        var state = new SavedState();
        state.Apply([chunk], whole: true, DateTime.UtcNow, build, limits ?? CodecLimits.Default);
        return state.Containers.Values.Single();
    }

    /// <summary>Fills <paramref name="container"/> with what's saved, as restored state.</summary>
    /// <exception cref="RecordingFormatException">An entry can't be read as the container's type.</exception>
    public void RestoreInto(StateContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        try
        {
            foreach (var entry in Entries.Values)
            {
                var reader = new CborReader(entry, CborConformanceMode.Lax);
                container.ReadEntry(new CborStateReader(reader, Messages));
            }
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or InvalidCastException or OverflowException or FormatException)
        {
            throw new RecordingFormatException($"its saved entries can't be read as {container.ValueType.Name}: {exception.Message}", exception);
        }
        container.Version = Version;
        container.IsRestored = true;
    }
}

/// <summary>
/// What a pipeline's state folder held when it was opened (state-store.md, "Opening a store"): its newest whole
/// snapshot, with the frames after it applied, each container's entries by key.
/// </summary>
public sealed class SavedState
{
    private readonly List<string> _notices = [];

    /// <summary>The snapshot's header, or null if there was nothing saved.</summary>
    public StateHeader? Header { get; internal set; }

    /// <summary>Each container's saved state.</summary>
    public Dictionary<ContainerId, SavedContainer> Containers { get; } = [];

    /// <summary>What was dropped or damaged, for notices.</summary>
    public IReadOnlyList<string> Notices => _notices;

    /// <summary>The highest epoch the files had.</summary>
    public long Epoch { get; internal set; }

    /// <summary>The sequence number of the last frame applied, or the snapshot's.</summary>
    public long Sequence { get; internal set; }

    /// <summary>How many frames were applied after the snapshot.</summary>
    public int FramesApplied { get; internal set; }

    /// <summary>What was found damaged, one line for each file: a part of <see cref="Notices"/>.</summary>
    public IReadOnlyList<string> Damage => _damage;

    private readonly List<string> _damage = [];

    internal void Note(string notice) => _notices.Add(notice);

    internal void Damaged(string notice)
    {
        _notices.Add(notice);
        _damage.Add(notice);
    }

    /// <summary>
    /// Renumbers the containers by <paramref name="numbers"/>, from the saved text's module numbers to the running
    /// text's, dropping, with a notice, those of modules that aren't in it.
    /// </summary>
    public void Renumber(IReadOnlyDictionary<int, int> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        var renumbered = new Dictionary<ContainerId, SavedContainer>();
        foreach (var (id, container) in Containers)
        {
            if (id.Number == 0)
                renumbered[id] = container; // the state the pipeline's modules share, which has no module
            else if (numbers.TryGetValue(id.Number, out var number))
                renumbered[id with { Number = number }] = container;
            else
                Note($"{id.Verb} #{id.Number}'s saved {id.Name} was dropped: the pipeline has no module that matches it now");
        }
        Containers.Clear();
        foreach (var (id, container) in renumbered)
            Containers[id] = container;
    }

    /// <summary>
    /// Applies a frame's or a snapshot's chunks: a snapshot's set containers whole; a frame's change them. Every chunk is
    /// read and checked before any is applied, so a frame applies whole or not at all.
    /// </summary>
    /// <exception cref="RecordingFormatException">A chunk can't be read, or its version doesn't follow.</exception>
    internal void Apply(IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool whole, DateTime written, BuildOptions build, CodecLimits limits)
    {
        var parsed = chunks.Select(chunk => Parse(chunk, limits)).ToList();
        var messages = new SavedMessages(build, limits);
        var versions = new Dictionary<ContainerId, long>();
        foreach (var chunk in parsed)
        {
            if (whole)
                continue;
            var before = versions.TryGetValue(chunk.Id, out var seen) ? seen : Containers.TryGetValue(chunk.Id, out var held) ? held.Version : 0;
            if (chunk.Version != before + 1)
                throw new RecordingFormatException($"{chunk.Id} changes at version {chunk.Version}, which doesn't follow the {before} saved.");
            versions[chunk.Id] = chunk.Version;
        }
        foreach (var chunk in parsed)
        {
            if (whole || !Containers.TryGetValue(chunk.Id, out var container))
                Containers[chunk.Id] = container = new SavedContainer(chunk.Shape, chunk.Version, messages);
            container.Shape = chunk.Shape;
            container.Version = chunk.Version;
            container.Changed = written;
            foreach (var entry in chunk.Entries)
            {
                var (key, deleted) = KeyOf(entry);
                if (deleted)
                    container.Entries.Remove(key);
                else
                    container.Entries[key] = entry;
            }
        }
    }

    private static Parsed Parse(ReadOnlyMemory<byte> chunk, CodecLimits limits)
    {
        try
        {
            var reader = new CborReader(chunk, CborConformanceMode.Lax);
            if (reader.ReadStartArray() is not (>= 7))
                throw new RecordingFormatException("A container in the state has too few items.");
            var id = new ContainerId(reader.ReadInt32(), reader.ReadTextString(), TextOrNull(reader), reader.ReadTextString());
            var shape = TextOrNull(reader);
            var version = reader.ReadInt64();

            // The entries, kept as they're written, messages and all, none of them made yet.
            var entries = new List<ReadOnlyMemory<byte>>();
            reader.ReadStartArray();
            while (reader.PeekState() != CborReaderState.EndArray)
            {
                var at = chunk.Length - reader.BytesRemaining;
                reader.SkipValue();
                var entry = chunk[at..(chunk.Length - reader.BytesRemaining)];
                KeyOf(entry); // checked now, so a bad one stops the frame before anything is applied
                entries.Add(entry);
                if (entries.Count > limits.MaxEntries)
                    throw new RecordingFormatException($"A container in the state has more than {limits.MaxEntries:N0} entries.");
            }
            reader.ReadEndArray();
            return new Parsed(id, shape, version, entries);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or ArgumentException || exception is FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"A container in the state can't be read: {exception.Message}", exception);
        }
    }

    private sealed record Parsed(ContainerId Id, string? Shape, long Version, List<ReadOnlyMemory<byte>> Entries);

    // An entry's key, as the object it reads as, and whether the entry is a deletion.
    private static (object Key, bool Deleted) KeyOf(ReadOnlyMemory<byte> entry)
    {
        var reader = new CborReader(entry, CborConformanceMode.Lax);
        reader.ReadStartArray();
        object key = reader.PeekState() switch
        {
            CborReaderState.TextString => reader.ReadTextString(),
            CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger => reader.ReadInt64(),
            CborReaderState.Tag when reader.ReadTag() == (CborTag)Tags.Uuid => new Guid(reader.ReadByteString(), bigEndian: true),
            _ => throw new RecordingFormatException("An entry in the state has a key that isn't text, a whole number or a GUID."),
        };
        return (key, reader.PeekState() == CborReaderState.Null);
    }

    internal static string? TextOrNull(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadTextString();
        reader.ReadNull();
        return null;
    }
}
