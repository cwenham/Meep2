using Meep2.SDK.Modules;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Codec.State;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Security;

namespace Meep2.Meeplang.Loading;

/// <summary>
/// Works out the values a pipeline fixes when it loads: its constants, its settings with the <c>defaults</c> block
/// applied, each module's options from its modifiers, and each module's error policy.
/// </summary>
/// <param name="syntax">The pipeline.</param>
/// <param name="diagnostics">Where mistakes are reported.</param>
internal sealed class OptionsBuilder(PipelineSyntax syntax, Diagnostics diagnostics)
{
    private static readonly string[] s_defaults = ["buffer", "expires", "on-error", "keep-finished", "script-timeout", "script-memory", "key-limit", "state-flush", "state-snapshot", "state-memory", "state-damaged", "state-keep-removed", "standby", "standby-grace", "merge", "merge-tombstones", "database", "week-start", "reveal", "sensitive-databases", "sensitive-files"];
    private static readonly string[] s_modifiers = ["buffer", "bypass", "errors", "no-errors", "expires", "accept-expired", "on-error", "permission", "proof", "trust", "sensitivity", "lower", "expose", "clear", "state"];

    /// <summary>The sets of choices the pipeline declares, included files' first.</summary>
    public DeclaredChoices Choices()
    {
        var sets = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var declared in syntax.Included.SelectMany(i => i.Choices).Concat(syntax.Choices))
        {
            if (declared.Name is "msg" or "fam" or "library" or "item")
                diagnostics.Error($"{declared.Name} is reserved, so it can't be a set of choices' name.", declared.NameSpan);
            else if (!sets.TryAdd(declared.Name, DeclaredChoices.Make(declared)))
                diagnostics.Error($"There's already a set of choices called {declared.Name}.", declared.NameSpan);
        }
        return new DeclaredChoices(sets);
    }

    /// <summary>The pipeline's constants, included files' first, so the pipeline's own can't be redeclared by them unnoticed.</summary>
    /// <param name="choices">The sets of choices a constant can name one of, as in <c>const Ready = Stage.final</c>.</param>
    public Dictionary<string, ConstantValue> Constants(DeclaredChoices choices)
    {
        var constants = new Dictionary<string, ConstantValue>(StringComparer.Ordinal);
        var scope = new CompileScope(constants, _ => null, _ => null, []) { Choices = choices };
        foreach (var constant in syntax.Included.SelectMany(i => i.Constants).Concat(syntax.Constants))
        {
            if (constant.Name is "msg" or "fam" or "library")
            {
                diagnostics.Error($"{constant.Name} is reserved, so it can't be a constant's name.", constant.NameSpan);
                continue;
            }
            if (constants.ContainsKey(constant.Name))
            {
                diagnostics.Error($"There's already a constant called {constant.Name}.", constant.NameSpan);
                continue;
            }
            if (choices.TryGet(constant.Name, out _))
            {
                diagnostics.Error($"There's already a set of choices called {constant.Name}.", constant.NameSpan);
                continue;
            }
            try
            {
                constants[constant.Name] = ExpressionCompiler.Evaluate(constant.Value, scope);
            }
            catch (BindException exception)
            {
                diagnostics.Error(exception.Message, exception.Span);
            }
        }
        return constants;
    }

    /// <summary><paramref name="options"/> with the pipeline's <c>defaults</c> block applied.</summary>
    public PipelineOptions WithDefaults(PipelineOptions options)
    {
        foreach (var setting in syntax.Defaults)
            options = WithDefault(options, setting);
        if (syntax.Permissions.Count > 0)
            options = options with { Permissions = [.. syntax.Permissions.Select(p => p.Permission)] };
        if (syntax.Holds is { } holds)
            options = options with { Holds = [.. holds.SelectMany(h => h.Permissions)] };
        if (options.ScriptLimits.WhyNot(options.ScriptCeiling) is { } tooMuch
            && syntax.Defaults.LastOrDefault(s => s.Name is "script-timeout" or "script-memory") is { } asked)
        {
            diagnostics.Error(tooMuch, asked.Value.Span);
        }
        return options;
    }

    /// <summary>A script's time limit, a duration longer than zero, as <c>script-timeout</c> and <c>timeout=</c> take; or null, having said why.</summary>
    public static TimeSpan? ScriptTimeout(ExpressionSyntax value, Diagnostics diagnostics)
    {
        if (!TryConstant(value, diagnostics, out var result))
            return null;
        if (result is TimeSpan timeout && timeout > TimeSpan.Zero)
            return timeout;
        diagnostics.Error("A script's time limit is a duration longer than zero, as in 250ms or 2s.", value.Span);
        return null;
    }

    /// <summary>A script's memory limit in bytes, as <c>script-memory</c> and <c>memory=</c> take; or null, having said why.</summary>
    public static long? ScriptMemory(ExpressionSyntax value, Diagnostics diagnostics)
    {
        if (!TryConstant(value, diagnostics, out var result))
            return null;
        if (result is not null && Dynamic.TryConvert(result, typeof(long), out var converted) && converted is long bytes && bytes >= ScriptLimits.LeastMemory)
            return bytes;
        diagnostics.Error($"A script's memory limit is a number of bytes, at least {ScriptLimits.LeastMemory:N0} (1 MB), as in 32 * 1024 * 1024.", value.Span);
        return null;
    }

    /// <summary>
    /// The members of more sensitive ancestors a line's <c>@expose</c> says its expressions and templates may read, which
    /// they're given as they're compiled, so it's worked out before they are.
    /// </summary>
    /// <param name="module">The line.</param>
    /// <param name="scope">What names mean on it, to check that each member is one there is.</param>
    public Exposures Exposed(ModuleSyntax module, CompileScope scope)
    {
        var members = new List<IReadOnlyList<string>>();
        foreach (var modifier in module.Modifiers.Where(m => m.Name == "expose"))
            members.AddRange(ExposedNames.Read(modifier, scope, diagnostics));
        return members.Count == 0 ? Exposures.None : new Exposures(members);
    }

    /// <summary>A module's options, from its modifiers and from which message types its expressions fit.</summary>
    public NodeOptions For(LoadNode node)
    {
        var options = NodeOptions.Default;
        foreach (var modifier in node.Syntax.Modifiers)
        {
            if (node.Registration.IsSource && modifier.Name is "buffer" or "bypass" or "errors" or "no-errors" or "accept-expired")
                diagnostics.Error($"{node.Syntax.Verb} is a source, so @{modifier.Name} doesn't apply to it.", modifier.Span);
            else
                options = With(options, node, modifier);
        }
        options = WithScripts(options, node);
        if (options.Proofs.Count > 0 && options.Permissions.Count == 0 && node.Registration.RequiredPermissions.Count == 0
            && node.Syntax.Modifiers.FirstOrDefault(m => m.Name == "proof") is { } proof)
        {
            diagnostics.Error($"@proof says how a gate's credentials must be proven, but {node.Syntax.Verb} isn't a gate: give it @permission too.", proof.Span);
        }
        if (options.Trust is not null && OnlyPassesOn(node)
            && node.Syntax.Modifiers.FirstOrDefault(m => m.Name == "trust") is { } trust)
        {
            diagnostics.Error($"@trust narrows what the messages a module makes are trusted with, but {node.Syntax.Verb} only passes on the messages it receives, as they are, so it would narrow nothing. Put it on the module the text comes in by, such as the Listen or Fetch above.", trust.Span);
        }
        if (options.TrustAll && node.Syntax.Modifiers.LastOrDefault(m => m.Name == "trust") is { } all)
        {
            if (options.Trust is not null)
                diagnostics.Error("@trust=all trusts what comes in with everything verified before, so it can't be written with other @trust too.", all.Span);
            else if (!node.Untrusted)
                diagnostics.Error($"@trust=all trusts what a verb that brings in text from outside makes, such as Listen's or Fetch.HTTP's, with what was verified before it, but {node.Syntax.Verb}'s messages are trusted with it already, so it would do nothing.", all.Span);
        }
        if (options.Sensitivity != Sensitivity.Unmarked && OnlyPassesOn(node)
            && node.Syntax.Modifiers.LastOrDefault(m => m.Name == "sensitivity") is { } level)
        {
            diagnostics.Error($"@sensitivity says how sensitive the messages a module makes are, but {node.Syntax.Verb} only passes on the messages it receives, as they are. Put it on the module that makes them, or mark them on a line of their own, as in Mark {SensitivityLevels.NameOf(options.Sensitivity)}.", level.Span);
        }
        if (options.Lower != Sensitivity.Unmarked && node.Syntax.Modifiers.LastOrDefault(m => m.Name == "lower") is { } lower)
            CheckLowered(options, node, lower);
        return WithHandlesType(options, node);
    }

    // @lower is only for what a module makes itself, of what it can leave things out of (Q842).
    private void CheckLowered(NodeOptions options, LoadNode node, ModifierSyntax lower)
    {
        var verb = node.Syntax.Verb;
        if (options.Sensitivity != Sensitivity.Unmarked)
            diagnostics.Error($"@sensitivity says what {verb} makes is at least that sensitive, and @lower that it's at most that sensitive, so use one or the other.", lower.Span);
        else if (OnlyPassesOn(node))
            diagnostics.Error($"@lower says that what a module makes is less sensitive than what it's made from, but {verb} passes on the messages it receives with everything in them. Put it on a module that makes something of them, such as a Render or an Extract.", lower.Span);
        else if (Registrations(node).All(r => r.Emits.Count > 0 && !r.EmitsInput && r.Emits.All(HeldMessages.In)))
            diagnostics.Error($"What {verb} makes holds the messages it's made from, which are as sensitive as they were, so it can't be lowered. Put @lower on what's made from it, such as a Render.", lower.Span);
    }

    // A module that takes a script is gated on meep.scripts.run for its language, and on a named script's own
    // @permission and @proof, as if they were written on the module's line (scripts.md, gate 2).
    private static NodeOptions WithScripts(NodeOptions options, LoadNode node)
    {
        var uses = node.Candidates.SelectMany(c => c.Parameters.Scripts).ToList();
        if (uses.Count == 0)
            return options;
        return options with
        {
            Permissions = [.. options.Permissions.Union(uses.SelectMany(u => u.Permissions))],
            Proofs = [.. options.Proofs.Union(uses.SelectMany(u => u.Proofs))],
        };
    }

    /// <summary>
    /// Works out each module's error policy: its own @on-error over the policy of the module it's indented under, and
    /// at the left margin, the pipeline's.
    /// </summary>
    public static void ApplyErrorPolicies(IReadOnlyList<LoadNode> ordered, ErrorPolicy pipeline)
    {
        var policies = new Dictionary<LoadNode, ErrorPolicy>();
        foreach (var node in ordered)
        {
            // A module comes after the module it's indented under, so its policy is already known.
            var basis = node.Parent is { } parent ? policies[parent] : pipeline;
            var policy = node.OnError?.ApplyTo(basis) ?? basis;
            policies[node] = policy;
            if (!ReferenceEquals(policy, pipeline))
                node.Options = node.Options with { ErrorPolicy = policy };
        }
    }

    /// <summary>A whole number of at least 1, or null.</summary>
    public static int? PositiveWholeNumber(object? value) =>
        value is not null && Dynamic.TryConvert(value, typeof(int), out var whole) && whole is int size and > 0 ? size : null;

    /// <summary>Works out a value that's the same for every message. Returns false, having reported why, if it can't.</summary>
    public static bool TryConstant(ExpressionSyntax value, Diagnostics diagnostics, out object? result)
    {
        try
        {
            result = ExpressionCompiler.Evaluate(value, CompileScope.Empty).Value;
            return true;
        }
        catch (BindException exception)
        {
            diagnostics.Error(exception.Message, exception.Span);
            result = null;
            return false;
        }
    }

    private PipelineOptions WithDefault(PipelineOptions options, ArgumentSyntax setting)
    {
        switch (setting.Name)
        {
            case "buffer":
                if (TryConstant(setting.Value, diagnostics, out var value))
                {
                    if (PositiveWholeNumber(value) is { } size)
                        return options with { BufferSize = size };
                    diagnostics.Error("buffer needs a whole number of messages, at least 1.", setting.Value.Span);
                }
                return options;
            case "expires":
                return Lifetime(setting.Value, "expires = 5s") is { } lifetime
                    ? options with { Expires = lifetime == Timeout.InfiniteTimeSpan ? null : lifetime }
                    : options;
            case "on-error":
                return Policy(setting.Value, "on-error = log, stop-branch after 5 in 1s", forPipeline: true) is { } parts
                    ? options with { ErrorPolicy = parts.ApplyTo(options.ErrorPolicy) }
                    : options;
            case "keep-finished":
                return Lifetime(setting.Value, "keep-finished = 24h", allowZero: true) is { } keep
                    ? options with { KeepFinished = keep == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : keep }
                    : options;
            case "key-limit":
                if (TryConstant(setting.Value, diagnostics, out var keys))
                {
                    if (PositiveWholeNumber(keys) is { } most)
                        return options with { KeyLimit = most };
                    diagnostics.Error("key-limit needs a whole number of keys, at least 1.", setting.Value.Span);
                }
                return options;
            case "database":
                if (TryConstant(setting.Value, diagnostics, out var database))
                {
                    if (database is not string name)
                    {
                        diagnostics.Error("database needs a name in quotes, as in database = \"shop\".", setting.Value.Span);
                        return options;
                    }
                    try
                    {
                        return options with { Database = DatabaseNames.Check(name) };
                    }
                    catch (ArgumentException exception)
                    {
                        diagnostics.Error(exception.Message.Split(" (Parameter")[0], setting.Value.Span);
                    }
                }
                return options;
            case "state-flush":
                if (Lifetime(setting.Value, "state-flush = 5s") is { } flush && flush != Timeout.InfiniteTimeSpan)
                    return options.State is { } saved ? options with { State = saved with { Flush = flush } } : options;
                return options;
            case "week-start":
            {
                // A day's name, quoted or not (Q789).
                var day = syntax.TextOf(setting.Value.Span).Trim().Trim('"', '\'');
                if (!Compilation.Choices.TryRead(typeof(DayOfWeek), day, out var start))
                {
                    diagnostics.Error("week-start needs a day of the week, as in week-start = sunday.", setting.Value.Span);
                    return options;
                }
                return options with { WeekStart = (DayOfWeek)start };
            }
            case "reveal":
                if (LevelNames.ReadRevealed(syntax.TextOf(setting.Value.Span), out var whyNot) is { } revealed)
                    return options with { PipelineReveal = revealed };
                diagnostics.Error(whyNot, setting.Value.Span);
                return options;
            case "sensitive-databases" or "sensitive-files":
                return options with { Marks = options.Marks.And(PipelineMarks(setting, options.MeepFolder ?? "")) };
            case "state-damaged":
            {
                // A word, as written, quoted or not: carry-on would otherwise read as carry minus on.
                var written = syntax.TextOf(setting.Value.Span).Trim().Trim('"', '\'');
                StateDamaged? chosen = written.ToLowerInvariant() switch
                {
                    "carry-on" => StateDamaged.CarryOn,
                    "stop" => StateDamaged.Stop,
                    _ => null,
                };
                if (chosen is not { } when)
                {
                    diagnostics.Error("state-damaged needs carry-on or stop, as in state-damaged = stop.", setting.Value.Span);
                    return options;
                }
                return options.State is { } saved ? options with { State = saved with { Damaged = when } } : options;
            }
            case "state-keep-removed":
            {
                // none keeps none of it, where none for an expiry means it never expires.
                var removed = setting.Value is NameSyntax { Name: "none" } ? TimeSpan.Zero : Lifetime(setting.Value, "state-keep-removed = 30d", allowZero: true);
                return removed is { } time && options.State is { } saved ? options with { State = saved with { KeepRemoved = time } } : options;
            }
            case "state-snapshot" or "state-memory":
                if (TryConstant(setting.Value, diagnostics, out var amount))
                {
                    if (amount is not null && Dynamic.TryConvert(amount, typeof(long), out var converted) && converted is long bytes && bytes > 0)
                    {
                        if (options.State is not { } saved)
                            return options;
                        return setting.Name == "state-snapshot"
                            ? options with { State = saved with { SnapshotBytes = bytes } }
                            : options with { State = saved with { ModuleLimit = bytes } };
                    }
                    diagnostics.Error($"{setting.Name} needs a size in bytes, more than zero, as in {setting.Name} = 1MB.", setting.Value.Span);
                }
                return options;
            case "standby":
            {
                var written = syntax.TextOf(setting.Value.Span).Trim().Trim('"', '\'').ToLowerInvariant();
                bool? on = written switch
                {
                    "on" or "yes" or "true" => true,
                    "off" or "no" or "false" => false,
                    _ => null,
                };
                if (on is not { } standby)
                {
                    diagnostics.Error("standby needs on or off, as in standby = on.", setting.Value.Span);
                    return options;
                }
                return options with { Standby = standby };
            }
            case "merge":
            {
                var written = syntax.TextOf(setting.Value.Span).Trim().Trim('"', '\'').ToLowerInvariant();
                bool? on = written switch
                {
                    "on" or "yes" or "true" => true,
                    "off" or "no" or "false" => false,
                    _ => null,
                };
                if (on is not { } merge)
                {
                    diagnostics.Error("merge needs on or off, as in merge = on.", setting.Value.Span);
                    return options;
                }
                return options with { Merge = merge };
            }
            case "merge-tombstones":
                if (Lifetime(setting.Value, "merge-tombstones = 7d") is { } kept && kept != Timeout.InfiniteTimeSpan)
                    return options with { MergeTombstones = kept };
                return options;
            case "standby-grace":
                if (Lifetime(setting.Value, "standby-grace = 5s") is { } grace && grace != Timeout.InfiniteTimeSpan)
                    return options with { StandbyGrace = grace };
                return options;
            case "script-timeout":
                return ScriptTimeout(setting.Value, diagnostics) is { } timeout
                    ? options with { ScriptLimits = options.ScriptLimits with { Timeout = timeout } }
                    : options;
            case "script-memory":
                return ScriptMemory(setting.Value, diagnostics) is { } memory
                    ? options with { ScriptLimits = options.ScriptLimits with { Memory = memory } }
                    : options;
            default:
                diagnostics.Error($"There's no default called {setting.Name}." + Suggestions.For(setting.Name, s_defaults), setting.NameSpan);
                return options;
        }
    }

    // What the pipeline itself says of how sensitive some databases or files are, for it alone (Q841, Q937): a list, each a
    // level and then what's at that level, as in "compromising shop, classified ~/data/clinic.db".
    private Marks PipelineMarks(ArgumentSyntax setting, string meepFolder)
    {
        var databases = setting.Name == "sensitive-databases";
        var example = databases ? "sensitive-databases = \"compromising shop\"" : "sensitive-files = \"classified ~/Medical/**\"";
        if (!TryConstant(setting.Value, diagnostics, out var value))
            return Marks.None;
        var marks = new List<PlaceMark>();
        foreach (var each in (value as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (each.Split((char[]?)null, 2, StringSplitOptions.TrimEntries) is not [var name, { Length: > 0 } named])
            {
                diagnostics.Error($"{setting.Name} needs a level and then what's at that level, as in {example}. {each} has only one of them.", setting.Value.Span);
                continue;
            }
            if (LevelNames.ReadMarked(name, out var whyNot) is not { } level)
            {
                diagnostics.Error($"{setting.Name} starts each with its level, as in {example}. {whyNot}", setting.Value.Span);
                continue;
            }
            if (level == Sensitivity.Benign)
            {
                diagnostics.Error($"{setting.Name} is for what's sensitive, and benign says that it isn't. To keep anything else out of a place that's public, mark it for every pipeline with meep mark, or write @clear=benign on the line that writes there.", setting.Value.Span);
                continue;
            }
            try
            {
                var from = Directory.GetCurrentDirectory();
                marks.Add(databases ? PlaceMark.Database(named, level, meepFolder, from) : PlaceMark.Files(named, level, from));
            }
            catch (FormatException exception)
            {
                diagnostics.Error(exception.Message, setting.Value.Span);
            }
        }
        if (marks.Count == 0 && !diagnostics.HasErrors)
            diagnostics.Error($"{setting.Name} needs text that says what's sensitive, as in {example}.", setting.Value.Span);
        return new Marks(marks);
    }

    private NodeOptions With(NodeOptions options, LoadNode node, ModifierSyntax modifier)
    {
        switch (modifier.Name)
        {
            case "buffer":
                return Buffer(modifier) is { } size ? options with { BufferSize = size } : options;
            case "bypass":
                return options with { Bypass = true };
            case "state":
                switch (modifier.Value)
                {
                    case NameSyntax { Name: "none" }:
                        return options with { State = StateKeeping.None };
                    case NameSyntax { Name: "local" }:
                        return options with { State = StateKeeping.Local };
                    case NameSyntax { Name: "saved" }:
                        return options with { State = StateKeeping.Saved };
                    default:
                        diagnostics.Error("@state takes none (forget it on a restart), local (save it, but never send it to another daemon) or saved.", modifier.Span);
                        return options;
                }
            case "errors":
                return options with { Errors = ErrorDelivery.Only };
            case "no-errors":
                return options with { Errors = ErrorDelivery.Exclude };
            case "expires":
                if (modifier.Value is null)
                    diagnostics.Error("@expires needs a duration, as in @expires=5s, or none.", modifier.Span);
                else if (Lifetime(modifier.Value, "@expires=5s") is { } lifetime)
                    return options with { Expires = lifetime };
                return options;
            case "accept-expired":
                return options with { AcceptExpired = true };
            case "on-error":
                if (modifier.Value is null)
                    diagnostics.Error("@on-error needs an error policy in quotes, as in @on-error=\"stop-branch after 5 in 1s\".", modifier.Span);
                else
                    node.OnError = Policy(modifier.Value, "@on-error=\"stop-branch after 5 in 1s\"", forPipeline: false) ?? node.OnError;
                return options;
            case "permission":
                return Permission(modifier) is { } permission && !options.Permissions.Contains(permission)
                    ? options with { Permissions = [.. options.Permissions, permission] }
                    : options;
            case "proof":
                return Proofs(modifier) is { } proofs
                    ? options with { Proofs = [.. options.Proofs.Union(proofs)] }
                    : options;
            case "sensitivity":
                return Level(modifier) is { } level ? options with { Sensitivity = level } : options;
            case "lower":
                return Lowered(modifier) is { } lowered ? options with { Lower = lowered } : options;
            case "expose":
                return options; // read already, by Exposed
            case "clear":
                return Cleared(modifier) is { } cleared ? options with { Clear = Clearance.UpTo(cleared) } : options;
            case "trust":
                if (WritesAll(modifier))
                    return options with { TrustAll = true };
                return Trust(modifier) is { } trusted
                    ? options with { Trust = [.. (options.Trust ?? []).Union(trusted)] }
                    : options;
            default:
                diagnostics.Error($"There's no modifier called @{modifier.Name}." + Suggestions.For(modifier.Name, s_modifiers), modifier.Span);
                return options;
        }
    }

    // @sensitivity's level (Q838): one that says something, so not unmarked; or null, having reported why.
    private Sensitivity? Level(ModifierSyntax modifier)
    {
        if (modifier.Value is null)
        {
            diagnostics.Error("@sensitivity needs a level, as in @sensitivity=compromising.", modifier.Span);
            return null;
        }
        if (LevelNames.Read(syntax.TextOf(modifier.Value.Span), out var whyNot) is not { } level)
        {
            diagnostics.Error(whyNot, modifier.Value.Span);
            return null;
        }
        if (level != Sensitivity.Unmarked)
            return level;
        diagnostics.Error("Unmarked means nobody has said how sensitive a message is, so @sensitivity=unmarked says nothing. Leave it out, or give a level.", modifier.Value.Span);
        return null;
    }

    // @lower's level (Q842); or null, having reported why.
    private Sensitivity? Lowered(ModifierSyntax modifier)
    {
        if (modifier.Value is null)
        {
            diagnostics.Error("@lower needs the level of what the module makes, as in @lower=benign.", modifier.Span);
            return null;
        }
        if (LevelNames.ReadLowered(syntax.TextOf(modifier.Value.Span), out var whyNot) is { } level)
            return level;
        diagnostics.Error(whyNot, modifier.Value.Span);
        return null;
    }

    // @clear's level (Q849); or null, having reported why.
    private Sensitivity? Cleared(ModifierSyntax modifier)
    {
        if (modifier.Value is null)
        {
            diagnostics.Error("@clear needs the level of the most sensitive message that may leave here, as in @clear=compromising.", modifier.Span);
            return null;
        }
        if (LevelNames.ReadCleared(syntax.TextOf(modifier.Value.Span), out var whyNot) is { } level)
            return level;
        diagnostics.Error(whyNot, modifier.Value.Span);
        return null;
    }

    // @permission's name, as written (ReadNotes, meep.files.read) or in quotes, needed for a scope
    // ("meep.files.write:~/notes/**") or from a constant; or null, having reported why.
    private PermissionName? Permission(ModifierSyntax modifier)
    {
        const string Needs = "@permission needs a permission's name, as in @permission=ReadNotes, with a scope in quotes, as in @permission=\"meep.files.write:~/notes/**\".";
        if (modifier.Value is null)
        {
            diagnostics.Error(Needs, modifier.Span);
            return null;
        }
        var written = syntax.TextOf(modifier.Value.Span);
        if (PermissionName.TryParse(written, out var name))
            return name;
        if (!TryConstant(modifier.Value, diagnostics, out var value))
            return null;
        if (value is string text && PermissionName.TryParse(text, out name))
            return name;
        diagnostics.Error(value is string other ? $"{other} isn't a permission's name. " + Needs : Needs, modifier.Value.Span);
        return null;
    }

    /// <summary>What @trust takes, for its errors.</summary>
    public const string TrustNeeds = "@trust needs the permissions the messages this module makes are trusted with, to choose a target or pass a gate, of what was verified before them: none, a permission's name, as in @trust=meep.files.read, names in quotes separated by spaces, each with a scope if it has one, as in @trust=\"meep.files.write:~/inbox/** ReadNotes\", or all.";

    // @trust=all, written as a name or in quotes: what an inflection that brings in text from outside makes is trusted
    // with everything (Q368).
    private bool WritesAll(ModifierSyntax modifier) =>
        modifier.Value is NameSyntax { Name: "all" } || (modifier.Value is not null && syntax.TextOf(modifier.Value.Span).Trim() == "\"all\"");

    // @trust's permissions (lineage-holds.md, Q363): none, a name as written, or names in quotes or a constant,
    // separated by spaces, each perhaps scoped; or null, having reported why.
    private IReadOnlyList<PermissionName>? Trust(ModifierSyntax modifier)
    {
        if (modifier.Value is null)
        {
            diagnostics.Error(TrustNeeds, modifier.Span);
            return null;
        }
        if (modifier.Value is NameSyntax { Name: "none" })
            return [];
        var written = syntax.TextOf(modifier.Value.Span);
        string text;
        if (PermissionName.TryParse(written, out _))
        {
            text = written;
        }
        else
        {
            if (!TryConstant(modifier.Value, diagnostics, out var value))
                return null;
            if (value is not string constant)
            {
                diagnostics.Error(TrustNeeds, modifier.Value.Span);
                return null;
            }
            text = constant;
        }
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words is ["none"])
            return [];
        if (words.Length == 0)
        {
            diagnostics.Error(TrustNeeds, modifier.Value.Span);
            return null;
        }
        var trusted = new List<PermissionName>();
        foreach (var word in words)
        {
            if (word is "none" or "all")
            {
                diagnostics.Error($"@trust={word} can't list permissions too: write {word} on its own.", modifier.Value.Span);
                return null;
            }
            if (!PermissionName.TryParse(word, out var permission))
            {
                diagnostics.Error($"{word} isn't a permission's name. " + TrustNeeds, modifier.Value.Span);
                return null;
            }
            if (MeepPermissions.WhyNotKnown(permission) is { } unknown)
            {
                diagnostics.Error(unknown, modifier.Value.Span);
                return null;
            }
            if (!trusted.Contains(permission))
                trusted.Add(permission);
        }
        return trusted;
    }

    // Whether every inflection the module could use only passes on what it receives, as it is, making nothing of its
    // own, so @trust would narrow nothing (Q366): a passthrough or a module that emits its input, declaring nothing else.
    private static bool OnlyPassesOn(LoadNode node) => Registrations(node).All(r => r.OnlyPassesOn);

    // The inflections the module could use: those its parameters leave, once worked out, or else all of its verb's.
    private static IEnumerable<ModuleRegistration> Registrations(LoadNode node) =>
        node.Candidates.Count > 0 ? node.Candidates.Select(c => c.Registration) : node.Registrations;

    // @proof's kinds of proof (Q299): signed for any proof of possession, or request, connection or tls for one kind;
    // or null, having reported why.
    private Proof[]? Proofs(ModifierSyntax modifier)
    {
        if (modifier.Value is null)
        {
            diagnostics.Error(ProofNeeds, modifier.Span);
            return null;
        }
        var proofs = ProofsOf(syntax.TextOf(modifier.Value.Span).Trim('"'));
        if (proofs is null)
            diagnostics.Error(ProofNeeds, modifier.Value.Span);
        return proofs;
    }

    /// <summary>What @proof needs, for its errors.</summary>
    public const string ProofNeeds = "@proof needs the kind of proof a gate's credentials must have been verified with: signed (any proof that whoever presented them holds their key), request, connection, tls or pipeline (the pipeline's own credential), as in @proof=signed; or any, to accept a bearer credential where the verb would need proof.";

    /// <summary>The kinds of proof @proof's value names, or null if it names none.</summary>
    public static Proof[]? ProofsOf(string? text) => text switch
    {
            "signed" => [Proof.RequestSignature, Proof.Connection, Proof.Tls],
            "request" => [Proof.RequestSignature],
            "connection" => [Proof.Connection],
            "tls" => [Proof.Tls],
            "pipeline" => [Proof.Pipeline],
            "any" => Enum.GetValues<Proof>(),
            _ => null,
        };

    // @buffer's size, or null, having reported why.
    private int? Buffer(ModifierSyntax modifier)
    {
        const string Needs = "@buffer needs a whole number of messages, at least 1, as in @buffer=1000.";
        if (modifier.Value is null)
        {
            diagnostics.Error(Needs, modifier.Span);
            return null;
        }
        if (!TryConstant(modifier.Value, diagnostics, out var value))
            return null;
        if (PositiveWholeNumber(value) is { } size)
            return size;
        diagnostics.Error(Needs, modifier.Span);
        return null;
    }

    // Messages an expression doesn't fit skip the module (Q69): a type goes in only if an inflection that takes it has
    // expressions that fit it.
    private static NodeOptions WithHandlesType(NodeOptions options, LoadNode node)
    {
        var candidates = node.Candidates;
        if (node.Registration.IsSource || !candidates.Any(c => c.Parameters.Computed.Count > 0))
            return options;
        return options with
        {
            HandlesType = type => candidates.Any(c => c.InputType.IsAssignableFrom(type) && c.Parameters.Computed.All(computed => computed.Fits(type))),
        };
    }

    // A duration, or none (Timeout.InfiniteTimeSpan): for expiry, none clears it; for keep-finished, it's zero.
    private TimeSpan? Lifetime(ExpressionSyntax value, string example, bool allowZero = false)
    {
        if (value is NameSyntax { Name: "none" })
            return Timeout.InfiniteTimeSpan;
        if (!TryConstant(value, diagnostics, out var result))
            return null;
        if (result is TimeSpan lifetime && (lifetime > TimeSpan.Zero || allowZero && lifetime == TimeSpan.Zero))
            return lifetime;
        diagnostics.Error(allowZero
            ? $"This needs a duration, as in {example}, or none."
            : $"Expiry needs a duration longer than zero, as in {example}, or none.", value.Span);
        return null;
    }

    // An error policy, whether it's written as it is (under defaults) or in quotes, or null, having reported why.
    private ErrorPolicyParts? Policy(ExpressionSyntax value, string example, bool forPipeline)
    {
        if (!TryConstant(value, diagnostics, out var result))
            return null;
        if (result is not string text)
        {
            diagnostics.Error($"on-error needs an error policy, as in {example}.", value.Span);
            return null;
        }
        var written = syntax.TextOf(value.Span);
        var quoted = written.Length > 0 && written[0] is '"' or '\'';
        return ErrorPolicyParser.Parse(text, quoted ? value.Span with { Column = value.Span.Column + 1 } : value.Span, forPipeline, diagnostics);
    }
}
