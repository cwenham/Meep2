using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Runtime;
using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Works out which message types can reach each module, from what modules declare they emit, and reports modules that
/// could never receive anything, types that reach a module that doesn't take them, inflections that can't be chosen
/// between, and expressions that fit none of the types that reach them.
/// </summary>
/// <param name="ordered">The pipeline's nodes, wired, in the order it numbers them.</param>
/// <param name="diagnostics">Where mistakes are reported.</param>
internal sealed class TypeFlow(IReadOnlyList<LoadNode> ordered, Diagnostics diagnostics)
{
    // typeof(Message) in a type set means "some message type nobody declared".
    private static readonly Type s_unknown = typeof(Message);

    /// <summary>Fills in each module's inputs and outputs, going round until nothing more can reach anything.</summary>
    public void Flow()
    {
        foreach (var node in ordered.Where(n => n.Registration.IsSource))
            node.Outputs.UnionWith(Declared(node.Candidates[0]));

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var node in ordered.Where(n => !n.Registration.IsSource))
                changed |= FlowThrough(node);
        }
    }

    /// <summary>Reports what doesn't fit, once the types have flowed.</summary>
    public void Check()
    {
        foreach (var node in ordered.Where(n => !n.Registration.IsSource))
        {
            var errorsOnly = node.Options.Errors == ErrorDelivery.Only;
            var arriving = node.Inputs.Where(t => t != s_unknown && (errorsOnly ? IsError(t) : !IsError(t))).ToList();
            var unknown = node.Inputs.Contains(s_unknown);
            var taken = arriving.Where(t => Taking(node, t).Count > 0).ToList();

            if (!errorsOnly && !unknown && arriving.Count > 0 && taken.Count == 0)
            {
                ReportNeverReceives(node, arriving);
                continue;
            }
            // Q20: every type that can reach a module needs an inflection that takes it, unless @bypass lets it past.
            // Otherwise each one would become an error (Q54).
            if (!errorsOnly && !node.Options.Bypass)
                ReportNotTaken(node, arriving.Except(taken).ToList(), taken);
            if (!errorsOnly && node.Options.Bypass && !unknown && arriving.Count > 0 && taken.Count == arriving.Count)
                WarnOfNeedlessBypass(node);
            ReportUnchosen(node, taken);
            CheckExpressions(node, taken, unknown);
            if (!unknown && node.Outputs.Count == 0)
                WarnOfNothingThrough(node, taken);
        }
    }

    // Adds what reaches a module to its inputs, and what it emits or passes on to its outputs. True if it has more
    // outputs than before.
    private static bool FlowThrough(LoadNode node)
    {
        node.Inputs.Add(typeof(ErrorMessage)); // any module upstream can fail
        foreach (var upstream in node.Upstream)
            node.Inputs.UnionWith(upstream.Outputs);

        var before = node.Outputs.Count;
        foreach (var type in node.Inputs.ToList())
        {
            var taking = Taking(node, type);
            if (taking.Count == 0)
            {
                if (IsError(type) || node.Options.Bypass)
                    node.Outputs.Add(type); // goes past the module
                continue;
            }
            if (type != s_unknown && taking.All(c => c.Parameters.Computed.Any(computed => computed.Drops(type))))
                continue; // a filter's condition doesn't fit it, so the filter drops it (Q362)
            if (type != s_unknown && !taking.Any(c => c.Parameters.Computed.All(computed => computed.Fits(type))))
            {
                node.Outputs.Add(type); // its expressions don't fit, so it skips the module
                continue;
            }
            foreach (var candidate in Routed(taking, type))
            {
                node.Outputs.UnionWith(Declared(candidate));
                if (candidate.Registration.IsPassthrough)
                    node.Outputs.Add(type); // passed on before the module sees it
                else if (candidate.Registration.EmitsInput)
                    node.Outputs.UnionWith(Filtered(candidate, type)); // passed on, if a filter lets it through
            }
        }
        return node.Outputs.Count != before;
    }

    // A filter drops the types its condition doesn't fit, which may be a surprise when they can reach it (Q362).
    private void WarnOfDropped(LoadNode node, ICheckedComputed condition, List<Type> arriving)
    {
        var fits = arriving.FirstOrDefault(condition.AppliesTo);
        foreach (var type in arriving.Where(t => !condition.AppliesTo(t)))
        {
            var why = condition.ProblemWith(type)?.Message ?? $"{condition.Text} doesn't fit it.";
            var name = Friendly(type);
            diagnostics.Warning(
                $"{node.Syntax.Verb} drops every {name}, since {why} "
                + $"To let them through, start with msg is {name} or …"
                + (fits is null ? "." : $"; to drop them without this warning, msg is {Friendly(fits)} and …."),
                node.Syntax.VerbSpan);
        }
    }

    // Q480: @bypass on a module that takes every type that can reach it does nothing, and would hide a type that
    // reaches it by mistake later. Usually a filter above it has made it unneeded.
    private void WarnOfNeedlessBypass(LoadNode node)
    {
        var verb = node.Syntax.Verb;
        var span = node.Syntax.Modifiers.FirstOrDefault(m => m.Name == "bypass")?.Span ?? node.Syntax.VerbSpan;
        diagnostics.Warning(
            $"{verb} takes every type that can reach it, so @bypass does nothing here. Take it off, so that a type {verb} doesn't take is reported if one can reach it later.",
            span);
    }

    // Q481: a filter whose tests of msg's type rule out every type that can reach it lets nothing through, as when
    // Where msg is Number sits under an Interval. Types its condition doesn't fit are warned of already (Q362).
    private void WarnOfNothingThrough(LoadNode node, List<Type> taken)
    {
        foreach (var condition in node.Candidates.SelectMany(c => c.Parameters.Computed).Where(c => c.IsFilter).Distinct())
        {
            var ruledOut = taken.Where(t => condition.IsUsedFor(t) && condition.AppliesTo(t) && condition.NarrowedFrom(t).Count == 0).ToList();
            if (ruledOut.Count == 0)
                continue;
            var names = string.Join(" or ", ruledOut.Select(Friendly));
            var only = ruledOut.Count < taken.Count ? "" : ruledOut.Count == 1 ? ", the only type that can reach it" : ", the only types that can reach it";
            diagnostics.Warning(
                $"{node.Syntax.Verb} never lets anything through: {condition.Text} can't be true for {names}{only}.",
                node.Syntax.VerbSpan);
        }
    }

    // The types a module passes on from messages of this type, once its filter's tests of msg's type have narrowed
    // them (Q479): under Where msg is JsonMessage, a Tick is no longer one of them.
    internal static IEnumerable<Type> Filtered(Candidate candidate, Type type) =>
        candidate.Parameters.Computed.Aggregate<ICheckedComputed, IEnumerable<Type>>(
            [type], (types, computed) => types.SelectMany(computed.LetsThrough).Distinct());

    internal static IEnumerable<Type> Declared(Candidate candidate)
    {
        var registration = candidate.Registration;
        if (registration.Emits.Count > 0)
            return registration.EmitsWith(candidate.Parameters.Value);
        return registration.EmitsInput || registration.IsPassthrough ? [] : [s_unknown];
    }

    // The inflections that would take messages of this type, closest fit first, or none if the module's options keep
    // them out. Any of them might take a type nobody declared.
    internal static List<Candidate> Taking(LoadNode node, Type type)
    {
        var wanted = node.Options.Errors switch
        {
            ErrorDelivery.Only => IsError(type),
            ErrorDelivery.Exclude => !IsError(type),
            _ => true,
        };
        if (!wanted)
            return [];
        if (type == s_unknown)
            return [.. node.Candidates];
        return [.. node.Candidates
            .Select(c => (Candidate: c, Rank: InflectionOrder.Rank(type, c.InputType)))
            .Where(c => c.Rank is not null)
            .OrderBy(c => c.Rank)
            .Select(c => c.Candidate)];
    }

    // The inflections a message of this type can go to: the closest fits, and if their parameters can refuse it, the
    // ones after them in turn, as the runtime tries them.
    internal static List<Candidate> Routed(List<Candidate> taking, Type type)
    {
        if (type == s_unknown)
            return taking;
        var routed = new List<Candidate>();
        foreach (var tier in taking.GroupBy(c => InflectionOrder.Rank(type, c.InputType)))
        {
            routed.AddRange(tier);
            if (tier.Any(c => c.WhyNot is null))
                break;
        }
        return routed;
    }

    internal static bool IsError(Type type) => typeof(ErrorMessage).IsAssignableFrom(type);

    private static string Friendly(Type type) => ExpressionBinder.FriendlyName(type);

    private void ReportNeverReceives(LoadNode node, List<Type> arriving)
    {
        // An inflection that would take what arrives, had the line been written for it, is likely the one meant.
        if (node.LeftOut.FirstOrDefault(left => arriving.Any(type => (left.Registration.InputType ?? typeof(Message)).IsAssignableFrom(type))) is { Problem: { } problem })
        {
            diagnostics.Add(problem);
            return;
        }
        var verb = node.Syntax.Verb;
        var input = string.Join(" or ", node.Candidates.Select(c => Friendly(c.InputType)).Distinct());
        var reaching = string.Join(" or ", arriving.Select(Friendly));
        diagnostics.Error($"{verb} takes {input}, but only {reaching} can reach it, so it would never receive anything.", node.Syntax.VerbSpan);
    }

    // Q485: the fix suggested first is a Where that keeps the type out, since it narrows what reaches the module
    // (Q479) and leaves the check on, where @bypass turns it off.
    private void ReportNotTaken(LoadNode node, List<Type> untaken, List<Type> taken)
    {
        var verb = node.Syntax.Verb;
        foreach (var type in untaken)
        {
            var where = taken.Count == 1 ? $"Where msg is {Friendly(taken[0])}" : $"Where msg is not {Friendly(type)}";
            diagnostics.Error(
                $"{Friendly(type)} can reach {verb}, but {verb} doesn't take it. Put {where} above {verb} to keep it out, or add @bypass to let it go past.",
                node.Syntax.VerbSpan);
        }
    }

    // Q20: inflections that fit a type equally well need parameters worked out per message to choose between them.
    // Otherwise the line has to name one.
    private void ReportUnchosen(LoadNode node, List<Type> taken)
    {
        foreach (var type in taken)
        {
            var closest = Taking(node, type).GroupBy(c => InflectionOrder.Rank(type, c.InputType)).First().ToList();
            if (closest.Count > 1 && closest.Any(c => c.WhyNot is null))
            {
                var names = string.Join(" and ", closest.Select(c => c.Registration.Inflection));
                diagnostics.Error(
                    $"{node.Syntax.Verb} can't choose between {names} for {Friendly(type)}. Name one, as in {node.Registration.Verb}.{closest[0].Registration.Inflection}.",
                    node.Syntax.VerbSpan);
            }
        }
    }

    // Expressions, checked once for each set of parameters the inflections share.
    private void CheckExpressions(LoadNode node, List<Type> taken, bool unknown)
    {
        foreach (var parameters in node.Candidates.Select(c => c.Parameters).Distinct())
        {
            bool Fits(Type t) => node.Candidates.Any(c => c.Parameters == parameters && c.InputType.IsAssignableFrom(t));
            var takenHere = taken.Where(Fits).ToList();
            var errorsHere = node.Inputs.Where(t => t != s_unknown && IsError(t) && Fits(t)).ToList();
            foreach (var computed in parameters.Computed)
            {
                var checkedAgainst = computed.ForErrors == true ? errorsHere : takenHere;
                if (checkedAgainst.Count == 0)
                {
                    if (unknown)
                    {
                        diagnostics.Warning(
                            $"Meeplang can't check {computed.Text} before the pipeline runs, because a module before {node.Syntax.Verb} doesn't say what it emits.",
                            node.Syntax.VerbSpan);
                    }
                    continue;
                }
                if (!checkedAgainst.Any(computed.AppliesTo) && computed.ProblemWith(checkedAgainst[0]) is { } problem)
                {
                    diagnostics.Error(problem.Message, problem.Span);
                    continue;
                }
                if (computed.IsFilter)
                    WarnOfDropped(node, computed, checkedAgainst);
            }
        }
    }
}
