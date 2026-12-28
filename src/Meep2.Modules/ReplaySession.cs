using Meep2.Codec;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Replays recordings into a pipeline that runs on their clock, as <c>meep run --replay</c> does (record-replay.md,
/// Q433 to Q435): each recorded message is emitted by the module standing in for the one that emitted it, at its
/// recorded time on the <see cref="ReplayClock"/>, with its recorded ID. Open it, give the pipeline its
/// <see cref="Clock"/> and <see cref="StandIns"/>, start the pipeline, then <see cref="RunAsync"/> it.
/// </summary>
public sealed class ReplaySession
{
    private readonly IReadOnlyList<string> _files;
    private readonly Dictionary<(int File, int Run, int Recorded), int> _standingIn = [];
    private readonly Dictionary<int, ModuleContext> _contexts = [];
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RecordingTrust _trust = RecordingTrust.None;
    private int _expected;

    private ReplaySession(IReadOnlyList<string> files, IReadOnlyList<RecordedRun> runs)
    {
        _files = files;
        Runs = runs;
        Clock = new ReplayClock(runs.Select(r => r.Header.Started).Where(t => t != default).DefaultIfEmpty(runs.Select(r => r.First).Min()).Min());
    }

    /// <summary>The clock the pipeline runs on: the recording's.</summary>
    public ReplayClock Clock { get; }

    /// <summary>Each run in the recordings, in the order they're replayed, with the modules it recorded messages from.</summary>
    public IReadOnlyList<RecordedRun> Runs { get; }

    /// <summary>
    /// Opens the recordings a path names (a <c>*</c> or <c>?</c> in its file name names each it matches, as Replay's
    /// does) and reads what each run in them recorded, without reading their messages yet.
    /// </summary>
    /// <exception cref="FileNotFoundException">There's no recording there.</exception>
    /// <exception cref="RecordingFormatException">One isn't a recording, or has been tampered with.</exception>
    public static ReplaySession Open(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Paths.Expand(path);
        var found = RecordingGlob.Find(full);
        if (found.Count == 0)
            throw new FileNotFoundException(RecordingGlob.IsPattern(full) ? $"There are no recordings matching {full}." : $"There's no recording at {full}.", full);

        var runs = new List<RecordedRun>();
        var started = new List<(string File, DateTime Started)>();
        foreach (var file in found)
        {
            using var reader = RecordingReader.Open(file);
            started.Add((file, reader.Header.Started));
        }
        var files = started.OrderBy(s => s.Started).ThenBy(s => s.File, StringComparer.Ordinal).Select(s => s.File).ToList();
        for (var index = 0; index < files.Count; index++)
        {
            using var reader = RecordingReader.Open(files[index]);
            var emitters = new Dictionary<int, HashSet<RecordedModule>>();
            var headers = new Dictionary<int, RecordingHeader>();
            var firsts = new Dictionary<int, DateTime>();
            try
            {
                foreach (var segment in reader.ReadSegments())
                {
                    headers.TryAdd(segment.Run, segment.Header);
                    firsts.TryAdd(segment.Run, segment.First);
                    if (!emitters.TryGetValue(segment.Run, out var set))
                        emitters[segment.Run] = set = [];
                    set.UnionWith(segment.Emitters);
                }
            }
            catch (RecordingFormatException)
            {
                // Replayed up to the problem, which RunAsync reports.
            }
            foreach (var (run, header) in headers)
                runs.Add(new RecordedRun(files[index], index, run, header, [.. emitters[run].OrderBy(e => e.Number)], firsts[run]));
        }
        if (runs.Count == 0)
            throw new RecordingFormatException($"{string.Join(", ", files)} {(files.Count == 1 ? "holds" : "hold")} no messages.");
        return new ReplaySession(files, runs);
    }

    /// <summary>
    /// The sources to stand in for modules of the pipeline being replayed into (<c>PipelineOptions.StandIns</c>), by
    /// their numbers there: for each run, <paramref name="numbers"/> says which module, by number, stands in for each
    /// recorded module, by its number in the run's pipeline text. A recorded module it doesn't name isn't replayed.
    /// A stand-in is vouched for if every run it replays was signed by an authority <paramref name="trust"/> trusts, and
    /// the messages of those runs are then believed about what can't be checked again (Q436).
    /// </summary>
    public IReadOnlyDictionary<int, StandInSource> StandIns(Func<RecordedRun, IReadOnlyDictionary<int, int>> numbers, RecordingTrust trust)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(trust);
        _trust = trust;
        var vouched = new Dictionary<int, bool>();
        foreach (var run in Runs)
        {
            var map = numbers(run);
            foreach (var emitter in run.Emitters)
            {
                if (!map.TryGetValue(emitter.Number, out var number))
                    continue;
                _standingIn[(run.FileIndex, run.Run, emitter.Number)] = number;
                vouched[number] = vouched.GetValueOrDefault(number, true) && trust.Vouches(run.Header);
            }
        }
        _expected = vouched.Count;
        if (_expected == 0)
            _ready.TrySetResult();
        return vouched.ToDictionary(pair => pair.Key, pair =>
        {
            var number = pair.Key;
            return new StandInSource(() => new ReplayStandIn(this, number), pair.Value);
        });
    }

    /// <summary>
    /// Whether every run was signed by an authority <paramref name="trust"/> trusts to sign recordings, so the
    /// recording's clock can be believed, as <c>Verify</c> believes it in a replay of one (Q436).
    /// </summary>
    public bool VouchedBy(RecordingTrust trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        return Runs.All(run => trust.Vouches(run.Header));
    }

    /// <summary>
    /// Replays every recorded message into the pipeline, moving its clock on to each one's time, then waits for it to
    /// finish with them. Starts once every source has started.
    /// </summary>
    /// <param name="quiet">Completes once the pipeline has nothing left to do for now (<c>Pipeline.WhenQuietAsync</c>).</param>
    /// <param name="cancellationToken">Stops the replay.</param>
    public async Task<ReplayReport> RunAsync(Func<CancellationToken, Task> quiet, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(quiet);
        long replayed = 0, notStoodIn = 0;
        var problems = new List<string>();
        try
        {
            await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            // The pipeline's other sources may still be starting: they set their timers before the clock moves on.
            await quiet(cancellationToken).ConfigureAwait(false);
            var options = new BuildOptions { Clock = Clock, ToEmit = true };
            for (var index = 0; index < _files.Count; index++)
            {
                try
                {
                    using var reader = RecordingReader.Open(_files[index]);
                    foreach (var segment in reader.ReadSegments())
                    {
                        var read = segment.Read(_trust.For(segment, UnderPipeline(options)));
                        problems.AddRange(read.Problems.Select(p => $"{_files[index]}: {p}"));
                        foreach (var recorded in read.Messages)
                        {
                            if (Context(index, segment.Run, recorded.Emitter) is not { } context)
                            {
                                notStoodIn++;
                                continue;
                            }
                            await Clock.MoveToAsync(recorded.Message.Created, quiet, cancellationToken).ConfigureAwait(false);
                            await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                            context.Emit(recorded.Renewed(Clock));
                            replayed++;
                        }
                    }
                }
                catch (Exception exception) when (exception is RecordingFormatException or IOException or UnauthorizedAccessException)
                {
                    problems.Add($"Couldn't replay all of {_files[index]}: {exception.Message}");
                }
            }
            await quiet(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _finished.TrySetResult();
        }
        return new ReplayReport(replayed, notStoodIn, problems);
    }

    // A stand-in's context, once it has started.
    internal void Started(int number, ModuleContext context)
    {
        lock (_lock)
        {
            _contexts[number] = context;
            if (_contexts.Count >= _expected)
                _ready.TrySetResult();
        }
    }

    // Completes when the replay has emitted everything, or stopped.
    internal Task Finished => _finished.Task;

    // The options with what's read descending from the pipeline's own credential. Every stand-in is in the one pipeline,
    // so any one's context says what that is; with none, nothing is emitted.
    private BuildOptions UnderPipeline(BuildOptions options)
    {
        lock (_lock)
            return _contexts.Values.FirstOrDefault() is { } context ? options.Under(context) : options;
    }

    private ModuleContext? Context(int file, int run, RecordedModule? emitter)
    {
        if (emitter is null || !_standingIn.TryGetValue((file, run, emitter.Number), out var number))
            return null;
        lock (_lock)
            return _contexts.GetValueOrDefault(number);
    }
}

/// <summary>A run in a recording, as <see cref="ReplaySession"/> found it.</summary>
/// <param name="File">The recording it's in.</param>
/// <param name="FileIndex">Which of the session's recordings that is, in the order they're replayed.</param>
/// <param name="Run">Which run in the file, counting from 1.</param>
/// <param name="Header">Its header: the pipeline's name and text, among others.</param>
/// <param name="Emitters">The modules it recorded messages from, numbered as in the header's pipeline text.</param>
/// <param name="First">When its first message was made.</param>
public sealed record RecordedRun(string File, int FileIndex, int Run, RecordingHeader Header, IReadOnlyList<RecordedModule> Emitters, DateTime First);

/// <summary>What a replay did.</summary>
/// <param name="Replayed">How many messages it replayed.</param>
/// <param name="NotStoodIn">How many it left out, because no module stood in for the one that emitted them.</param>
/// <param name="Problems">What went wrong reading the recordings: one cut short, or a message that couldn't be read.</param>
public sealed record ReplayReport(long Replayed, long NotStoodIn, IReadOnlyList<string> Problems);

/// <summary>
/// Stands in for a recorded module in a replayed pipeline: emits what <see cref="ReplaySession"/> replays for it, under
/// that module's verb and name, and finishes when the replay does.
/// </summary>
internal sealed class ReplayStandIn(ReplaySession session, int number) : ASource
{
    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        session.Started(number, context);
        await session.Finished.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
