using Meep2.Shared;

namespace Meep2.Tests.Support;

/// <summary>
/// Keeps open the file that's at a path now, to tell whether what's written there later replaces it or writes over it.
/// A file that's replaced is left as it was, so it's what being killed part-way would have left at the path.
/// </summary>
public sealed class HeldFile : IDisposable
{
    private readonly string _path;
    private readonly string _before;
    private readonly FileStream _file;

    public HeldFile(string path)
    {
        _path = path;
        _before = File.ReadAllText(path);
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>
    /// Checks that the file at the path holds something else now, that nothing was written to the one that was there, and
    /// that no temporary file was left beside either it or what it leads to.
    /// </summary>
    public async Task WasReplaced()
    {
        await Assert.That(await File.ReadAllTextAsync(_path)).IsNotEqualTo(_before);
        _file.Position = 0;
        using var reader = new StreamReader(_file, leaveOpen: true);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(_before).Because($"{_path} was written over, not replaced");
        foreach (var path in new[] { Path.GetFullPath(_path), RealPaths.Of(_path) })
            await Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Where(WholeFile.IsTemporary)).IsEmpty();
    }

    public void Dispose() => _file.Dispose();
}
