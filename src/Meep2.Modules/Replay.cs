using System.Globalization;
using Meep2.Codec;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Emits the messages a recording holds, as <c>Record</c> recorded them: each with its recorded ID, time, content and
/// family, at the pace they were recorded unless <c>speed=</c> says otherwise (record-replay.md, Q432 and Q434). In
/// Meeplang: <c>Replay "~/recordings/orders-2026-12-04.meeprec" speed=10</c>.
/// </summary>
/// <remarks>
/// <para>
/// A <c>*</c> or <c>?</c> in the file's name reads every recording it matches, in the order they started. The pipeline
/// must hold <c>meep.files.read</c> for each. A recording cut short is replayed up to the cut, with an error saying
/// where; one tampered with stops there, too.
/// </para>
/// <para>
/// What it replays is untrusted, as what a Listen receives is: it can trigger a target the pipeline names in full, but
/// can't choose one, and a gate refuses it, unless <c>@trust</c> says otherwise, or a <c>Verify</c> under it verifies a
/// credential it carries (Q436). Credentials and grants are checked again here,
/// against today's trust store. A recording signed by a daemon this machine trusts to sign recordings
/// (<c>Record sign=true</c>) is also believed about what can't be checked again: which challenges its Listens issued
/// and which client certificates TLS proved, so <c>Verify</c> accepts those. A signature that doesn't hold stops the
/// replay of that file there, as a file tampered with does. A message's recorded lifetime starts again when it's replayed. A type that isn't loaded here is replayed as
/// a dynamic message, so <c>msg.Total</c> still reads its field (Q429).
/// </para>
/// </remarks>
[Verb("Replay")]
[BringsFamily]
[Lossless]
[ChecksPermission(MeepPermissions.FilesRead, "each recording it reads")]
[Role(VerbRole.Inlet)]
[Untrusted]
public sealed class Replay(ReplayParameters parameters) : ASource, IReadsFiles<ReplayParameters>
{
    /// <summary>The recordings it reads: each message is at least as sensitive as they're marked, whatever it was recorded as.</summary>
    public static FilePlace FilesWith(ReplayParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return FilePlace.Of(parameters.Path);
    }

    /// <inheritdoc/>
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var path = Paths.Expand(parameters.Path);
        var files = RecordingGlob.Find(path);
        if (files.Count == 0)
        {
            context.EmitError(RecordingGlob.IsPattern(path) ? $"There are no recordings matching {path}." : $"There's no recording at {path}.");
            return;
        }
        foreach (var file in files)
            context.DemandFile(MeepPermissions.FilesRead, null, file, writtenInFull: true);

        var options = new BuildOptions { Clock = context.Time, ToEmit = true };
        var trust = new RecordingTrust(context.RecordingAuthority);
        var pace = new Pace(context.Time, parameters.Speed);
        foreach (var file in Ordered(files, context))
        {
            try
            {
                using var reader = RecordingReader.Open(file);
                foreach (var segment in reader.ReadSegments())
                {
                    if (parameters.To is { } to && segment.First > to)
                        break;
                    if (parameters.From is { } from && segment.Last < from)
                        continue;
                    var read = segment.Read(trust.For(segment, options.Under(context)));
                    foreach (var problem in read.Problems)
                        context.Notice($"{file}: {problem}");
                    foreach (var recorded in read.Messages)
                    {
                        var created = recorded.Message.Created;
                        if (parameters.From is { } start && created < start || parameters.To is { } end && created > end)
                            continue;
                        await pace.Until(created, cancellationToken).ConfigureAwait(false);
                        await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                        context.Emit(recorded.Renewed(context.Time));
                    }
                }
            }
            catch (Exception exception) when (exception is RecordingFormatException or IOException or UnauthorizedAccessException)
            {
                context.EmitError($"Couldn't replay all of {file}: {exception.Message}", exception);
            }
        }
    }

    // The recordings in the order they started, leaving out, with an error, any that can't be opened.
    private static List<string> Ordered(IReadOnlyList<string> files, ModuleContext context)
    {
        if (files.Count == 1)
            return [.. files];
        var started = new List<(string File, DateTime Started)>();
        foreach (var file in files)
        {
            try
            {
                using var reader = RecordingReader.Open(file);
                started.Add((file, reader.Header.Started));
            }
            catch (Exception exception) when (exception is RecordingFormatException or IOException or UnauthorizedAccessException)
            {
                context.EmitError($"Couldn't replay {file}: {exception.Message}", exception);
            }
        }
        return [.. started.OrderBy(s => s.Started).ThenBy(s => s.File, StringComparer.Ordinal).Select(s => s.File)];
    }

    // Holds each message back until its time comes: as far after the first as it was recorded, divided by the speed.
    private sealed class Pace(TimeProvider clock, ReplaySpeed speed)
    {
        private DateTime? _first;
        private DateTimeOffset _started;

        public Task Until(DateTime created, CancellationToken cancellationToken)
        {
            if (speed.IsMax)
                return Task.CompletedTask;
            if (_first is not { } first)
            {
                _first = created;
                _started = clock.GetUtcNow();
                return Task.CompletedTask;
            }
            var due = _started + (created - first) / speed.Factor;
            var wait = due - clock.GetUtcNow();
            return wait > TimeSpan.Zero ? LongTimer.DelayAsync(wait, clock, cancellationToken) : Task.CompletedTask;
        }
    }
}

/// <summary>Parameters for <see cref="Replay"/>.</summary>
public sealed record ReplayParameters
{
    /// <summary>The recording to replay; a <c>*</c> or <c>?</c> in its file name replays each it matches, in order.</summary>
    [Positional]
    [FilePath]
    public required string Path { get; init; }

    /// <summary>
    /// How fast to replay: <c>1</c>, as recorded (the default); <c>10</c>, ten times as fast; <c>0.5</c>, half as
    /// fast; or <c>max</c>, as fast as the pipeline takes them.
    /// </summary>
    public ReplaySpeed Speed { get; init; } = ReplaySpeed.AsRecorded;

    /// <summary>Replays only messages made at or after this time, in UTC unless it says otherwise.</summary>
    public DateTime? From { get; init; }

    /// <summary>Replays only messages made at or before this time, in UTC unless it says otherwise.</summary>
    public DateTime? To { get; init; }
}

/// <summary>How fast <see cref="Replay"/> goes: a multiple of the recorded pace, or as fast as it can (<c>max</c>).</summary>
public readonly record struct ReplaySpeed : IParsable<ReplaySpeed>
{
    private ReplaySpeed(double factor) => Factor = factor;

    /// <summary>As recorded: <c>speed=1</c>.</summary>
    public static ReplaySpeed AsRecorded { get; } = new(1);

    /// <summary>As fast as the pipeline takes them: <c>speed=max</c>.</summary>
    public static ReplaySpeed Max { get; } = new(double.PositiveInfinity);

    /// <summary>How many times as fast as recorded; infinity for <see cref="Max"/>.</summary>
    public double Factor { get; }

    /// <summary>Whether it's <c>max</c>, with no waiting between messages.</summary>
    public bool IsMax => double.IsPositiveInfinity(Factor);

    /// <summary>Reads <c>max</c>, or a number more than zero.</summary>
    /// <exception cref="FormatException">It's neither.</exception>
    public static ReplaySpeed Parse(string s, IFormatProvider? provider) =>
        TryParse(s, provider, out var speed) ? speed : throw new FormatException($"speed= needs max, or a number more than zero, such as 10, not {s}.");

    /// <inheritdoc/>
    public static bool TryParse(string? s, IFormatProvider? provider, out ReplaySpeed result)
    {
        result = default;
        if (s is null)
            return false;
        if (string.Equals(s.Trim(), "max", StringComparison.OrdinalIgnoreCase))
        {
            result = Max;
            return true;
        }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) || !(factor > 0) || double.IsInfinity(factor))
            return false;
        result = new ReplaySpeed(factor);
        return true;
    }

    /// <inheritdoc/>
    public override string ToString() => IsMax ? "max" : Factor.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The recordings a path names: the one file, or each a <c>*</c> or <c>?</c> in its file name matches.</summary>
internal static class RecordingGlob
{
    /// <summary>Whether the path's file name has a wildcard in it.</summary>
    public static bool IsPattern(string path) => Path.GetFileName(path).AsSpan().IndexOfAny('*', '?') >= 0;

    /// <summary>The files the path names that are there, sorted by name.</summary>
    public static IReadOnlyList<string> Find(string path)
    {
        if (!IsPattern(path))
            return File.Exists(path) ? [path] : [];
        var folder = Path.GetDirectoryName(path);
        if (folder is null || !Directory.Exists(folder))
            return [];
        var options = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.PlatformDefault, IgnoreInaccessible = true };
        return [.. Directory.EnumerateFiles(folder, Path.GetFileName(path), options).Order(StringComparer.Ordinal)];
    }
}
