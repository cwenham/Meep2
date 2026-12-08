using System.Text;
using Meep2.SDK.Messages;

namespace Meep2.Codec;

/// <summary>Where a recorded type came from: its full name, and the assembly and version it was in.</summary>
/// <param name="Name">The type's full name, such as <c>Meep2.Modules.HttpRequest</c>.</param>
/// <param name="Assembly">Its assembly's name, which for a plugin's type is the plugin's.</param>
/// <param name="Version">Its assembly's version.</param>
public sealed record RecordedType(string Name, string Assembly, string Version)
{
    /// <summary>The type's name without its namespace, as a person would call it.</summary>
    public string ShortName => Name[(Name.LastIndexOf('.') + 1)..];

    // Weak, so a plugin's message types don't keep the plugin loaded.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, RecordedType> s_types = new();

    /// <summary>Where <paramref name="type"/> came from: worked out once for each type, as each saved message has a table of its own.</summary>
    public static RecordedType Of(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return s_types.GetValue(type, Find);
    }

    private static RecordedType Find(Type type)
    {
        var assembly = type.Assembly;
        var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString()
            ?? "";
        return new RecordedType(type.FullName ?? type.Name, assembly.GetName().Name ?? "", version);
    }
}

/// <summary>
/// A message whose type isn't loaded here, such as a plugin's, read back from a recording (Q429). Its fields are read by
/// name, as a JSON message's are, so <c>msg.Total</c> still works on it.
/// </summary>
public sealed record RecordedMessage : Message, IHasDynamicMembers, IHasText
{
    /// <summary>Makes one from what a recording held.</summary>
    public RecordedMessage(RecordedType type, IReadOnlyDictionary<string, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(fields);
        Type = type;
        Fields = fields;
    }

    /// <summary>The type it was recorded as.</summary>
    public RecordedType Type { get; }

    /// <summary>Its fields, by name, in the order they were recorded.</summary>
    public IReadOnlyDictionary<string, object?> Fields { get; }

    /// <summary>Its <c>Text</c> field, if it has one, otherwise its description.</summary>
    public string Text => Fields.TryGetValue("Text", out var text) && text is string value ? value : ToString();

    /// <inheritdoc/>
    public bool TryGetMember(string name, out object? value) => Fields.TryGetValue(name, out value);

    /// <inheritdoc/>
    IEnumerable<string> IHasDynamicMembers.MemberNames => Fields.Keys;

    /// <summary>Prints the type it was recorded as, and its fields.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Type = ").Append(Type.ShortName);
        foreach (var (name, value) in Fields)
            builder.Append(", ").Append(name).Append(" = ").Append(value);
        return true;
    }
}

/// <summary>
/// An ancestor kept without its content (Q415, Q428): its ID, type, emitter, time and parents, so <c>fam.X</c> finds it
/// and a gate can walk past it, but <c>fam.X.Field</c> on it finds nothing. A message that couldn't be written is kept
/// as one too, with the reason (Q439).
/// </summary>
public sealed record MessageStub : Message, IHasDynamicMembers
{
    /// <summary>Makes a stub of a message of <paramref name="type"/>.</summary>
    public MessageStub(RecordedType type, string? why = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        Type = type;
        Why = why;
    }

    /// <summary>The type of the message it stands for.</summary>
    public RecordedType Type { get; }

    /// <summary>Why it's a stub, if it isn't only an ancestor kept without content: the message couldn't be written or read.</summary>
    public string? Why { get; }

    /// <summary>Finds no member: a stub has no content.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        value = null;
        return false;
    }

    /// <inheritdoc/>
    public override string ToText() => Why is null ? $"({Type.ShortName}, recorded without its content)" : $"({Type.ShortName}, not recorded: {Why})";

    /// <summary>Prints the type it stands for, and why it's a stub.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Type = ").Append(Type.ShortName);
        if (Why is not null)
            builder.Append(", Why = ").Append(Why);
        return true;
    }
}
