using System.Reflection;
using System.Runtime.CompilerServices;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Codec;

/// <summary>
/// How a type is written and made again: the fields it's written as, and the constructor and setters it's made with,
/// worked out once by reflection (Q429), or its own <see cref="IRecordable{TSelf}"/> methods.
/// </summary>
/// <remarks>
/// <para>
/// The fields are the constructor's parameters and the public properties with a public <c>set</c> or <c>init</c>,
/// matched by name. A property that's only worked out from others, such as <c>JsonMessage.Text</c>, isn't a field, nor
/// is anything internal to the type, such as <c>HttpRequest.Streamed</c>, nor what every message has, which the codec
/// writes itself.
/// </para>
/// <para>Shapes are held weakly by their type, as <c>MessageJson</c>'s properties are, so a plugin's types can unload.</para>
/// </remarks>
internal sealed class Shape
{
    private static readonly ConditionalWeakTable<Type, Shape> s_shapes = new();
    private static readonly ConditionalWeakTable<Type, StrongBox<bool>> s_live = new();

    private Shape(Type type)
    {
        Type = type;
        if (FindRecordable(type) is { } recordable)
        {
            Recordable = recordable;
            Fields = [];
            return;
        }
        var readable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true }
                && p.DeclaringType != typeof(Message) && p.PropertyType != typeof(Family) && !IsLive(p.PropertyType))
            .OrderBy(p => p.MetadataToken)
            .ToList();
        Constructor = ChooseConstructor(type, readable);
        var parameters = Constructor?.GetParameters() ?? [];
        var fields = new List<ShapeField>();
        foreach (var property in readable)
        {
            var parameter = Array.FindIndex(parameters, p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            // A setter of any kind: ErrorMessage.AnsweredBy is set inside the runtime, but says which gate answered.
            var setter = property.SetMethod is not null ? property : null;
            if (parameter < 0 && setter is null)
                continue; // worked out from others, so not written
            fields.Add(new ShapeField(property.Name, property, setter, parameter, parameter >= 0 ? parameters[parameter].ParameterType : property.PropertyType));
        }
        Fields = [.. fields];
        Parameters = [.. parameters.Select(p => fields.FindIndex(f => f.Parameter == p.Position))];
        ParameterTypes = [.. parameters.Select(p => p.ParameterType)];
        CanMake = Constructor is not null && Parameters.All(index => index >= 0);
    }

    /// <summary>The type.</summary>
    public Type Type { get; }

    /// <summary>Its own way to be written and read, if it has one.</summary>
    public RecordableMethods? Recordable { get; }

    /// <summary>The fields it's written as, in the order its properties are declared.</summary>
    public ShapeField[] Fields { get; }

    /// <summary>The constructor it's made with, or null if it has none that fits.</summary>
    public ConstructorInfo? Constructor { get; }

    /// <summary>For each of the constructor's parameters, the field that gives it.</summary>
    public int[] Parameters { get; } = [];

    /// <summary>The constructor's parameters' types.</summary>
    public Type[] ParameterTypes { get; } = [];

    /// <summary>Whether it can be made again by reflection.</summary>
    public bool CanMake { get; }

    /// <summary>The shape of <paramref name="type"/>.</summary>
    public static Shape Of(Type type) => s_shapes.GetValue(type, static t => new Shape(t));

    /// <summary>
    /// Whether values of <paramref name="type"/> live in this process only and are never written: leases, streams, tasks,
    /// delegates, anything that's disposed (a running pipeline, a socket), and lists of them.
    /// </summary>
    public static bool IsLive(Type type) => s_live.GetValue(type, static t => new StrongBox<bool>(FindLive(t))).Value;

    private static bool FindLive(Type type)
    {
        if (typeof(Lease).IsAssignableFrom(type) || typeof(Stream).IsAssignableFrom(type) || typeof(Task).IsAssignableFrom(type)
            || typeof(Delegate).IsAssignableFrom(type))
            return true;
        if (!type.IsValueType && type != typeof(object) && (typeof(IDisposable).IsAssignableFrom(type) || typeof(IAsyncDisposable).IsAssignableFrom(type)))
            return true;
        if (type.IsArray)
            return FindLive(type.GetElementType()!);
        return type.IsGenericType && type.GetGenericArguments().Any(FindLive);
    }

    // The constructor whose every parameter is a readable property of the same name: a public one before any other,
    // then the one with the most parameters. A record's copy constructor isn't one.
    private static ConstructorInfo? ChooseConstructor(Type type, List<PropertyInfo> readable)
    {
        if (type.IsAbstract)
            return null;
        var candidates = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(c => c.GetParameters() is var parameters
                && !(parameters.Length == 1 && parameters[0].ParameterType == type)
                && parameters.All(p => readable.Any(r => string.Equals(r.Name, p.Name, StringComparison.OrdinalIgnoreCase)
                    && Fits(r.PropertyType, p.ParameterType))))
            .OrderByDescending(c => c.IsPublic)
            .ThenByDescending(c => c.GetParameters().Length)
            .ToList();
        return candidates.FirstOrDefault();
    }

    // Whether a property's value can be given to a constructor's parameter: the same type, or bytes or a list held
    // another way, as AuthorityKey's constructor takes a byte[] for its ReadOnlyMemory<byte> Key.
    private static bool Fits(Type property, Type parameter)
    {
        if (parameter.IsAssignableFrom(property))
            return true;
        if (Nullable.GetUnderlyingType(parameter) == property || Nullable.GetUnderlyingType(property) == parameter)
            return true;
        if (IsBytes(property) && IsBytes(parameter))
            return true;
        return Element(property) is { } item && Element(parameter) == item;
    }

    private static bool IsBytes(Type type) =>
        type == typeof(byte[]) || type == typeof(ReadOnlyMemory<byte>) || type == typeof(Memory<byte>) || type == typeof(ArraySegment<byte>);

    private static Type? Element(Type type)
    {
        if (type.IsArray)
            return type.GetElementType();
        if (type == typeof(string) || !type.IsGenericType)
            return null;
        return type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?
            .GetGenericArguments()[0];
    }

    private static RecordableMethods? FindRecordable(Type type)
    {
        if (!typeof(Message).IsAssignableFrom(type))
            return null;
        if (!type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRecordable<>) && i.GetGenericArguments()[0] == type))
            return null;
        var invoker = typeof(RecordableInvoker<>).MakeGenericType(type);
        return new RecordableMethods(
            invoker.GetMethod(nameof(RecordableInvoker<>.Write))!.CreateDelegate<Action<Message, RecordWriter>>(),
            invoker.GetMethod(nameof(RecordableInvoker<>.Read))!.CreateDelegate<Func<RecordReader, Message>>());
    }

    // Calls a type's static IRecordable methods without knowing the type at compile time.
    private static class RecordableInvoker<T>
        where T : Message, IRecordable<T>
    {
        public static void Write(Message message, RecordWriter writer) => T.Write((T)message, writer);

        public static Message Read(RecordReader reader) => T.Read(reader);
    }
}

/// <summary>
/// A field of a shape: its name, the property it's read from, the property it's set with if any, the constructor
/// parameter it gives (or -1), and the type it's read back as: the parameter's, or the property's.
/// </summary>
internal sealed record ShapeField(string Name, PropertyInfo Property, PropertyInfo? Setter, int Parameter, Type ValueType);

/// <summary>A type's own <see cref="IRecordable{TSelf}"/> methods.</summary>
internal sealed record RecordableMethods(Action<Message, RecordWriter> Write, Func<RecordReader, Message> Read);
