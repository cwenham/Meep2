using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// <c>Watch</c> under another module, or fed by <c>+</c> lines: it watches files as <see cref="Watch"/> does, and the
/// messages it's given say what else to watch, what to stop watching, and which files are done with. In Meeplang:
/// <c>Watch "~/photos/**" existing=changed add=msg.Folders done=msg.Done</c>. See changed.md, Q791–Q795.
/// </summary>
/// <remarks>
/// <para>
/// The messages it's given don't go on, except errors, which pass through. Each path one names must be one it may read,
/// by its own credentials (<c>meep.files.read</c>), or the whole message is refused. An event for a file under a path a
/// message added descends from that message, so <c>fam</c> finds it, and it's trusted with no more than it was. One for
/// the path written in the pipeline is trusted as a source's is.
/// </para>
/// <para>
/// It holds the pipeline open while it's watching anything (Q794). Added paths are saved with the pipeline's state, each
/// with its message, and checked again when they're taken back (Q795).
/// </para>
/// </remarks>
[Verb("Watch", Inflection = "Fed")]
[KeepsState]
[KeepsStateAs("Watch")]
[ChecksPermission(MeepPermissions.FilesRead, "the folder it watches, each file it reports, and each path a message names")]
[Emits(typeof(FileEvent))]
public sealed class FedWatch(FedWatchParameters parameters) : AInflection<Message>, IReadsFiles<FedWatchParameters>, IDisposable
{
    /// <summary>The files its line names: each event about one is as sensitive as that file is marked.</summary>
    public static FilePlace FilesWith(FedWatchParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Path is { } path ? WatchPattern.PlaceOf(path) : FilePlace.Unknown;
    }

    private readonly List<WatchedPath> _adding = [];
    private FileWatch? _watch;
    private StateMap<string, AddedPath>? _added;
    private IDisposable? _hold;
    private bool _started;
    private int _woken;

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Open(context);
        return ValueTask.CompletedTask;
    }

    // Made as it starts, which can't emit, so what it watches from the start is looked for at its first flush.
    private FileWatch Open(ModuleContext context)
    {
        if (_watch is not null)
            return _watch;
        _watch = new FileWatch(parameters, context, happened => Emit(happened, context)) { Woken = () => Wake(context) };
        _added = context.State.Map<string, AddedPath>("added");
        if ((parameters.Remembers || parameters.Add is not null) && !context.State.IsSaved)
            context.Notice(Watch.NotSaved, quotesMessages: false);
        HoldWhileWatching(context, starting: parameters.Path is not null || _added.Count > 0);
        context.FlushAfter(TimeSpan.Zero);
        return _watch;
    }

    private Task<MessageOutcome> Emit(FileEvent happened, ModuleContext context)
    {
        if (parameters.Remembers)
            return context.EmitLaterTracked(happened);
        context.EmitLater(happened);
        return Task.FromResult(MessageOutcome.Completed);
    }

    // Called by the system's watchers, on another thread, for each event: one flush takes all those before it.
    private void Wake(ModuleContext context)
    {
        if (Interlocked.Exchange(ref _woken, 1) == 0)
            context.FlushAfter(TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var watch = Open(context);
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return ValueTask.CompletedTask;
        }

        Asked asked;
        try
        {
            asked = Asked.By(message, parameters);
        }
        catch (Exception exception) when (exception is EvaluationException or FormatException)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }

        // Everything it names is checked before any of it is done, so a message is refused whole (Q793).
        foreach (var path in asked.Named)
            context.DemandFile(MeepPermissions.FilesRead, message, path, carryMark: false);

        foreach (var (file, item) in asked.Done)
        {
            if (item.IsGone)
                watch.Forget(file);
            else
                watch.Done(file, item.State);
        }
        foreach (var file in asked.NotDone)
            watch.NotDone(file);
        foreach (var path in asked.Remove)
            Remove(path, watch, context);
        _adding.AddRange(asked.Add);
        HoldWhileWatching(context, starting: !_started && parameters.Path is not null || _adding.Count > 0);
        context.FlushAfter(TimeSpan.Zero);
        return ValueTask.CompletedTask;
    }

    private void Remove(WatchedPath path, FileWatch watch, ModuleContext context)
    {
        var pattern = path.Pattern.Pattern;
        if (!Knows(pattern) && Knows(pattern + "/**"))
            pattern += "/**"; // a folder that has gone since it was added
        if (parameters.Path is { } own && watch.Paths.Any(watched => watched.From is null && watched.Pattern.Pattern == pattern))
        {
            context.EmitError($"Watch can't stop watching {own}, as it's written in the pipeline: a message can only take away what one added.");
            return;
        }
        var adding = _adding.RemoveAll(waiting => waiting.Pattern.Pattern == pattern) > 0;
        var saved = _added!.Remove(pattern);
        if (!watch.Remove(pattern) && !adding && !saved)
            context.Notice($"wasn't watching {path.Written}, so there's nothing to stop.");

        bool Knows(string named) => watch.Has(named) || _added!.ContainsKey(named) || _adding.Any(waiting => waiting.Pattern.Pattern == named);
    }

    /// <inheritdoc/>
    protected override async ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Finishing || _watch is not { } watch)
            return;
        Volatile.Write(ref _woken, 0); // before anything is taken, so what comes from now on asks for another flush
        var found = false;
        if (!_started)
        {
            _started = true;
            found = StartOwn(watch, context) | TakeBackAdded(watch, context);
        }
        foreach (var path in _adding)
            found |= Add(path, watch, context);
        _adding.Clear();
        if (found)
            await watch.ListAsync(cancellationToken).ConfigureAwait(false);
        await watch.TurnAsync(cancellationToken).ConfigureAwait(false);
        HoldWhileWatching(context, starting: false);

        // A later request replaces an earlier one, so events that came since the turn are looked for after asking.
        if (watch.NextDue is { } due)
            context.FlushAfter(due - context.Time.GetUtcNow());
        if (watch.HasEvents)
            context.FlushAfter(TimeSpan.Zero);
    }

    // The path written in the pipeline, watched as a source would.
    private bool StartOwn(FileWatch watch, ModuleContext context)
    {
        if (parameters.Path is not { } own)
            return false;
        try
        {
            watch.Add(new WatchedPath(own, WatchPattern.Parse(own, parameters.Hidden), From: null));
            return true;
        }
        catch (Exception exception) when (exception is FormatException or IOException or PermissionDeniedException)
        {
            context.EmitError($"Watch can't watch {own}: {exception.Message}", exception);
            return false;
        }
    }

    // The paths added before a restart, each checked again (Q795). One whose folder isn't there now is kept for the next.
    private bool TakeBackAdded(FileWatch watch, ModuleContext context)
    {
        var found = false;
        var added = _added!;
        foreach (var (pattern, saved) in added.OrderBy(entry => entry.Value.At).ToList())
        {
            try
            {
                watch.Add(new WatchedPath(saved.Written, WatchPattern.Parse(pattern, parameters.Hidden), saved.From?.Value ?? throw new FormatException("the message that added it wasn't saved.")));
                found = true;
            }
            catch (IOException exception)
            {
                context.Notice($"isn't watching {saved.Written}, which a message added in an earlier run: {exception.Message}");
            }
            catch (Exception exception) when (exception is FormatException or PermissionDeniedException)
            {
                added.Remove(pattern);
                context.Notice($"no longer watches {saved.Written}, which a message added in an earlier run: {exception.Message}");
            }
        }
        return found;
    }

    private bool Add(WatchedPath path, FileWatch watch, ModuleContext context)
    {
        var pattern = path.Pattern.Pattern;
        if (watch.Paths.Any(watched => watched.From is null && watched.Pattern.Pattern == pattern))
            return false; // the pipeline's own, which stays trusted as it was
        try
        {
            if (!watch.Has(pattern) && _added!.Count >= context.KeyLimit)
                throw new IOException($"messages have added {_added.Count:N0} paths already, the most it keeps (key-limit).");
            watch.Add(path);
        }
        catch (Exception exception) when (exception is IOException or PermissionDeniedException)
        {
            context.EmitLater(new ErrorMessage { Error = $"Watch can't watch {path.Written}: {exception.Message}", Exception = exception, Parents = [path.From!] });
            return false;
        }
        _added!.Set(pattern, new AddedPath(path.Written, context.Time.GetUtcNow().UtcDateTime, path.From));
        return true;
    }

    // Holds the pipeline open while there's anything to watch, or to start watching at the next flush (Q794).
    private void HoldWhileWatching(ModuleContext context, bool starting)
    {
        if (starting || _watch!.Paths.Count > 0)
        {
            _hold ??= context.HoldOpen();
            return;
        }
        _hold?.Dispose();
        _hold = null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _watch?.Dispose();
        _hold?.Dispose();
    }

    // What a message asks for, with each path worked out.
    private sealed record Asked(
        IReadOnlyList<(string File, WatchItem Item)> Done,
        IReadOnlyList<string> NotDone,
        IReadOnlyList<WatchedPath> Remove,
        IReadOnlyList<WatchedPath> Add)
    {
        // Every path it names, as its permission is checked: a folder, or one file.
        public IEnumerable<string> Named =>
            [.. Done.Select(done => done.File), .. NotDone, .. Remove.Concat(Add).Select(path => path.Pattern.Demanded)];

        public static Asked By(Message message, FedWatchParameters parameters)
        {
            return new Asked(
                [.. Items(parameters.Done).Select(item => (FileOf(item, "done"), item))],
                [.. Items(parameters.NotDone).Select(item => FileOf(item, "not-done"))],
                [.. Items(parameters.Remove).Select(PathOf)],
                [.. Items(parameters.Add).Select(PathOf)]);

            // A message of a type the parameter doesn't fit has no such value, so it asks for nothing with it (Q792).
            IReadOnlyList<WatchItem> Items(Computed<object?>? parameter) =>
                parameter is not null && parameter.AppliesTo(message.GetType()) ? WatchItem.AllIn(parameter.Evaluate(message)) : [];

            static string FileOf(WatchItem item, string parameter)
            {
                var file = Paths.Expand(item.Path);
                return Directory.Exists(file) ? throw new FormatException($"Watch's {parameter} takes files, and {item.Path} is a folder.") : file;
            }

            WatchedPath PathOf(WatchItem item) => new(item.Path, WatchPattern.Parse(item.Path, parameters.Hidden), message);
        }
    }
}

/// <summary>Parameters for <see cref="FedWatch"/>.</summary>
public sealed record FedWatchParameters : WatchSettings, ICheckedParameters
{
    /// <summary>
    /// The files to watch from the start, written as for a <c>Watch</c> at the start of a line. Without it, only what
    /// messages add is watched.
    /// </summary>
    [Positional]
    [FilePath]
    public string? Path { get; init; }

    /// <summary>
    /// The files to watch as well, from each message: a file, a folder or a pattern, or a list of them, as in
    /// <c>add=msg.Folders</c>. A message with no such value adds nothing.
    /// </summary>
    [WhenGiven]
    public Computed<object?>? Add { get; init; }

    /// <summary>What an earlier message added to stop watching, written as it was then, or a list of them.</summary>
    [WhenGiven]
    public Computed<object?>? Remove { get; init; }

    /// <summary>
    /// Files to remember as done with, so <c>existing=changed</c> doesn't report them until they change: a path, or
    /// something with a <c>Path</c>, or a list. Each is remembered as it is now, or with the <c>Size</c> and
    /// <c>Modified</c> given with it, as a <c>FileEvent</c>'s are.
    /// </summary>
    [WhenGiven]
    public Computed<object?>? Done { get; init; }

    /// <summary>Files to forget, and report again at once if they're there: a path, or something with a <c>Path</c>, or a list.</summary>
    [WhenGiven]
    public Computed<object?>? NotDone { get; init; }

    /// <summary>The paths messages add are this machine's too, so they can't merge either.</summary>
    public override bool StateMerges => base.StateMerges && Add is null;

    /// <summary>Its messages must do something, and only a <c>Watch</c> that remembers files can be told they're done.</summary>
    public string? WhyNot()
    {
        if (Add is null && Remove is null && Done is null && NotDone is null)
            return "takes messages here, so it needs add=, remove=, done= or not-done= to say what they do, as in Watch add=msg.Path. To watch a path without them, put it at the start of a line";
        if (Path is null && Add is null)
            return "has nothing to watch: give it a path, or add= to take paths from its messages";
        if (Remove is not null && Add is null)
            return "takes away with remove= only what a message added, so it needs add= too";
        return !Remembers && (Done is not null || NotDone is not null) ? "remembers files only with existing=changed, so done= and not-done= need it" : null;
    }
}

/// <summary>A path a message added, as it's saved (Q795).</summary>
/// <param name="Written">The path as the message gave it.</param>
/// <param name="At">When it was added, in UTC.</param>
/// <param name="From">The message, whose credentials allow it.</param>
internal sealed record AddedPath(string Written, DateTime At, StateMessage? From) : IStateEntry<AddedPath>
{
    public static AddedPath Read(StateReader reader) => new(reader.ReadString() ?? "", reader.ReadUtc() ?? default, reader.ReadStateMessage());

    public void Write(StateWriter writer)
    {
        writer.WriteString(Written);
        writer.WriteUtc(At);
        writer.WriteStateMessage(From);
    }
}
