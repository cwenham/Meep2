using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Scripting;

/// <summary>
/// What a script may read of a message and the values in it: public properties, members of JSON and of messages
/// whose members are only known when they arrive, entries of dictionaries, and items of lists counted from 1, as
/// Lua counts. Only ever data: no method is called but a property's getter, and values that would reach the rest of
/// the process, such as types, streams, tasks and leases, read as nothing.
/// </summary>
/// <remarks>
/// One reader serves one run of a script. It keeps the lists it had to make from sequences, and where iteration is
/// up to, until <see cref="Clear"/>. A message more sensitive than the one the run is for reads as an
/// <see cref="UnreadableMessage"/>, however it's reached.
/// </remarks>
internal sealed class MemberReader
{
    // Weak on the type, so a plugin's types don't stay loaded because a getter was cached for them.
    private static readonly ConditionalWeakTable<Type, Getters> s_getters = new();

    private static readonly string[] s_blockedNamespaces =
        ["System.Reflection", "System.IO", "System.Threading", "System.Runtime", "System.Diagnostics", "System.Net.Sockets", "System.Security", "Microsoft."];

    private readonly Dictionary<object, object?[]> _lists = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, Keys> _keys = new(ReferenceEqualityComparer.Instance);

    /// <summary>The message the run is for, or null for a run without one, which reads no messages.</summary>
    public Message? For { get; set; }

    /// <summary>Forgets what this run made, ready for the next.</summary>
    public void Clear()
    {
        For = null;
        _lists.Clear();
        _keys.Clear();
    }

    /// <summary>A value as this run may see it: a message that's too sensitive for it as an <see cref="UnreadableMessage"/>.</summary>
    public object? Shown(object? value) =>
        value is Message message && For is { } reading && !AncestorReads.Allows(reading, message) ? new UnreadableMessage(reading, message) : value;

    /// <summary>
    /// Reads a member by name, or an item by its position from 1. False if there's none; the value is then nothing,
    /// as Lua has it.
    /// </summary>
    /// <exception cref="Meep2.SDK.Modules.EvaluationException">It's of a message too sensitive to read here.</exception>
    public bool TryRead(object target, object? key, out object? value)
    {
        var found = TryFind(target, key, out value);
        value = Shown(value);
        return found;
    }

    /// <summary>
    /// Reads as <see cref="TryRead"/> does, but gives a message as it is, however sensitive, for a reader that has asked
    /// whether the line exposes it.
    /// </summary>
    public bool TryFind(object target, object? key, out object? value)
    {
        if (target is UnreadableMessage unreadable)
            throw unreadable.Refused();
        value = null;
        switch (target)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } json when key is string name:
                if (!json.TryGetProperty(name, out var property))
                    return false;
                value = property;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Array } array when key is long position:
                if (position < 1 || position > array.GetArrayLength())
                    return false;
                value = array[(int)(position - 1)];
                return true;
            case JsonElement:
                return false;
            case IDictionary dictionary when key is string name:
                if (!dictionary.Contains(name))
                    return false;
                value = dictionary[name];
                return true;
            case IReadOnlyDictionary<string, string> strings when key is string name:
                if (!strings.TryGetValue(name, out var text))
                    return false;
                value = text;
                return true;
            case IReadOnlyDictionary<string, object?> objects when key is string name:
                return objects.TryGetValue(name, out value);
            case IList list when key is long position:
                if (position < 1 || position > list.Count)
                    return false;
                value = list[(int)(position - 1)];
                return true;
        }

        if (key is string member)
        {
            if (Getters.For(target.GetType()).TryGet(member, out var getter))
            {
                value = getter(target);
                return true;
            }
            if (target is IHasDynamicMembers dynamic)
                return dynamic.TryGetMember(member, out value);
            return false;
        }
        if (key is long index && IsSequence(target))
        {
            var items = Items(target);
            if (index < 1 || index > items.Length)
                return false;
            value = items[index - 1];
            return true;
        }
        return false;
    }

    /// <summary>How many items a list has, or 0 for anything else.</summary>
    public int Length(object target) => target switch
    {
        UnreadableMessage unreadable => throw unreadable.Refused(),
        JsonElement { ValueKind: JsonValueKind.Array } array => array.GetArrayLength(),
        JsonElement => 0,
        IList list => list.Count,
        _ when IsSequence(target) => Items(target).Length,
        _ => 0,
    };

    /// <summary>The key after <paramref name="key"/> when iterating, or after none for the first. False when there's none.</summary>
    public bool TryNext(object target, object? key, out object? next)
    {
        if (!_keys.TryGetValue(target, out var keys))
            _keys[target] = keys = new Keys(KeysOf(target));
        var at = key is null ? 0 : keys.Positions.TryGetValue(key, out var position) ? position + 1 : keys.List.Length;
        next = at < keys.List.Length ? keys.List[at] : null;
        return next is not null;
    }

    /// <summary>
    /// Whether a value may be shown to a script at all. Types, members, assemblies, delegates, streams, tasks and
    /// the like would reach the rest of the process, and a lease is a live resource.
    /// </summary>
    public static bool IsBlocked(Type type)
    {
        if (type.IsPointer || type.IsByRef || type == typeof(nint) || type == typeof(nuint)
            || typeof(MemberInfo).IsAssignableFrom(type) || typeof(Assembly).IsAssignableFrom(type) || typeof(Module).IsAssignableFrom(type)
            || typeof(Delegate).IsAssignableFrom(type) || typeof(Stream).IsAssignableFrom(type) || typeof(Task).IsAssignableFrom(type)
            || typeof(Lease).IsAssignableFrom(type) || typeof(IServiceProvider).IsAssignableFrom(type))
            return true;
        var space = type.Namespace ?? "";
        if (s_blockedNamespaces.Any(blocked => space.StartsWith(blocked, StringComparison.Ordinal)))
            return true;
        // A sequence of what's blocked, such as a message's leases.
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) && IsBlocked(type.GetGenericArguments()[0]);
    }

    // Whether a value is a sequence that isn't text or a dictionary, whose items a script reads by position.
    private static bool IsSequence(object target) => target is IEnumerable and not string and not IDictionary;

    private object?[] Items(object target)
    {
        if (!_lists.TryGetValue(target, out var items))
            _lists[target] = items = [.. ((IEnumerable)target).Cast<object?>()];
        return items;
    }

    private object[] KeysOf(object target) => target switch
    {
        UnreadableMessage unreadable => throw unreadable.Refused(),
        JsonElement { ValueKind: JsonValueKind.Object } json => [.. json.EnumerateObject().Select(p => (object)p.Name)],
        JsonElement { ValueKind: JsonValueKind.Array } array => Positions(array.GetArrayLength()),
        JsonElement => [],
        IDictionary dictionary => [.. dictionary.Keys.OfType<string>()],
        IReadOnlyDictionary<string, string> strings => [.. strings.Keys],
        IReadOnlyDictionary<string, object?> objects => [.. objects.Keys],
        IList list => Positions(list.Count),
        _ when IsSequence(target) => Positions(Items(target).Length),
        IHasDynamicMembers dynamic => [.. Getters.For(target.GetType()).Names, .. dynamic.MemberNames.Where(n => !Getters.For(target.GetType()).TryGet(n, out _))],
        _ => [.. Getters.For(target.GetType()).Names],
    };

    private static object[] Positions(int count) => [.. Enumerable.Range(1, count).Select(i => (object)(long)i)];

    private sealed class Keys(object[] list)
    {
        public object[] List { get; } = list;

        public Dictionary<object, int> Positions { get; } = list.Select((key, i) => (key, i)).ToDictionary(p => p.key, p => p.i);
    }

    // A type's readable properties, by name, as compiled getters.
    private sealed class Getters
    {
        private readonly Dictionary<string, Func<object, object?>> _byName;

        private Getters(Type type)
        {
            _byName = new(StringComparer.Ordinal);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0 || property.GetMethod is not { IsPublic: true } || IsBlocked(property.PropertyType)
                    || _byName.ContainsKey(property.Name))
                    continue;
                var target = Expression.Parameter(typeof(object));
                var read = Expression.Property(Expression.Convert(target, type), property);
                _byName[property.Name] = Expression.Lambda<Func<object, object?>>(Expression.Convert(read, typeof(object)), target).Compile();
            }
            Names = [.. _byName.Keys.Order(StringComparer.Ordinal)];
        }

        public string[] Names { get; }

        public static Getters For(Type type) => s_getters.GetValue(type, static t => new Getters(t));

        public bool TryGet(string name, out Func<object, object?> getter) => _byName.TryGetValue(name, out getter!);
    }
}
