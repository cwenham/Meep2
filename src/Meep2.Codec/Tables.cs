using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Codec;

/// <summary>The layout constants a segment is written with, shared by its writer and reader.</summary>
internal static class Layout
{
    /// <summary>The version of the segment layout.</summary>
    public const int Version = 1;

    // An entry's flags.
    public const int Recorded = 1; // a message the module recorded, which a replay emits, not only an ancestor
    public const int Stub = 2; // kept without its content
    public const int Streamed = 4; // its body was streamed, so only its length was recorded
    public const int Again = 8; // a message written earlier in the segment, recorded now: [flags, entry]
    public const int Unwritable = 16; // a stub because it couldn't be written, with the reason

    // An entry's slots: [flags, type, id, created, emitter, expires, parents, content, streamed length?].
    public const int EntrySlots = 8;

    // The keys of a segment's table.
    public const int TableVersion = 0;
    public const int TableBase = 1;
    public const int TableTypes = 2;
    public const int TableModules = 3;
    public const int TableEntries = 4;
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
