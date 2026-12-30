using System.Formats.Cbor;
using System.Numerics;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;

namespace Meep2.Codec;

/// <summary>A segment read back, before its entries are made into messages: its tables and its entries.</summary>
internal sealed class Segment
{
    public required IReadOnlyList<SegmentType> Types { get; init; }

    public required IReadOnlyList<SegmentModule> Modules { get; init; }

    public required IReadOnlyList<SegmentEntry> Entries { get; init; }
}

/// <summary>A type in a segment's table, read back.</summary>
internal sealed record SegmentType(RecordedType Type, IReadOnlyList<string> Fields);

/// <summary>A module in a segment's table, read back: as a module of a running pipeline, and as the recording names it.</summary>
internal sealed record SegmentModule(ModuleInfo Info, RecordedModule Recorded)
{
    /// <summary>What the segment says of where it is, or null if it says nothing: it's in the pipeline that wrote it.</summary>
    public SegmentOrigin? Origin { get; init; }

    /// <summary>The module as one of a segment from <paramref name="writer"/>, or as this pipeline's own if that's null.</summary>
    public ModuleInfo InfoFrom(ModuleOrigin? writer) =>
        (Origin?.Place ?? writer) is { } place ? Info.From(place, Origin?.Key) : Info;
}

/// <summary>One entry of a segment, read back: a message, an ancestor, a stub, or a message recorded again.</summary>
internal sealed class SegmentEntry
{
    public int Flags { get; init; }

    /// <summary>How sensitive the message is: <see cref="Sensitivity.Unmarked"/> in a layout that doesn't say.</summary>
    public Sensitivity Sensitivity { get; init; }

    public int Type { get; init; }

    public Guid Id { get; init; }

    public DateTime Created { get; init; }

    public int? Emitter { get; init; }

    public long? Lifetime { get; init; }

    public int[] Parents { get; init; } = [];

    public IReadOnlyList<FieldValue>? Fields { get; init; }

    public string? Why { get; init; }

    public long? StreamedLength { get; init; }

    /// <summary>For a message recorded again, the entry it was first written as.</summary>
    public int Again { get; init; } = -1;

    public bool IsRecorded => (Flags & Layout.Recorded) != 0;

    public bool IsStub => (Flags & Layout.Stub) != 0;

    public bool IsAgain => (Flags & Layout.Again) != 0;

    public bool IsStreamed => (Flags & Layout.Streamed) != 0;
}

/// <summary>
/// Reads a segment's CBOR sequence back into its tables and entries, checking every number it refers by, so a tampered
/// segment fails with a reason rather than making messages that refer to nothing (state.md, "Reading data from a peer
/// safely"). No type named in the segment picks what's made here: that's for <see cref="MessageBuilder"/>.
/// </summary>
internal sealed class SegmentReader
{
    private readonly CodecLimits _limits;
    private readonly List<SegmentType> _types = [];
    private readonly List<SegmentModule> _modules = [];
    private readonly List<SegmentEntry> _entries = [];
    private int _version = Layout.Version;

    private SegmentReader(CodecLimits limits) => _limits = limits;

    /// <summary>Reads a segment as <see cref="SegmentWriter.Finish"/> wrote it.</summary>
    /// <exception cref="RecordingFormatException">It isn't a segment, or it's been cut short or tampered with.</exception>
    public static Segment Read(ReadOnlyMemory<byte> raw, CodecLimits? limits = null)
    {
        var reader = new SegmentReader(limits ?? CodecLimits.Default);
        try
        {
            return reader.ReadAll(new CborReader(raw, CborConformanceMode.Lax, allowMultipleRootLevelValues: true));
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException or OverflowException or ArgumentException or FormatException and not RecordingFormatException)
        {
            throw new RecordingFormatException($"A segment can't be read at entry {reader._entries.Count + 1}: {exception.Message}", exception);
        }
    }

    private Segment ReadAll(CborReader reader)
    {
        var baseTicks = ReadTable(reader);
        var last = baseTicks;
        while (reader.PeekState() != CborReaderState.Finished)
        {
            if (_entries.Count >= _limits.MaxEntries)
                throw new RecordingFormatException($"A segment holds more than {_limits.MaxEntries} entries.");
            var entry = ReadEntry(reader, ref last);
            _entries.Add(entry);
        }
        return new Segment { Types = _types, Modules = _modules, Entries = _entries };
    }

    private long ReadTable(CborReader reader)
    {
        long baseTicks = 0;
        var count = reader.ReadStartMap() ?? throw Bad("its table has no length");
        for (var i = 0; i < count; i++)
        {
            switch (reader.ReadInt32())
            {
                case Layout.TableVersion:
                    _version = reader.ReadInt32();
                    if (_version is < Layout.OldestVersion or > Layout.Version)
                        throw new RecordingFormatException($"A segment is in layout {_version}, which this Meep doesn't read (it reads {Layout.OldestVersion} to {Layout.Version}).");
                    break;
                case Layout.TableBase:
                    baseTicks = reader.ReadInt64();
                    break;
                case Layout.TableTypes:
                    var types = ReadLength(reader.ReadStartArray());
                    for (var t = 0; t < types; t++)
                    {
                        reader.ReadStartArray();
                        var type = new RecordedType(reader.ReadTextString(), reader.ReadTextString(), reader.ReadTextString());
                        var fields = new string[ReadLength(reader.ReadStartArray())];
                        for (var f = 0; f < fields.Length; f++)
                            fields[f] = reader.ReadTextString();
                        reader.ReadEndArray();
                        reader.ReadEndArray();
                        _types.Add(new SegmentType(type, fields));
                    }
                    reader.ReadEndArray();
                    break;
                case Layout.TableModules:
                    var modules = ReadLength(reader.ReadStartArray());
                    for (var m = 0; m < modules; m++)
                    {
                        reader.ReadStartArray();
                        var number = reader.ReadInt32();
                        var verb = reader.ReadTextString();
                        if (string.IsNullOrWhiteSpace(verb))
                            throw Bad("a module in its table has no verb");
                        var name = ReadTextOrNull(reader);
                        var inflection = ReadTextOrNull(reader);
                        List<string>? trust = null;
                        if (reader.PeekState() == CborReaderState.Null)
                        {
                            reader.ReadNull();
                        }
                        else
                        {
                            trust = [];
                            var permissions = ReadLength(reader.ReadStartArray());
                            for (var p = 0; p < permissions; p++)
                                trust.Add(reader.ReadTextString());
                            reader.ReadEndArray();
                        }
                        var byDefault = reader.ReadBoolean();
                        reader.ReadEndArray();
                        var info = new ModuleInfo(number, verb, name, inflection, TrustText.Read(trust, byDefault));
                        _modules.Add(new SegmentModule(info, new RecordedModule(number, verb, name, inflection)));
                    }
                    reader.ReadEndArray();
                    break;
                case Layout.TableOrigins:
                    ReadOrigins(reader);
                    break;
                default:
                    reader.SkipValue(); // a key from a later layout
                    break;
            }
        }
        reader.ReadEndMap();
        return baseTicks;
    }

    // Where modules in the table are, which comes after the modules.
    private void ReadOrigins(CborReader reader)
    {
        var origins = ReadLength(reader.ReadStartArray());
        for (var i = 0; i < origins; i++)
        {
            reader.ReadStartArray();
            var module = reader.ReadInt32();
            if (module < 0 || module >= _modules.Count)
                throw Bad($"it says where module {module} is, which isn't in its table");
            var place = reader.ReadInt32();
            var (daemon, pipeline, key) = (ReadTextOrNull(reader), ReadTextOrNull(reader), ReadTextOrNull(reader));
            reader.ReadEndArray();
            var kind = place == Layout.OriginRecording ? OriginKind.Recording : OriginKind.Meep;
            _modules[module] = _modules[module] with { Origin = new SegmentOrigin(place == Layout.OriginHere ? null : new ModuleOrigin(kind, daemon, pipeline), key) };
        }
        reader.ReadEndArray();
    }

    private SegmentEntry ReadEntry(CborReader reader, ref long last)
    {
        var slots = reader.ReadStartArray() ?? throw Bad("an entry has no length");
        var flags = reader.ReadInt32();
        if ((flags & Layout.Again) != 0)
        {
            var again = reader.ReadInt32();
            if (again < 0 || again >= _entries.Count || _entries[again].IsAgain)
                throw Bad($"an entry is recorded again as entry {again}, which isn't before it");
            for (var i = 2; i < slots; i++)
                reader.SkipValue();
            reader.ReadEndArray();
            return new SegmentEntry { Flags = flags, Again = again, Type = _entries[again].Type };
        }
        if (slots < Layout.EntrySlots)
            throw Bad("an entry is too short");
        var sensitivity = _version == Layout.OldestVersion
            ? Sensitivity.Unmarked
            : Layout.SensitivityOf(flags) ?? throw Bad("an entry's sensitivity is a level this Meep doesn't know");
        var type = reader.ReadInt32();
        if (type < 0 || type >= _types.Count)
            throw Bad($"an entry's type is {type}, which isn't in its table");
        var id = ReadGuid(reader);
        last = checked(last + reader.ReadInt64());
        if (last is < 0 or > 3155378975999999999)
            throw Bad("an entry's time is out of range");
        var created = new DateTime(last, DateTimeKind.Utc);
        int? emitter = null;
        if (reader.PeekState() == CborReaderState.Null)
            reader.ReadNull();
        else if ((emitter = reader.ReadInt32()) is < 0 || emitter >= _modules.Count)
            throw Bad($"an entry's emitter is {emitter}, which isn't in its table");
        long? lifetime = null;
        if (reader.PeekState() == CborReaderState.Null)
            reader.ReadNull();
        else
            lifetime = reader.ReadInt64();
        var parents = new int[ReadLength(reader.ReadStartArray())];
        for (var i = 0; i < parents.Length; i++)
        {
            parents[i] = reader.ReadInt32();
            if (parents[i] < 0 || parents[i] >= _entries.Count)
                throw Bad($"an entry's parent is entry {parents[i]}, which isn't before it");
        }
        reader.ReadEndArray();
        IReadOnlyList<FieldValue>? fields = null;
        string? why = null;
        switch (reader.PeekState())
        {
            case CborReaderState.StartMap:
                var count = ReadLength(reader.ReadStartMap());
                var list = new List<FieldValue>(count);
                var names = _types[type].Fields.Count;
                for (var i = 0; i < count; i++)
                {
                    var field = reader.ReadInt32();
                    if (field < 0 || field >= names)
                        throw Bad($"an entry's field is {field}, which isn't in its type's table");
                    list.Add(new FieldValue(field, ReadValue(reader, 1)));
                }
                reader.ReadEndMap();
                fields = list;
                break;
            case CborReaderState.TextString:
                why = reader.ReadTextString();
                break;
            default:
                reader.ReadNull();
                break;
        }
        long? streamed = null;
        if (slots > Layout.EntrySlots)
        {
            if (reader.PeekState() == CborReaderState.Null)
                reader.ReadNull();
            else
                streamed = reader.ReadInt64();
            for (var i = Layout.EntrySlots + 1; i < slots; i++)
                reader.SkipValue(); // slots from a later layout
        }
        reader.ReadEndArray();
        if ((flags & Layout.Stub) == 0 && fields is null)
            throw Bad("an entry with content has no fields");
        return new SegmentEntry
        {
            Flags = flags,
            Sensitivity = sensitivity,
            Type = type,
            Id = id,
            Created = created,
            Emitter = emitter,
            Lifetime = lifetime,
            Parents = parents,
            Fields = fields,
            Why = why,
            StreamedLength = streamed,
        };
    }

    // A value, as the codec wrote it: CBOR's own kinds, and the tags in Tags.
    private object? ReadValue(CborReader reader, int depth)
    {
        if (depth > _limits.MaxDepth)
            throw Bad($"its values nest more than {_limits.MaxDepth} deep");
        switch (reader.PeekState())
        {
            case CborReaderState.UnsignedInteger:
                var unsigned = reader.ReadUInt64();
                return unsigned <= long.MaxValue ? (long)unsigned : unsigned;
            case CborReaderState.NegativeInteger:
                var magnitude = reader.ReadCborNegativeIntegerRepresentation();
                return magnitude < long.MaxValue ? -1L - (long)magnitude : -BigInteger.One - magnitude;
            case CborReaderState.ByteString:
            case CborReaderState.StartIndefiniteLengthByteString:
                return new ReadOnlyMemory<byte>(reader.ReadByteString());
            case CborReaderState.TextString:
            case CborReaderState.StartIndefiniteLengthTextString:
                return reader.ReadTextString();
            case CborReaderState.StartArray:
                var length = reader.ReadStartArray();
                var items = new List<object?>(Math.Min(length ?? 4, 1024));
                while (reader.PeekState() != CborReaderState.EndArray)
                {
                    if (items.Count >= _limits.MaxItems)
                        throw Bad($"a list holds more than {_limits.MaxItems} items");
                    items.Add(ReadValue(reader, depth + 1));
                }
                reader.ReadEndArray();
                return items;
            case CborReaderState.StartMap:
                return ReadMap(reader, depth, folded: false);
            case CborReaderState.Tag:
                return ReadTagged(reader, depth);
            case CborReaderState.Boolean:
                return reader.ReadBoolean();
            case CborReaderState.Null:
                reader.ReadNull();
                return null;
            case CborReaderState.HalfPrecisionFloat:
                return (double)reader.ReadHalf();
            case CborReaderState.SinglePrecisionFloat:
                return (double)reader.ReadSingle();
            case CborReaderState.DoublePrecisionFloat:
                return reader.ReadDouble();
            default:
                reader.SkipValue(); // undefined, or a simple value this layout doesn't use
                return null;
        }
    }

    private MapValue ReadMap(CborReader reader, int depth, bool folded)
    {
        var length = reader.ReadStartMap();
        var pairs = new List<KeyValuePair<object?, object?>>(Math.Min(length ?? 4, 1024));
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            if (pairs.Count >= _limits.MaxItems)
                throw Bad($"a dictionary holds more than {_limits.MaxItems} items");
            var key = ReadValue(reader, depth + 1);
            pairs.Add(new(key, ReadValue(reader, depth + 1)));
        }
        reader.ReadEndMap();
        return new MapValue(pairs, folded);
    }

    private object? ReadTagged(CborReader reader, int depth)
    {
        var tag = reader.PeekTag();
        switch (tag)
        {
            case CborTag.UnsignedBigNum or CborTag.NegativeBigNum:
                return reader.ReadBigInteger();
            case (CborTag)Tags.Uuid:
                return ReadGuid(reader);
            case CborTag.DecimalFraction:
                reader.ReadTag();
                reader.ReadStartArray();
                var exponent = reader.ReadInt32();
                var mantissa = reader.PeekState() == CborReaderState.Tag ? reader.ReadBigInteger() : (BigInteger)reader.ReadInt64();
                reader.ReadEndArray();
                return new BigDecimal(mantissa, exponent);
        }
        reader.ReadTag();
        switch ((ulong)tag)
        {
            case Tags.Time:
                if (reader.PeekState() == CborReaderState.StartArray)
                {
                    reader.ReadStartArray();
                    var ticks = reader.ReadInt64();
                    var kind = reader.ReadInt32();
                    reader.ReadEndArray();
                    return new DateTime(ticks, kind is >= 0 and <= 2 ? (DateTimeKind)kind : DateTimeKind.Unspecified);
                }
                return new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            case Tags.TimeOffset:
                reader.ReadStartArray();
                var utc = reader.ReadInt64();
                var minutes = reader.ReadInt32();
                reader.ReadEndArray();
                var offset = TimeSpan.FromMinutes(minutes);
                return new DateTimeOffset(utc + offset.Ticks, offset);
            case Tags.Duration:
                return new TimeSpan(reader.ReadInt64());
            case Tags.Entry:
                var entry = reader.ReadInt32();
                // It may be a stub: a message can hold one that came here as one, or couldn't be written.
                if (entry < 0 || entry >= _entries.Count)
                    throw Bad($"a value refers to entry {entry}, which isn't a message before it");
                return new EntryRef(entry);
            case Tags.Module:
                var module = reader.ReadInt32();
                if (module < 0 || module >= _modules.Count)
                    throw Bad($"a value refers to module {module}, which isn't in its table");
                return new ModuleRef(module);
            case Tags.Object:
                reader.ReadStartArray();
                var type = reader.ReadInt32();
                if (type < 0 || type >= _types.Count)
                    throw Bad($"a record's type is {type}, which isn't in its table");
                var count = ReadLength(reader.ReadStartMap());
                var fields = new List<FieldValue>(count);
                for (var i = 0; i < count; i++)
                {
                    var field = reader.ReadInt32();
                    if (field < 0 || field >= _types[type].Fields.Count)
                        throw Bad($"a record's field is {field}, which isn't in its type's table");
                    fields.Add(new FieldValue(field, ReadValue(reader, depth + 1)));
                }
                reader.ReadEndMap();
                reader.ReadEndArray();
                return new ObjectValue(type, fields);
            case Tags.Json:
                return new JsonValue(ReadValue(reader, depth + 1));
            case Tags.Cut:
                reader.ReadStartArray();
                var kept = ReadValue(reader, depth + 1) ?? throw Bad("a cut value keeps nothing");
                var whole = reader.ReadInt64();
                var hash = reader.ReadByteString();
                reader.ReadEndArray();
                return new CutValue(kept, whole, hash);
            case Tags.Exception:
                return ReadException(reader, depth);
            case Tags.FoldedKeys:
                return ReadMap(reader, depth, folded: true);
            default:
                return ReadValue(reader, depth + 1); // a tag this layout doesn't use: its value as it is
        }
    }

    private RecordedException ReadException(CborReader reader, int depth)
    {
        if (depth > _limits.MaxDepth)
            throw Bad($"its values nest more than {_limits.MaxDepth} deep");
        reader.ReadStartArray();
        var type = reader.ReadTextString();
        var message = ReadValue(reader, depth + 1) switch
        {
            string text => text,
            CutValue { Kept: string text } => text,
            _ => "",
        };
        var trace = ReadValue(reader, depth + 1) switch
        {
            string text => text,
            CutValue { Kept: string text } => text,
            _ => null,
        };
        RecordedException? inner = null;
        if (reader.PeekState() == CborReaderState.Null)
        {
            reader.ReadNull();
        }
        else
        {
            if ((ulong)reader.ReadTag() != Tags.Exception)
                throw Bad("an exception's inner exception isn't one");
            inner = ReadException(reader, depth + 1);
        }
        reader.ReadEndArray();
        return new RecordedException(type, message, trace, inner);
    }

    private static Guid ReadGuid(CborReader reader)
    {
        if (reader.ReadTag() != (CborTag)Tags.Uuid)
            throw Bad("an ID isn't a UUID");
        var bytes = reader.ReadByteString();
        if (bytes.Length != 16)
            throw Bad("an ID isn't 16 bytes");
        return new Guid(bytes, bigEndian: true);
    }

    private static string? ReadTextOrNull(CborReader reader)
    {
        if (reader.PeekState() != CborReaderState.Null)
            return reader.ReadTextString();
        reader.ReadNull();
        return null;
    }

    private int ReadLength(int? length)
    {
        if (length is not { } count || count < 0 || count > _limits.MaxItems)
            throw Bad("a list or dictionary has no length, or too long a one");
        return count;
    }

    private static RecordingFormatException Bad(string why) => new($"A segment can't be read: {why}.");
}
