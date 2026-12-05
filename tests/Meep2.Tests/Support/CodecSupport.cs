using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Meep2.Codec;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;

namespace Meep2.Tests.Support;

/// <summary>Writes messages to a recording in memory and reads them back.</summary>
internal static class Recordings
{
    /// <summary>The bytes of a recording of <paramref name="messages"/>.</summary>
    public static byte[] Write(IEnumerable<Message> messages, WriteOptions? options = null, RecordingHeader? header = null, IRecordingSigner? signer = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new RecordingWriter(stream, header ?? new RecordingHeader { MeepVersion = "test", Started = FakeTime.Start.UtcDateTime }, options, signer, leaveOpen: true))
        {
            foreach (var message in messages)
                writer.Add(message);
        }
        return stream.ToArray();
    }

    /// <summary>Every message a recording holds, each segment read in turn.</summary>
    public static List<ReadMessage> Read(byte[] recording, BuildOptions? options = null)
    {
        using var reader = RecordingReader.Open(new MemoryStream(recording));
        return [.. reader.ReadSegments().SelectMany(s => s.Read(options).Messages)];
    }

    /// <summary><paramref name="messages"/>, written and read back.</summary>
    public static List<ReadMessage> RoundTrip(IEnumerable<Message> messages, WriteOptions? options = null, BuildOptions? build = null) =>
        Read(Write(messages, options), build);

    /// <summary>A module of a pipeline, as the runtime stamps a message with.</summary>
    public static ModuleInfo Module(int number, string verb, string? name = null, string? inflection = null) =>
        new(number, verb, name, inflection);

    /// <summary><paramref name="message"/> as if <paramref name="emitter"/> emitted it, with <paramref name="parents"/>.</summary>
    public static T Emitted<T>(T message, ModuleInfo emitter, params Message[] parents)
        where T : Message
    {
        message.EmittedBy = emitter;
        if (parents.Length > 0)
            message.SetParents(new Parents(parents));
        return message;
    }
}

/// <summary>
/// Makes a sample of any message type from its constructor and setters, with a value of every field filled in, and
/// says how two messages' fields differ: for round-tripping every message type there is without a test for each.
/// </summary>
internal static class Samples
{
    private static readonly DateTime s_time = new(2026, 12, 5, 10, 30, 15, 123, DateTimeKind.Utc);

    /// <summary>A sample of <paramref name="type"/>, or null if it can't be made from its fields.</summary>
    public static Message? Make(Type type)
    {
        var constructor = Constructor(type);
        if (constructor is null)
            return null;
        var arguments = constructor.GetParameters().Select(p => Value(p.ParameterType, p.Name ?? "")).ToArray();
        if (arguments.Any(a => a is Unmakeable))
            return null;
        var message = (Message)constructor.Invoke(arguments);
        foreach (var property in Settable(type))
        {
            var value = Value(property.PropertyType, property.Name);
            if (value is not Unmakeable)
                property.SetValue(message, value);
        }
        return message;
    }

    /// <summary>How <paramref name="read"/>'s fields differ from <paramref name="written"/>'s, or null if they don't.</summary>
    public static string? Difference(Message written, Message read)
    {
        if (read.GetType() != written.GetType())
            return $"read back as {read.GetType().Name}, not {written.GetType().Name}";
        foreach (var property in Fields(written.GetType()))
        {
            if (Differs(property.GetValue(written), property.GetValue(read)) is { } why)
                return $"{property.Name}: {why}";
        }
        return null;
    }

    // The properties a message is written as: public getters with a setter or a constructor parameter of the same name.
    private static IEnumerable<PropertyInfo> Fields(Type type)
    {
        var parameters = Constructor(type)?.GetParameters().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.DeclaringType != typeof(Message) && p.GetIndexParameters().Length == 0 && p.PropertyType != typeof(Family))
            .Where(p => p.SetMethod is not null || parameters.Contains(p.Name));
    }

    private static IEnumerable<PropertyInfo> Settable(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.DeclaringType != typeof(Message) && p.SetMethod is not null && p.GetIndexParameters().Length == 0);

    private static ConstructorInfo? Constructor(Type type) =>
        type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(c => !(c.GetParameters() is [var only] && only.ParameterType == type))
            .OrderByDescending(c => c.IsPublic)
            .ThenByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();

    private sealed class Unmakeable;

    private static object? Value(Type type, string name)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Value(underlying, name);
        if (type == typeof(string))
            return $"{name} text, ünïcode ✓";
        if (type == typeof(bool))
            return true;
        if (type == typeof(int))
            return 42;
        if (type == typeof(long))
            return 4_200_000_000L;
        if (type == typeof(short))
            return (short)7;
        if (type == typeof(byte))
            return (byte)9;
        if (type == typeof(double))
            return 2.5;
        if (type == typeof(float))
            return 1.5f;
        if (type == typeof(decimal))
            return 12.34m;
        if (type == typeof(BigDecimal))
            return BigDecimal.Parse("1.000000000000000000000000000000001");
        if (type == typeof(BigInteger))
            return BigInteger.Pow(2, 80);
        if (type == typeof(DateTime))
            return s_time;
        if (type == typeof(DateTimeOffset))
            return new DateTimeOffset(s_time.Ticks, TimeSpan.FromHours(-5));
        if (type == typeof(TimeSpan))
            return TimeSpan.FromMilliseconds(1500);
        if (type == typeof(Guid))
            return Guid.Parse("0193a7c4-5b6e-7f00-8a1b-2c3d4e5f6071");
        if (type == typeof(Uri))
            return new Uri("https://example.com/path?q=1");
        if (type.IsEnum)
            return Enum.GetValues(type).Cast<object>().Last();
        if (type == typeof(ReadOnlyMemory<byte>))
            return new ReadOnlyMemory<byte>([1, 2, 3, 250]);
        if (type == typeof(byte[]))
            return new byte[] { 4, 5, 6 };
        if (type == typeof(JsonElement))
            return JsonDocument.Parse("""{"a":[1,2.5,"x",true,null],"b":{"c":12345678901234567890123}}""").RootElement.Clone();
        if (type == typeof(Message))
            return new TextMessage("held");
        if (type == typeof(Exception))
            return Thrown();
        if (type == typeof(ModuleInfo))
            return Recordings.Module(3, "Gate", "Door");
        if (type == typeof(object))
            return "an object";
        if (Pairs(type) is ({ } key, { } item))
        {
            var dictionary = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(key, item),
                key == typeof(string) ? [StringComparer.OrdinalIgnoreCase] : [])!;
            var sampleKey = key == typeof(string) ? "Content-Type" : Value(key, name);
            var sampleItem = Value(item, name);
            if (sampleKey is Unmakeable or null || sampleItem is Unmakeable)
                return new Unmakeable();
            dictionary[sampleKey] = sampleItem;
            return type.IsAssignableFrom(dictionary.GetType()) ? dictionary : new Unmakeable();
        }
        if (Element(type) is { } element)
        {
            var one = Value(element, name);
            if (one is Unmakeable)
                return new Unmakeable();
            var array = Array.CreateInstance(element, 2);
            array.SetValue(one, 0);
            array.SetValue(one, 1);
            if (type.IsAssignableFrom(array.GetType()))
                return array;
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
            list.Add(one);
            list.Add(one);
            return type.IsAssignableFrom(list.GetType()) ? list : new Unmakeable();
        }
        if (type.IsValueType || type.IsAbstract || type.IsInterface)
            return type.IsValueType ? Activator.CreateInstance(type) : new Unmakeable();
        var constructor = Constructor(type);
        if (constructor is null)
            return new Unmakeable();
        var arguments = constructor.GetParameters().Select(p => Value(p.ParameterType, p.Name ?? "")).ToArray();
        return arguments.Any(a => a is Unmakeable) ? new Unmakeable() : constructor.Invoke(arguments);
    }

    private static Exception Thrown()
    {
        try
        {
            try
            {
                throw new FormatException("the inner one");
            }
            catch (Exception inner)
            {
                throw new InvalidOperationException("the outer one", inner);
            }
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static (Type?, Type?) Pairs(Type type)
    {
        var candidates = type.IsInterface ? type.GetInterfaces().Append(type) : type.GetInterfaces();
        foreach (var candidate in candidates)
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() is var definition
                && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)))
                return (candidate.GetGenericArguments()[0], candidate.GetGenericArguments()[1]);
        }
        return (null, null);
    }

    private static Type? Element(Type type)
    {
        if (type == typeof(string))
            return null;
        if (type.IsArray)
            return type.GetElementType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return type.GetGenericArguments()[0];
        return type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
    }

    // Whether two values differ, comparing collections by their items, bytes by their bytes, JSON by its text,
    // messages by ID, and exceptions by type, message and inner exception.
    private static string? Differs(object? written, object? read)
    {
        switch (written)
        {
            case null:
                return read is null ? null : $"wrote null, read {read}";
            case ReadOnlyMemory<byte> bytes:
                return read is ReadOnlyMemory<byte> readBytes && bytes.Span.SequenceEqual(readBytes.Span) ? null : "bytes differ";
            case byte[] bytes:
                return read is byte[] readArray && bytes.AsSpan().SequenceEqual(readArray) ? null : "bytes differ";
            case JsonElement json:
                return read is JsonElement readJson && JsonElement.DeepEquals(json, readJson) ? null : $"JSON {json} read back as {read}";
            case Message message:
                return read is Message readMessage && readMessage.Id == message.Id ? null : "a different message";
            case Exception exception:
                if (read is not RecordedException recorded)
                    return $"read back as {read?.GetType().Name}, not a RecordedException";
                if (recorded.TypeName != exception.GetType().FullName || recorded.Message != exception.Message || recorded.StackTrace != exception.StackTrace)
                    return "the exception differs";
                return exception.InnerException is { } inner ? Differs(inner, recorded.InnerException) : null;
            case ModuleInfo module:
                return read is ModuleInfo readModule && readModule.Number == module.Number && readModule.Verb == module.Verb && readModule.Name == module.Name
                    ? null : $"module {module} read back as {read}";
            case IDictionary dictionary:
                if (read is not IDictionary readDictionary || readDictionary.Count != dictionary.Count)
                    return "the dictionaries differ in size";
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (!readDictionary.Contains(entry.Key))
                        return $"key {entry.Key} is missing";
                    if (Differs(entry.Value, readDictionary[entry.Key]) is { } why)
                        return $"[{entry.Key}]: {why}";
                }
                if (dictionary.Keys.Cast<object>().FirstOrDefault() is string key && readDictionary.Contains(key.ToUpperInvariant()) != dictionary.Contains(key.ToUpperInvariant()))
                    return "the dictionary's keys don't ignore case as they did";
                return null;
            case IEnumerable items and not string:
                if (read is not IEnumerable readItems || read is string)
                    return $"a list read back as {read}";
                var left = items.Cast<object?>().ToList();
                var right = readItems.Cast<object?>().ToList();
                if (left.Count != right.Count)
                    return $"{left.Count} items read back as {right.Count}";
                for (var i = 0; i < left.Count; i++)
                {
                    if (Differs(left[i], right[i]) is { } why)
                        return $"[{i}]: {why}";
                }
                return null;
            default:
                if (written.GetType().IsValueType || written is string || written is Uri)
                    return Equals(written, read) ? null : $"{written} read back as {read}";
                if (read is null || read.GetType() != written.GetType())
                    return $"a {written.GetType().Name} read back as {read?.GetType().Name ?? "null"}";
                foreach (var property in written.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0))
                {
                    if (Differs(property.GetValue(written), property.GetValue(read)) is { } why)
                        return $"{property.Name}: {why}";
                }
                return null;
        }
    }
}

/// <summary>A message whose property throws, so it can't be written (Q439).</summary>
public sealed record Unwritable(string Text) : Message
{
    /// <summary>Throws when it's read; it has a setter, so it's a field the codec reads.</summary>
    public string Broken
    {
        get => throw new InvalidOperationException("this property can't be read");
        init => _ = value;
    }
}

/// <summary>A message that writes and reads itself, as a plugin may (<see cref="IRecordable{TSelf}"/>).</summary>
public sealed record SelfWritten : Message, IRecordable<SelfWritten>
{
    public SelfWritten(string secret, int count)
    {
        Secret = secret;
        Count = count;
    }

    public string Secret { get; }

    public int Count { get; }

    /// <summary>How many times <see cref="Read"/> was called, to show it was.</summary>
    public static int Reads;

    public static void Write(SelfWritten message, RecordWriter writer)
    {
        writer.Write("s", new string(message.Secret.Reverse().ToArray()));
        writer.Write("n", message.Count);
    }

    public static SelfWritten Read(RecordReader reader)
    {
        Interlocked.Increment(ref Reads);
        return new SelfWritten(new string(reader.Need<string>("s").Reverse().ToArray()), reader.Read<int>("n"));
    }
}

/// <summary>A message holding records, lists of records and a dictionary of lists, for the codec's object values.</summary>
public sealed record Nested(IReadOnlyList<Point> Points, IReadOnlyDictionary<string, IReadOnlyList<int>> Groups, Point? Origin) : Message;

/// <summary>A record that isn't a message.</summary>
public sealed record Point(double X, double Y)
{
    public string? Label { get; init; }
}
