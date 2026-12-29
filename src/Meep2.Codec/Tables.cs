using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Codec;

/// <summary>The layout constants a segment is written with, shared by its writer and reader.</summary>
internal static class Layout
{
    /// <summary>
    /// The version of the segment layout: 2 since an entry says how sensitive its message is, so a Meep that doesn't know
    /// about that refuses the segment instead of forgetting it (sensitivity.md, Q853).
    /// </summary>
    public const int Version = 2;

    /// <summary>The oldest layout it reads. Layout 1 says nothing of sensitivity, so its messages are read as unmarked.</summary>
    public const int OldestVersion = 1;

    // An entry's flags.
    public const int Recorded = 1; // a message the module recorded, which a replay emits, not only an ancestor
    public const int Stub = 2; // kept without its content
    public const int Streamed = 4; // its body was streamed, so only its length was recorded
    public const int Again = 8; // a message written earlier in the segment, recorded now: [flags, entry]
    public const int Unwritable = 16; // a stub because it couldn't be written, with the reason

    // How sensitive the message is, in three bits above the flags, so an unmarked one costs nothing: 0 for unmarked, 1 to
    // 4 for delicate to grave, and 5 for benign.
    private const int SensitivityShift = 5;
    private const int SensitivityMask = 7;
    private const int BenignBits = 5;

    /// <summary>A message's level as an entry's flags hold it.</summary>
    public static int FlagsOf(Sensitivity sensitivity) => (sensitivity == Sensitivity.Benign ? BenignBits : (int)sensitivity) << SensitivityShift;

    /// <summary>The level an entry's flags hold, or null if it's none this Meep knows.</summary>
    public static Sensitivity? SensitivityOf(int flags) => ((flags >> SensitivityShift) & SensitivityMask) switch
    {
        BenignBits => Sensitivity.Benign,
        <= (int)Sensitivity.Grave and var level => (Sensitivity)level,
        _ => null,
    };

    // An entry's slots: [flags, type, id, created, emitter, expires, parents, content, streamed length?].
    public const int EntrySlots = 8;

    // The keys of a segment's table.
    public const int TableVersion = 0;
    public const int TableBase = 1;
    public const int TableTypes = 2;
    public const int TableModules = 3;
    public const int TableEntries = 4;
    public const int TableOrigins = 5; // only when there's something to say; a Meep from before it skips it

    // Where a module in the table of origins is: [module, one of these, daemon, pipeline, key].
    public const int OriginHere = 0; // the pipeline that wrote the segment
    public const int OriginMeep = 1;
    public const int OriginRecording = 2;
}

/// <summary>A segment's table of types: each type's name, where it came from, and its fields' names, numbered.</summary>
internal sealed class TypeTable
{
    private readonly Dictionary<Type, int> _byType = [];
    private readonly Dictionary<RecordedType, int> _byRecorded = [];

    public List<TypeEntry> Entries { get; } = [];

    /// <summary>The number of <paramref name="type"/>, adding it with its shape's fields if it's new.</summary>
    public int IndexOf(Type type, Shape shape)
    {
        if (_byType.TryGetValue(type, out var index))
            return index;
        var recorded = RecordedType.Of(type);
        index = Add(recorded);
        foreach (var field in shape.Fields)
            Entries[index].Number(field.Name);
        _byType[type] = index;
        return index;
    }

    /// <summary>The number of a type known only by its recorded name, as a replayed message's is.</summary>
    public int IndexOf(RecordedType type) => _byRecorded.TryGetValue(type, out var index) ? index : Add(type);

    public void Clear()
    {
        _byType.Clear();
        _byRecorded.Clear();
        Entries.Clear();
    }

    private int Add(RecordedType type)
    {
        if (_byRecorded.TryGetValue(type, out var index))
            return index;
        index = Entries.Count;
        Entries.Add(new TypeEntry(type));
        _byRecorded[type] = index;
        return index;
    }
}

/// <summary>A type in a segment's table, with its fields' names, numbered as they're first written.</summary>
internal sealed class TypeEntry(RecordedType type)
{
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);

    public RecordedType Type { get; } = type;

    public List<string> Fields { get; } = [];

    /// <summary>The number of the field called <paramref name="name"/>, adding it if it's new.</summary>
    public int Number(string name)
    {
        if (_numbers.TryGetValue(name, out var number))
            return number;
        number = Fields.Count;
        Fields.Add(name);
        _numbers[name] = number;
        return number;
    }
}

/// <summary>A segment's table of modules: each emitter's number, verb, name, inflection and <c>@trust</c>.</summary>
internal sealed class ModuleTable
{
    private readonly Dictionary<ModuleInfo, int> _indexes = new(ReferenceEqualityComparer.Instance);

    public List<ModuleInfo> Entries { get; } = [];

    public int IndexOf(ModuleInfo module)
    {
        if (_indexes.TryGetValue(module, out var index))
            return index;
        index = Entries.Count;
        Entries.Add(module);
        _indexes[module] = index;
        return index;
    }

    public void Clear()
    {
        _indexes.Clear();
        Entries.Clear();
    }

    /// <summary>What's to be said of where its modules are, by each one's index in the table.</summary>
    public IReadOnlyList<(int Module, SegmentOrigin Origin)> Origins(OriginRule rule)
    {
        List<(int, SegmentOrigin)>? origins = null;
        for (var i = 0; i < Entries.Count; i++)
        {
            if (SegmentOrigin.Of(Entries[i], rule) is { } origin)
                (origins ??= []).Add((i, origin));
        }
        return origins ?? (IReadOnlyList<(int, SegmentOrigin)>)[];
    }
}

/// <summary>Where a module in a segment's table is, as the segment says it.</summary>
/// <param name="Place">The pipeline it's in, or null for the one that wrote the segment.</param>
/// <param name="Key">The key it has there, or null if that isn't known or isn't said.</param>
internal sealed record SegmentOrigin(ModuleOrigin? Place, string? Key)
{
    /// <summary>What <paramref name="rule"/> lets a segment say of where a module is, or null for nothing.</summary>
    public static SegmentOrigin? Of(ModuleInfo module, OriginRule rule) => module.Origin switch
    {
        null => rule == OriginRule.All && module.Key is { } key ? new SegmentOrigin(null, key) : null,
        // Still said to be from elsewhere, or the reader would take it for the writer's own.
        { } place when rule == OriginRule.Hidden => new SegmentOrigin(new ModuleOrigin(place.Kind, null, null), null),
        { } place => new SegmentOrigin(place, module.Key),
    };
}

/// <summary>What a module's <c>@trust</c> is written as: the permissions it trusts with, and whether it's the default.</summary>
internal static class TrustText
{
    public static IReadOnlyList<string>? Of(ModuleInfo module) =>
        module.Trust is { } trust ? [.. trust.Permissions.Select(p => p.ToString())] : null;

    public static bool ByDefault(ModuleInfo module) => module.Trust?.ByDefault ?? false;

    public static ModuleTrust? Read(IReadOnlyList<string>? permissions, bool byDefault) =>
        permissions is null ? null : new ModuleTrust([.. permissions.Select(PermissionName.Parse)], byDefault);
}
