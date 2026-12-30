using Meep2.Client;
using Meep2.Meeplang.Loading;
using Meep2.SDK.Messages;
using Meep2.Security;

namespace Meep2.Cli;

/// <summary>
/// <c>meep mark</c>: says how sensitive a database, or some files, are, for every pipeline that runs from this Meep folder
/// (sensitivity.md, Q841, Q937). Running pipelines follow a change by themselves, and it names the lines of theirs that the
/// change stops.
/// </summary>
internal sealed class MarkCommand(CommandContext context)
{
    public const string Usage = """
        Usage:
          meep mark database <name or path> <level> [--lower]
                                                Say how sensitive a database is: one of Meep's by its name, or any
                                                other by its path, with a / in it. What pipelines read from it is
                                                at least that sensitive, and nothing above that is written to it.
                                                The level is delicate, compromising, classified or grave, or
                                                benign for a place that's public, where nothing else may be
                                                written. Lowering a mark needs --lower.
          meep mark files <pattern> <level> [--lower]
                                                The same, for the files a path or a pattern names, in quotes, as
                                                "~/Medical/**"
          meep mark list                        Show what's marked, and as what
          meep mark remove database <name or path>
          meep mark remove files <pattern>      Take a mark away
        """;

    private readonly MarkList _list = new(context.Plugins.Home);

    /// <summary>Runs <c>meep mark</c> with what followed it.</summary>
    public async Task<int> RunAsync(string[] args)
    {
        var lower = args.Contains("--lower");
        var words = args.Where(word => word != "--lower").ToArray();
        try
        {
            return words switch
            {
                ["list"] when !lower => await ListAsync().ConfigureAwait(false),
                ["remove", var kind, var named] when !lower && KindOf(kind) is { } of => await RemoveAsync(of, named).ConfigureAwait(false),
                [var kind, var named, var level] when KindOf(kind) is { } of => await MarkAsync(of, named, level, lower).ConfigureAwait(false),
                ["files", _, _, _, ..] or ["remove", "files", _, _, ..] => await SayAsync("That's more than one path. Put the pattern in quotes, as in meep mark files \"~/Medical/**\" classified, so your shell leaves it for Meep.", 2).ConfigureAwait(false),
                _ => await SayAsync(Usage, 2).ConfigureAwait(false),
            };
        }
        catch (Exception exception) when (exception is FormatException or MarkListException or IOException or UnauthorizedAccessException)
        {
            return await SayAsync(exception.Message, 1).ConfigureAwait(false);
        }
    }

    private static MarkKind? KindOf(string word) => word switch
    {
        "database" => MarkKind.Database,
        "files" => MarkKind.Files,
        _ => null,
    };

    private async Task<int> ListAsync()
    {
        var marks = _list.Load().All;
        if (marks.Count == 0)
        {
            await context.Output.WriteLineAsync("Nothing is marked.").ConfigureAwait(false);
            return 0;
        }
        var width = marks.Max(m => What(m).Length);
        foreach (var mark in marks.OrderBy(m => m.Kind).ThenBy(m => m.Named, StringComparer.OrdinalIgnoreCase))
            await context.Output.WriteLineAsync($"{What(mark).PadRight(width)}  {SensitivityLevels.NameOf(mark.Level)}{(IsThere(mark) ? "" : "  (not there yet)")}").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> MarkAsync(MarkKind kind, string named, string written, bool lower)
    {
        if (LevelNames.ReadMarked(written, out var whyNot) is not { } level)
            return await SayAsync(whyNot, 2).ConfigureAwait(false);
        var mark = Make(kind, named, level);
        var effects = new Effects(context);
        await effects.BeforeAsync().ConfigureAwait(false);
        PlaceMark? was = null;
        var refused = "";
        _list.Change(marks =>
        {
            was = marks.All.FirstOrDefault(m => m.IsOnSameAs(mark));
            refused = WhyKept(was, mark, lower);
            return refused.Length > 0 || was?.Level == level ? marks : new Marks([.. marks.All.Where(m => !m.IsOnSameAs(mark)), mark]);
        });
        if (refused.Length > 0)
            return await SayAsync(refused, 1).ConfigureAwait(false);
        await context.Output.WriteLineAsync(was is null ? $"Marked {What(mark)} {SensitivityLevels.NameOf(level)}."
            : was.Level == level ? $"The mark on {What(mark)} is {SensitivityLevels.NameOf(level)} already."
            : $"Marked {What(mark)} {SensitivityLevels.NameOf(level)}. It was {SensitivityLevels.NameOf(was.Level)}.").ConfigureAwait(false);
        if (level == Sensitivity.Benign)
            await context.Output.WriteLineAsync("Pipelines can write nothing there but what's been called benign. What they read from there is unmarked, as before.").ConfigureAwait(false);
        await SayIfNotThereAsync(mark, named).ConfigureAwait(false);
        return await effects.SayAsync().ConfigureAwait(false);
    }

    // Why a mark that's there already stays as it is, or empty if it may be changed: a slip shouldn't take protection away.
    private static string WhyKept(PlaceMark? was, PlaceMark mark, bool lower)
    {
        if (was is null || was.Level == mark.Level)
            return "";
        var (before, after) = (SensitivityLevels.NameOf(was.Level), SensitivityLevels.NameOf(mark.Level));
        if (was.Level == Sensitivity.Benign)
            return $"The mark on {What(mark)} is benign, for a place that's public, so nothing sensitive can be written there. If it isn't public, take that mark off first, with meep mark remove, and then mark it {after}.";
        return was.Level > mark.Level && !lower ? $"The mark on {What(mark)} is {before}, which is above {after}. If it should be lowered, add --lower." : "";
    }

    private async Task<int> RemoveAsync(MarkKind kind, string named)
    {
        // Any level will do, since only what it's on is compared.
        var mark = Make(kind, named, Sensitivity.Grave);
        var effects = new Effects(context);
        await effects.BeforeAsync().ConfigureAwait(false);
        PlaceMark? was = null;
        _list.Change(marks =>
        {
            was = marks.All.FirstOrDefault(m => m.IsOnSameAs(mark));
            return was is null ? marks : new Marks(marks.All.Where(m => !m.IsOnSameAs(mark)));
        });
        if (was is null)
            return await SayAsync($"There's no mark on {What(mark)}. meep mark list shows what's marked.", 1).ConfigureAwait(false);
        await context.Output.WriteLineAsync($"Took the mark off {What(was)}, which was {SensitivityLevels.NameOf(was.Level)}.").ConfigureAwait(false);
        return await effects.SayAsync().ConfigureAwait(false);
    }

    private PlaceMark Make(MarkKind kind, string named, Sensitivity level) => kind == MarkKind.Database
        ? PlaceMark.Database(named, level, context.Plugins.Home, Directory.GetCurrentDirectory())
        : PlaceMark.Files(named, level, Directory.GetCurrentDirectory());

    // A mistyped name would leave the real one without its mark, so it says when there's nothing by that name.
    private async Task SayIfNotThereAsync(PlaceMark mark, string written)
    {
        if (IsThere(mark))
            return;
        var beside = mark.Kind == MarkKind.Database && !PlaceMark.IsPath(written) && File.Exists(written)
            ? $" To mark the file {written} in this folder, use ./{written}."
            : "";
        await context.Output.WriteLineAsync(mark.Kind == MarkKind.Database
            ? $"There's no such database yet, at {mark.Path}, so the mark is for when there is.{beside}"
            : $"There's nothing at {mark.Path} yet, so the mark is for when there is.").ConfigureAwait(false);
    }

    // A pattern with a wildcard in it isn't looked for.
    private static bool IsThere(PlaceMark mark) => mark.Path.AsSpan().IndexOfAny('*', '?') >= 0 || Path.Exists(mark.Path);

    private static string What(PlaceMark mark) => $"{PlaceMark.NameOf(mark.Kind)} {mark.Named}";

    private async Task<int> SayAsync(string text, int code)
    {
        await context.Error.WriteLineAsync(text).ConfigureAwait(false);
        return code;
    }

    // What a change does to the pipelines that this folder's daemon is running, found by asking it before and after.
    private sealed class Effects(CommandContext context)
    {
        private HashSet<string> _before = [];
        private bool _unknown;

        public async Task BeforeAsync() => _before = [.. (await AskAsync().ConfigureAwait(false)).SelectMany(p => p.Problems)];

        // Says what's new. The change is made whatever the daemon says, so this never fails.
        public async Task<int> SayAsync()
        {
            var after = _unknown ? [] : await AskAsync().ConfigureAwait(false);
            foreach (var pipeline in after)
            {
                var problems = pipeline.Problems.Where(p => !_before.Contains(p)).ToList();
                if (problems.Count == 0)
                    continue;
                await context.Output.WriteLineAsync($"{pipeline.Pipeline} is running, and this changes what it can do:").ConfigureAwait(false);
                foreach (var problem in problems)
                    await context.Output.WriteLineAsync($"  {problem}").ConfigureAwait(false);
            }
            return 0;
        }

        private async Task<IReadOnlyList<MarkEffects>> AskAsync()
        {
            // This folder's own daemon, whatever MEEP_DAEMON says, since the list is this folder's.
            var socket = DaemonConnection.DefaultSocket(context.Plugins.Home);
            if (!File.Exists(socket))
                return [];
            using var client = new DaemonClient(new DaemonConnection { Address = socket });
            try
            {
                return await client.MarkEffectsAsync(context.Cancellation).ConfigureAwait(false);
            }
            catch (DaemonException exception)
            {
                _unknown = true;
                if (exception.Status == 404)
                    await context.Error.WriteLineAsync("The daemon that's running is from before Meep had marks, so its pipelines take no notice of them. Restart it with this version.").ConfigureAwait(false);
                else if (exception.Status != 0)
                    await context.Error.WriteLineAsync($"The daemon couldn't say what this does to its pipelines: {exception.Message}").ConfigureAwait(false);
                return []; // with none running, which leaves its socket behind if it was killed, there's nothing to say
            }
        }
    }
}
