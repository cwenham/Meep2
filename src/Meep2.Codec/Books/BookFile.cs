using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meep2.Codec.Books;

/// <summary>The kinds of value a book's field can hold, as a <c>.book</c> file stores them.</summary>
public enum BookFieldKind
{
    /// <summary>Text.</summary>
    Text,

    /// <summary>A whole number, as a <see cref="long"/>.</summary>
    Integer,

    /// <summary>A number with a fraction, as a <see cref="double"/>.</summary>
    Number,

    /// <summary>A date, as a <see cref="DateOnly"/>.</summary>
    Date,

    /// <summary>A list of text, such as a river's countries.</summary>
    TextList,

    /// <summary>True or false.</summary>
    Boolean,
}

/// <summary>A field of a book's items, as a <c>.book</c> file declares it.</summary>
/// <param name="Name">Its name, which is the item type's property.</param>
/// <param name="Kind">The kind of value it holds.</param>
public sealed record BookFileField(string Name, BookFieldKind Kind);

/// <summary>What a <c>.book</c> file says about the book in it.</summary>
public sealed record BookHeader
{
    /// <summary>The book's name, such as <c>Rivers</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Its items' fields, in the order each item stores them.</summary>
    public required IReadOnlyList<BookFileField> Fields { get; init; }

    /// <summary>The field that is each item's text.</summary>
    public required string TextField { get; init; }

    /// <summary>The fields it's looked up by, before the text.</summary>
    public IReadOnlyList<string> KeyFields { get; init; } = [];

    /// <summary>The field the items are in order of, or null for an order of their own.</summary>
    public string? OrderField { get; init; }

    /// <summary>Whether they're in order from the largest down.</summary>
    public bool OrderDescending { get; init; }

    /// <summary>Where the items came from, and under what licence.</summary>
    public string? Source { get; init; }

    /// <summary>How many items there are, across every block.</summary>
    public long Count { get; init; }
}

/// <summary>
/// A book packed for the library (library-expansion.md, Q729): a header, a table of blocks, then the items in blocks of
/// about 64 KB, each a Zstandard frame that can be decompressed on its own. So an <c>Enumerate</c> stepping through
/// a book, or a lookup, decompresses one block rather than the book, and a pool can keep the blocks in use for a while.
/// </summary>
/// <remarks>
/// <para>The layout, with numbers big-endian:</para>
/// <code>
/// "MEEPBOOK"  u16 version (1)
/// u32 header length, header as UTF-8 JSON
/// u32 blocks, then for each: u64 offset from the start, u32 frame length, u32 bytes when decompressed, u64 first item, u32 items
/// the frames
/// </code>
/// <para>
/// In a block, each item is a bitmap of the fields that are null (a bit for each, from the lowest bit of the first
/// byte), then each field that isn't: text as a varint length and UTF-8; an integer as a zigzag varint; a number as
/// eight bytes; a date as a zigzag varint of <see cref="DateOnly.DayNumber"/>; a list of text as a varint count and
/// each text; a boolean as a byte.
/// </para>
/// </remarks>
public sealed class BookFile
{
    /// <summary>About how many bytes of items go into a block before it's compressed.</summary>
    public const int BlockBytes = 64 * 1024;

    private const ushort Version = 1;
    private const int Quality = 19; // packed once, at build time, and read many times: compress hard
    private const int MaxWindowLog2 = 23;
    private const int MaxHeaderBytes = 1 << 20;
    private const int MaxBlockBytes = 16 << 20;
    private static readonly byte[] s_magic = "MEEPBOOK"u8.ToArray();
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Func<Stream> _open;

    private BookFile(Func<Stream> open, BookHeader header, IReadOnlyList<BookBlock> blocks)
    {
        _open = open;
        Header = header;
        Blocks = blocks;
    }

    /// <summary>What the file says about its book.</summary>
    public BookHeader Header { get; }

    /// <summary>Its blocks, in order.</summary>
    public IReadOnlyList<BookBlock> Blocks { get; }

    /// <summary>The block that holds an item, by binary search of the table.</summary>
    public int BlockOf(long item)
    {
        int low = 0, high = Blocks.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            var block = Blocks[middle];
            if (item < block.FirstItem)
                high = middle - 1;
            else if (item >= block.FirstItem + block.Items)
                low = middle + 1;
            else
                return middle;
        }
        throw new ArgumentOutOfRangeException(nameof(item), $"{Header.Name} has no item {item}.");
    }

    /// <summary>Reads a file's header and table, keeping <paramref name="open"/> to read its blocks when they're wanted.</summary>
    /// <param name="open">Opens the file afresh, seekable, each time a block is read.</param>
    /// <exception cref="InvalidDataException">It isn't a book file, or it's damaged.</exception>
    public static BookFile Open(Func<Stream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        using var stream = open();
        Span<byte> head = stackalloc byte[14];
        stream.ReadExactly(head);
        if (!head[..8].SequenceEqual(s_magic))
            throw new InvalidDataException("This isn't a book file.");
        if (BinaryPrimitives.ReadUInt16BigEndian(head[8..]) != Version)
            throw new InvalidDataException("This book file is from another version of Meep.");
        var headerLength = BinaryPrimitives.ReadInt32BigEndian(head[10..]);
        if (headerLength is < 0 or > MaxHeaderBytes)
            throw new InvalidDataException("This book file's header is damaged.");
        var json = new byte[headerLength];
        stream.ReadExactly(json);
        var header = JsonSerializer.Deserialize<BookHeader>(json, s_json) ?? throw new InvalidDataException("This book file has no header.");
        Span<byte> count = stackalloc byte[4];
        stream.ReadExactly(count);
        var blocks = new BookBlock[BinaryPrimitives.ReadInt32BigEndian(count)];
        Span<byte> entry = stackalloc byte[28];
        for (var i = 0; i < blocks.Length; i++)
        {
            stream.ReadExactly(entry);
            blocks[i] = new BookBlock(
                (long)BinaryPrimitives.ReadUInt64BigEndian(entry),
                BinaryPrimitives.ReadInt32BigEndian(entry[8..]),
                BinaryPrimitives.ReadInt32BigEndian(entry[12..]),
                (long)BinaryPrimitives.ReadUInt64BigEndian(entry[16..]),
                BinaryPrimitives.ReadInt32BigEndian(entry[24..]));
        }
        return new BookFile(open, header, blocks);
    }

    /// <summary>Decompresses a block and reads its items, each as its fields' values in the header's order.</summary>
    /// <exception cref="InvalidDataException">The block is damaged.</exception>
    public object?[][] ReadBlock(int index)
    {
        var block = Blocks[index];
        if (block.Length is < 0 or > MaxBlockBytes || block.Bytes is < 0 or > MaxBlockBytes)
            throw new InvalidDataException($"Block {index} of {Header.Name} is damaged.");
        var frame = ArrayPool<byte>.Shared.Rent(block.Length);
        try
        {
            using (var stream = _open())
            {
                stream.Seek(block.Offset, SeekOrigin.Begin);
                stream.ReadExactly(frame, 0, block.Length);
            }
            var raw = new byte[block.Bytes];
            using var decoder = new ZstandardDecoder(new ZstandardDecompressionOptions { MaxWindowLog2 = MaxWindowLog2 });
            var status = decoder.Decompress(frame.AsSpan(0, block.Length), raw, out _, out var written);
            if (status != OperationStatus.Done || written != raw.Length)
                throw new InvalidDataException($"Block {index} of {Header.Name} can't be decompressed.");
            return Decode(raw, block.Items);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private object?[][] Decode(ReadOnlySpan<byte> raw, int items)
    {
        var fields = Header.Fields;
        var nullBytes = (fields.Count + 7) / 8;
        var rows = new object?[items][];
        var at = 0;
        for (var r = 0; r < items; r++)
        {
            var row = new object?[fields.Count];
            var nulls = raw.Slice(at, nullBytes);
            at += nullBytes;
            for (var f = 0; f < fields.Count; f++)
            {
                if ((nulls[f / 8] & (1 << (f % 8))) != 0)
                    continue;
                row[f] = fields[f].Kind switch
                {
                    BookFieldKind.Text => ReadText(raw, ref at),
                    BookFieldKind.Integer => Unzig(ReadVarint(raw, ref at)),
                    BookFieldKind.Number => ReadDouble(raw, ref at),
                    BookFieldKind.Date => DateOnly.FromDayNumber((int)Unzig(ReadVarint(raw, ref at))),
                    BookFieldKind.TextList => ReadList(raw, ref at),
                    BookFieldKind.Boolean => raw[at++] != 0,
                    _ => throw new InvalidDataException($"{Header.Name} has a field of a kind this Meep doesn't know."),
                };
            }
            rows[r] = row;
        }
        if (at != raw.Length)
            throw new InvalidDataException($"A block of {Header.Name} has more in it than its items.");
        return rows;
    }

    /// <summary>Packs a book: its items, each as its fields' values in the header's order, already in the book's order.</summary>
    /// <param name="output">Where to write it; it needn't be seekable.</param>
    /// <param name="header">The book; its <see cref="BookHeader.Count"/> is filled in from the items.</param>
    /// <param name="rows">The items.</param>
    public static void Write(Stream output, BookHeader header, IEnumerable<object?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(rows);
        var blocks = new List<(byte[] Frame, int Bytes, long First, int Items)>();
        var raw = new ArrayBufferWriter<byte>(BlockBytes * 2);
        long count = 0, first = 0;
        var inBlock = 0;
        foreach (var row in rows)
        {
            if (row.Length != header.Fields.Count)
                throw new ArgumentException($"Item {count} of {header.Name} has {row.Length} fields, not {header.Fields.Count}.", nameof(rows));
            Encode(raw, header.Fields, row);
            count++;
            inBlock++;
            if (raw.WrittenCount >= BlockBytes)
                Flush();
        }
        if (inBlock > 0)
            Flush();

        var json = JsonSerializer.SerializeToUtf8Bytes(header with { Count = count }, s_json);
        var tableStart = s_magic.Length + 2 + 4 + json.Length + 4;
        var offset = (long)tableStart + (28L * blocks.Count);
        Span<byte> number = stackalloc byte[8];
        output.Write(s_magic);
        BinaryPrimitives.WriteUInt16BigEndian(number, Version);
        output.Write(number[..2]);
        BinaryPrimitives.WriteInt32BigEndian(number, json.Length);
        output.Write(number[..4]);
        output.Write(json);
        BinaryPrimitives.WriteInt32BigEndian(number, blocks.Count);
        output.Write(number[..4]);
        Span<byte> entry = stackalloc byte[28];
        foreach (var block in blocks)
        {
            BinaryPrimitives.WriteUInt64BigEndian(entry, (ulong)offset);
            BinaryPrimitives.WriteInt32BigEndian(entry[8..], block.Frame.Length);
            BinaryPrimitives.WriteInt32BigEndian(entry[12..], block.Bytes);
            BinaryPrimitives.WriteUInt64BigEndian(entry[16..], (ulong)block.First);
            BinaryPrimitives.WriteInt32BigEndian(entry[24..], block.Items);
            output.Write(entry);
            offset += block.Frame.Length;
        }
        foreach (var block in blocks)
            output.Write(block.Frame);

        void Flush()
        {
            blocks.Add((Compress(raw.WrittenSpan), raw.WrittenCount, first, inBlock));
            first = count;
            inBlock = 0;
            raw.ResetWrittenCount();
        }
    }

    private static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        using var encoder = new ZstandardEncoder(new ZstandardCompressionOptions { Quality = Quality, WindowLog2 = MaxWindowLog2 });
        encoder.SetSourceLength(raw.Length);
        var frame = new byte[ZstandardEncoder.GetMaxCompressedLength(raw.Length)];
        var status = encoder.Compress(raw, frame, out _, out var written, isFinalBlock: true);
        if (status != OperationStatus.Done)
            throw new InvalidOperationException($"A block couldn't be compressed: {status}.");
        return frame[..written];
    }

    private static void Encode(ArrayBufferWriter<byte> raw, IReadOnlyList<BookFileField> fields, object?[] row)
    {
        var nulls = raw.GetSpan((fields.Count + 7) / 8)[..((fields.Count + 7) / 8)];
        nulls.Clear();
        for (var f = 0; f < fields.Count; f++)
        {
            if (row[f] is null)
                nulls[f / 8] |= (byte)(1 << (f % 8));
        }
        raw.Advance(nulls.Length);
        for (var f = 0; f < fields.Count; f++)
        {
            switch (row[f])
            {
                case null:
                    break;
                case var value when fields[f].Kind == BookFieldKind.Text:
                    WriteText(raw, (string)value);
                    break;
                case var value when fields[f].Kind == BookFieldKind.Integer:
                    WriteVarint(raw, Zig(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)));
                    break;
                case var value when fields[f].Kind == BookFieldKind.Number:
                    BinaryPrimitives.WriteDoubleBigEndian(raw.GetSpan(8), Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture));
                    raw.Advance(8);
                    break;
                case DateOnly date:
                    WriteVarint(raw, Zig(date.DayNumber));
                    break;
                case IEnumerable<string> list when fields[f].Kind == BookFieldKind.TextList:
                    var items = list.ToList();
                    WriteVarint(raw, (ulong)items.Count);
                    foreach (var item in items)
                        WriteText(raw, item);
                    break;
                case bool flag:
                    raw.GetSpan(1)[0] = flag ? (byte)1 : (byte)0;
                    raw.Advance(1);
                    break;
                default:
                    throw new ArgumentException($"{fields[f].Name} is a {fields[f].Kind} field, and {row[f]} isn't one.", nameof(row));
            }
        }
    }

    private static void WriteText(ArrayBufferWriter<byte> raw, string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        WriteVarint(raw, (ulong)length);
        Encoding.UTF8.GetBytes(text, raw.GetSpan(length));
        raw.Advance(length);
    }

    private static void WriteVarint(ArrayBufferWriter<byte> raw, ulong value)
    {
        var span = raw.GetSpan(10);
        var i = 0;
        while (value >= 0x80)
        {
            span[i++] = (byte)(value | 0x80);
            value >>= 7;
        }
        span[i++] = (byte)value;
        raw.Advance(i);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> raw, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = raw[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return value;
        }
        throw new InvalidDataException("A number in a book file is damaged.");
    }

    private static string ReadText(ReadOnlySpan<byte> raw, ref int at)
    {
        var length = (int)ReadVarint(raw, ref at);
        var text = Encoding.UTF8.GetString(raw.Slice(at, length));
        at += length;
        return text;
    }

    private static string[] ReadList(ReadOnlySpan<byte> raw, ref int at)
    {
        var list = new string[(int)ReadVarint(raw, ref at)];
        for (var i = 0; i < list.Length; i++)
            list[i] = ReadText(raw, ref at);
        return list;
    }

    private static double ReadDouble(ReadOnlySpan<byte> raw, ref int at)
    {
        var value = BinaryPrimitives.ReadDoubleBigEndian(raw.Slice(at, 8));
        at += 8;
        return value;
    }

    private static ulong Zig(long value) => (ulong)((value << 1) ^ (value >> 63));

    private static long Unzig(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);
}

/// <summary>Where a block of a <c>.book</c> file is, and which items it holds.</summary>
/// <param name="Offset">Where its frame starts, from the start of the file.</param>
/// <param name="Length">Its frame's length.</param>
/// <param name="Bytes">How many bytes it holds when decompressed.</param>
/// <param name="FirstItem">The first item it holds.</param>
/// <param name="Items">How many items it holds.</param>
public sealed record BookBlock(long Offset, int Length, int Bytes, long FirstItem, int Items);
