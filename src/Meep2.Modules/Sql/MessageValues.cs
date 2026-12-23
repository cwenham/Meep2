using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>One of a message's values, with the column it's stored in by the convention (sql.md).</summary>
/// <param name="Column">The column's name.</param>
/// <param name="Value">The value.</param>
/// <param name="Type">For one of a type's properties, its .NET type, which decides the column's type in a table Meep makes; null for a value only known when it arrives.</param>
internal sealed record MessageValue(string Column, object? Value, Type? Type)
{
    /// <summary>Whether it's a member every message has, <c>Id</c> or <c>Created</c>, rather than one of its own.</summary>
    public bool IsImplicit { get; init; }

    /// <summary>Whether it's part of the key a table Meep makes for the message has.</summary>
    public bool IsKey { get; init; }

    /// <summary>Whether a table Meep makes indexes its column, and uniquely.</summary>
    public bool IsIndexed { get; init; }

    /// <inheritdoc cref="IsIndexed"/>
    public bool IsUnique { get; init; }
}

/// <summary>
/// A message's values by the convention Insert, Update and Delete follow when no columns are named (sql.md, Q766): a
/// typed message's data properties, as its <see cref="TableLayout"/> says; or, for a message whose members are only
/// known when it arrives, those members. Every message's <c>Id</c> and <c>Created</c> come too, unless it has members
/// of those names, which win (Q768): so a JSON object's own <c>id</c> is its key, and a row read back keeps the
/// <c>Id</c> it was stored with.
/// </summary>
internal static class MessageValues
{
    /// <summary>The values of <paramref name="message"/>, in the order a table Meep makes has its columns.</summary>
    public static IReadOnlyList<MessageValue> Of(Message message)
    {
        var layout = TableLayout.Of(message.GetType());
        if (!layout.IsDynamic)
        {
            return [.. layout.Columns.Select(c => new MessageValue(c.Column, c.ValueOf(message), c.Type)
            {
                IsImplicit = c.IsImplicit,
                IsKey = c.IsKey,
                IsIndexed = c.IsIndexed,
                IsUnique = c.IsUnique,
            })];
        }

        var members = (IHasDynamicMembers)message;
        var own = new List<MessageValue>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in members.MemberNames)
        {
            if (!names.Add(name) || !members.TryGetMember(name, out var value))
                continue;
            own.Add(new MessageValue(name, value, Type: null) { IsKey = string.Equals(name, "Id", StringComparison.OrdinalIgnoreCase) });
        }
        var values = new List<MessageValue>();
        if (!names.Contains("Id"))
            values.Add(new MessageValue("Id", message.Id, typeof(Guid)) { IsImplicit = true, IsKey = true });
        values.AddRange(own);
        if (!names.Contains("Created"))
            values.Add(new MessageValue("Created", message.Created, typeof(DateTime)) { IsImplicit = true });
        return values;
    }

    /// <summary>The table a message goes to when none is named: the one a row was read from, or its type's (Q769).</summary>
    public static string TableOf(Message message) =>
        message is Row { SourceTable: { } table } ? table : TableLayout.Of(message.GetType()).Table;
}
