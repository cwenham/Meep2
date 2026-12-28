using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Meep2.Meeplang.Compilation;

/// <summary>
/// The choices of an enumeration, by the names a pipeline writes them with: bare or in quotes, in any case (Q921). A
/// parameter's value, as in <c>mode=append</c>, and what's compared with a message's member, as in
/// <c>msg.Event == deleted</c>, are both read here.
/// </summary>
internal static class Choices
{
    // Weak, so that a plugin's enumeration doesn't keep the plugin loaded.
    private static readonly ConditionalWeakTable<Type, FrozenDictionary<string, object>> s_byName = [];

    /// <summary>The enumeration a type is, or is a nullable one of, or null if it's something else.</summary>
    public static Type? Of(Type type) => (Nullable.GetUnderlyingType(type) ?? type) is { IsEnum: true } choices ? choices : null;

    /// <summary>The choice called <paramref name="name"/>, in any case. A number isn't a choice's name.</summary>
    public static bool TryRead(Type choices, string name, [NotNullWhen(true)] out object? choice) =>
        ByName(choices).TryGetValue(name, out choice);

    /// <summary>The choices' names in lower case, as a pipeline would write them, in order from the lowest.</summary>
    public static IReadOnlyList<string> Names(Type choices) =>
        [.. ByName(choices).OrderBy(c => c.Value).Select(c => c.Key.ToLowerInvariant())];

    /// <summary>Why something written isn't one of the choices, with what they are.</summary>
    public static string WhyNot(Type choices, string name) =>
        $"{(name.Length == 0 ? "Empty text" : name)} isn't one of {ExpressionBinder.FriendlyName(choices)}'s choices: {string.Join(", ", Names(choices))}.{Suggestions.For(name, Names(choices))}";

    // GetNames is in order of the values as if they had no sign, so a choice below zero would come last: Names sorts them.
    private static FrozenDictionary<string, object> ByName(Type choices) =>
        s_byName.GetValue(choices, static type => Enum.GetNames(type)
            .DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(name => name, name => Enum.Parse(type, name), StringComparer.OrdinalIgnoreCase));
}
