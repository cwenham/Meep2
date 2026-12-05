using System.Globalization;
using Meep2.Codec;
using Meep2.Security;

namespace Meep2.Cli;

/// <summary><c>meep replay</c>: what a recording holds, and its messages as JSON lines.</summary>
internal static class ReplayCommands
{
    public const string Usage = """
        Usage:
          meep replay <file.meeprec>            Show what a recording holds: when, from where, how many messages
          meep replay --print [--from <time>] [--to <time>] <file.meeprec>
                                                Write its messages as JSON, one a line, for reading or for jq.
                                                --from and --to take UTC times, as 2026-12-04T09:00:00Z.
        """;

    /// <summary>Runs <c>meep replay</c> with what followed it.</summary>
    /// <param name="args">What followed <c>meep replay</c>.</param>
    /// <param name="home">Meep's folder, whose trust store says whether a recording's signer is trusted.</param>
    /// <param name="output">Where the summary or the messages go.</param>
    /// <param name="error">Where problems go.</param>
    public static async Task<int> RunAsync(string[] args, string home, TextWriter output, TextWriter error)
    {
        var print = false;
        DateTime? from = null, to = null;
        string? file = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--print":
                    print = true;
                    break;
                case "--from" when i + 1 < args.Length && Time(args[i + 1]) is { } start:
                    from = start;
                    i++;
                    break;
                case "--to" when i + 1 < args.Length && Time(args[i + 1]) is { } end:
                    to = end;
                    i++;
                    break;
                case var path when file is null && !path.StartsWith("--", StringComparison.Ordinal):
                    file = path;
                    break;
                default:
                    await error.WriteLineAsync($"meep replay doesn't understand {args[i]}.").ConfigureAwait(false);
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        if (file is null || (!print && (from is not null || to is not null)))
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }

        RecordingReader reader;
        try
        {
            reader = RecordingReader.Open(Expand(file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or RecordingFormatException)
        {
            await error.WriteLineAsync($"Can't read {file}: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
        using (reader)
        {
            if (!print)
            {
                RecordingPrinter.PrintSummary(reader, output, RecordingTrust.Of(Store(home)));
                return 0;
            }
            try
            {
                RecordingPrinter.PrintJsonLines(reader, output, from, to);
                return 0;
            }
            catch (RecordingFormatException exception)
            {
                await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
                return 1;
            }
        }
    }

    // This machine's trust store, or null if it has none or it can't be read: the summary then trusts no signer.
    private static TrustStore? Store(string home)
    {
        var folder = TrustFolder.In(home);
        if (!Directory.Exists(folder.Path))
            return null;
        try
        {
            return TrustStore.Load(folder);
        }
        catch (TrustStoreException)
        {
            return null;
        }
    }

    private static DateTime? Time(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static string Expand(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;
}
