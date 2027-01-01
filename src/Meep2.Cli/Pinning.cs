using System.Security.Cryptography;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Shared;

namespace Meep2.Cli;

/// <summary>
/// <c>meep pin</c> (Q136): pins the files a pipeline includes on their <c>#include</c> lines, those they include first,
/// and says the pipeline's own SHA-256. A pipeline pinned by that SHA, as <c>#sha256=</c> on its URL, then pins
/// everything it includes too.
/// </summary>
internal static class Pinning
{
    /// <summary>Pins each file's includes. Returns the exit code.</summary>
    public static async Task<int> PinAsync(IReadOnlyList<string> files, TextWriter output, TextWriter error)
    {
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file);
            if (!File.Exists(path))
            {
                await error.WriteLineAsync($"Can't find {file}.").ConfigureAwait(false);
                return 1;
            }
            var pins = new Pins();
            string sha;
            try
            {
                sha = await pins.PinAsync(path).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
                return 1;
            }
            var includes = pins.Changed == 1 ? "1 include" : $"{pins.Changed} includes";
            await output.WriteLineAsync($"Pinned {includes} of {file}. Its SHA-256 is {sha}, so pin it with #sha256={sha} on its URL.").ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>One pipeline's pins: the files seen so far, and how many <c>#include</c> lines have changed.</summary>
    private sealed class Pins
    {
        private readonly Dictionary<string, string> _done = new(StringComparer.Ordinal);
        private readonly HashSet<string> _within = [];

        /// <summary>How many <c>#include</c> lines were given a pin, or another one.</summary>
        public int Changed { get; private set; }

        /// <summary>Pins what a file includes, and returns the file's SHA-256 as it then is.</summary>
        public async Task<string> PinAsync(string path)
        {
            if (_done.TryGetValue(path, out var known))
                return known;
            if (!_within.Add(path))
                throw new InvalidOperationException($"{path} includes itself, through the files it includes.");
            if (!File.Exists(path))
                throw new InvalidOperationException($"There's no file {path} to pin.");

            // A script file includes nothing, so its SHA is all there is to it.
            if (ScriptLanguages.OfFile(path) is null)
                await PinIncludesAsync(path).ConfigureAwait(false);
            _within.Remove(path);
            return _done[path] = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path).ConfigureAwait(false)));
        }

        private async Task PinIncludesAsync(string path)
        {
            var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var syntax = MeeplangParser.Parse(new SourceFile(path, text), _ => ""); // only its own #include lines are needed
            var lines = text.Split('\n');
            foreach (var include in syntax.Includes)
            {
                var sha = await PinAsync(MeeplangParser.IncludePath(include.Path, path)).ConfigureAwait(false);
                if (include.Sha256 == sha)
                    continue;
                lines[include.Span.Line - 1] = WithPin(lines[include.Span.Line - 1], include, sha);
                Changed++;
            }
            var written = string.Join('\n', lines);

            // It may be the only copy of someone's work, so the disk has it before meep says it's pinned (Q1018).
            if (written != text)
                await WholeFile.WriteTextAsync(path, WholeFileReaders.AsUsual, written, waitForDisk: true).ConfigureAwait(false);
        }
    }

    // The #include line with sha256: and the SHA after its file, in place of any pin it had, keeping what follows.
    private static string WithPin(string line, IncludeDirective include, string sha)
    {
        var quote = line.IndexOfAny(['"', '\''], include.Span.Column - 1);
        var close = line.IndexOf(line[quote], quote + 1);
        var after = line[(close + 1)..];
        var rest = after.TrimStart(' ', '\t');
        if (rest.StartsWith("sha256:", StringComparison.Ordinal))
        {
            var end = rest.IndexOfAny([' ', '\t', '\r']);
            after = end < 0 ? "" : rest[end..];
        }
        return $"{line[..(close + 1)]} sha256:{sha}{after}";
    }
}
