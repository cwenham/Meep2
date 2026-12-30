using System.IO.Compression;
using System.Net.Http.Headers;
using Meep2.Shared;

namespace Meep2.Modules.Books;

/// <summary>
/// A list Meep fetches from whoever publishes it, such as Mozilla's OneCRL, for a book made from it
/// (library-expansion.md, Q749). The last good copy is kept, compressed, in Meep's own folder (<c>~/.meep/library</c>,
/// or <c>MEEP_HOME</c>'s), where no pipeline can reach it. It's fetched again when that copy is six hours old, and if
/// fetching fails, the last copy serves, with a problem saying how old it is. A failed fetch isn't tried again for 15
/// minutes. With <c>MEEP_LIBRARY_OFFLINE=1</c> it never fetches, and only a copy already there serves.
/// </summary>
public sealed class FetchedFile
{
    private static readonly HttpClient Client = NewClient();

    private readonly Func<Uri, byte[]> _download;
    private readonly Func<byte[], string?> _check;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private string? _failure;

    /// <summary>A list to fetch.</summary>
    /// <param name="name">What it is, as a sentence names it: "Mozilla's OneCRL".</param>
    /// <param name="address">Where it's fetched from.</param>
    /// <param name="fileName">The name of its copy in the folder.</param>
    /// <param name="check">Why fetched bytes aren't the list, or null if they are; a copy that fails isn't kept.</param>
    /// <param name="folder">The folder its copy is kept in; <see cref="DefaultFolder"/> unless given.</param>
    /// <param name="download">How it's fetched; over HTTP unless given, as tests give their own.</param>
    /// <param name="time">The clock; the system's unless given.</param>
    public FetchedFile(string name, Uri address, string fileName, Func<byte[], string?> check, string? folder = null, Func<Uri, byte[]>? download = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(check);
        Name = name;
        Address = address;
        FileName = fileName;
        _check = check;
        Folder = folder ?? DefaultFolder;
        _download = download ?? Download;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>What it is: "Mozilla's OneCRL".</summary>
    public string Name { get; }

    /// <summary>Where it's fetched from.</summary>
    public Uri Address { get; }

    /// <summary>The name of its copy in <see cref="Folder"/>.</summary>
    public string FileName { get; }

    /// <summary>The folder its copy is kept in.</summary>
    public string Folder { get; }

    /// <summary>How old a copy can be before it's fetched again: six hours (Q749).</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromHours(6);

    /// <summary>How long after a failed fetch it's tried again.</summary>
    public static TimeSpan RetryAfter { get; } = TimeSpan.FromMinutes(15);

    /// <summary>Meep's library folder: <c>library</c> in <c>MEEP_HOME</c>, or in <c>~/.meep</c>.</summary>
    public static string DefaultFolder => Path.Combine(
        Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } home ? home : Path.Combine(Meep2.Shared.HomeFolder.Path, ".meep"),
        "library");

    /// <summary>Whether fetching is turned off, by <c>MEEP_LIBRARY_OFFLINE=1</c>.</summary>
    public static bool Offline => Environment.GetEnvironmentVariable("MEEP_LIBRARY_OFFLINE") is "1" or "true";

    /// <summary>The newest copy it can have: fetched now if the last is too old, or the last if fetching fails.</summary>
    public FetchedCopy Get()
    {
        lock (_lock)
        {
            var path = Path.Combine(Folder, FileName + ".br");
            DateTime? keptAt = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
            var now = _time.GetUtcNow();
            if (keptAt is { } at && now.UtcDateTime - at < MaxAge && Read(path) is { } fresh)
                return new FetchedCopy(fresh, at, null);

            string problem;
            if (Offline)
            {
                problem = $"Meep doesn't fetch {Name}, as MEEP_LIBRARY_OFFLINE is set";
            }
            else if (now - _failedAt < RetryAfter && _failure is not null)
            {
                problem = _failure;
            }
            else
            {
                try
                {
                    var bytes = _download(Address);
                    if (_check(bytes) is { } wrong)
                        throw new InvalidDataException(wrong);
                    Keep(path, bytes, now.UtcDateTime);
                    _failure = null;
                    return new FetchedCopy(bytes, now.UtcDateTime, null);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    _failedAt = now;
                    _failure = problem = $"couldn't fetch {Name} from {Address}: {exception.Message.TrimEnd('.')}";
                }
            }
            if (keptAt is { } kept && Read(path) is { } old)
                return new FetchedCopy(old, kept, $"{problem}, so it uses the copy from {kept:yyyy-MM-dd HH:mm} UTC.");
            return new FetchedCopy(null, null, $"{problem}, and there's no earlier copy.");
        }
    }

    private static byte[]? Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var brotli = new BrotliStream(file, CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            brotli.CopyTo(bytes);
            return bytes.ToArray();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Keep(string path, byte[] bytes, DateTime at)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".new";
        using (var file = File.Create(temporary))
        using (var brotli = new BrotliStream(file, CompressionLevel.SmallestSize))
            brotli.Write(bytes);
        File.Move(temporary, path, overwrite: true);
        File.SetLastWriteTimeUtc(path, at);
    }

    private static byte[] Download(Uri address)
    {
        using var response = Client.Send(new HttpRequestMessage(HttpMethod.Get, address));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidDataException($"it's {response.Content.Headers.ContentLength:N0} bytes, more than the {MaxBytes:N0} Meep takes");
        using var stream = response.Content.ReadAsStream();
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (bytes.Length + read > MaxBytes)
                throw new InvalidDataException($"it's more than the {MaxBytes:N0} bytes Meep takes");
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    private const long MaxBytes = 64L * 1024 * 1024;

    private static HttpClient NewClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { Proxy = ProxyToOthers.Usual }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Meep", typeof(FetchedFile).Assembly.GetName().Version?.ToString(3) ?? "2"));
        return client;
    }
}

/// <summary>A copy of a fetched list, and when it was fetched; or why there's none, or why it's old.</summary>
/// <param name="Bytes">The list, or null if there's no copy at all.</param>
/// <param name="FetchedAt">When the copy was fetched, in UTC.</param>
/// <param name="Problem">Why it isn't fresh, as a sentence, or null.</param>
public sealed record FetchedCopy(byte[]? Bytes, DateTime? FetchedAt, string? Problem);
