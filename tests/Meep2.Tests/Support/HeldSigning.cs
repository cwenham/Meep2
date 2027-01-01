namespace Meep2.Tests.Support;

/// <summary>
/// Holds up the signing of a repository's next commit until it's let go, so a test can do something in between, such as
/// move the branch the commit is for. The repository is one <see cref="GitRepo.Init"/> made.
/// </summary>
/// <remarks>
/// The key it has the repository sign with is a named pipe, so <c>ssh-keygen</c> waits at opening it until there's
/// something to read. It gives up after 15 seconds, as with any key, and the commit is then unsigned.
/// </remarks>
public sealed class HeldSigning : IDisposable
{
    private readonly string _key;
    private readonly string _path;
    private readonly Task<FileStream> _opened;

    private HeldSigning(string folder)
    {
        _key = Path.Combine(folder, ".git", "signing-key");
        _path = $"{_key}-{Guid.NewGuid():N}";
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", ["-m", "600", _path]))
            mkfifo.WaitForExit();
        // Opening it waits for ssh-keygen to, so it has a thread of its own.
        _opened = Task.Factory.StartNew(
            () => new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        GitRepo.Run(folder, "config", "user.signingkey", _path);
    }

    /// <summary>Whether this machine has what it takes.</summary>
    public static bool Available => GitRepo.Available && !OperatingSystem.IsWindows();

    /// <summary>Holds up the next signing to begin in a repository. Any already held stay held, until they're let go.</summary>
    public static HeldSigning In(string folder) => new(folder);

    /// <summary>Once <c>ssh-keygen</c> has been asked to sign, and is waiting.</summary>
    public Task Begun => _opened;

    /// <summary>Lets it sign, and any after it that use the same key.</summary>
    public void LetGo()
    {
        // ssh-keygen opens the key more than once, and from now on it finds a file.
        File.Copy(_key, _path + ".file");
        File.Move(_path + ".file", _path, overwrite: true);
        using var pipe = _opened.Result;
        pipe.Write(File.ReadAllBytes(_key));
    }

    public void Dispose()
    {
        if (!_opened.IsCompleted && File.Exists(_path))
            new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose(); // nobody came, so the thread is still waiting
        File.Delete(_path); // first, or an ssh-keygen that was never let go would open it again, and wait for good
        if (_opened.IsCompletedSuccessfully)
            _opened.Result.Dispose();
    }
}
