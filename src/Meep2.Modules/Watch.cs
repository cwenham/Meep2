using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Watches files and emits a <see cref="FileEvent"/> when one is created, changed or deleted. With
/// <c>existing=true</c> it emits one for each file there when it starts, and with <c>existing=changed</c>, for each
/// that differs from when it was last dealt with, in an earlier run. In Meeplang:
/// <c>Watch "~/.claude/projects/**/*.jsonl" existing=true</c>. The path is written as a permission's file scope is, so
/// <c>**</c> stands for any number of folders; a folder without wildcards means every file under it. See watch.md.
/// </summary>
/// <remarks>
/// <para>
/// This is the source, at the start of a line. Under another module, or fed by <c>+</c> lines, <c>Watch</c> is
/// <see cref="FedWatch"/>, which takes messages; both drive a <see cref="FileWatch"/>.
/// </para>
/// <para>
/// With <c>existing=changed</c>, a file is remembered, with the pipeline's state, once everything made from its event has
/// finished without an error (changed.md, Q695), so one whose work failed or was cut short is reported again at the next
/// start. Files that went while the pipeline was stopped are reported deleted.
/// </para>
/// </remarks>
[Verb("Watch")]
[KeepsState]
[ChecksPermission(MeepPermissions.FilesRead, "the folder it watches, and each file it reports")]
[Emits(typeof(FileEvent))]
public sealed class Watch(WatchParameters parameters) : ASource, IReadsFiles<WatchParameters>
{
    /// <summary>The files it watches: each event about one is as sensitive as that file is marked.</summary>
    public static FilePlace FilesWith(WatchParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return WatchPattern.PlaceOf(parameters.Path);
    }

    /// <summary>What's said at the start when what it remembers will go when the pipeline stops (changed.md, Q699).</summary>
    internal const string NotSaved = "remembers nothing between runs without saved state: run it with --state, or under the daemon.";

    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        using var watch = new FileWatch(parameters, context, parameters.Remembers ? context.EmitTracked : Untracked);
        try
        {
            watch.Add(new WatchedPath(parameters.Path, WatchPattern.Parse(parameters.Path, parameters.Hidden), From: null));
        }
        catch (Exception exception) when (exception is FormatException or IOException)
        {
            context.EmitError($"Watch can't watch {parameters.Path}: {exception.Message}", exception);
            return;
        }
        if (parameters.Remembers && !context.State.IsSaved)
            context.Notice(NotSaved, quotesMessages: false);
        await watch.ListAsync(cancellationToken).ConfigureAwait(false);
        while (await watch.WaitAsync(cancellationToken).ConfigureAwait(false))
            await watch.TurnAsync(cancellationToken).ConfigureAwait(false);

        Task<MessageOutcome> Untracked(FileEvent happened)
        {
            context.Emit(happened);
            return Task.FromResult(MessageOutcome.Completed);
        }
    }
}

/// <summary>What <c>Watch</c> does with the files there when it starts.</summary>
public enum ExistingFiles
{
    /// <summary>Says nothing of them.</summary>
    False,

    /// <summary>Reports each as <c>Found</c>.</summary>
    True,

    /// <summary>
    /// Reports those that differ from when they were last dealt with, in an earlier run: <c>Found</c> for one it doesn't
    /// know, <c>Changed</c> for one it does, and <c>Deleted</c> for one that's gone.
    /// </summary>
    Changed,
}

/// <summary>How <c>Watch</c> watches, wherever its paths come from.</summary>
public abstract record WatchSettings : IStateMergesByParameters
{
    /// <summary>
    /// What to do with the files there when it starts: <c>true</c> to report each, <c>changed</c> to report those that
    /// changed since they were last dealt with. False unless set (Q471, changed.md Q693).
    /// </summary>
    public ExistingFiles Existing { get; init; }

    /// <summary>How long a file must be quiet before it's looked at, so a burst of writes is one event. 1 s unless set (Q472).</summary>
    public TimeSpan Settle
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Settle), "settle= can't be less than zero.");
    } = TimeSpan.FromSeconds(1);

    /// <summary>The longest a file that never goes quiet waits before it's looked at anyway. 30 s unless set (Q472).</summary>
    public TimeSpan MaxWait
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(MaxWait), "max-wait= must be longer than zero.");
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often to look at every file as well, for file systems that don't send events, such as some network shares.
    /// Without it, Watch looks at every file only when the system says events were lost.
    /// </summary>
    public TimeSpan? Poll
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Poll), "poll= must be longer than zero.");
    }

    /// <summary>Whether files and folders whose names start with <c>.</c> are watched. False unless set (Q474).</summary>
    public bool Hidden { get; init; }

    /// <summary>How many files it watches at once. 100,000 unless set (Q476).</summary>
    public int Limit
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Limit), "limit= must be at least 1.");
    } = 100_000;

    /// <summary>Whether it remembers files between runs.</summary>
    internal bool Remembers => Existing == ExistingFiles.Changed;

    /// <summary>What it remembers is of this machine's files, so it can't merge with other daemons' (changed.md, Q706).</summary>
    public virtual bool StateMerges => !Remembers;
}

/// <summary>Parameters for <see cref="Watch"/>.</summary>
public sealed record WatchParameters : WatchSettings
{
    /// <summary>The files to watch: a file, a folder (every file under it), or a pattern such as <c>~/notes/**/*.md</c>.</summary>
    [Positional]
    [FilePath]
    public required string Path { get; init; }
}
