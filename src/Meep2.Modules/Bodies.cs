using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Primitives;

namespace Meep2.Modules;

/// <summary>The body of a request was larger than the limit.</summary>
internal sealed class BodyTooLargeException() : Exception("The body is larger than the limit.");

/// <summary>Reading bodies with a size limit, and turning query values and headers into dictionaries.</summary>
internal static class Bodies
{
    public const string PlainText = "text/plain; charset=utf-8";

    public static Stream Open(ReadOnlyMemory<byte> body) =>
        MemoryMarshal.TryGetArray(body, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(body.ToArray(), writable: false);

    // Reads a whole body. A declared length says how many bytes to read, not how much to allocate: the body grows as
    // it arrives, so a client that declares 16 MiB and sends nothing has not made us reserve it.
    public static async Task<ReadOnlyMemory<byte>> ReadAsync(Stream stream, long declaredLength, long limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (declaredLength > limit || declaredLength > int.MaxValue)
            throw new BodyTooLargeException();
        if (declaredLength == 0)
            return ReadOnlyMemory<byte>.Empty;

        // Only a body that's already small is given its own size up front; anything larger grows as it arrives.
        var initial = declaredLength is > 0 and <= 64 * 1024 ? (int)declaredLength : 0;
        using var buffer = new MemoryStream(initial);
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var remaining = declaredLength;
            while (true)
            {
                var want = declaredLength > 0 ? (int)Math.Min(chunk.Length, remaining) : chunk.Length;
                if (want == 0)
                    break;
                var read = await stream.ReadAsync(chunk.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (declaredLength > 0)
                        throw new EndOfStreamException("The body ended before its declared length.");
                    break;
                }
                if (buffer.Length + read > limit)
                    throw new BodyTooLargeException();
                buffer.Write(chunk, 0, read);
                if (declaredLength > 0)
                    remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return buffer.ToArray();
    }

    // Text read as File.ReadAllText reads it: UTF-8 unless a byte order mark says otherwise.
    public static string Decode(ReadOnlyMemory<byte> bytes)
    {
        using var reader = new StreamReader(Open(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // Query values and headers by name, ignoring case. A name given more than once has its values joined with commas.
    public static IReadOnlyDictionary<string, string> ToDictionary(IEnumerable<KeyValuePair<string, StringValues>> values)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
            dictionary[key] = value.ToString();
        return dictionary;
    }
}
