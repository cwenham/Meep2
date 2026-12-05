using Meep2.Codec;
using Meep2.Meeplang.Editing;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Modules;

namespace Meep2.Cli;

/// <summary>
/// <c>meep run --replay</c>: runs a pipeline on recorded input (record-replay.md). The modules whose messages were
/// recorded are stood in for by the recording, matched by <see cref="ReplayMatching"/> (Q435); the pipeline runs on the
/// recording's clock (Q433); and once everything recorded has been replayed and dealt with, the pipeline stops.
/// </summary>
internal sealed class ReplayRun
{
    private readonly ReplaySession _session;
    private readonly Func<RecordedRun, IReadOnlyDictionary<int, int>> _numbers;
    private readonly Action<string> _log;
    private PipelineOptions? _applied;

    private ReplayRun(ReplaySession session, Func<RecordedRun, IReadOnlyDictionary<int, int>> numbers, Action<string> log)
    {
        _session = session;
        _numbers = numbers;
        _log = log;
    }

    /// <summary>The replay once it has started, which completes when it has finished.</summary>
    public Task<ReplayReport>? Replaying { get; private set; }

    /// <summary>
    /// Opens the recordings and matches the modules they recorded to the pipeline's. Returns null, having said why, if
    /// they can't be read or nothing in the pipeline matches.
    /// </summary>
    /// <param name="pipelineFile">The pipeline file being run.</param>
    /// <param name="recordings">The recording, or a pattern for several, as <c>Replay</c> takes.</param>
    /// <param name="log">Where to say what was matched and what went wrong.</param>
    public static ReplayRun? Prepare(string pipelineFile, string recordings, Action<string> log)
    {
        ReplaySession session;
        PipelineSyntax syntax;
        try
        {
            session = ReplaySession.Open(recordings);
            var path = Path.GetFullPath(pipelineFile);
            syntax = MeeplangParser.Parse(new SourceFile(path, File.ReadAllText(path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or RecordingFormatException)
        {
            log($"Can't replay {recordings}: {exception.Message}");
            return null;
        }

        var matched = new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.Ordinal);
        IReadOnlyDictionary<int, int> Numbers(RecordedRun run)
        {
            if (run.Header.PipelineText is not { } text)
            {
                // Without its text, a module can only be found by name.
                var named = ReplayMatching.NamedNumbers(syntax);
                return run.Emitters.Where(e => e.Name is { } name && named.ContainsKey(name)).ToDictionary(e => e.Number, e => named[e.Name!]);
            }
            if (!matched.TryGetValue(text, out var numbers))
                matched[text] = numbers = ReplayMatching.Numbers(text, run.Header.Pipeline, syntax);
            return numbers;
        }

        var anyMatch = false;
        foreach (var run in session.Runs)
        {
            var numbers = Numbers(run);
            anyMatch |= run.Emitters.Any(e => numbers.ContainsKey(e.Number));
            foreach (var emitter in run.Emitters.Where(e => !numbers.ContainsKey(e.Number)))
                log($"{emitter}, recorded in {run.File}, matches no module of {Path.GetFileName(pipelineFile)}, so its messages aren't replayed.");
        }
        if (!anyMatch)
        {
            log($"Nothing recorded in {recordings} matches a module of {Path.GetFileName(pipelineFile)}, so there's nothing to replay.");
            return null;
        }
        return new ReplayRun(session, Numbers, log);
    }

    /// <summary>
    /// The pipeline's options, on the recording's clock and with the stand-ins. Runs signed by an authority the
    /// pipeline's trust store trusts to sign recordings are vouched for, and if every run is, <c>Verify</c> checks dates
    /// against the recording's clock too; otherwise against today's (Q436).
    /// </summary>
    public PipelineOptions Apply(PipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_applied is not null)
            return options with { Time = _applied.Time, StandIns = _applied.StandIns, VerifyTime = _applied.VerifyTime };
        var trust = RecordingTrust.Of(options.Trust?.Current);
        var standIns = _session.StandIns(_numbers, trust);
        var vouched = _session.VouchedBy(trust);
        foreach (var run in _session.Runs)
        {
            _log(trust.AuthorityOf(run.Header) is { } authority
                ? $"{RunName(run)} was signed by {authority}, whom this machine trusts to sign recordings: its challenges and TLS handshakes are believed."
                : run.Header.SigningKey is not null
                    ? $"{RunName(run)} was signed by a key this machine doesn't trust to sign recordings, so it replays as untrusted input."
                    : $"{RunName(run)} isn't signed, so it replays as untrusted input.");
        }
        _applied = options with { Time = _session.Clock, StandIns = standIns, VerifyTime = vouched ? _session.Clock : null };
        return _applied;
    }

    private string RunName(RecordedRun run) =>
        _session.Runs.Count(r => r.File == run.File) > 1 ? $"Run {run.Run} of {Path.GetFileName(run.File)}" : Path.GetFileName(run.File);

    /// <summary>Starts replaying into the pipeline once it runs, and stops it once the replay is done.</summary>
    public void Start(Pipeline pipeline, CancellationToken cancellationToken)
    {
        if (Replaying is not null)
            return;
        Replaying = Task.Run(async () =>
        {
            try
            {
                var report = await _session.RunAsync(pipeline.WhenQuietAsync, cancellationToken).ConfigureAwait(false);
                foreach (var problem in report.Problems)
                    _log(problem);
                _log($"Replayed {report.Replayed:N0} message{(report.Replayed == 1 ? "" : "s")}{(report.NotStoodIn > 0 ? $", and left out {report.NotStoodIn:N0} from modules nothing matched" : "")}, up to {_session.Clock.GetUtcNow().UtcDateTime:yyyy-MM-dd HH:mm:ss'Z'} on the recording's clock.");
                return report;
            }
            finally
            {
                pipeline.Stop();
            }
        }, CancellationToken.None);
    }
}
