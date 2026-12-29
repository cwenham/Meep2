using System.Reflection;
using System.Runtime.CompilerServices;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Meep2.Shared;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Finds where a class is written from its assembly's portable PDB: the one beside it, or one embedded in it. The
/// PDB gives the file and lines of each method's code; the class's own line is found by reading back from its first
/// method in the file, when the file is on this machine. SourceLink in the PDB, if it has it, gives an address the
/// file can be read from anywhere.
/// </summary>
internal static class SourceLocator
{
    private static readonly Guid s_sourceLink = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    // By assembly, without keeping a plugin's assembly from being unloaded.
    private static readonly ConditionalWeakTable<Assembly, Symbols> s_symbols = new();
    private static readonly Symbols s_none = new(null);

    /// <summary>Where a class is written, or null if its assembly has no symbols to say.</summary>
    public static SourceLocation? Find(Type type)
    {
        try
        {
            return s_symbols.GetValue(type.Assembly, assembly => Open(assembly) ?? s_none).Find(type);
        }
        catch (Exception exception) when (exception is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Symbols? Open(Assembly assembly)
    {
        if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location) || !File.Exists(assembly.Location))
            return null;
        try
        {
            using var stream = File.OpenRead(assembly.Location);
            using var pe = new PEReader(stream);
            var embedded = pe.ReadDebugDirectory().FirstOrDefault(d => d.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
            if (embedded.DataSize > 0)
                return new Symbols(pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded));
            var beside = Path.ChangeExtension(assembly.Location, ".pdb");
            if (!File.Exists(beside))
                return null;
            return new Symbols(MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(beside)));
        }
        catch (Exception exception) when (exception is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed class Symbols(MetadataReaderProvider? provider)
    {
        private readonly MetadataReader? _pdb = provider?.GetMetadataReader();
        private readonly Lock _lock = new();
        private IReadOnlyList<(string Local, string Url)>? _links;

        public SourceLocation? Find(Type type)
        {
            if (_pdb is null)
                return null;
            lock (_lock)
            {
                string? file = null;
                var line = int.MaxValue;
                foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                    .Cast<MethodBase>()
                    .Concat(type.GetConstructors(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)))
                {
                    var handle = MetadataTokens.MethodDefinitionHandle(method.MetadataToken);
                    var information = _pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
                    foreach (var point in information.GetSequencePoints())
                    {
                        if (point.IsHidden)
                            continue;
                        var document = _pdb.GetString(_pdb.GetDocument(point.Document).Name);
                        // A class may be split over files; keep to the first file met, as its methods mostly are.
                        file ??= document;
                        if (document == file && point.StartLine < line)
                            line = point.StartLine;
                    }
                }
                if (file is null)
                    return null;
                var (path, url) = Linked(file);
                return new SourceLocation(path, Declaration(file, line, type.Name) ?? line, url) { File = file, Handler = HandlerOf(type, file) };
            }
        }

        // The line the method that handles messages, or runs a source, starts on, if it's the class's own and in this file.
        private int? HandlerOf(Type type, string file)
        {
            var handler = type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name is "HandleAsync" or "RunAsync" && m.GetBaseDefinition().DeclaringType != type);
            if (handler is null || FirstLine(handler, file) is not { } line)
                return null;
            return LineAbove(file, line, text => text.Contains($" {handler.Name}(", StringComparison.Ordinal)) ?? line;
        }

        // The first line of a method's code in a file. An async method's code is in the class the compiler makes for it.
        private int? FirstLine(MethodInfo method, string file)
        {
            var code = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                .GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ?? method;
            var handle = MetadataTokens.MethodDefinitionHandle(code.MetadataToken);
            var lines = _pdb!.GetMethodDebugInformation(handle.ToDebugInformationHandle()).GetSequencePoints()
                .Where(p => !p.IsHidden && _pdb.GetString(_pdb.GetDocument(p.Document).Name) == file)
                .Select(p => p.StartLine)
                .ToList();
            return lines.Count == 0 ? null : lines.Min();
        }

        // The line the class is declared on: the nearest line above its first code that declares it.
        private static int? Declaration(string file, int from, string name)
        {
            var plain = name.Split('`')[0];
            return LineAbove(file, from, text => ((string[])["class ", "record ", "struct "]).Any(keyword =>
            {
                var at = text.IndexOf(keyword + plain, StringComparison.Ordinal);
                var after = at + keyword.Length + plain.Length;
                return at >= 0 && (after == text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_'));
            }));
        }

        // The nearest line that fits, at or above one of a file's lines, if the file is on this machine.
        private static int? LineAbove(string file, int from, Func<string, bool> fits)
        {
            if (!File.Exists(file))
                return null;
            var lines = File.ReadAllLines(file);
            for (var i = Math.Min(from, lines.Length) - 1; i >= 0; i--)
            {
                if (fits(lines[i]))
                    return i + 1;
            }
            return null;
        }

        // The file's path in its repository, and its address, from SourceLink, whose map is local paths (ending in * for
        // a folder) to addresses. Without it, the file's name alone.
        private (string Path, string? Url) Linked(string file)
        {
            _links ??= Links(_pdb!);
            foreach (var (local, url) in _links)
            {
                if (local.EndsWith('*') && file.StartsWith(local[..^1], StringComparison.Ordinal))
                {
                    var path = file[(local.Length - 1)..].Replace('\\', '/');
                    return (path, url.Replace("*", path, StringComparison.Ordinal));
                }
                if (local == file)
                    return (NameOf(file), url);
            }
            return (NameOf(file), null);
        }

        // The name at the end of a path from whichever system built the assembly.
        private static string NameOf(string file) => file[(file.LastIndexOfAny(['/', '\\']) + 1)..];

        private static List<(string Local, string Url)> Links(MetadataReader pdb)
        {
            var links = new List<(string, string)>();
            foreach (var handle in pdb.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
            {
                var information = pdb.GetCustomDebugInformation(handle);
                if (pdb.GetGuid(information.Kind) != s_sourceLink)
                    continue;
                using var json = JsonDocument.Parse(pdb.GetBlobBytes(information.Value));
                if (json.RootElement.TryGetProperty("documents", out var documents))
                {
                    foreach (var document in documents.EnumerateObject())
                        links.Add((document.Name, document.Value.GetString() ?? ""));
                }
            }
            return links;
        }
    }
}
