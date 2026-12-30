using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meep2.SDK.Messages;

namespace Meep2.Scripting.Templates;

/// <summary>
/// How Liquid's <c>json</c> filter writes a message: what's in it, and not what it was made from, which could be more
/// sensitive (sensitivity.md, Q843), and always ends with the pipeline's own credential, whose holder is a person.
/// </summary>
internal static class LiquidJson
{
    private static readonly HashSet<string> s_family = [nameof(Message.Parents), nameof(Message.Parent), nameof(Message.Fam), nameof(Message.EmittedBy), nameof(Message.Leases)];

    /// <summary>Options for one library: they keep what they learn of each type, so ones shared by all would keep a plugin's types loaded.</summary>
    public static JsonSerializerOptions Options() => new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { LeaveOut } } };

    // Leaves out a message's family, and anything a template couldn't read by its name either.
    private static void LeaveOut(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object)
            return;
        var isMessage = typeof(Message).IsAssignableFrom(type.Type);
        for (var i = type.Properties.Count - 1; i >= 0; i--)
        {
            var property = type.Properties[i];
            if (MemberReader.IsBlocked(property.PropertyType) || (isMessage && s_family.Contains(property.Name)))
                type.Properties.RemoveAt(i);
        }
    }
}
