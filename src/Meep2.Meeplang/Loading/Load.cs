using System.Globalization;
using Meep2.Scripting;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using System.Reflection;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Loads a parsed pipeline: works out its constants and settings, copies in templates and Distribute's branches,
/// resolves each module line's verb and binds its parameters (<see cref="VerbResolver"/>), works out its options
/// (<see cref="OptionsBuilder"/>), connects the modules (<see cref="Wiring"/>), checks the message types that flow
/// between them (<see cref="TypeFlow"/>) and how sensitive they are (<see cref="LevelFlow"/>), and defines the pipeline it makes.
/// </summary>
internal sealed class Load(ModuleRegistry registry, PipelineSyntax syntax, Diagnostics diagnostics)
{
    private readonly Dictionary<ModuleSyntax, LoadNode> _nodes = [];
    private readonly List<LoadNode> _ordered = [];
    private readonly VerbResolver _verbs = new(registry, syntax, diagnostics);
    private readonly OptionsBuilder _options = new(syntax, diagnostics);

    // The scripts this load compiled, which the pipeline disposes of when it finishes (Q351).
    private ScriptCatalog? _scripts;

    // The pipeline's modules once templates are copied in.
    private IReadOnlyList<ModuleSyntax> _modules = syntax.Modules;

    // The names fam.X reads in the modules' parameters and machines, for Record and meep:// (Q428).
    private readonly HashSet<string> _famNames = new(StringComparer.Ordinal);

    /// <summary>The pipeline's settings, with its defaults block applied, once it has loaded.</summary>
    public PipelineOptions Options { get; private set; } = PipelineOptions.Default;

    public Pipeline? Run(PipelineOptions options) => Prepare(options) ? Define(Options)?.Builder.Build() : null;

    /// <summary>
    /// Whether the only errors are about how sensitive messages are, as when some are too sensitive to go where they would.
    /// The pipeline mustn't run then, but its modules and links are all known and can be drawn (sensitivity.md, Q858).
    /// </summary>
    public bool OnlyRefused { get; private set; }

    /// <summary>Resolves, binds, wires and checks every module. Returns false if there were errors.</summary>
    public bool Prepare(PipelineOptions options)
    {
        var choices = _options.Choices();
        var constants = _options.Constants(choices);
        options = _options.WithDefaults(options);
        // Nobody knows what the list would have marked, so nothing runs until it can be read (Q937).
        if (options.Marks.WhyNotRead is { Length: > 0 } unread)
            diagnostics.Error(unread, syntax.Modules.FirstOrDefault()?.VerbSpan ?? default);
        _modules = TemplateExpander.Expand(syntax, diagnostics, name => registry.TryGetVerb(name, out _) || registry.IsPlugin(name));
        _modules = CopyDistributedBranches(_modules, diagnostics);
        if (diagnostics.HasErrors)
            return false;
        CreateNodes(_modules);
        CheckNames();

        var scope = Scope(constants, choices, options.WeekStart);
        var templates = new TemplateCatalog(syntax, constants, ownersAlone: options.Credential.Vouch == Meep2.SDK.Security.PipelineVouch.Owner);
        var scripts = _scripts = new ScriptCatalog(syntax, diagnostics, options.ScriptLimits, options.ScriptCeiling, templates);
        scripts.Machines = new MachineCatalog(syntax, diagnostics, scope, scripts);
        foreach (var node in _ordered)
        {
            var exposed = _options.Exposed(node.Syntax, scope);
            _verbs.Bind(node, scope.Exposing(exposed), scripts);
            node.Options = _options.For(node) with { Exposed = exposed };
        }
        if (options.MeepFolder is { } meepFolder)
            MeepsOwnPaths.Check(_ordered, meepFolder, diagnostics);
        var gatherings = new Gatherings(_ordered, diagnostics);
        gatherings.Mark();
        if (options.Merge)
            CheckMerging(options);
        if (diagnostics.HasErrors)
            return false;
        NoteTemplatesFam(templates);

        var wiring = new Wiring(_nodes, _ordered, diagnostics);
        wiring.Wire(_modules);
        wiring.WireReferences();
        if (diagnostics.HasErrors)
            return false;
        gatherings.CheckDaemons();
        new Confirmations(_ordered, diagnostics).Mark();

        OptionsBuilder.ApplyErrorPolicies(_ordered, options.ErrorPolicy);
        var types = new TypeFlow(_ordered, diagnostics);
        types.Flow();
        types.Check();
        if (diagnostics.HasErrors)
            return false;
        var levels = new LevelFlow(_ordered, new MarkedPlaces(options, Name), diagnostics);
        levels.Flow();
        levels.Check();
        foreach (var node in _ordered)
        {
            node.Levels = levels.Of(node);
            node.Routes = levels.Into(node);
        }
        OnlyRefused = diagnostics.HasErrors;
        wiring.CheckBuffers(options.BufferSize);
        Options = options with
        {
            Text = syntax.Source.Text,
            FamNames = _famNames.ToHashSet(StringComparer.Ordinal),
            State = options.State is { } state ? Editing.StateMatching.For(state, syntax) : null,
        };
        return !OnlyRefused;
    }

    // The pipeline's name, which is its file's.
    private string Name => Path.GetFileNameWithoutExtension(syntax.Source.Path) is { Length: > 0 } name ? name : "Pipeline";

    // A merged pipeline (merging.md): not standby too, and no verb whose state can't merge unless it says where its
    // state stays (Q598).
    private void CheckMerging(PipelineOptions options)
    {
        if (options.Standby)
        {
            var first = _ordered.FirstOrDefault();
            diagnostics.Error("merge = on and standby = on can't go together: a merged pipeline runs on every member of the group, a standby one on the leader alone.",
                first is null ? default : first.Syntax.VerbSpan);
        }
        foreach (var node in _ordered)
        {
            if (node.Options.State != StateKeeping.Saved || node.StateMerges)
                continue;
            var verb = node.Registration.Verb;
            diagnostics.Error($"{verb} keeps state that can't merge with other daemons', and this pipeline says merge = on. Give it @state=local to keep its state on each daemon (each one runs its own {verb}), or @state=none to keep none.",
                node.Syntax.NameSpan ?? node.Syntax.VerbSpan);
        }
    }

    /// <summary>
    /// The modules a pipeline runs, in the order it numbers them: with templates copied in and Distribute's branches
    /// copied. Mistakes are left for loading to report. Edits find modules by these numbers (Q129).
    /// </summary>
    internal static IReadOnlyList<ModuleSyntax> Running(PipelineSyntax syntax)
    {
        var ignored = new Diagnostics(syntax.Source.Path);
        return CopyDistributedBranches(TemplateExpander.Expand(syntax, ignored, _ => false), ignored);
    }

    /// <summary>
    /// The pipeline as a builder, with each module line's identity in it and what its parameters were made from, for
    /// building it or changing a running one into it.
    /// </summary>
    internal LoadedModules? Define(PipelineOptions options)
    {
        var builder = new PipelineBuilder(Name, options);
        var infos = new Dictionary<LoadNode, ModuleInfo>();
        var standIns = new Dictionary<LoadNode, StandInSource>();
        for (var index = 0; index < _ordered.Count; index++)
        {
            if (StandInFor(_ordered[index], index + 1, options) is { } standIn)
                standIns[_ordered[index]] = standIn;
        }
        var stoodIn = standIns.Keys.ToHashSet();
        var lossless = Below([.. _ordered.Where(n => stoodIn.Contains(n) || n.Lossless)], stoodIn);
        // Distribute's copies of a named module share its name, so fam finds whichever copy a message came through (Q711).
        foreach (var shared in _ordered.Where(n => n.Syntax.CopyOf is not null).Select(n => n.Syntax.Name).OfType<string>())
            builder.Sharing(shared);
        foreach (var node in _ordered)
        {
            try
            {
                infos[node] = standIns.TryGetValue(node, out var standIn)
                    ? AddStandIn(builder, node, standIn)
                    : Add(builder, node, options.Dry, lossless.Contains(node));
            }
            catch (ArgumentException exception)
            {
                // What the builder refuses is a mistake in the file, on the line that made it (Q711).
                diagnostics.Error(WithoutParameter(exception), node.Syntax.NameSpan ?? node.Syntax.VerbSpan);
                return null;
            }
        }
        foreach (var node in _ordered)
        {
            // A stand-in takes nothing in: what reached the module it stands in for came from the recording.
            if (stoodIn.Contains(node))
                continue;
            foreach (var upstream in node.Upstream)
                builder.Connect(infos[upstream], infos[node]);
        }
        foreach (var script in _scripts?.Compiled ?? [])
            builder.Owns(script);
        return new LoadedModules(
            builder,
            ReferenceEquals(_modules, syntax.Modules) ? syntax : syntax.WithModules(_modules),
            _ordered.ToDictionary(node => node.Syntax, node => infos[node]),
            _ordered.ToDictionary(node => node.Syntax, node => (IReadOnlyList<Type>)[.. node.Candidates.Select(c => c.Registration.ModuleType)]),
            [.. _ordered.Select(node => Describe(node, infos[node]))])
        {
            Templates = _scripts?.Templates.Loaded ?? TemplateFiles.None,
        };
    }

    // What was worked out about a module, for describing it.
    private static LoadedModule Describe(LoadNode node, ModuleInfo info)
    {
        LoadNode[] upstream = [.. node.Upstream.Distinct()];
        return new LoadedModule(
            node.Syntax,
            info,
            [.. node.Candidates.Select(c => c.Registration)],
            node.Options.Errors,
            [.. upstream.Select(u => u.Syntax)],
            node.Outputs.ToHashSet(),
            node.Parent?.Syntax)
        {
            Permissions = [.. node.Options.Permissions.Union(node.Candidates.SelectMany(c => c.Registration.RequiredPermissions))],
            Trust = node.Options.TrustFor(node.Untrusted),
            Parameters = [.. node.Candidates.Select(c => c.Parameters.Value).OfType<object>().Distinct()],
            Levels = node.Levels,
            Routes = [.. upstream.Select(u => node.Routes.GetValueOrDefault(u, RouteLevel.Unmarked))],
        };
    }

    // What expressions in the modules' parameters can name: the constants, the choices declared, fam's modules,
    // the message types, and the modules' labels.
    private CompileScope Scope(Dictionary<string, ConstantValue> constants, DeclaredChoices choices, DayOfWeek weekStart) => new(
        constants,
        FamTarget,
        name => registry.TryGetMessageType(name, out var type) ? type : null,
        [.. _ordered.Select(n => n.Label).Distinct()],
        name => registry.SharedBy(name) is { } plugins
            ? VerbResolver.SharedMessage(name, plugins)
            : $"There's no message type called {name}." + Suggestions.For(name, registry.MessageTypeNames))
    {
        Library = name => registry.TryGetBook(name, out var book) ? book : null,
        BookNames = registry.Books,
        ReadsFam = NoteFam,
        Choices = choices,
        WeekStart = weekStart,
    };

    // Counts a name an expression reads with fam.X, unless fam finds nothing by it.
    private void NoteFam(string name)
    {
        if (FamTarget(name) is not null)
            _famNames.Add(name);
    }

    private void CreateNodes(IReadOnlyList<ModuleSyntax> modules, bool under = false)
    {
        var feeders = false;
        foreach (var module in modules)
        {
            if (_verbs.Resolve(module) is { } registrations)
            {
                var node = new LoadNode(module, ByPosition(registrations, fed: !module.IsFeeder && (under || feeders)));
                _nodes[module] = node;
                _ordered.Add(node);
            }
            feeders = module.IsFeeder;
            CreateNodes(module.Children, under: true);
        }
    }

    // A verb that can start a line or take messages, as Watch can (changed.md, Q791), means its source where nothing
    // feeds it, and otherwise its inflections that take messages.
    private static IReadOnlyList<ModuleRegistration> ByPosition(IReadOnlyList<ModuleRegistration> registrations, bool fed) =>
        registrations.Any(r => r.IsSource) && registrations.Any(r => !r.IsSource) ? [.. registrations.Where(r => r.IsSource != fed)] : registrations;

    private void CheckNames()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in _ordered)
        {
            // Distribute's copies share their original's name.
            if (node.Syntax.Name is { } name && !seen.Add(name) && node.Syntax.CopyOf is null)
            {
                var hint = node.Syntax.ExpandedFrom is { Name: null } use
                    ? $" It's named inside the template {use.Verb}: give each use of it a name, as in {use.Verb} as First, and the names inside start with that name (First_{name})."
                    : "";
                diagnostics.Error($"There's already a module called {name}.{hint}", node.Syntax.NameSpan ?? node.Syntax.VerbSpan);
            }
        }
    }

    // An exception's message without the " (Parameter 'name')" .NET adds, which means nothing in a pipeline file.
    private static string WithoutParameter(ArgumentException exception) =>
        exception.ParamName is { } parameter ? exception.Message.Replace($" (Parameter '{parameter}')", "", StringComparison.Ordinal) : exception.Message;

    // The modules below these, which take what they emit, directly or further down: below a replay, those that never
    // drop (Q447). A stand-in takes nothing in, so nothing leads into one.
    private HashSet<LoadNode> Below(IReadOnlyList<LoadNode> from, HashSet<LoadNode> stoodIn)
    {
        var below = new HashSet<LoadNode>();
        if (from.Count == 0)
            return below;
        var feeds = _ordered
            .Where(node => !stoodIn.Contains(node))
            .SelectMany(node => node.Upstream.Select(upstream => (Upstream: upstream, Node: node)))
            .ToLookup(link => link.Upstream, link => link.Node);
        var next = new Stack<LoadNode>(from);
        while (next.TryPop(out var node))
        {
            foreach (var fed in feeds[node])
            {
                if (below.Add(fed))
                    next.Push(fed);
            }
        }
        return below;
    }

    // A module in the builder: a source with its setup, or a verb with each inflection it could be, each stubbed if
    // this dry run stubs it (Q437); and below a replay, one that never drops (Q447).
    private static ModuleInfo Add(PipelineBuilder builder, LoadNode node, DryRun dry, bool lossless)
    {
        if (node.Registration.IsSource)
        {
            var source = node.Candidates[0];
            return builder.AddSource(
                source.Registration.Verb,
                new SourceSetup(() => (ASource)source.Registration.Create(source.Parameters.Value))
                {
                    Parameters = source.Parameters.Value,
                    Reconfigure = source.Registration.Reconfigure,
                    Untrusted = source.Untrusted,
                    Sensitivity = source.Sensitivity,
                },
                node.Syntax.Name,
                node.Options,
                source.Registration.Inflection);
        }
        var inflections = node.Candidates
            .Select(c => new VerbInflection(c.Registration.Inflection, Creator(c, dry), c.WhyNot)
            {
                Parameters = c.Parameters.Value,
                Reconfigure = c.Registration.Reconfigure,
                Untrusted = c.Untrusted,
                Sensitivity = c.Sensitivity,
                StateName = c.Registration.StateName,
            })
            .ToList();
        return builder.AddVerb(node.Registration.Verb, inflections, node.Syntax.Name, lossless ? node.Options with { Lossless = true } : node.Options);
    }

    // Makes the inflection, or in a dry run that stubs it, a stub that says what it would have done (Q437): every
    // outlet, and what declares [StubbedWhenDry], from the dry run it names.
    private static Func<AInflection> Creator(Candidate candidate, DryRun dry)
    {
        var registration = candidate.Registration;
        var parameters = candidate.Parameters.Value;
        var from = registration.ModuleType.GetCustomAttribute<StubbedWhenDryAttribute>(inherit: false)?.From
            ?? (registration.Role == VerbRole.Outlet ? DryRun.Outlets : DryRun.Off);
        if (dry == DryRun.Off || from == DryRun.Off || dry < from)
            return () => (AInflection)registration.Create(parameters);
        // One that can say what it would act on, as it would work it out, and check it, is asked (Q445, Q446).
        if (typeof(IDryTarget).IsAssignableFrom(registration.ModuleType))
            return () => DryRunStubs.For((IDryTarget)registration.Create(parameters));
        var target = TargetOf(parameters);
        return () => DryRunStubs.For(registration.ModuleType, target);
    }

    // What a stubbed module that can't say would have acted on, for a message: its main parameter, worked out for the
    // message, such as Run's script.
    private static Func<Message, string?> TargetOf(object? parameters)
    {
        var positional = parameters?.GetType().GetProperties().FirstOrDefault(p => p.IsDefined(typeof(PositionalAttribute)));
        var value = positional?.GetValue(parameters);
        return value switch
        {
            null => static _ => null,
            Computed<string> computed => computed.Evaluate,
            _ => _ => value.ToString(),
        };
    }

    // The source to run in place of a module, in a replay (Q435): the one given for its number, or, for an inlet none
    // stands in for, one that emits nothing, since a replay's input comes from the recording alone.
    private StandInSource? StandInFor(LoadNode node, int number, PipelineOptions options)
    {
        if (options.StandIns is not { } standIns)
            return null;
        if (standIns.TryGetValue(number, out var standIn))
            return standIn;
        if (node.Registration.Role != VerbRole.Inlet)
            return null;
        diagnostics.Warning($"{node.Label} doesn't run in a replay, since nothing was recorded from it: its messages come from the recording alone.", node.Syntax.VerbSpan);
        return new StandInSource(static () => new LeftOut());
    }

    // A stand-in, under the module's verb and name, so the pipeline reads as written. What it replays is untrusted
    // input, as a Listen's is, unless a signed recording from a daemon trusted here vouches for it as the module's own (Q436).
    private static ModuleInfo AddStandIn(PipelineBuilder builder, LoadNode node, StandInSource standIn)
    {
        var options = node.Options with
        {
            BufferSize = null,
            Bypass = false,
            Errors = ErrorDelivery.Include,
            AcceptExpired = false,
            HandlesType = null,
        };
        return builder.AddSource(
            node.Registration.Verb,
            new SourceSetup(standIn.Create) { Untrusted = !standIn.Vouched || node.Untrusted, Sensitivity = SensitivityLevels.Highest(node.Sensitivity, Sensitivity.Unmarked) },
            node.Syntax.Name,
            options,
            node.Registration.IsSource ? node.Registration.Inflection : null);
    }

    // What stands in for an inlet nothing was recorded from: it emits nothing.
    private sealed class LeftOut : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The most copies one Distribute makes of its branch (Q713).</summary>
    internal const int MostCopies = 256;

    /// <summary>The most modules Distribute's copies add to a pipeline, all its Distributes together (Q713).</summary>
    internal const int MostCopiedModules = 2048;

    // Distribute N copies the branch indented under it N times, side by side, before anything else sees it (Q53). The
    // count is checked before anything is copied, so a large one, perhaps typed a digit at a time in an editor that
    // loads the file at each keystroke, is a mistake rather than a wait (Q713).
    private static IReadOnlyList<ModuleSyntax> CopyDistributedBranches(IReadOnlyList<ModuleSyntax> modules, Diagnostics diagnostics)
    {
        static bool IsDistribute(ModuleSyntax m) => m.Verb == "Distribute" && m.Plugin is null;
        static bool Any(IEnumerable<ModuleSyntax> list) => list.Any(m => IsDistribute(m) || Any(m.Children));
        static int Count(IEnumerable<ModuleSyntax> list) => list.Sum(m => 1 + Count(m.Children));
        if (!Any(modules))
            return modules;
        var added = 0;
        return Copy(modules);

        List<ModuleSyntax> Copy(IReadOnlyList<ModuleSyntax> list)
        {
            var copied = new List<ModuleSyntax>();
            foreach (var module in list)
            {
                IEnumerable<ModuleSyntax> children = Copy(module.Children);
                if (IsDistribute(module) && module.Children.Count > 0)
                {
                    if (module.Positional is null || !OptionsBuilder.TryConstant(module.Positional, diagnostics, out var value) || OptionsBuilder.PositiveWholeNumber(value) is not (>= 2 and var copies))
                    {
                        diagnostics.Error("Distribute needs a whole number of copies, at least 2, written in the file, as in Distribute 4, so the loader can make them.", module.Positional?.Span ?? module.VerbSpan);
                        copies = 1;
                    }
                    var originals = children.ToList();
                    copies = Bounded(module, copies, Count(originals));
                    children = Enumerable.Range(0, copies).SelectMany(lane => lane == 0 ? originals : originals.Select(DeepCopy));
                }
                copied.Add(module.Copy(e => e, children));
            }
            return copied;
        }

        // The copies to make, or 1, having said why, if they'd be more than Distribute makes.
        int Bounded(ModuleSyntax distribute, int copies, int branch)
        {
            var span = distribute.Positional?.Span ?? distribute.VerbSpan;
            if (copies > MostCopies)
            {
                diagnostics.Error(string.Create(CultureInfo.InvariantCulture, $"Distribute makes at most {MostCopies} copies of its branch, not {copies:N0}. Each copy handles one message at a time, so more copies than can usefully work at once only cost memory and time to load."), span);
                return 1;
            }
            var adding = (copies - 1) * branch;
            if (added + adding > MostCopiedModules)
            {
                diagnostics.Error(string.Create(CultureInfo.InvariantCulture, $"These copies would add {adding:N0} modules, and Distribute adds at most {MostCopiedModules:N0} to a pipeline{(added > 0 ? $", {added:N0} of them already" : "")}. Make fewer copies, or a shorter branch, as by distributing only the slow part of it."), span);
                return 1;
            }
            added += adding;
            return copies;
        }

        static ModuleSyntax DeepCopy(ModuleSyntax module)
        {
            var copy = module.Copy(e => e, module.Children.Select(DeepCopy));
            copy.CopyOf = module.CopyOf ?? module;
            return copy;
        }
    }

    // What the templates read with fam counts as fam.X in a parameter does, for what Record and meep:// keep of a
    // message's family; one that reads it by a value could read any ancestor, so they keep them all, and say so (Q448).
    private void NoteTemplatesFam(TemplateCatalog templates)
    {
        _famNames.UnionWith(templates.FamNames);
        if (templates is not { FamByValueIn: { } template, FamByValueAt: { } span })
            return;
        _famNames.Add(ModuleContext.AnyFamName);
        // Only what keeps a family, or asks another daemon to, is changed by it.
        if (_ordered.Any(n => n.Registrations.Any(r => r.Verb == "Record" || r.Inflection == "Meep")))
            diagnostics.Warning($"{template} reads fam by a value, so it could read any of a message's ancestors: Record and meep:// keep the content of them all, as family=full does.", span);
    }

    // What fam.Name finds: a module with that name, or failing that, modules with that verb or inflection and no name
    // of their own (Q74), or, in a pipeline whose messages bring their family from another, a module of that one.
    private FamTarget? FamTarget(string name)
    {
        var matches = _ordered
            .Where(n => n.Syntax.Name == name)
            .Select(n => n.Registrations)
            .ToList();
        if (matches.Count == 0)
        {
            matches = _ordered
                .Where(n => n.Syntax.Name is null)
                .Select(n => n.Syntax.Verb == name || n.Registration.Verb == name
                    ? n.Registrations
                    : [.. n.Registrations.Where(r => r.Inflection == name)])
                .Where(registrations => registrations.Count > 0)
                .ToList();
        }
        if (matches.Count == 0)
        {
            // Below a Listen "meep://…" or a Replay, it may name a module of the pipeline the messages came from.
            return _ordered.Any(n => n.Registrations.Any(r => r.BringsFamily)) ? new FamTarget(Type: null) : null;
        }
        var emitted = matches.SelectMany(registrations => registrations).SelectMany(r => r.Emits).Distinct().ToList();
        return new FamTarget(emitted.Count == 1 ? emitted[0] : null);
    }
}
