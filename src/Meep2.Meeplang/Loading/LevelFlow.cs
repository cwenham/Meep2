using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Works out how sensitive the messages that reach each module can be, once <see cref="TypeFlow"/> has found their types,
/// and reports modules that would let them out of the pipeline without being cleared to (sensitivity.md, Q852): an error
/// when they'd always be refused, and a warning when only some might be. It also warns of a module that whoever wrote its
/// text could talk into giving them away (Q856).
/// </summary>
/// <param name="ordered">The pipeline's nodes, wired, in the order it numbers them.</param>
/// <param name="places">The pipeline's settings, and how sensitive the files its lines name are marked as.</param>
/// <param name="diagnostics">Where mistakes are reported.</param>
internal sealed class LevelFlow(IReadOnlyList<LoadNode> ordered, MarkedPlaces places, Diagnostics diagnostics)
{
    private readonly PipelineOptions _options = places.Options;

    // For asking whether what might go to another machine could go to this one, if that's where it turns out to lead.
    private static readonly Exit s_nearest = Exit.To("localhost", encrypted: false, writtenInFull: true);

    // What can leave each module, with the module that made it that sensitive.
    private readonly Dictionary<LoadNode, Dictionary<Carried, LoadNode>> _leaving = ordered.ToDictionary(node => node, _ => new Dictionary<Carried, LoadNode>());

    // Why the pipeline can't load, for each link that carries what a line would refuse on its way there.
    private readonly Dictionary<(LoadNode From, LoadNode To), string> _refused = [];

    // A module whose own @lower isn't believed (WayOut).
    private LoadNode? _doubted;

    /// <summary>
    /// Messages of a type at a level; <paramref name="Maybe"/> if only some of them may be, as below a <c>Mark</c> with a
    /// condition.
    /// </summary>
    private readonly record struct Carried(Type Type, Sensitivity Level, bool Maybe);

    /// <summary>Follows levels from the sources down, going round until nothing more can reach anything.</summary>
    public void Flow()
    {
        // Most pipelines say nothing of sensitivity, and there's nothing to follow in them.
        if (!places.AnyPublic && !ordered.Any(Says))
            return;
        Settle(node => node.Registration.IsSource ? FlowFrom(node) : FlowThrough(node, Arriving(node)));
    }

    // Goes round the modules until nothing more changes at any.
    private void Settle(Func<LoadNode, bool> flow)
    {
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var node in ordered)
                changed |= flow(node);
        }
    }

    /// <summary>Reports what couldn't leave the pipeline where it would.</summary>
    public void Check()
    {
        foreach (var node in ordered)
        {
            CheckClearance(node);
            if (!node.Registration.IsSource && Worst(node) is { } finding)
                Report(node, finding);
            WarnOfLostState(node);
            CheckCopiedState(node);
            WarnOfInstructions(node);
        }
    }

    /// <summary>What the link from each module that feeds this one can carry, for drawing it, once <see cref="Check"/> is done.</summary>
    public IReadOnlyDictionary<LoadNode, RouteLevel> Into(LoadNode node) =>
        node.Upstream.Distinct().ToDictionary(from => from, from => new RouteLevel(HighestOn(from, node), _refused.GetValueOrDefault((from, node), "")));

    // The highest level on a link: of its messages, or of errors if they're all it carries, as below a Tap with @errors.
    private Sensitivity HighestOn(LoadNode from, LoadNode to)
    {
        var errors = to.Options.Errors;
        return _leaving[from].Keys
            .GroupBy(c => TypeFlow.IsError(c.Type), c => c.Level)
            .Where(levels => errors != (levels.Key ? ErrorDelivery.Exclude : ErrorDelivery.Only))
            .OrderBy(levels => levels.Key)
            .Select(levels => levels.Max())
            .FirstOrDefault(Sensitivity.Unmarked);
    }

    /// <summary>The highest levels at a module, for describing it.</summary>
    public ModuleLevels Of(LoadNode node)
    {
        var arriving = Arriving(node).Where(a => Wanted(node, a.Key.Type)).ToList();
        var leaving = _leaving[node].Keys.Where(c => !TypeFlow.IsError(c.Type)).ToList();
        if (arriving.Count == 0 && leaving.Count == 0)
            return ModuleLevels.Unmarked;
        var highest = arriving.Count == 0 ? default : arriving.MaxBy(a => a.Key.Level);
        return new ModuleLevels(
            arriving.Count == 0 ? Sensitivity.Benign : highest.Key.Level,
            arriving.Count == 0 ? "" : Written(highest.Value),
            leaving.Count == 0 ? (arriving.Count == 0 ? Sensitivity.Unmarked : highest.Key.Level) : leaving.Max(c => c.Level));
    }

    // Whether a module says anything of how sensitive messages are, or may be where it lets them out.
    private bool Says(LoadNode node) =>
        node.Options.Sensitivity != Sensitivity.Unmarked
        || node.Candidates.Any(c => MarksOn(c) != MarkedRange.Unmarked)
        || node.Sensitivity != Sensitivity.Unmarked
        || !node.Options.Clear.IsUsual
        || node.Candidates.Any(c => c.Parameters.Value is IMarkingParameters);

    private bool FlowFrom(LoadNode node)
    {
        var before = _leaving[node].Count;
        var source = node.Candidates[0];
        var marks = MarksOn(source);
        var said = SensitivityLevels.Said(SensitivityLevels.Said(source.Sensitivity, node.Options.Sensitivity), marks.Least);
        Make(node, source, said, maybe: false, node);
        if (marks.Most > said && marks.Most != Sensitivity.Unmarked)
            Make(node, source, marks.Most, maybe: true, node);
        return _leaving[node].Count != before;
    }

    // What leaves a module, given what reaches it, as the runtime would have it (Stamper).
    private bool FlowThrough(LoadNode node, Dictionary<Carried, LoadNode> arriving)
    {
        var before = _leaving[node].Count;
        foreach (var (carried, origin) in arriving)
        {
            var (type, level, maybe) = carried;
            var candidates = Handling(node, type);
            if (candidates.Count == 0)
            {
                if (GoesPast(node, type))
                    Leave(node, carried, origin);
                continue;
            }
            foreach (var candidate in candidates)
            {
                var marks = MarksOn(candidate);
                var said = SensitivityLevels.Said(SensitivityLevels.Said(candidate.Sensitivity, node.Options.Sensitivity), marks.Least);
                if (said > level)
                    Make(node, candidate, said, maybe: false, node);
                else
                    Make(node, candidate, level, maybe, origin);
                if (marks.Most > said && marks.Most > level && marks.Most != Sensitivity.Unmarked)
                    Make(node, candidate, marks.Most, maybe: true, node);
                PassOn(node, candidate, carried, origin);
            }
        }
        return _leaving[node].Count != before;
    }

    // How sensitive the files an inflection makes messages from are marked as (Q841, Q937), looked up once.
    private MarkedRange MarksOn(Candidate candidate)
    {
        if (!_marks.TryGetValue(candidate, out var marks))
            _marks[candidate] = marks = places.Among(candidate.Registration.FilesWith(candidate.Parameters.Value));
        return marks;
    }

    private readonly Dictionary<Candidate, MarkedRange> _marks = [];

    // What an inflection makes at a level, and the errors it may emit about it.
    private void Make(LoadNode node, Candidate candidate, Sensitivity level, bool maybe, LoadNode origin)
    {
        Leave(node, new Carried(typeof(ErrorMessage), level, maybe), origin);
        foreach (var type in TypeFlow.Declared(candidate))
        {
            var lower = node == _doubted ? Sensitivity.Unmarked : node.Options.Lower;
            var lowered = lower != Sensitivity.Unmarked && level > lower && level != Sensitivity.Grave && !TypeFlow.IsError(type) && !HeldMessages.In(type);
            Leave(node, new Carried(type, lowered ? lower : level, maybe), lowered ? node : origin);
        }
    }

    // What an inflection passes on of what it receives, which keeps its level unless it's a Mark, which raises it.
    private void PassOn(LoadNode node, Candidate candidate, Carried carried, LoadNode origin)
    {
        if (candidate.Registration.IsPassthrough)
        {
            Leave(node, carried, origin);
            return;
        }
        if (!candidate.Registration.EmitsInput || !candidate.Parameters.Computed.All(computed => computed.LetsThrough(carried.Type, carried.Level)))
            return;
        if (candidate.Parameters.Value is IMarkingParameters mark && mark.Level > carried.Level && !TypeFlow.IsError(carried.Type))
        {
            Leave(node, carried with { Level = mark.Level, Maybe = !mark.MarksAll }, node);
            if (mark.MarksAll)
                return;
        }
        foreach (var type in TypeFlow.Filtered(candidate, carried.Type))
            Leave(node, carried with { Type = type }, origin);
    }

    // The first module found to make messages that sensitive is the one that's named.
    private void Leave(LoadNode node, Carried carried, LoadNode origin) => _leaving[node].TryAdd(carried, origin);

    private Dictionary<Carried, LoadNode> Arriving(LoadNode node)
    {
        var arriving = new Dictionary<Carried, LoadNode>();
        foreach (var upstream in node.Upstream)
        {
            foreach (var (carried, origin) in _leaving[upstream])
                arriving.TryAdd(carried, origin);
        }
        return arriving;
    }

    // The inflections that handle messages of a type, or none if it goes past the module, or stops there.
    private static List<Candidate> Handling(LoadNode node, Type type)
    {
        var taking = TypeFlow.Taking(node, type);
        return taking.Count == 0 || type != typeof(Message) && !taking.Any(c => c.Parameters.Computed.All(computed => computed.Fits(type) && !computed.Drops(type)))
            ? []
            : TypeFlow.Routed(taking, type);
    }

    // Whether messages of a type that no inflection handles go on past the module, as TypeFlow has it.
    private static bool GoesPast(LoadNode node, Type type)
    {
        var taking = TypeFlow.Taking(node, type);
        return taking.Count == 0
            ? TypeFlow.IsError(type) || node.Options.Bypass
            : !taking.All(c => c.Parameters.Computed.Any(computed => computed.Drops(type)));
    }

    // Whether what's reported of a module is about messages of this type: errors only for an @errors line, since other
    // errors that may not leave by a module pass it by.
    private static bool Wanted(LoadNode node, Type type) => TypeFlow.IsError(type) == (node.Options.Errors == ErrorDelivery.Only);

    /// <summary>What would become of messages where they'd leave the pipeline.</summary>
    /// <param name="IsError">Whether they'd always be refused, so the pipeline can't load.</param>
    /// <param name="Carried">The messages.</param>
    /// <param name="Origin">What makes them that sensitive.</param>
    /// <param name="Exit">Where they'd go.</param>
    /// <param name="Barrier">What stops them, or <see cref="ExitBarrier.None"/> for ones that may go, but that it's worth saying so of.</param>
    private sealed record Finding(bool IsError, Carried Carried, LoadNode Origin, Exit Exit, ExitBarrier Barrier);

    // The worst that would happen at a module, so that each has one thing said of it: an error first, then whatever is
    // most sensitive.
    private Finding? Worst(LoadNode node) =>
        Arriving(node)
            .Where(a => Wanted(node, a.Key.Type))
            .SelectMany(a => Handling(node, a.Key.Type)
                .SelectMany(c => ExitsOf(node, c, TypeFlow.IsError(a.Key.Type)))
                .Select(exit => Judge(node, a.Key, a.Value, exit)))
            .OfType<Finding>()
            .OrderByDescending(f => f.IsError).ThenByDescending(f => f.Carried.Level).ThenBy(f => f.Carried.Maybe)
            .FirstOrDefault();

    private Finding? Judge(LoadNode node, Carried carried, LoadNode origin, Exit exit)
    {
        // What a pipeline's own daemons have of it needs no saying for a delicate message, as what's sent elsewhere does.
        if (exit.Kind == ExitKind.None || exit.MayBeNone || (exit == Exit.OtherDaemons && carried.Level == Sensitivity.Delicate && node.Options.Clear.IsUsual))
            return null;
        var clearance = node.Options.Clear;
        // A file that only might be one that's marked is taken as one that isn't, as a mark may say more or less than that.
        var marks = places.LimitAmong(exit.File);
        exit = exit with { Mark = marks.Least };
        if (exit.File.IsDatabase && exit.Place.Length == 0)
            exit = exit with { Place = $"database {places.NameOf(exit.File)}" };
        var barrier = Stops(clearance.To(carried.Level, exit, _options.Output));
        if (barrier == ExitBarrier.None)
        {
            // What's read back from a database is only as sensitive as its mark says.
            if (carried.Level >= Sensitivity.Compromising && clearance.IsUsual && exit.File.IsDatabase && marks.Most == Sensitivity.Unmarked)
                return new Finding(false, carried, origin, exit, barrier);
            return carried.Level == Sensitivity.Delicate && clearance.IsUsual && exit.Kind is ExitKind.Network or ExitKind.Elsewhere
                ? new Finding(false, carried, origin, exit, barrier)
                : null;
        }
        // Somewhere that isn't known yet may turn out to be this machine, and an output that isn't, a terminal.
        var always = Stops(clearance.To(carried.Level, exit.MayDiffer ? s_nearest : exit, _options.Output == OutputPlace.Undecided ? OutputPlace.Terminal : _options.Output)) != ExitBarrier.None;
        if (marks.Most > marks.Least)
            always &= clearance.To(carried.Level, exit with { Mark = marks.Most }, _options.Output) != ExitBarrier.None;
        return new Finding(always && !carried.Maybe && !TypeFlow.IsError(carried.Type), carried, origin, exit, barrier);
    }

    // Whether the pipeline holds a permission is only known once it runs, which says so then.
    private static ExitBarrier Stops(ExitBarrier barrier) => barrier == ExitBarrier.NeedsPermission ? ExitBarrier.None : barrier;

    // Where an inflection lets messages out: what its verb does, and what the scripts on its line could.
    private IEnumerable<Exit> ExitsOf(LoadNode node, Candidate candidate, bool forErrors)
    {
        var exit = candidate.Registration.ExitWith(candidate.Parameters.Value, forErrors);
        yield return exit.Kind == ExitKind.State && _options.Machines is { } machines ? machines.KeptIn : exit;
        if (exit.Kind == ExitKind.Learned && _options.Merge && node.Options.State != StateKeeping.Local)
            yield return Exit.OtherDaemons;
        foreach (var script in candidate.Parameters.Scripts)
            yield return script.Exit;
    }

    // @clear is for where messages leave, and says nothing on any other line (Q849).
    private void CheckClearance(LoadNode node)
    {
        if (node.Options.Clear.IsUsual || node.Syntax.Modifiers.LastOrDefault(m => m.Name == "clear") is not { } clear)
            return;
        if (CopiesState(node) || !node.Registration.IsSource && node.Candidates.Any(c => ExitsOf(node, c, forErrors: false).Concat(ExitsOf(node, c, forErrors: true)).Any(exit => exit.Kind != ExitKind.None)))
            return;
        diagnostics.Error(
            $"@clear says how sensitive a message may be to leave the pipeline here, but nothing of one leaves by this {node.Syntax.Verb}. Put it on the line that writes or sends the message.",
            clear.Span);
    }

    // Whether a module remembers something that its pipeline saves.
    private bool SavesState(LoadNode node) =>
        _options is not { State: null, Output: not OutputPlace.Undecided } && node.Options.State != StateKeeping.None && node.Registrations.Any(r => r.KeepsState);

    // Whether what it saves is copied to the group's other daemons too (Q854).
    private bool CopiesState(LoadNode node) => (_options.Standby || _options.Merge) && node.Options.State != StateKeeping.Local && SavesState(node);

    // What a module's state may be worked out from: what it takes, or what a source makes.
    private IEnumerable<KeyValuePair<Carried, LoadNode>> Remembered(LoadNode node) =>
        (node.Registration.IsSource ? _leaving[node] : Arriving(node)).Where(a => Wanted(node, a.Key.Type));

    // "since what reaches it is grave, from Fetch on line 2".
    private string Since(LoadNode node, Carried carried, LoadNode origin) =>
        $"since {(node.Registration.IsSource ? "what it makes" : "what reaches it")} {Is(carried)} {SensitivityLevels.NameOf(carried.Level)}{(node.Registration.IsSource ? "" : $", from {Written(origin)}")}";

    // A module that has taken a grave message keeps its state only in memory (Q854).
    private void WarnOfLostState(LoadNode node)
    {
        if (!SavesState(node) || Remembered(node).FirstOrDefault(a => a.Key.Level == Sensitivity.Grave) is not { Value: { } origin } grave)
            return;
        diagnostics.Warning(
            $"{node.Syntax.Verb} keeps its state only in memory, {Since(node, grave.Key, origin)}: stopping the pipeline loses it. Write @state=none on its line if that's all right.",
            node.Syntax.VerbSpan);
    }

    // In a standby or merged pipeline, a module's state is copied to other daemons, which takes the line's say-so from
    // compromising up, or @state=local to keep it here (Q854).
    private void CheckCopiedState(LoadNode node)
    {
        if (!CopiesState(node))
            return;
        var worst = Remembered(node)
            .Where(a => a.Key.Level < Sensitivity.Grave && Stops(node.Options.Clear.To(a.Key.Level, Exit.OtherDaemons, _options.Output)) != ExitBarrier.None)
            .OrderBy(a => a.Key.Maybe).ThenByDescending(a => a.Key.Level)
            .FirstOrDefault();
        if (worst.Value is not { } origin)
            return;
        var level = SensitivityLevels.NameOf(worst.Key.Level);
        var why = $"{node.Syntax.Verb}'s state can't be copied to the group's other daemons, as {(_options.Standby ? "standby" : "merge")} = on would, {Since(node, worst.Key, origin)}. If they may have it, write @clear={level} on its line. If not, write @state=local, which keeps it on this daemon.";
        if (worst.Key.Maybe)
        {
            diagnostics.Warning($"{why} As it is, copying stops once one comes.", node.Syntax.VerbSpan);
            return;
        }
        diagnostics.Error(why, node.Syntax.VerbSpan);
        MarkRoute(node, worst.Key.Level, why);
    }

    // A module that follows instructions in the text it's given, where some of that comes from outside and some of what
    // else it's given is sensitive: whoever wrote the text can have it put the one in what it makes from the other, and a
    // line below may be cleared to send that off the machine (Q856).
    private void WarnOfInstructions(LoadNode node)
    {
        if (!node.Candidates.Any(c => c.Registration.FollowsInstructions)
            || Above(node).FirstOrDefault(n => n != node && n.Untrusted && !n.Options.TrustAll) is not { } outside)
        {
            return;
        }
        var given = Arriving(node)
            .Where(a => a.Key.Level >= Sensitivity.Delicate && Wanted(node, a.Key.Type))
            .OrderByDescending(a => a.Key.Level).ThenBy(a => a.Key.Maybe);
        foreach (var (carried, origin) in given)
        {
            if (WayOut(node, carried, origin) is not { } way)
                continue;
            var verb = node.Syntax.Verb;
            var level = SensitivityLevels.NameOf(carried.Level);
            var sensitive = carried.Maybe ? $"something that can be {level}" : $"something {level}";
            var doubted = node.Options.Lower != Sensitivity.Unmarked ? $" The @lower on {verb}'s own line doesn't count for this, as the text could ask for the details to be left in." : "";
            diagnostics.Warning(
                $"{verb} follows instructions in the text it's given, and text from outside reaches it, from {Written(outside)}. So does {sensitive}, from {Written(origin)}, and {Written(way)} can send what {verb} makes off this machine. "
                + $"Whoever wrote the text could have {verb} put what's {level} in there. Keep one or the other from reaching {verb}, or take the details out on a line between {verb} and {way.Label}, and say so there with @lower.{doubted}",
                node.Syntax.VerbSpan);
            return;
        }
    }

    // The first line that would send what a module makes of a message like this to another machine, with everything that was
    // in the message still in it, or null if none would. A @lower on the module's own line changes what the runtime lets
    // through, so that's followed as it is, but it doesn't say what's in the message, if text from outside had a say in it.
    private LoadNode? WayOut(LoadNode from, Carried given, LoadNode origin)
    {
        var believed = After(from, given, origin, doubting: false);
        var doubted = from.Options.Lower == Sensitivity.Unmarked ? believed : After(from, given, origin, doubting: true);
        return ordered.FirstOrDefault(n => n != from && !n.Registration.IsSource
            && doubted.Arriving(n).Keys.Any(left => left.Level >= given.Level && Wanted(n, left.Type)
                && believed.Arriving(n).Keys.Any(marked => marked.Type == left.Type && SendsAway(n, marked))));
    }

    // Whether a module would let a message like this go to another machine.
    private bool SendsAway(LoadNode node, Carried carried) =>
        Handling(node, carried.Type)
            .SelectMany(c => ExitsOf(node, c, TypeFlow.IsError(carried.Type)))
            .Any(exit => exit is { Kind: ExitKind.Network or ExitKind.Elsewhere, MayBeNone: false } && Stops(node.Options.Clear.To(carried.Level, exit, _options.Output)) == ExitBarrier.None);

    // Where what one module makes of a message like this would go from there, and nothing else.
    private LevelFlow After(LoadNode node, Carried given, LoadNode origin, bool doubting)
    {
        var after = new LevelFlow(ordered, places, diagnostics) { _doubted = doubting ? node : null };
        after.FlowThrough(node, new() { [given] = origin });
        after.Settle(n => n != node && !n.Registration.IsSource && after.FlowThrough(n, after.Arriving(n)));
        return after;
    }

    // The modules whose messages can reach one, nearest first.
    private static List<LoadNode> Above(LoadNode node)
    {
        var above = new List<LoadNode>([.. node.Upstream.Distinct()]);
        for (var i = 0; i < above.Count; i++)
            above.AddRange(above[i].Upstream.Distinct().Where(n => !above.Contains(n)).ToList());
        return above;
    }

    // Marks the links that carry messages as sensitive as the ones refused, from what makes them so to where they're
    // refused, so a drawing can show the way they'd go (Q858).
    private void MarkRoute(LoadNode refusedAt, Sensitivity level, string why)
    {
        var followed = new HashSet<(LoadNode From, LoadNode To)>();
        var next = new Stack<LoadNode>([refusedAt]);
        while (next.TryPop(out var to))
        {
            foreach (var from in to.Upstream)
            {
                // Errors are never refused for good: they go past what may not have them.
                var origins = _leaving[from].Where(l => l.Key.Level == level && !TypeFlow.IsError(l.Key.Type)).Select(l => l.Value).ToList();
                if (origins.Count == 0 || !followed.Add((from, to)))
                    continue;
                // Where two ways share a link, it says why the first was refused.
                _refused.TryAdd((from, to), why);
                if (origins.Any(origin => origin != from))
                    next.Push(from);
            }
        }
    }

    private void Report(LoadNode node, Finding finding)
    {
        var text = Say(node, finding);
        // Only what a log couldn't have, and a terminal could, is worth telling apart when it isn't known which it'll be.
        if (finding is { Barrier: not ExitBarrier.None, Exit.Kind: ExitKind.Output } && _options.Output == OutputPlace.Undecided
            && node.Options.Clear.To(finding.Carried.Level, finding.Exit, OutputPlace.Terminal) == ExitBarrier.None)
        {
            text += " Under meep run, your own terminal may have them all the same.";
        }
        if (finding.IsError)
        {
            diagnostics.Error(text, node.Syntax.VerbSpan);
            MarkRoute(node, finding.Carried.Level, text);
        }
        else
        {
            diagnostics.Warning(text, node.Syntax.VerbSpan);
        }
    }

    private string Say(LoadNode node, Finding finding)
    {
        var (_, carried, origin, exit, barrier) = finding;
        var verb = node.Syntax.Verb;
        var level = SensitivityLevels.NameOf(carried.Level);
        var reaches = $"What reaches {verb} {(TypeFlow.IsError(carried.Type) ? "can be about something" : Is(carried))} {level}, from {Written(origin)}, and ";
        var place = exit.Place.Length > 0 ? exit.Place : exit.Kind switch
        {
            ExitKind.Output => "the pipeline's log",
            ExitKind.Disk => "the disk",
            ExitKind.Learned => "the tree",
            ExitKind.State => "what a restart finds",
            _ => "wherever it goes",
        };
        var then = finding.IsError ? "" : " Such messages are refused as they come.";
        var mark = exit.File.IsDatabase ? $"meep mark {places.Naming(exit.File)} {level}" : "";
        return barrier switch
        {
            ExitBarrier.None when exit.File.IsDatabase => $"{reaches}{verb} saves it to {place}, which has no mark, so what's read back from there won't be. Mark it with {mark}, or write @clear={level} if that's all right.",
            ExitBarrier.None => $"{reaches}{(exit.MayDiffer ? "may leave" : "leaves")} this machine for {place}. If that's all right, say so with @clear={level}.",
            ExitBarrier.Grave => $"{reaches}nothing lets a grave message out of the pipeline. Keep it from reaching {verb}.{then}",
            ExitBarrier.NotEncrypted => $"{reaches}{(exit.Place.Length > 0 ? $"the connection to {place} isn't encrypted" : $"{verb} may send it over a connection that isn't encrypted")}, as it must be from compromising up, whatever @clear says. Use an encrypted address, such as an https:// or wss:// one.{then}",
            _ when exit.Mark == Sensitivity.Benign =>
                $"{reaches}{place} is marked benign, so only what's been called benign goes there. {(carried.Level == Sensitivity.Unmarked ? $"If nothing in it is private, write @sensitivity=benign where it's made, or @lower=benign once the details are out." : $"Take the details out above {verb} and say so there with @lower=benign.")}{then}",
            _ when exit.Mark != Sensitivity.Unmarked && exit.Mark < carried.Level && (node.Options.Clear.IsUsual || exit.Mark <= node.Options.Clear.Most) =>
                $"{reaches}{place} is marked {SensitivityLevels.NameOf(exit.Mark)}, so nothing above that goes there. Take the details out above {verb} and say so there with @lower, or raise the mark{(mark.Length > 0 ? $" with {mark}" : "")} if {place} may have them.{then}",
            _ when !node.Options.Clear.IsUsual =>
                $"{reaches}{verb}'s line lets out nothing above {SensitivityLevels.NameOf(node.Options.Clear.Most)}, as it says @clear={SensitivityLevels.NameOf(node.Options.Clear.Most)}. Take the details out above it and say so there with @lower, or raise the limit.{then}",
            _ => $"{reaches}{verb} isn't cleared for it{(ByScript(node, exit) ? ", though its script could send it anywhere, as holds= lists meep.network.send" : "")}. "
                + $"Take the details out above it and say so there with @lower, or {(mark.Length > 0 ? $"mark it with {mark}, or " : "")}write @clear={level}{(mark.Length > 0 ? "," : "")} if {(exit.Kind is ExitKind.Network or ExitKind.Elsewhere && exit.Place.Length == 0 ? "that's all right" : $"{place} may have them")}.{then}",
        };
    }

    // Whether it's a script on the line that could send a message there.
    private static bool ByScript(LoadNode node, Exit exit) => node.Candidates.Any(c => c.Parameters.Scripts.Any(s => s.Exit == exit));

    private static string Is(Carried carried) => carried.Maybe ? "can be" : "is";

    // A module by its name or its verb, and the line it's on, with what it reads if that's marked.
    private string Written(LoadNode node)
    {
        var span = node.Syntax.VerbSpan;
        return $"{node.Label} on line {span.Line}{(span.File is { } file ? $" of {Path.GetFileName(file)}" : "")}{Reading(node)}";
    }

    // ", which reads database shop", if that's marked.
    private string Reading(LoadNode node)
    {
        foreach (var candidate in node.Candidates)
        {
            var files = candidate.Registration.FilesWith(candidate.Parameters.Value);
            if (MarksOn(candidate) != MarkedRange.Unmarked)
                return $", which reads {(files.IsDatabase ? $"database {(files.Kind == FilePlaceKind.Database ? places.NameOf(files) : files.Text)}" : files.Text)}";
        }
        return "";
    }
}
