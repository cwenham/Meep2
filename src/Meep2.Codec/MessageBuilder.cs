using System.Reflection;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Codec;

/// <summary>How a segment's entries are made into messages.</summary>
public sealed record BuildOptions
{
    /// <summary>The defaults: types found among the loaded assemblies, expiry on the system's clock.</summary>
    public static BuildOptions Default { get; } = new();

    /// <summary>Finds the type a recording names, or null if it isn't loaded here. <see cref="LoadedTypes.Find"/> unless set.</summary>
    public Func<RecordedType, Type?> FindType { get; init; } = LoadedTypes.Find;

    /// <summary>The clock the messages' deadlines are set on: the pipeline's.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// The message every family read back descends from, such as the replaying pipeline's own credential, so a replayed
    /// message's lines lead to it as a source's do. Null leaves the recorded families as they were.
    /// </summary>
    public Message? Root { get; init; }

    /// <summary>
    /// The pipeline the messages came from, for the modules that made them (<see cref="ModuleInfo.Origin"/>), except any
    /// the segment says are from further back. Null when it's this pipeline, reading its own saved state. A recording
    /// gives its own.
    /// </summary>
    public ModuleOrigin? Origin { get; init; }

    /// <summary>
    /// Whether the recorded messages are to be emitted again, as <c>Replay</c> emits them. Each is then left without
    /// its emitter, so the pipeline stamps it as the replaying module's, and without a deadline until
    /// <see cref="ReadMessage.Renewed"/> starts its recorded lifetime. Their ancestors keep their emitters but not
    /// their deadlines, which the recorded messages' own lifetimes already took in.
    /// </summary>
    public bool ToEmit { get; init; }

    /// <summary>
    /// Whether the recording was signed by a daemon trusted here, whose signature vouches for what can't be checked
    /// again: that a connection's challenge was issued, and that a TLS handshake proved a certificate (Q436). Otherwise
    /// a recorded proof isn't genuine and a recorded certificate isn't proven, so <c>Verify</c> passes them by.
    /// </summary>
    public bool Vouched { get; init; }

    /// <summary>
    /// Checks what a verification read back had verified again, here and now, and gives a verification of its own, or null
    /// to leave the one read, which isn't genuine. Only a pipeline's own saved state has one (state.md, Q416): it's asked
    /// for verifications that were genuine when they were saved. Null for recordings and messages from elsewhere, whose
    /// credentials <c>Verify</c> checks downstream instead.
    /// </summary>
    public Func<VerifiedMessage, VerifiedMessage?>? VerifyAgain { get; init; }

    /// <summary>
    /// These options, for messages <paramref name="source"/> is to emit: every family read back descends from its
    /// pipeline's own credential as it is now, as the families of messages any source makes do. Without it, a message with
    /// recorded parents descends only from what the recorded pipeline held, which counts for nothing here, so it couldn't
    /// even trigger a target the pipeline names in full (lineage-holds.md, Q372). Ask again for each segment, since a
    /// change to the running pipeline can give it another credential.
    /// </summary>
    public BuildOptions Under(ModuleContext source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return this with { Root = source.OwnCredential };
    }
}

/// <summary>
/// Makes a segment's entries into messages: each type the recording names that's loaded here and is a message, made
/// with its own <see cref="IRecordable{TSelf}"/> <c>Read</c> or its constructor and setters; one that isn't loaded, a
/// <see cref="RecordedMessage"/> (Q429); a stub, a <see cref="MessageStub"/>. Each keeps its recorded ID, time, emitter
/// and parents. A field the type has but the recording doesn't gets the type's default, and one the recording has but
/// the type doesn't is passed by.
/// </summary>
internal sealed class MessageBuilder
{
    private readonly Segment _segment;
    private readonly BuildOptions _options;
    private readonly Message?[] _built;
    private readonly Type?[] _types;
    private readonly ModuleInfo[] _modules;
    private readonly List<string> _problems = [];

    private MessageBuilder(Segment segment, BuildOptions options)
    {
        _segment = segment;
        _options = options;
        _built = new Message?[segment.Entries.Count];
        _modules = [.. segment.Modules.Select(m => m.InfoFrom(options.Origin))];
        _types = new Type?[segment.Types.Count];
        for (var i = 0; i < _types.Length; i++)
            _types[i] = options.FindType(segment.Types[i].Type);
    }

    /// <summary>Why entries that couldn't be made into what they were recorded as were made into stubs.</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>The messages a segment recorded, in order, each with its family.</summary>
    public static ReadSegment Build(Segment segment, BuildOptions? options = null)
    {
        var builder = new MessageBuilder(segment, options ?? BuildOptions.Default);
        var recorded = new List<ReadMessage>();
        for (var i = 0; i < segment.Entries.Count; i++)
        {
            var entry = segment.Entries[i];
            var message = builder._built[i] = entry.IsAgain ? builder._built[entry.Again] : builder.Make(entry);
            if (!entry.IsRecorded)
                continue;
            var first = entry.IsAgain ? segment.Entries[entry.Again] : entry;
            recorded.Add(new ReadMessage(
                message!,
                first.Emitter is { } emitter ? segment.Modules[emitter].Recorded : null,
                first.Lifetime is { } lifetime ? TimeSpan.FromTicks(lifetime) : null));
        }
        return new ReadSegment(recorded, builder.Problems);
    }

    private Message Make(SegmentEntry entry)
    {
        var recordedType = _segment.Types[entry.Type].Type;
        Message message;
        if (entry.IsStub)
        {
            message = new MessageStub(recordedType, entry.Why);
        }
        else
        {
            try
            {
                message = MakeContent(entry, recordedType);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                var inner = exception is TargetInvocationException { InnerException: { } thrown } ? thrown : exception;
                var why = $"{recordedType.ShortName} couldn't be read: {inner.Message}";
                if (_problems.Count < 10)
                    _problems.Add(why);
                message = new MessageStub(recordedType, why);
            }
        }

        message.Restore(entry.Id, entry.Created);
        message.SetSensitivity(entry.Sensitivity);
        if (entry.Parents.Length > 0)
            message.SetParents(new Parents(entry.Parents.Select(p => _built[p]!)));
        else if (_options.Root is { } root)
            message.SetParents(new Parents(root));
        if (entry.Emitter is { } emitter && !(_options.ToEmit && entry.IsRecorded))
            message.EmittedBy = _modules[emitter];
        if (entry.Lifetime is { } lifetime && !_options.ToEmit)
        {
            message.ExpiresTimestamp = Deadlines.On(_options.Clock, entry.Created.AddTicks(lifetime));
            message.ExpiresClock = _options.Clock;
        }
        return message;
    }

    private Message MakeContent(SegmentEntry entry, RecordedType recordedType)
    {
        var fields = entry.Fields!;
        var names = _segment.Types[entry.Type].Fields;
        var type = _types[entry.Type];
        if (type is null || !typeof(Message).IsAssignableFrom(type) || type.IsAbstract)
        {
            var plain = new Dictionary<string, object?>(fields.Count, StringComparer.Ordinal);
            foreach (var field in fields)
                plain[names[field.Field]] = Plain(field.Value);
            return new RecordedMessage(recordedType, plain);
        }
        var shape = Shape.Of(type);
        if (shape.Recordable is { } recordable)
        {
            var read = recordable.Read(new EntryReader(this, names, fields));
            return read is VerifiedMessage { WasGenuine: true } verified && _options.VerifyAgain?.Invoke(verified) is { } again ? again : read;
        }
        return (Message?)Make(shape, names, fields) ?? throw new FormatException($"{type.Name} has no constructor whose parameters are all its properties");
    }

    // Makes a record from its fields by its constructor and setters, or null if its shape can't be made.
    private object? Make(Shape shape, IReadOnlyList<string> names, IReadOnlyList<FieldValue> fields)
    {
        if (!shape.CanMake)
            return null;
        var values = new object?[shape.Fields.Length];
        var given = new bool[shape.Fields.Length];
        foreach (var field in fields)
        {
            var name = names[field.Field];
            var index = Array.FindIndex(shape.Fields, f => f.Name == name);
            if (index < 0)
                continue; // a field from another version of the type
            values[index] = To(field.Value, shape.Fields[index].ValueType, out var converted);
            given[index] = converted;
        }
        var arguments = new object?[shape.Parameters.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var field = shape.Parameters[i];
            arguments[i] = given[field] ? values[field] : Missing(shape.ParameterTypes[i]);
        }
        var made = shape.Constructor!.Invoke(arguments);
        for (var i = 0; i < shape.Fields.Length; i++)
        {
            if (given[i] && shape.Fields[i] is { Parameter: < 0, Setter: { } setter })
                setter.SetValue(made, values[i]);
        }
        return made;
    }

    // What a constructor parameter the recording doesn't give gets: empty text or an empty list for a type that
    // shouldn't be null, otherwise its default.
    private static object? Missing(Type type)
    {
        if (type == typeof(string))
            return "";
        if (type.IsValueType)
            return Activator.CreateInstance(type);
        if (Collections.Empty(type) is { } empty)
            return empty;
        return null;
    }

    /// <summary>Converts a value read back to <paramref name="target"/>; false, with its default, if it isn't one.</summary>
    internal object? To(object? value, Type target, out bool converted)
    {
        converted = true;
        var result = ValueConverter.Convert(value, target, this);
        if (result is ValueConverter.NotConverted)
        {
            converted = false;
            return target.IsValueType ? Activator.CreateInstance(target) : null;
        }
        return result;
    }

    /// <summary>A value as plain .NET values, for a message whose type isn't loaded.</summary>
    internal object? Plain(object? value) => ValueConverter.Plain(value, this);

    /// <summary>The message an entry was made into.</summary>
    internal Message? Entry(int index) => _built[index];

    /// <summary>The module a segment's table holds at <paramref name="index"/>.</summary>
    internal ModuleInfo Module(int index) => _modules[index];

    /// <summary>
    /// A record that isn't a message, made as <paramref name="target"/> from its fields: the type it's made as is the
    /// one the message declares, never the one the recording names, so a recording can't choose what's made.
    /// </summary>
    internal object? Record(ObjectValue value, Type target)
    {
        var names = _segment.Types[value.TypeIndex].Fields;
        if (target == typeof(object) || target.IsInterface || target.IsAbstract)
        {
            var plain = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in value.Fields)
                plain[names[field.Field]] = Plain(field.Value);
            return target.IsAssignableFrom(plain.GetType()) ? plain : ValueConverter.NotConverted.Instance;
        }
        if (typeof(Message).IsAssignableFrom(target))
            return ValueConverter.NotConverted.Instance;
        return Make(Shape.Of(target), names, value.Fields) ?? ValueConverter.NotConverted.Instance;
    }

    // Reads the fields an IRecordable message wrote.
    private sealed class EntryReader(MessageBuilder builder, IReadOnlyList<string> names, IReadOnlyList<FieldValue> fields) : RecordReader
    {
        public override bool Has(string field) => Find(field) is not null;

        internal override bool VouchedFor => builder._options.Vouched;

        public override T? Read<T>(string field) where T : default =>
            Find(field) is { } found && builder.To(found.Value, typeof(T), out var converted) is var value && converted ? (T?)value : default;

        private FieldValue? Find(string name)
        {
            foreach (var field in fields)
            {
                if (names[field.Field] == name)
                    return field;
            }
            return null;
        }
    }
}

/// <summary>Finds the types a recording names among the assemblies loaded here, plugins' included.</summary>
public static class LoadedTypes
{
    /// <summary>The type <paramref name="recorded"/> names, if its assembly is loaded and has it; otherwise null.</summary>
    public static Type? Find(RecordedType recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || !string.Equals(assembly.GetName().Name, recorded.Assembly, StringComparison.Ordinal))
                continue;
            if (assembly.GetType(recorded.Name, throwOnError: false) is { } type)
                return type;
        }
        return null;
    }
}

/// <summary>Deadlines on a pipeline's clock, from times on the wall clock.</summary>
internal static class Deadlines
{
    /// <summary>The timestamp on <paramref name="clock"/> <paramref name="lifetime"/> from now, never 0.</summary>
    public static long After(TimeProvider clock, TimeSpan lifetime) =>
        On(clock, clock.GetUtcNow().UtcDateTime + lifetime);

    /// <summary>The timestamp on <paramref name="clock"/> at <paramref name="utc"/>, never 0, which means no deadline.</summary>

    public static long On(TimeProvider clock, DateTime utc)
    {
        var left = utc - clock.GetUtcNow().UtcDateTime;
        var ticks = (Int128)left.Ticks * clock.TimestampFrequency / TimeSpan.TicksPerSecond;
        var timestamp = clock.GetTimestamp() + ticks;
        return timestamp > long.MaxValue ? long.MaxValue : timestamp < 1 ? 1 : (long)timestamp;
    }
}

/// <summary>Empty collections for constructor parameters a recording doesn't give.</summary>
internal static class Collections
{
    public static object? Empty(Type type)
    {
        if (type.IsArray)
            return Array.CreateInstance(type.GetElementType()!, 0);
        if (!type.IsGenericType)
            return null;
        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if (definition == typeof(IReadOnlyList<>) || definition == typeof(IEnumerable<>) || definition == typeof(IReadOnlyCollection<>)
            || definition == typeof(IList<>) || definition == typeof(ICollection<>) || definition == typeof(List<>))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(arguments));
        if (definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>) || definition == typeof(Dictionary<,>))
            return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments));
        return null;
    }
}
