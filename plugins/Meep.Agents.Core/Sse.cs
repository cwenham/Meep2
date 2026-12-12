using System.Runtime.CompilerServices;
using System.Text;

namespace Meep.Agents.Core;

/// <summary>One server-sent event: its <c>event:</c> name, or <c>message</c>, and its joined <c>data:</c> lines.</summary>
public readonly record struct SseEvent(string Name, string Data);

/// <summary>Reads a server-sent events stream a line at a time, without waiting for the whole answer.</summary>
public static class Sse
{
    /// <summary>Each event as it arrives, until the stream ends or the token is cancelled.</summary>
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var name = "message";
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return new SseEvent(name, data.ToString());
                    name = "message";
                    data.Clear();
                }
                continue;
            }
            if (line[0] == ':')
                continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            switch (field)
            {
                case "event":
                    name = value;
                    break;
                case "data":
                    if (data.Length > 0)
                        data.Append('\n');
                    data.Append(value);
                    break;
            }
        }
        if (data.Length > 0)
            yield return new SseEvent(name, data.ToString());
    }
}
