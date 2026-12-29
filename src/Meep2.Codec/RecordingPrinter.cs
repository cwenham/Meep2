using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Codec;

/// <summary>
/// Writes a recording out for people and for <c>jq</c>: as JSON, one message a line (<c>meep replay --print</c>), or as
/// a summary of what it holds. It reads the recording's own tables, so it needs none of its types loaded: a plugin's
/// messages print as well as Meep's.
/// </summary>
public static class RecordingPrinter
{
    /// <summary>
    /// Writes each message recorded between <paramref name="from"/> and <paramref name="to"/> as a line of JSON: its ID,
    /// type, time, emitter, lifetime, parents' IDs and fields. A message held as a field is written as its ID.
    /// </summary>
    /// <returns>How many messages were written.</returns>
    /// <exception cref="RecordingFormatException">The recording's been cut short or tampered with, after what was written.</exception>
    public static long PrintJsonLines(RecordingReader reader, TextWriter output, DateTime? from = null, DateTime? to = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(output);
        var buffer = new ArrayBufferWriter<byte>(4096);
        long count = 0;
        foreach (var recorded in reader.ReadSegments())
        {
            if (to is { } end && recorded.First > end || from is { } start && recorded.Last < start)
                continue;
            var segment = recorded.Decode();
            foreach (var entry in segment.Entries)
            {
                if (!entry.IsRecorded)
                    continue;
                var first = entry.IsAgain ? segment.Entries[entry.Again] : entry;
                if (from is { } after && first.Created < after || to is { } before && first.Created > before)
                    continue;
                buffer.ResetWrittenCount();
                using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true, MaxDepth = CodecLimits.Default.MaxDepth + 8 }))
                    WriteEntry(json, segment, first);
                output.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Writes what a recording holds: its runs, segments, messages, time span and the modules they came from, and who
    /// signed it, if anyone, and whether <paramref name="trust"/> trusts them to.
    /// </summary>
    public static void PrintSummary(RecordingReader reader, TextWriter output, RecordingTrust? trust = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(output);
        var header = reader.Header;
        output.WriteLine($"Recorded by Meep {header.MeepVersion}{(header.Daemon is { } daemon ? $" on {daemon}" : "")}, from {header.Pipeline ?? "a pipeline"}{(header.Recorder is { } recorder ? $"'s {recorder}" : "")}, starting {Time(header.Started)}.");
        var named = header.FamNames.Contains(Meep2.SDK.Modules.ModuleContext.AnyFamName)
            ? " (every ancestor, as a template reads fam by a value)"
            : header.FamNames.Count > 0 ? $" ({string.Join(", ", header.FamNames)})" : "";
        output.WriteLine($"Bodies kept up to {header.Bodies:N0} bytes; family: {header.Family.ToString().ToLowerInvariant()}{named}; left out: {(header.Redacted.Count > 0 ? string.Join(", ", header.Redacted) : "nothing")}.");
        var signer = RecordingSignature.KeyOf(header);
        long segments = 0, messages = 0, compressed = 0, raw = 0;
        DateTime? first = null, last = null;
        var emitters = new Dictionary<RecordedModule, long>();
        RecordingFormatException? cut = null;
        try
        {
            foreach (var segment in reader.ReadSegments())
            {
                segments++;
                messages += segment.Count;
                compressed += segment.CompressedLength;
                raw += segment.RawLength;
                first ??= segment.First;
                last = segment.Last;
                foreach (var emitter in segment.Emitters)
                    emitters[emitter] = emitters.GetValueOrDefault(emitter) + 1;
            }
        }
        catch (RecordingFormatException exception)
        {
            cut = exception;
        }
        output.WriteLine($"{messages:N0} message{(messages == 1 ? "" : "s")} in {segments:N0} segment{(segments == 1 ? "" : "s")}{(reader.Runs > 1 ? $" and {reader.Runs} runs" : "")}, {compressed:N0} bytes compressed from {raw:N0}{(first is { } from && last is { } to ? $", from {Time(from)} to {Time(to)}" : "")}.");
        if (signer is not null)
        {
            var by = (trust ?? RecordingTrust.None).AuthorityOf(header) is { } authority
                ? $"by {authority}, whom this machine trusts to sign recordings"
                : "by a key this machine doesn't trust to sign recordings, so a replay here takes it as untrusted input";
            output.WriteLine($"Signed with {signer.Type} {signer.Fingerprint}, {by}.{(cut is null ? " Every signature checks out." : "")}");
        }
        if (emitters.Count > 0)
            output.WriteLine($"From: {string.Join(", ", emitters.Keys.OrderBy(e => e.Number).Select(e => e.ToString()))}.");
        if (reader.End is { } closed)
            output.WriteLine($"Closed {Time(closed.Closed)}{(closed.Unwritable > 0 ? $", with {closed.Unwritable:N0} message{(closed.Unwritable == 1 ? "" : "s")} recorded as stubs because they couldn't be written" : "")}.");
        else if (cut is null)
            output.WriteLine("Not closed: the recording is still being written, or what wrote it stopped without closing it.");
        if (cut is not null)
            output.WriteLine(cut.Message);
    }

    private static string Time(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void WriteEntry(Utf8JsonWriter json, Segment segment, SegmentEntry entry)
    {
        json.WriteStartObject();
        json.WriteString("id", entry.Id);
        json.WriteString("type", segment.Types[entry.Type].Type.ShortName);
        json.WriteString("created", entry.Created);
        if (entry.Sensitivity != Sensitivity.Unmarked)
            json.WriteString("sensitivity", SensitivityLevels.NameOf(entry.Sensitivity));
        if (entry.Emitter is { } emitter)
            json.WriteString("emitter", segment.Modules[emitter].Recorded.ToString());
        if (entry.Lifetime is { } lifetime)
            json.WriteString("lifetime", TimeSpan.FromTicks(lifetime).ToString("c", CultureInfo.InvariantCulture));
        if (entry.Parents.Length > 0)
        {
            json.WriteStartArray("parents");
            foreach (var parent in entry.Parents)
                json.WriteStringValue(Original(segment, parent).Id);
            json.WriteEndArray();
        }
        if (entry.IsStreamed)
        {
            if (entry.StreamedLength is { } length)
                json.WriteNumber("streamed", length);
            else
                json.WriteBoolean("streamed", true);
        }
        if (entry.Why is { } why)
            json.WriteString("unwritable", why);
        if (entry.Fields is { } fields)
        {
            json.WritePropertyName("fields");
            WriteFields(json, segment, entry.Type, fields);
        }
        json.WriteEndObject();
    }

    private static SegmentEntry Original(Segment segment, int index)
    {
        var entry = segment.Entries[index];
        return entry.IsAgain ? segment.Entries[entry.Again] : entry;
    }

    private static void WriteFields(Utf8JsonWriter json, Segment segment, int type, IReadOnlyList<FieldValue> fields)
    {
        var names = segment.Types[type].Fields;
        json.WriteStartObject();
        foreach (var field in fields)
        {
            json.WritePropertyName(names[field.Field]);
            WriteValue(json, segment, field.Value);
        }
        json.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter json, Segment segment, object? value)
    {
        switch (value)
        {
            case EntryRef entry:
                json.WriteStringValue(Original(segment, entry.Index).Id);
                break;
            case ModuleRef module:
                json.WriteStringValue(segment.Modules[module.Index].Recorded.ToString());
                break;
            case ObjectValue record:
                WriteFields(json, segment, record.TypeIndex, record.Fields);
                break;
            case JsonValue inner:
                ValueConverter.WriteJson(json, inner.Value);
                break;
            case CutValue cut:
                json.WriteStartObject();
                json.WritePropertyName("kept");
                WriteValue(json, segment, cut.Kept);
                json.WriteNumber("length", cut.Length);
                json.WriteString("sha256", Convert.ToHexStringLower(cut.Sha256.Span));
                json.WriteEndObject();
                break;
            case RecordedException exception:
                WriteException(json, exception);
                break;
            case MapValue map:
                json.WriteStartObject();
                foreach (var (key, item) in map.Pairs)
                {
                    json.WritePropertyName(key switch
                    {
                        null => "",
                        string text => text,
                        EntryRef entry => Original(segment, entry.Index).Id.ToString(),
                        _ => Convert.ToString(key, CultureInfo.InvariantCulture) ?? "",
                    });
                    WriteValue(json, segment, item);
                }
                json.WriteEndObject();
                break;
            case List<object?> items:
                json.WriteStartArray();
                foreach (var item in items)
                    WriteValue(json, segment, item);
                json.WriteEndArray();
                break;
            default:
                ValueConverter.WriteJson(json, value);
                break;
        }
    }

    private static void WriteException(Utf8JsonWriter json, RecordedException exception)
    {
        json.WriteStartObject();
        json.WriteString("type", exception.TypeName);
        json.WriteString("message", exception.Message);
        if (exception.StackTrace is { } trace)
            json.WriteString("stack", trace);
        if (exception.InnerException is RecordedException inner)
        {
            json.WritePropertyName("inner");
            WriteException(json, inner);
        }
        json.WriteEndObject();
    }
}
