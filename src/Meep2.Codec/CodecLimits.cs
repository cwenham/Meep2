namespace Meep2.Codec;

/// <summary>
/// The limits a reader holds a recording to, so a file cut short, tampered with or made to attack the reader fails
/// with a reason instead of using up memory or stack (state.md, "Reading data from a peer safely").
/// </summary>
public sealed record CodecLimits
{
    /// <summary>The defaults: enough for any recording Meep writes with <c>bodies=</c> up to 16 MB.</summary>
    public static CodecLimits Default { get; } = new();

    /// <summary>How deeply values may nest: lists in lists, records in dictionaries.</summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>The most items a list or dictionary may hold.</summary>
    public int MaxItems { get; init; } = 1_000_000;

    /// <summary>The most entries (messages, ancestors and stubs) a segment may hold.</summary>
    public int MaxEntries { get; init; } = 1_000_000;

    /// <summary>The most bytes a segment may hold once decompressed, against a frame made to decompress without end.</summary>
    public int MaxSegmentBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>The most bytes a block of the file (a header, or a segment as written) may take.</summary>
    public int MaxBlockBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// The limits for a recording made with <c>bodies=</c> of <paramref name="bodies"/> bytes: room for a segment holding
    /// a few messages of that size, up to 1 GB, which a header can't raise further.
    /// </summary>
    public CodecLimits ForBodies(long bodies)
    {
        var wanted = Math.Min(bodies * 4L + 16 * 1024 * 1024, 1L << 30);
        return wanted <= MaxSegmentBytes ? this : this with { MaxSegmentBytes = (int)wanted, MaxBlockBytes = (int)wanted };
    }
}
