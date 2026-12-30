using System.Buffers;
using System.Collections;
using System.Formats.Cbor;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;
using Meep2.SDK.Security;

namespace Meep2.Codec;

/// <summary>
/// Writes messages and their families into one segment: a CBOR sequence of a table, then one entry for each message,
/// ancestor and stub, each written once and referred to by number after that (record-replay.md, "The file").
/// </summary>
/// <remarks>
/// <para>
/// A message's family is written as <see cref="WriteOptions.Family"/> says: its ancestors as stubs (ID, type, emitter,
/// time, parents), with content for those the pipeline names in a <c>fam.X</c>. Verifications and what they verified are
/// always written whole, since that's what a stub keeps of what was verified (Q415). An ancestor more sensitive than the
/// message, as above an <c>@lower</c>, is a stub unless <see cref="WriteOptions.MoreSensitiveAncestors"/>. A message held
/// as a field, as <c>Zipped</c> holds two, is written whole and referred to.
/// </para>
/// <para>
/// A message that can't be written, such as one whose property throws, is written as a stub with the reason and counted
/// (Q439). Not safe to use from more than one thread at once.
/// </para>
/// </remarks>
public sealed class SegmentWriter
{
    private readonly WriteOptions _options;
    private readonly ArrayBufferWriter<byte> _body;
    private readonly CborWriter _entry = new(CborConformanceMode.Lax);
    private readonly TypeTable _types = new();
    private readonly ModuleTable _modules = new();
    private readonly Dictionary<Message, Written> _written = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<RecordedModule> _emitters = [];
    private readonly List<string> _problems = [];
    private readonly ValueWriter _values;
    private readonly CborWriter _table = new(CborConformanceMode.Lax);
    private long _baseTicks = -1;
    private long _lastTicks;

    // The most sensitive an ancestor of the message being written may be and keep its content.
    private Sensitivity _mostSensitive;

    /// <summary>Starts a segment, with room for <paramref name="capacity"/> bytes of entries before it grows.</summary>
    public SegmentWriter(WriteOptions? options = null, int capacity = 64 * 1024)
    {
        _options = options ?? WriteOptions.Default;
        _body = new ArrayBufferWriter<byte>(capacity);
        _values = new ValueWriter(_options, _types, _modules, EntryOf);
    }

    /// <summary>How many messages were recorded in it.</summary>
    public int RecordedCount { get; private set; }

    /// <summary>How many entries it holds: messages, ancestors and stubs.</summary>
    public int EntryCount { get; private set; }

    /// <summary>How many messages couldn't be written, and were written as stubs with the reason (Q439).</summary>
    public int UnwritableCount { get; private set; }

    /// <summary>Why the first few messages that couldn't be written couldn't be.</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>When the first message recorded in it was made, or null if none was.</summary>
    public DateTime? First { get; private set; }

    /// <summary>When the last message recorded in it was made, or null if none was.</summary>
    public DateTime? Last { get; private set; }

    /// <summary>How many bytes its entries take so far, before compression.</summary>
    public long Length => _body.WrittenCount;

    /// <summary>Whether it has reached <see cref="WriteOptions.SegmentBytes"/>, and should close.</summary>
    public bool IsFull => _body.WrittenCount >= _options.SegmentBytes;

    /// <summary>The modules whose messages were recorded in it, for <c>meep run --replay</c> to stand <c>Replay</c> in for.</summary>
    public IReadOnlyCollection<RecordedModule> Emitters => _emitters;

    /// <summary>Records <paramref name="message"/>, with as much of its family as the options say.</summary>
    public void Add(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Write(message, content: true, recorded: true);
        RecordedCount++;
        var created = message.Created.ToUniversalTime();
        First ??= created;
        Last = created;
        if (message.EmittedBy is { } emitter)
            _emitters.Add(new RecordedModule(emitter.Number, emitter.Verb, emitter.Name, emitter.Inflection));
    }

    /// <summary>
    /// Empties it to write another segment with the same options, keeping the room it has grown, as a saved state does
    /// for each message it holds.
    /// </summary>
    public void Reset()
    {
        _body.ResetWrittenCount();
        _entry.Reset();
        _types.Clear();
        _modules.Clear();
        _written.Clear();
        _emitters.Clear();
        _problems.Clear();
        _baseTicks = -1;
        _lastTicks = 0;
        RecordedCount = EntryCount = UnwritableCount = 0;
        First = Last = null;
    }

    /// <summary>The segment as written: its table, then its entries, a CBOR sequence ready to compress.</summary>
    public byte[] Finish()
    {
        var table = _table;
        var origins = _modules.Origins(_options.Origins);
        table.Reset();
        table.WriteStartMap(origins.Count > 0 ? 6 : 5);
        table.WriteInt32(Layout.TableVersion);
        table.WriteInt32(Layout.Version);
        table.WriteInt32(Layout.TableBase);
        table.WriteInt64(Math.Max(_baseTicks, 0));
        table.WriteInt32(Layout.TableTypes);
        table.WriteStartArray(_types.Entries.Count);
        foreach (var entry in _types.Entries)
        {
            table.WriteStartArray(4);
            table.WriteTextString(entry.Type.Name);
            table.WriteTextString(entry.Type.Assembly);
            table.WriteTextString(entry.Type.Version);
            table.WriteStartArray(entry.Fields.Count);
            foreach (var field in entry.Fields)
                table.WriteTextString(field);
            table.WriteEndArray();
            table.WriteEndArray();
        }
        table.WriteEndArray();
        table.WriteInt32(Layout.TableModules);
        table.WriteStartArray(_modules.Entries.Count);
        foreach (var module in _modules.Entries)
        {
            table.WriteStartArray(6);
            table.WriteInt32(module.Number);
            table.WriteTextString(module.Verb);
            WriteTextOrNull(table, module.Name);
            WriteTextOrNull(table, module.Inflection);
            if (TrustText.Of(module) is { } trust)
            {
                table.WriteStartArray(trust.Count);
                foreach (var permission in trust)
                    table.WriteTextString(permission);
                table.WriteEndArray();
            }
            else
            {
                table.WriteNull();
            }
            table.WriteBoolean(TrustText.ByDefault(module));
            table.WriteEndArray();
        }
        table.WriteEndArray();
        if (origins.Count > 0)
        {
            table.WriteInt32(Layout.TableOrigins);
            table.WriteStartArray(origins.Count);
            foreach (var (module, origin) in origins)
            {
                table.WriteStartArray(5);
                table.WriteInt32(module);
                table.WriteInt32(origin.Place?.Kind switch { null => Layout.OriginHere, OriginKind.Recording => Layout.OriginRecording, _ => Layout.OriginMeep });
                WriteTextOrNull(table, origin.Place?.Daemon);
                WriteTextOrNull(table, origin.Place?.Pipeline);
                WriteTextOrNull(table, origin.Key);
                table.WriteEndArray();
            }
            table.WriteEndArray();
        }
        table.WriteInt32(Layout.TableEntries);
        table.WriteInt32(EntryCount);
        table.WriteEndMap();

        var raw = new byte[table.BytesWritten + _body.WrittenCount];
        table.Encode(raw);
        _body.WrittenSpan.CopyTo(raw.AsSpan(table.BytesWritten));
        return raw;
    }

    // A message written earlier, by its entry's number, and whether with its content, or as much as there is of it: one
    // that couldn't be written, or came here as a stub, is no better for writing again.
    private readonly record struct Written(int Index, bool Content);

    // A message waiting to be written once what it refers to has been: its parents and the messages it holds.
    private sealed class Pending(Message message, bool content, bool recorded)
    {
        public Message Message { get; } = message;
        public bool Asked { get; } = content; // for its content, whether or not it could be had
        public bool Content { get; set; } = content;
        public bool Recorded { get; } = recorded;
        public List<(string Name, object? Value)>? Fields { get; set; }
        public string? Why { get; set; }
        public bool Gathered { get; set; }
    }

    // Writes a message, and first whatever it refers to that isn't written yet, without recursion, so a long family
    // costs no stack.
    private void Write(Message root, bool content, bool recorded)
    {
        if (IsWritten(root, content))
        {
            if (recorded)
                WriteAgain(_written[root].Index);
            return;
        }
        _mostSensitive = _options.MoreSensitiveAncestors ? Sensitivity.Grave : root.Sensitivity;
        var stack = new Stack<Pending>();
        // The messages begun and not yet written: the ones that lead to the one at the top, which can't be written
        // before it. The rest of the stack is only what they need besides.
        var begun = new HashSet<Message>(ReferenceEqualityComparer.Instance);
        stack.Push(new Pending(root, content, recorded));
        while (stack.TryPeek(out var pending))
        {
            if (!pending.Gathered)
            {
                // Two of the messages waiting may need the same one, which is then in the stack twice.
                if (IsWritten(pending.Message, pending.Asked))
                {
                    stack.Pop();
                    continue;
                }
                begun.Add(pending.Message);
                Gather(pending);
                pending.Gathered = true;
            }
            var pushed = false;
            foreach (var (needed, withContent) in Needs(pending))
            {
                if (IsWritten(needed, withContent) || begun.Contains(needed))
                    continue; // a family can't loop back to one begun, but a tampered object graph might
                stack.Push(new Pending(needed, withContent, recorded: false));
                pushed = true;
            }
            if (pushed)
                continue;
            if (!TryEncode(pending, out var missing))
            {
                // It holds a message further in than Needs looks: write that first, then try again.
                if (missing is not null && !begun.Contains(missing))
                {
                    stack.Push(new Pending(missing, content: true, recorded: false));
                    continue;
                }
                pending.Content = false;
                pending.Why ??= "it refers to itself";
                TryEncode(pending, out _);
            }
            stack.Pop();
            begun.Remove(pending.Message);
        }
    }

    // Whether a message is written already, with its content if that's asked for.
    private bool IsWritten(Message message, bool content) => _written.TryGetValue(message, out var written) && (written.Content || !content);

    // What a message refers to: its parents, with content if the options say, and the messages its fields hold.
    private IEnumerable<(Message Message, bool Content)> Needs(Pending pending)
    {
        foreach (var parent in pending.Message.Parents)
            yield return (parent, WantsContent(parent));
        if (pending.Fields is null)
            yield break;
        foreach (var (_, value) in pending.Fields)
        {
            switch (value)
            {
                case Message held:
                    yield return (held, true);
                    break;
                case IEnumerable items and not string and not IDictionary:
                    foreach (var item in items)
                    {
                        if (item is Message message)
                            yield return (message, true);
                    }
                    break;
            }
        }
    }

    // Whether an ancestor keeps its content: always for what was verified, never for one more sensitive than the message
    // it's written for unless the options let it, and otherwise as they say.
    private bool WantsContent(Message ancestor) => ancestor switch
    {
        MessageStub => false,
        VerifiedMessage or Credential or Certificate or Grant or ConnectionProof or PipelineCredential or Permission or AuthorityKey => true,
        _ when ancestor.Sensitivity > _mostSensitive => false,
        _ => _options.Family switch
        {
            FamilyRule.Full => true,
            FamilyRule.Stubs => false,
            _ => ancestor.EmittedBy is { } emitter && _options.NamedByFam(emitter),
        },
    };

    // Reads the fields of a message that keeps its content, by its own Write or by reflection.
    private void Gather(Pending pending)
    {
        if (!pending.Content)
            return;
        var message = pending.Message;
        try
        {
            switch (message)
            {
                case MessageStub stub:
                    pending.Content = false;
                    pending.Why = stub.Why;
                    return;
                case RecordedMessage recorded:
                    pending.Fields = [.. recorded.Fields.Select(f => (f.Key, f.Value))];
                    return;
            }
            var shape = Shape.Of(message.GetType());
            if (shape.Recordable is { } recordable)
            {
                var writer = new FieldCollector();
                recordable.Write(message, writer);
                pending.Fields = writer.Fields;
                return;
            }
            var fields = new List<(string, object?)>(shape.Fields.Length);
            foreach (var field in shape.Fields)
                fields.Add((field.Name, field.Property.GetValue(message)));
            pending.Fields = fields;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            pending.Content = false;
            pending.Fields = null;
            pending.Why = WhyNot(message, exception);
        }
    }

    private static string WhyNot(Message message, Exception exception)
    {
        var inner = exception is TargetInvocationException { InnerException: { } thrown } ? thrown : exception;
        return $"{message.GetType().Name} couldn't be written: {inner.Message}";
    }

    // Encodes a pending message as an entry. False, with the message it needs first, if it holds one that isn't written.
    private bool TryEncode(Pending pending, out Message? missing)
    {
        missing = null;
        var message = pending.Message;
        var w = _entry;
        w.Reset();
        var stub = !pending.Content;
        var flags = (pending.Recorded ? Layout.Recorded : 0) | (stub ? Layout.Stub : 0) | (pending.Why is not null ? Layout.Unwritable : 0)
            | Layout.FlagsOf(message.Sensitivity);
        var streamed = message is IHasBody { IsStreamed: true };
        if (streamed)
            flags |= Layout.Streamed;
        try
        {
            var created = message.Created.ToUniversalTime().Ticks;
            if (_baseTicks < 0)
                _baseTicks = _lastTicks = created;
            w.WriteStartArray(streamed ? Layout.EntrySlots + 1 : Layout.EntrySlots);
            w.WriteInt32(flags);
            var typeIndex = TypeIndexOf(message, out var typeEntry);
            w.WriteInt32(typeIndex);
            ValueWriter.WriteGuid(w, message.Id);
            w.WriteInt64(created - _lastTicks);
            if (message.EmittedBy is { } emitter)
                w.WriteInt32(_modules.IndexOf(emitter));
            else
                w.WriteNull();
            if (Lifetime(message) is { } lifetime)
                w.WriteInt64(lifetime);
            else
                w.WriteNull();
            w.WriteStartArray(message.Parents.Count);
            foreach (var parent in message.Parents)
                w.WriteInt32(_written[parent].Index);
            w.WriteEndArray();
            if (!stub && pending.Fields is { } fields)
            {
                w.WriteStartMap(fields.Count);
                for (var i = 0; i < fields.Count; i++)
                {
                    var (name, value) = fields[i];
                    w.WriteInt32(typeEntry.Number(name));
                    _values.Write(w, value, 1);
                }
                w.WriteEndMap();
            }
            else if (pending.Why is { } why)
            {
                w.WriteTextString(why);
            }
            else
            {
                w.WriteNull();
            }
            if (streamed)
            {
                if (StreamedLength(message) is { } length)
                    w.WriteInt64(length);
                else
                    w.WriteNull();
            }
            w.WriteEndArray();
            _lastTicks = created;
        }
        catch (NeedsEntryException needs)
        {
            missing = needs.Message;
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && pending.Content)
        {
            // A value it holds can't be written: write it as a stub with the reason instead.
            pending.Content = false;
            pending.Why = WhyNot(message, exception);
            return TryEncode(pending, out missing);
        }

        var index = EntryCount++;
        var span = _body.GetSpan(w.BytesWritten);
        w.Encode(span);
        _body.Advance(w.BytesWritten);
        _written[message] = new Written(index, pending.Asked || message is MessageStub);
        if (pending.Why is not null)
        {
            UnwritableCount++;
            if (_problems.Count < 10)
                _problems.Add(pending.Why);
        }
        return true;
    }

    // The entry a message was written as with its content, if it has been.
    private int? EntryOf(Message message) => _written.TryGetValue(message, out var written) && written.Content ? written.Index : null;

    // Marks a message written earlier in the segment as recorded now.
    private void WriteAgain(int index)
    {
        var w = _entry;
        w.Reset();
        w.WriteStartArray(2);
        w.WriteInt32(Layout.Recorded | Layout.Again);
        w.WriteInt32(index);
        w.WriteEndArray();
        var span = _body.GetSpan(w.BytesWritten);
        w.Encode(span);
        _body.Advance(w.BytesWritten);
        EntryCount++;
    }

    private int TypeIndexOf(Message message, out TypeEntry entry)
    {
        var index = message switch
        {
            RecordedMessage recorded => _types.IndexOf(recorded.Type),
            MessageStub stub => _types.IndexOf(stub.Type),
            _ => _types.IndexOf(message.GetType(), Shape.Of(message.GetType())),
        };
        entry = _types.Entries[index];
        return index;
    }

    // How long the message had left when it was made, in ticks, from its deadline on the pipeline's clock.
    private long? Lifetime(Message message)
    {
        var clock = _options.Clock;
        var timestamp = message.ExpiresOn(clock);
        if (timestamp == 0)
            return null;
        var expires = clock.GetUtcNow().UtcDateTime + clock.GetElapsedTime(clock.GetTimestamp(), timestamp);
        return expires.Ticks - message.Created.ToUniversalTime().Ticks;
    }

    // A streamed body's length, if its message says: from its Content-Length header.
    private static long? StreamedLength(Message message) =>
        message is IHttpRequest request && request.Headers.TryGetValue("Content-Length", out var text) && long.TryParse(text, out var length)
            ? length
            : message.GetType().GetProperty("Headers")?.GetValue(message) is IReadOnlyDictionary<string, string> headers
                && headers.TryGetValue("Content-Length", out var given) && long.TryParse(given, out var stated)
                ? stated
                : null;

    private static void WriteTextOrNull(CborWriter w, string? text)
    {
        if (text is null)
            w.WriteNull();
        else
            w.WriteTextString(text);
    }

    // Collects the fields an IRecordable message writes, so what they refer to can be written first.
    private sealed class FieldCollector : RecordWriter
    {
        public List<(string Name, object? Value)> Fields { get; } = [];

        public override void Write(string field, object? value)
        {
            ArgumentNullException.ThrowIfNull(field);
            Fields.Add((field, value));
        }
    }
}
