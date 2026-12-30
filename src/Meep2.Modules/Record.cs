using System.Reflection;
using Meep2.Codec;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Records each message, with its family, to a recording that <c>Replay</c> and <c>meep run --replay</c> read back as
/// the same messages (record-replay.md). A passthrough module, as Save is: messages carry on downstream straight away.
/// In Meeplang: <c>Record "~/recordings/orders-{msg.Created:yyyy-MM-dd}.meeprec" keep=14d</c>.
/// </summary>
/// <remarks>
/// <para>
/// The path works as Save's does, holes, <c>root=</c> and <c>any-path=</c> included, and each message must hold
/// <c>meep.files.write</c> for the file. A path that changes, as one with a date in it does each day, starts a new
/// recording; a recording already there is continued with another run. Files and the folders Record makes are readable
/// by their owner only.
/// </para>
/// <para>
/// Messages are written in segments, each closed after a minute or 4 MB. Text and bytes longer than <c>bodies=</c> are
/// cut there, with their whole length and a hash (Q430); the values of <c>Authorization</c>, <c>Proxy-Authorization</c>,
/// <c>Cookie</c> and <c>Set-Cookie</c> are left out unless <c>redact=none</c>, and <c>redact=</c> names more (Q431). A
/// message's ancestors are kept as stubs, but for those the pipeline reads with <c>fam.X</c> (Q428). A message that
/// can't be written is kept as a stub with the reason, and counted (Q439).
/// </para>
/// <para>
/// <c>keep=</c> and <c>max=</c> delete the oldest recordings this module made: files its path matches, with any hole
/// standing for any text, that are recordings of this pipeline. They're checked when a recording starts, and each hour.
/// </para>
/// <para>
/// <c>sign=true</c> signs each segment with this machine's authority key (<c>meep trust init</c> makes it), as an SSH
/// signature in the <c>meep-recording</c> namespace. A replay here, or on a daemon that trusts this one's key for
/// recordings, then believes what only this daemon saw: which challenges its Listens issued, and which client
/// certificates TLS proved (Q436). Credentials and grants are checked again wherever it's replayed, signed or not.
/// </para>
/// </remarks>
[Verb("Record")]
[ChecksPermission(MeepPermissions.FilesWrite, "each recording it writes, and those keep= and max= delete")]
[Role(VerbRole.Outlet)]
public sealed class Record(RecordParameters parameters) : APassthrough<Message>, IDisposable, IDryTarget, IHasExit<RecordParameters>
{
    /// <summary>This machine's disk: the message itself goes there.</summary>
    public static Exit ExitWith(RecordParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return Exit.Disk(FilePlace.Of(parameters.Path, parameters.Root), parameters.Path.ReadsMessage ? "" : parameters.Path.WrittenStart, writtenInFull: true);
    }

    /// <summary>How long a segment stays open before it's written, if it doesn't fill first.</summary>
    public static TimeSpan SegmentAge { get; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a recording no message has gone to stays open before its run is closed.</summary>
    public static TimeSpan IdleAge { get; } = TimeSpan.FromMinutes(5);

    /// <summary>How often <c>keep=</c> and <c>max=</c> are checked, besides when a recording starts.</summary>
    public static TimeSpan PruneEvery { get; } = TimeSpan.FromHours(1);

    // The most recordings open at once, for a path with a hole that differs between messages.
    private const int MaxOpen = 16;

    private readonly Dictionary<string, OpenRecording> _open = new(StringComparer.Ordinal);
    private RecordingFiles? _files;
    private IRecordingSigner? _signer;
    private DateTimeOffset _pruned = DateTimeOffset.MinValue;
    private bool _flushAsked;

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        MessagePath file;
        try
        {
            file = FileFor(message);
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }
        catch (PathRefusedException exception)
        {
            context.EmitError($"Record refused a path: {exception.Message}", exception);
            return ValueTask.CompletedTask;
        }

        file.DemandWrite(message, context);
        var (path, pieces) = file;
        var now = context.Time.GetUtcNow();
        OpenRecording? open = null;
        try
        {
            open = Writer(path, pieces, context, now);
            open.Writer.Add(message);
            open.LastUsed = now;
            ReportUnwritable(open, context);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            context.EmitError($"Couldn't record to {path}: {exception.Message}", exception, SafeText.Of(exception));
            Close(path);
            return ValueTask.CompletedTask;
        }
        catch (InvalidOperationException exception) when (parameters.Sign && _signer is null)
        {
            context.EmitError($"Couldn't sign a recording at {path}: {exception.Message}", exception);
            return ValueTask.CompletedTask;
        }
        if (!_flushAsked)
        {
            context.FlushAfter(SegmentAge);
            _flushAsked = true;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Writes segments that have been open a minute, closes recordings left idle, and checks <c>keep=</c> and <c>max=</c> each hour.</summary>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var now = context.Time.GetUtcNow();
        _flushAsked = false;
        foreach (var (path, open) in _open.ToList())
        {
            try
            {
                if (now - open.LastUsed >= IdleAge)
                {
                    Close(path);
                    continue;
                }
                if (context.Finishing || open.Writer.SegmentStarted is { } started && now - started >= SegmentAge)
                {
                    open.Writer.Flush();
                    ReportUnwritable(open, context);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                context.Notice($"couldn't write to {path}: {exception.Message}", quotesMessages: !parameters.Path.IsConstant);
                Close(path);
            }
        }
        if (now - _pruned >= PruneEvery)
            Prune(context, now);
        if (_open.Values.Select(o => o.Writer.SegmentStarted).OfType<DateTimeOffset>().DefaultIfEmpty().Min() is var oldest && oldest != default)
        {
            var due = oldest + SegmentAge - now;
            context.FlushAfter(due < TimeSpan.Zero ? TimeSpan.Zero : due);
            _flushAsked = true;
        }
        else if (_open.Count > 0)
        {
            context.FlushAfter(IdleAge);
            _flushAsked = true;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>The recording it would have written to, with <c>root=</c> and <c>~</c> applied, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        MessagePath.Dry(() => FileFor(message), file => file.DemandWrite(message, context));

    private MessagePath FileFor(Message message) => MessagePath.For(parameters.Path, message, parameters.Root, parameters.AnyPath);

    /// <summary>Writes what's left and closes every recording, each with its closing block.</summary>
    public void Dispose()
    {
        foreach (var path in _open.Keys.ToList())
            Close(path);
    }

    private OpenRecording Writer(string path, IReadOnlyList<TextPiece> pieces, ModuleContext context, DateTimeOffset now)
    {
        if (_open.TryGetValue(path, out var open))
            return open;
        if (_open.Count >= MaxOpen)
            Close(_open.MinBy(pair => pair.Value.LastUsed).Key);
        if (parameters.Sign)
            _signer ??= context.RecordingSigner();
        _files ??= new RecordingFiles(pieces, parameters.Root, context.PipelineName);
        var header = new RecordingHeader
        {
            MeepVersion = MeepVersion,
            Daemon = context.HostId,
            Pipeline = context.PipelineName,
            PipelineText = context.PipelineText,
            Recorder = new RecordedModule(context.Module.Number, context.Module.Verb, context.Module.Name, context.Module.Inflection),
            Started = now.UtcDateTime,
        };
        var options = new WriteOptions
        {
            Bodies = parameters.Bodies,
            Redact = Redacted(parameters.Redact),
            Family = parameters.Family,
            FamNames = context.FamNames,
            Origins = OriginRule.All,
            Clock = context.Time,
        };
        open = new OpenRecording(RecordingWriter.Open(path, header, options, _signer), now);
        _open[path] = open;
        Prune(context, now);
        return open;
    }

    private void Close(string path)
    {
        if (!_open.Remove(path, out var open))
            return;
        try
        {
            open.Writer.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The stream is closed either way; what couldn't be written is lost, as it would be in a crash.
        }
    }

    private void Prune(ModuleContext context, DateTimeOffset now)
    {
        _pruned = now;
        if (_files is null || (parameters.Keep is null && parameters.Max is null))
            return;
        foreach (var why in _files.Prune(parameters.Keep, parameters.Max, now, _open.Keys, path => context.DemandFile(MeepPermissions.FilesWrite, null, path)))
            context.Notice(why);
    }

    private static void ReportUnwritable(OpenRecording open, ModuleContext context)
    {
        var count = open.Writer.Unwritable;
        if (count == open.Reported)
            return;
        var problems = open.Writer.Problems;
        context.Notice($"couldn't write {count - open.Reported} message{(count - open.Reported == 1 ? "" : "s")}, recorded as stubs with the reason{(problems.Count > 0 ? $": {problems[^1]}" : "")}");
        open.Reported = count;
    }

    // The keys whose values are left out: the secret headers and those redact= names, or none for redact=none.
    private static IReadOnlySet<string> Redacted(string? redact)
    {
        if (redact is null)
            return WriteOptions.SecretHeaders;
        var names = redact.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names is ["none"])
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var set = new HashSet<string>(WriteOptions.SecretHeaders, StringComparer.OrdinalIgnoreCase);
        set.UnionWith(names);
        return set;
    }

    private static string MeepVersion { get; } =
        typeof(Record).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    private sealed class OpenRecording(RecordingWriter writer, DateTimeOffset lastUsed)
    {
        public RecordingWriter Writer { get; } = writer;

        public DateTimeOffset LastUsed { get; set; } = lastUsed;

        public long Reported { get; set; }
    }
}

/// <summary>Parameters for <see cref="Record"/>.</summary>
public sealed record RecordParameters
{
    /// <summary>The recording to write to, worked out for each message.</summary>
    [Positional]
    [FilePath(RelativeTo = nameof(Root))]
    public required Computed<string> Path { get; init; }

    /// <summary>
    /// The longest text or bytes recorded whole, in bytes: a longer one is cut there, with its whole length and its
    /// SHA-256, and replayed as what was kept (Q430). 1MB unless set.
    /// </summary>
    public long Bodies
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Bodies), "Bodies must be at least 1 byte.");
    } = 1024 * 1024;

    /// <summary>
    /// More keys whose values are left out of dictionaries a message holds, such as headers, separated by commas, as in
    /// <c>redact="X-Api-Key, X-Token"</c>; or <c>none</c> to leave nothing out. <c>Authorization</c>,
    /// <c>Proxy-Authorization</c>, <c>Cookie</c> and <c>Set-Cookie</c> are always left out unless it's <c>none</c>.
    /// </summary>
    public string? Redact { get; init; }

    /// <summary>
    /// How much of each message's family is recorded with content: <c>named</c>, the ancestors the pipeline reads with
    /// <c>fam.X</c> (the default); <c>full</c>, all of them; or <c>stubs</c>, none.
    /// </summary>
    public FamilyRule Family { get; init; } = FamilyRule.Named;

    /// <summary>Deletes recordings this module made that were last written longer ago than this. None are, unless set.</summary>
    public TimeSpan? Keep
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Keep), "keep= must be longer than zero.");
    }

    /// <summary>
    /// Deletes the oldest recordings this module made while they take more than this many bytes together, as in
    /// <c>max=1GB</c>. The one being written is never deleted. None are, unless set.
    /// </summary>
    public long? Max
    {
        get;
        init => field = value is null || value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Max), "max= must be at least 1 byte.");
    }

    /// <summary>A folder every path has to stay inside, as Save's <c>root=</c>.</summary>
    [FilePath]
    public string? Root { get; init; }

    /// <summary>Lets a message choose any path through a hole, as Save's <c>any-path=</c>.</summary>
    public bool AnyPath { get; init; }

    /// <summary>
    /// Signs each segment with this machine's authority key, in the <c>meep-recording</c> namespace, so a replay on a
    /// daemon that trusts the key believes the challenges and TLS handshakes it recorded (Q436).
    /// </summary>
    public bool Sign { get; init; }
}
