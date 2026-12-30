using System.Reflection;
using System.Runtime.CompilerServices;

namespace Meep2.SDK.Messages;

/// <summary>
/// Which types of message hold other messages, as a batch does its items. Such a message has all that they have, so
/// nothing can say it's less sensitive than they are (<c>@lower</c>, sensitivity.md, Q842).
/// </summary>
public static class HeldMessages
{
    // Weak on the type, so a plugin's types don't stay loaded because of an answer kept for them.
    private static readonly ConditionalWeakTable<Type, StrongBox<bool>> s_known = new();

    /// <summary>
    /// Whether a message of this type holds others: in a property of its own that's a message or a collection of them, not
    /// in its <see cref="Message.Parents"/>, which every message has.
    /// </summary>
    public static bool In(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        return s_known.GetValue(messageType, static type => new StrongBox<bool>(type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Any(property => property.DeclaringType != typeof(Message) && Holds(property.PropertyType)))).Value;
    }

    private static bool Holds(Type type) =>
        typeof(Message).IsAssignableFrom(type)
        || type.GetInterfaces().Append(type).Any(each => each.IsGenericType
            && each.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            && each.GetGenericArguments()[0] is var item
            && (typeof(Message).IsAssignableFrom(item) || (IsPair(item) && item.GetGenericArguments().Any(Holds))));

    private static bool IsPair(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>);
}
