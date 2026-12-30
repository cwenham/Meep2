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
/// <remarks>
/// After its entries come, for one set aside, the place in the header of the text it came from and whether it stays on
/// this daemon; and last, for one that may hold something marked, how sensitive that is (sensitivity.md, Q951). So a chunk
/// has 7 items, or 8 with a level, or 9 and 10 when it's set aside.
/// </remarks>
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
        cbor.WriteStartArray(Items(aside: false, container.Sensitivity));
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
        Level(cbor, container.Sensitivity);
        cbor.WriteEndArray();
        if (changed && !all)
            container.Version++;
        return cbor.Encode();
    }

    /// <summary>
    /// A saved container written whole again, as a snapshot carries what no module has opened yet: its entries as they
    /// were, messages and all, none of them made. One set aside from a module that's gone is written with
    /// <paramref name="aside"/>, the place in the snapshot's header of the text it came from (Q796).
    /// </summary>
    public static byte[] Rewrite(ContainerId id, SavedContainer saved, int? aside = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var cbor = new CborWriter(CborConformanceMode.Lax);
        cbor.WriteStartArray(Items(aside is not null, saved.Sensitivity));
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
        if (aside is { } place)
        {
            cbor.WriteInt32(place);
            cbor.WriteBoolean(saved.Local);
        }
        Level(cbor, saved.Sensitivity);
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

    // How many items a chunk has. Its level comes last, and only if it has one, so what nobody marked takes no more room.
    private static int Items(bool aside, Sensitivity level) => (aside ? 9 : 7) + (level > Sensitivity.Unmarked ? 1 : 0);

    private static void Level(CborWriter cbor, Sensitivity level)
    {
        if (level > Sensitivity.Unmarked)
            cbor.WriteInt32((int)level);
    }

    /// <summary>The level written as this number. One that this Meep doesn't know counts as the highest, as nothing says it isn't.</summary>
    internal static Sensitivity LevelOf(int written) => written is >= 0 and <= (int)Sensitivity.Grave ? (Sensitivity)written : Sensitivity.Grave;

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

    /// <summary>How sensitive what it holds may be, unmarked or above (<see cref="StateContainer.Sensitivity"/>).</summary>
    public Sensitivity Sensitivity { get; internal set; }

    /// <summary>For one set aside: whether its module said <c>@state=local</c>, so it never leaves the daemon.</summary>
    public bool Local { get; set; }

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
        container.Holds(Sensitivity);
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
        container.Holds(Sensitivity);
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

    /// <summary>The state of modules taken out of the pipeline, kept in case they're put back (Q796).</summary>
    public SetAsideStates Aside { get; } = new();

    /// <summary>What was dropped, set aside or damaged, for notices.</summary>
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
    /// Moves the state to a changed text of the pipeline: each container takes its module's number in the running text;
    /// modules that are back take up what was set aside from them; and what matches no module now is set aside for
    /// <paramref name="keep"/>, or dropped if that's no time at all, each with a notice.
    /// </summary>
    /// <param name="match">Matches a saved text's modules to the running text's.</param>
    /// <param name="keep">How long the state of modules that are gone is kept.</param>
    /// <param name="now">The time now, in UTC.</param>
    public void Renumber(Func<StateHeader, StateMatches> match, TimeSpan keep, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(match);
        var header = Header ?? new StateHeader();
        var (numbers, local) = match(header);
        var had = numbers.Values.Select(m => m.Number).ToHashSet();
        foreach (var forgotten in Aside.Expire(keep, now))
            Note(SetAsideStates.Note(forgotten));
        var returning = Aside.Returning(match, number => !had.Contains(number), now);
        var gone = header.Text is { } text && keep > TimeSpan.Zero ? new SetAside(new StateOrigin(text, header.Includes, now, keep)) : null;
        var renumbered = new Dictionary<ContainerId, SavedContainer>();
        foreach (var (id, container) in Containers)
        {
            if (id.Number == 0)
                renumbered[id] = container; // the state the pipeline's modules share, which has no module
            else if (numbers.TryGetValue(id.Number, out var to))
                renumbered[id with { Number = to.Number }] = container;
            else if (gone is not null)
            {
                if (container.Count == 0)
                    continue; // nothing to keep
                container.Local = local.Contains(id.Number);
                gone.Containers[id] = container;
                Note(SetAsideStates.Note(id, keep));
            }
            else
                Note($"{id.Verb} #{id.Number}'s saved {id.Name} was dropped: the pipeline has no module that matches it now");
        }
        foreach (var returned in returning)
        {
            Aside.Take(returned);
            renumbered[returned.Id] = returned.Container;
            Note(SetAsideStates.Note(returned));
        }
        if (gone is not null)
            Aside.Add(gone);
        Containers.Clear();
        foreach (var (id, container) in renumbered)
            Containers[id] = container;
    }

    /// <summary>
    /// Applies a frame's or a snapshot's chunks: a snapshot's set containers whole; a frame's change them. Every chunk is
    /// read and checked before any is applied, so a frame applies whole or not at all.
    /// </summary>
    /// <param name="chunks">The chunks.</param>
    /// <param name="whole">Whether they're a snapshot's.</param>
    /// <param name="written">When they were written.</param>
    /// <param name="build">How messages in them are made again.</param>
    /// <param name="limits">The most they may hold.</param>
    /// <param name="aside">For a snapshot's, the texts its header says state was set aside from.</param>
    /// <exception cref="RecordingFormatException">A chunk can't be read, or its version doesn't follow.</exception>
    internal void Apply(IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool whole, DateTime written, BuildOptions build, CodecLimits limits, IReadOnlyList<StateOrigin>? aside = null)
    {
        var parsed = chunks.Select(chunk => Parse(chunk, limits)).ToList();
        if (parsed.FirstOrDefault(c => c.Aside is { } place && (!whole || place < 0 || place >= (aside?.Count ?? 0))) is { } lost)
            throw new RecordingFormatException($"{lost.Id} was set aside from a text that isn't there.");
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
        if (whole)
            Aside.Fill(aside ?? []);
        foreach (var chunk in parsed)
        {
            var containers = chunk.Aside is { } place ? Aside.Groups[place].Containers : Containers;
            if (whole || !containers.TryGetValue(chunk.Id, out var container))
                containers[chunk.Id] = container = new SavedContainer(chunk.Shape, chunk.Version, messages) { Local = chunk.Local };
            container.Shape = chunk.Shape;
            container.Version = chunk.Version;
            container.Sensitivity = chunk.Level;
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
        Aside.Tidy();
    }

    private static Parsed Parse(ReadOnlyMemory<byte> chunk, CodecLimits limits)
    {
        try
        {
            var reader = new CborReader(chunk, CborConformanceMode.Lax);
            var items = reader.ReadStartArray();
            if (items is not (>= 7))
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
            var (aside, local, level) = StateFrames.ReadRest(reader, items.Value);
            return new Parsed(id, shape, version, entries, aside, local, level);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or ArgumentException || exception is FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"A container in the state can't be read: {exception.Message}", exception);
        }
    }

    private sealed record Parsed(ContainerId Id, string? Shape, long Version, List<ReadOnlyMemory<byte>> Entries, int? Aside, bool Local, Sensitivity Level);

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
