using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;

namespace Meep2.Codec.State;

/// <summary>
/// What a state file says about itself, in its first block: a snapshot's says what it holds and the pipeline's text,
/// for matching modules after an edit (Q418); a log's, which generation it follows and the epoch that started it.
/// </summary>
public sealed record StateHeader
{
    /// <summary>The version of the layout.</summary>
    public const int Format = 1;

    /// <summary>Whether it heads a snapshot, rather than a log.</summary>
    public bool Snapshot { get; init; }

    /// <summary>The generation: a snapshot and the log after it share one.</summary>
    public int Generation { get; init; }

    /// <summary>The epoch of the process that wrote it: one more each time the store is opened.</summary>
    public long Epoch { get; init; }

    /// <summary>For a snapshot, the sequence number of the last frame it holds.</summary>
    public long Through { get; init; }

    /// <summary>When it was written, in UTC.</summary>
    public DateTime Written { get; init; }

    /// <summary>The version of Meep that wrote it.</summary>
    public string MeepVersion { get; init; } = "";

    /// <summary>The pipeline's name.</summary>
    public string? Pipeline { get; init; }

    /// <summary>For a snapshot, the pipeline's text, which numbers its modules.</summary>
    public string? Text { get; init; }

    /// <summary>For a snapshot, the files the pipeline's text includes, by path, with their text.</summary>
    public IReadOnlyDictionary<string, string> Includes { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// A hash of the text and of the files it includes, in the order it includes them, but not of their paths, which
    /// may differ between machines. The same hash means the same modules under the same numbers.
    /// </summary>
    public string TextHash
    {
        get
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes(Text ?? ""));
            foreach (var included in Includes.Values)
            {
                hash.AppendData([0xFF]); // which UTF-8 never has, so where one file ends and the next starts counts
                hash.AppendData(Encoding.UTF8.GetBytes(included));
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
    }

    /// <summary>For a snapshot, the texts its set-aside state came from, whose containers refer to them by place (Q796).</summary>
    public IReadOnlyList<StateOrigin> Aside { get; init; } = [];

    /// <summary>For a snapshot, how many containers it holds, as its end block says.</summary>
    public int Containers { get; init; }

    /// <summary>The header as its block holds it.</summary>
    public byte[] Encode()
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        w.WriteStartMap(null);
        w.WriteTextString("format");
        w.WriteInt32(Format);
        w.WriteTextString("kind");
        w.WriteTextString(Snapshot ? "snapshot" : "log");
        w.WriteTextString("generation");
        w.WriteInt32(Generation);
        w.WriteTextString("epoch");
        w.WriteInt64(Epoch);
        w.WriteTextString("through");
        w.WriteInt64(Through);
        w.WriteTextString("written");
        w.WriteInt64(Written.ToUniversalTime().Ticks);
        w.WriteTextString("meep");
        w.WriteTextString(MeepVersion);
        Entry(w, "pipeline", Pipeline);
        Entry(w, "text", Text);
        if (Includes.Count > 0)
        {
            w.WriteTextString("includes");
            WriteFiles(w, Includes);
        }
        if (Aside.Count > 0)
        {
            w.WriteTextString("aside");
            w.WriteStartArray(Aside.Count);
            foreach (var origin in Aside)
            {
                w.WriteStartArray(4);
                w.WriteTextString(origin.Text);
                WriteFiles(w, origin.Includes);
                w.WriteInt64(origin.Since.ToUniversalTime().Ticks);
                w.WriteInt64(origin.Kept.Ticks);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        w.WriteEndMap();
        return w.Encode();
    }

    /// <summary>Reads a header from its block.</summary>
    /// <exception cref="RecordingFormatException">It can't be read.</exception>
    public static StateHeader Decode(ReadOnlyMemory<byte> payload)
    {
        var r = new CborReader(payload, CborConformanceMode.Lax);
        var header = new StateHeader();
        r.ReadStartMap();
        while (r.PeekState() != CborReaderState.EndMap)
        {
            switch (r.ReadTextString())
            {
                case "format":
                    if (r.ReadInt32() is var format && format != Format)
                        throw new RecordingFormatException($"The state is in format {format}, which this Meep doesn't read (it reads {Format}).");
                    break;
                case "kind":
                    header = header with { Snapshot = r.ReadTextString() == "snapshot" };
                    break;
                case "generation":
                    header = header with { Generation = r.ReadInt32() };
                    break;
                case "epoch":
                    header = header with { Epoch = r.ReadInt64() };
                    break;
                case "through":
                    header = header with { Through = r.ReadInt64() };
                    break;
                case "written":
                    header = header with { Written = ReadTime(r) };
                    break;
                case "meep":
                    header = header with { MeepVersion = r.ReadTextString() };
                    break;
                case "pipeline":
                    header = header with { Pipeline = SavedState.TextOrNull(r) };
                    break;
                case "text":
                    header = header with { Text = SavedState.TextOrNull(r) };
                    break;
                case "includes":
                    header = header with { Includes = ReadFiles(r) };
                    break;
                case "aside":
                    header = header with { Aside = ReadOrigins(r) };
                    break;
                default:
                    r.SkipValue(); // from a later format
                    break;
            }
        }
        r.ReadEndMap();
        return header;
    }

    private static void WriteFiles(CborWriter w, IReadOnlyDictionary<string, string> files)
    {
        w.WriteStartMap(files.Count);
        foreach (var (path, text) in files)
        {
            w.WriteTextString(path);
            w.WriteTextString(text);
        }
        w.WriteEndMap();
    }

    private static Dictionary<string, string> ReadFiles(CborReader r)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = r.ReadStartMap();
        if (count is null or > 10_000)
            throw new RecordingFormatException("The state's header lists too many included files.");
        for (var i = 0; i < count; i++)
            files[r.ReadTextString()] = r.ReadTextString();
        r.ReadEndMap();
        return files;
    }

    private static List<StateOrigin> ReadOrigins(CborReader r)
    {
        var origins = new List<StateOrigin>();
        r.ReadStartArray();
        while (r.PeekState() != CborReaderState.EndArray)
        {
            r.ReadStartArray();
            origins.Add(new StateOrigin(r.ReadTextString(), ReadFiles(r), ReadTime(r), new TimeSpan(Math.Max(0, r.ReadInt64()))));
            r.ReadEndArray();
        }
        r.ReadEndArray();
        return origins;
    }

    private static DateTime ReadTime(CborReader r) => new(Math.Clamp(r.ReadInt64(), 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc);

    private static void Entry(CborWriter w, string key, string? value)
    {
        if (value is null)
            return;
        w.WriteTextString(key);
        w.WriteTextString(value);
    }
}
