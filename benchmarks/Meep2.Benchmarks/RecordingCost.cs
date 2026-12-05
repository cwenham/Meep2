using System.Diagnostics;
using System.Runtime;
using System.Text;
using System.Text.Json;
using Meep2.Codec;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Benchmarks;

/// <summary>
/// What recording costs (record-replay.md, phase 1): messages a second written and read back, and bytes a message on
/// disk, for an <see cref="HttpRequest"/> and a <see cref="JsonMessage"/> parsed from it, measured with a stopwatch so
/// it runs quickly on a small machine too. Run with: dotnet run -c Release -- recording [--messages 100000].
/// </summary>
/// <remarks>
/// Each request is a POST with eight headers (an Authorization among them, which is left out) and a JSON body of about
/// 600 bytes, differing in a few fields, as an API's requests do. Each JSON message is that body, parsed, with the
/// request as its parent, which is recorded as a stub under the default family rule. Writing is to memory, so the
/// disk's speed isn't measured; reading makes every message again, as Replay does. Signing adds an SSH signature to
/// each 4 MB segment.
/// </remarks>
internal static class RecordingCost
{
    public static int Run(string[] args)
    {
        var messages = args.SkipWhile(a => a != "--messages").Skip(1).Select(int.Parse).FirstOrDefault(100_000);
        Console.WriteLine($"{Environment.ProcessorCount} processors, .NET {Environment.Version}, {(GCSettings.IsServerGC ? "server" : "workstation")} GC, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}.");
        Console.WriteLine($"{messages:N0} messages of each kind, best of five runs.");
        Console.WriteLine();
        Console.WriteLine($"  {"",-34} {"write/s",10} {"signed/s",10} {"read/s",10} {"bytes each",11} {"alloc w/r",14}");
        using var key = SshKeyPair.CreateEd25519("bench");
        var signer = new Signer(key);
        var listen = new ModuleInfo(1, "Listen", "Api");
        var parse = new ModuleInfo(2, "Parse", null);
        var requests = Requests(messages, listen);
        Measure("HttpRequest", requests, signer);
        Measure("JsonMessage, its request as a stub", Parsed(requests, parse), signer);
        return 0;
    }

    private static void Measure(string what, IReadOnlyList<Message> messages, IRecordingSigner signer)
    {
        Write(messages, null); // warm up
        double write = 0, signed = 0, read = 0;
        long bytes = 0, writeAlloc = 0, readAlloc = 0;
        byte[] recording = [];
        for (var run = 0; run < 5; run++)
        {
            var (w, wa, made) = Timed(() => Write(messages, null));
            var (s, _, _) = Timed(() => Write(messages, signer));
            recording = made;
            var (r, ra, count) = Timed(() => Read(recording));
            if (count != messages.Count)
                throw new InvalidOperationException($"Read {count} of {messages.Count}.");
            write = Math.Max(write, messages.Count / w.TotalSeconds);
            signed = Math.Max(signed, messages.Count / s.TotalSeconds);
            read = Math.Max(read, messages.Count / r.TotalSeconds);
            writeAlloc = wa / messages.Count;
            readAlloc = ra / messages.Count;
            bytes = made.Length;
        }
        Console.WriteLine($"  {what,-34} {write,10:N0} {signed,10:N0} {read,10:N0} {(double)bytes / messages.Count,11:N0} {$"{writeAlloc:N0}/{readAlloc:N0}",14}");
    }

    private static (TimeSpan Elapsed, long Allocated, T Result) Timed<T>(Func<T> act)
    {
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        var result = act();
        var elapsed = watch.Elapsed;
        return (elapsed, GC.GetTotalAllocatedBytes(precise: true) - before, result);
    }

    private static byte[] Write(IReadOnlyList<Message> messages, IRecordingSigner? signer)
    {
        using var stream = new MemoryStream();
        using (var writer = new RecordingWriter(stream, new RecordingHeader { MeepVersion = "bench", Pipeline = "api", Started = DateTime.UtcNow }, null, signer, leaveOpen: true))
        {
            foreach (var message in messages)
                writer.Add(message);
        }
        return stream.ToArray();
    }

    private static int Read(byte[] recording)
    {
        using var reader = RecordingReader.Open(new MemoryStream(recording));
        var count = 0;
        foreach (var segment in reader.ReadSegments())
            count += segment.Read().Messages.Count;
        return count;
    }

    private static List<Message> Requests(int count, ModuleInfo emitter)
    {
        var list = new List<Message>(count);
        for (var i = 0; i < count; i++)
        {
            var body = Encoding.UTF8.GetBytes(Body(i));
            list.Add(new HttpRequest
            {
                Method = "POST",
                Url = $"https://api.example.com/orders?source=web&page={i % 7}",
                Path = "/orders",
                Query = new Dictionary<string, string> { ["source"] = "web", ["page"] = $"{i % 7}" },
                Headers = new Dictionary<string, string>
                {
                    ["Host"] = "api.example.com",
                    ["User-Agent"] = "orders-client/2.3 (+https://example.com)",
                    ["Accept"] = "application/json",
                    ["Content-Type"] = "application/json",
                    ["Content-Length"] = $"{body.Length}",
                    ["Authorization"] = "Bearer eyJhbGciOiJFUzI1NiJ9.c2VjcmV0.c2lnbmF0dXJl",
                    ["X-Request-Id"] = Guid.NewGuid().ToString(),
                    ["Accept-Encoding"] = "gzip, br",
                },
                ContentType = "application/json",
                Body = body,
                RemoteAddress = $"203.0.113.{i % 250}",
                EmittedBy = emitter,
            });
        }
        return list;
    }

    private static List<Message> Parsed(IReadOnlyList<Message> requests, ModuleInfo emitter)
    {
        var list = new List<Message>(requests.Count);
        foreach (HttpRequest request in requests)
        {
            using var document = JsonDocument.Parse(request.Body);
            list.Add(new JsonMessage(document.RootElement.Clone()) { Parents = new Parents(request), EmittedBy = emitter });
        }
        return list;
    }

    // About 600 bytes of an order, differing in its ID, customer, amounts and the time.
    private static string Body(int i) => $$$"""
        {"orderId":"ORD-{{{100000 + i}}}","customer":{"id":"C-{{{i % 977}}}","name":"Customer {{{i % 977}}}","email":"customer{{{i % 977}}}@example.com","tier":"{{{(i % 3 == 0 ? "gold" : "standard")}}}"},
        "items":[{"sku":"SKU-{{{i % 53}}}","name":"Widget {{{i % 53}}}","quantity":{{{1 + i % 4}}},"price":{{{9.99 + i % 20}}}},{"sku":"SKU-{{{(i + 7) % 53}}}","name":"Gadget {{{(i + 7) % 53}}}","quantity":1,"price":24.5}],
        "shipping":{"method":"standard","address":{"line1":"{{{i % 400}}} Main Street","city":"Springfield","postcode":"SP{{{i % 90}}} 1AA","country":"GB"}},
        "total":{{{34.49 + i % 20}}},"currency":"GBP","placed":"2026-12-05T10:{{{i / 60 % 60:00}}}:{{{i % 60:00}}}Z","notes":null}
        """;

    private sealed class Signer(SshKeyPair key) : IRecordingSigner
    {
        public string PublicKey { get; } = key.Public.Text;

        public byte[] Sign(ReadOnlySpan<byte> data) => key.Sign(data.ToArray(), IRecordingSigner.Namespace).ToBinary();
    }
}
