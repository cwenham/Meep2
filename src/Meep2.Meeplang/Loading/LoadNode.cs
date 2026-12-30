using Meep2.Meeplang.Syntax;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>One module while a pipeline is being loaded.</summary>
internal sealed class LoadNode(ModuleSyntax syntax, IReadOnlyList<ModuleRegistration> registrations)
{
    public ModuleSyntax Syntax { get; } = syntax;

    /// <summary>The inflections the module's line could mean, before its parameters are filled in.</summary>
    public IReadOnlyList<ModuleRegistration> Registrations { get; } = registrations;

    /// <summary>The inflections its parameters fit, in the order the verb tries them.</summary>
    public List<Candidate> Candidates { get; } = [];

    /// <summary>
    /// The inflections the line doesn't fit, when it fits others, each with why: what to say if no message that reaches
    /// the module goes to those it does fit, as for a <c>Fetch</c> whose address was forgotten.
    /// </summary>
    public List<(ModuleRegistration Registration, Diagnostic Problem)> LeftOut { get; } = [];

    /// <summary>What every inflection of the module has in common: whether it's a source, or a passthrough module.</summary>
    public ModuleRegistration Registration => Registrations[0];

    public NodeOptions Options { get; set; } = NodeOptions.Default;

    /// <summary>
    /// Whether the modules below it never drop its messages: its verb is <see cref="LosslessAttribute"/>, or it's a source
    /// whose parameters ask for it (<see cref="ILosslessParameters"/>).
    /// </summary>
    public bool Lossless =>
        Registration.Lossless || Registration.IsSource && Candidates is [{ Parameters.Value: ILosslessParameters { Lossless: true } }, ..];

    /// <summary>Whether its state can merge with other daemons' (merging.md, Q598), by its verb and its parameters.</summary>
    public bool StateMerges =>
        Registrations.All(r => r.StateMerges) && !Candidates.Any(c => c.Parameters.Value is IStateMergesByParameters { StateMerges: false });

    /// <summary>
    /// Whether what it makes may be made from text from outside the pipeline (<see cref="Candidate.Untrusted"/>), going by
    /// the inflections its parameters leave, or else all of its verb's.
    /// </summary>
    public bool Untrusted => Candidates.Count > 0 ? Candidates.Any(c => c.Untrusted) : Registrations.Any(r => r.Untrusted);

    /// <summary>How sensitive what it makes is by its verb's nature: the highest among the inflections its parameters leave.</summary>
    public Sensitivity Sensitivity => Candidates.Count > 0 ? Candidates.Max(c => c.Sensitivity) : Registrations.Max(r => r.Sensitivity);

    /// <summary>The module this one is indented under, whose error policy it inherits.</summary>
    public LoadNode? Parent { get; set; }

    /// <summary>The parts of the error policy its <c>@on-error</c> sets.</summary>
    public ErrorPolicyParts? OnError { get; set; }

    public List<LoadNode> Upstream { get; } = [];

    public HashSet<Type> Inputs { get; } = [];

    public HashSet<Type> Outputs { get; } = [];

    /// <summary>How sensitive the messages at it can be, once <see cref="LevelFlow"/> has followed them.</summary>
    public ModuleLevels Levels { get; set; } = ModuleLevels.Unmarked;

    /// <summary>What the link from each module that feeds it can carry, once <see cref="LevelFlow"/> has followed the levels.</summary>
    public IReadOnlyDictionary<LoadNode, RouteLevel> Routes { get; set; } = new Dictionary<LoadNode, RouteLevel>();

    /// <summary>Modules named by its parameters, such as Tap's.</summary>
    public IReadOnlyList<(string Name, SourceSpan Span)> References => Candidates.Count > 0 ? Candidates[0].Parameters.References : [];

    /// <summary>Whether it gets messages without being indented under anything: a source, or a Tap.</summary>
    public bool HasOwnInput => Registration.IsSource || References.Count > 0;

    public string Label => Syntax.Name ?? Syntax.Verb;
}
