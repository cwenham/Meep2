using Meep2.Git;
using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// What the daemon knows of a running pipeline's file while the pipeline is edited through the API: the text it last
/// loaded from the file or wrote to it, where that came from if it's in a Git repository, and the edits that aren't in
/// it. So an edit isn't written over what someone has saved there since (Q1020), nor committed over what they've
/// committed (Q1021), and a reload doesn't undo an edit without saying so (Q120).
/// </summary>
/// <param name="name">The pipeline's name, for what people are told.</param>
/// <param name="address">Where the pipeline came from, which may not be a file on this machine.</param>
internal sealed class PipelineFile(string name, PipelineAddress address)
{
    private readonly Lock _lock = new();
    private readonly List<(string Edit, string? Commit)> _unsaved = [];
    private string? _text;
    private string? _checkedOut;
    private TextHistory? _history;
    private bool _edited;

    /// <summary>Whether edits made through the API make the pipeline's text differ from the file's as last loaded.</summary>
    public bool Edited
    {
        get
        {
            lock (_lock)
                return _edited;
        }
    }

    /// <summary>
    /// Call just before the file is read, and <see cref="Holds"/> once the pipeline runs what it had. It notes the commit
    /// that's checked out, if the file is in a Git repository.
    /// </summary>
    public void Reading()
    {
        if (!address.IsFile)
            return;
        var checkedOut = TextHistory.CheckedOut(address.Location);
        lock (_lock)
            _checkedOut = checkedOut;
    }

    /// <summary>Records that the pipeline runs as the file had it, or that the file now has what the pipeline runs.</summary>
    /// <param name="text">The file's text.</param>
    public void Holds(string text)
    {
        lock (_lock)
        {
            _text = text;
            _history = new TextHistory(_checkedOut, text);
            _edited = false;
            _unsaved.Clear();
        }
    }

    /// <summary>Records edits that were committed to a branch, or not saved at all, so aren't in the file yet.</summary>
    /// <param name="edits">The edits, in words.</param>
    /// <param name="commit">The commit that has them, if one does.</param>
    public void Lacks(IEnumerable<string> edits, string? commit)
    {
        lock (_lock)
        {
            _edited = true;
            _unsaved.AddRange(edits.Select(edit => (edit, commit)));
        }
    }

    /// <summary>
    /// Writes the pipeline's text to its file, unless the file has changed since the pipeline was loaded from it or an
    /// edit was last written to it. The file may be the only copy of someone's work, so it's replaced whole, and the
    /// disk has it before this returns (Q1018).
    /// </summary>
    /// <returns>Null once it's written, or why it wasn't.</returns>
    public async Task<string?> WriteAsync(string text)
    {
        var path = address.Location;
        try
        {
            if (await HasChangedAsync(path).ConfigureAwait(false))
                return $"{path} has changed since {name} was loaded from it. Writing the edit would undo that, so it's only in the running pipeline. To keep both, make the edit in the file as well, then: meep reload {name} --force";
            await WholeFile.WriteTextAsync(path, WholeFileReaders.AsUsual, text, waitForDisk: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"Couldn't write {path}: {exception.Message}";
        }
        Holds(text);
        return null;
    }

    /// <summary>
    /// Commits the pipeline's text to a branch, keeping changes to the file that others have committed since the pipeline
    /// was loaded (Q1021).
    /// </summary>
    /// <exception cref="PendingBranchException">It couldn't be committed.</exception>
    public Task<PendingCommit> CommitAsync(string text, string message, string? branch)
    {
        TextHistory? history;
        lock (_lock)
            history = _history;
        return PendingBranch.CommitAsync(address.Location, text, message, branch ?? PendingBranch.Default, history);
    }

    // Compared as Read reads it, so a byte order mark isn't a change, but any other character is, line endings included.
    // One that has gone has nothing in it to lose, so it's written again.
    private async Task<bool> HasChangedAsync(string path)
    {
        string? known;
        lock (_lock)
            known = _text;
        try
        {
            return await File.ReadAllTextAsync(path).ConfigureAwait(false) != known;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// What a reload from the file would undo, as a warning, or null if nothing: edits made through the API that went to
    /// a branch that hasn't been merged into the one checked out, or weren't saved (Q120).
    /// </summary>
    public string? WouldUndoEdits()
    {
        List<(string Edit, string? Commit)> unsaved;
        lock (_lock)
            unsaved = [.. _unsaved];
        if (unsaved.Count == 0)
            return null;
        var commits = unsaved.Select(u => u.Commit).Distinct().ToList();
        if (address.IsFile && commits.All(commit => commit is not null && PendingBranch.IsMerged(address.Location, commit)))
        {
            lock (_lock)
                _unsaved.Clear();
            return null; // they've been merged, so the file has them
        }
        var where = commits.Where(c => c is not null).Select(c => c![..7]).ToList();
        var saved = where.Count > 0 ? $" They're committed as {string.Join(", ", where)}; merge them into your branch to keep them." : " They weren't saved anywhere.";
        return $"Reloading {name} from its file would undo edits made through meep edit that aren't in the file: {string.Join("; ", unsaved.Select(u => u.Edit))}.{saved} To reload anyway: meep reload {name} --force";
    }
}
