using Meep2.Meeplang.Syntax;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>A loaded pipeline as a builder, with the module each module line became and the classes that make it.</summary>
/// <param name="Builder">The pipeline, ready to build, or to change a running one into.</param>
/// <param name="Expanded">The file with its templates copied in: the modules that were built.</param>
/// <param name="Infos">Each module line's identity in the pipeline, by the module lines of <paramref name="Expanded"/>.</param>
/// <param name="Types">The classes each module line's inflections are made from.</param>
/// <param name="Modules">What the loader worked out about each module, in the order the pipeline numbers them.</param>
internal sealed record LoadedModules(
    PipelineBuilder Builder,
    PipelineSyntax Expanded,
    IReadOnlyDictionary<ModuleSyntax, ModuleInfo> Infos,
    IReadOnlyDictionary<ModuleSyntax, IReadOnlyList<Type>> Types,
    IReadOnlyList<LoadedModule> Modules)
{
    /// <summary>The template files it loaded, for watching them and noticing when one changes.</summary>
    public TemplateFiles Templates { get; init; } = TemplateFiles.None;
}

/// <summary>What the loader worked out about one module, for describing the pipeline as a graph.</summary>
/// <param name="Syntax">Its line, as built: a copy if a template or Distribute made it.</param>
/// <param name="Info">Its identity in the pipeline.</param>
/// <param name="Inflections">The inflections it can resolve to, in the order the verb tries them.</param>
/// <param name="Errors">Whether it receives errors: only errors for <c>@errors</c>.</param>
/// <param name="Upstream">The modules that feed it, in the order that numbers its inputs, without repeats.</param>
/// <param name="Outputs">
/// The message types it can emit or pass on, as far as the loader can tell. <see cref="Message"/> stands for a type
/// nobody declared. A source's leave out errors, though any module can emit them.
/// </param>
/// <param name="Parent">The module it's indented under, if any.</param>
internal sealed record LoadedModule(
    ModuleSyntax Syntax,
    ModuleInfo Info,
    IReadOnlyList<ModuleRegistration> Inflections,
    ErrorDelivery Errors,
    IReadOnlyList<ModuleSyntax> Upstream,
    IReadOnlySet<Type> Outputs,
    ModuleSyntax? Parent)
{
    /// <summary>
    /// The permissions a message needs to reach it: its <c>@permission</c> modifiers, then what its inflections require
    /// (<see cref="ModuleRegistration.RequiredPermissions"/>). Empty for a module that isn't gated.
    /// </summary>
    public IReadOnlyList<SDK.Security.PermissionName> Permissions { get; init; } = [];

    /// <summary>
    /// What the messages it makes are trusted with of what was verified before them (<c>@trust</c>), or null if it
    /// doesn't narrow it; empty for <c>@trust=none</c>, and for a verb that brings in text from outside, such as Listen, whose line
    /// doesn't say otherwise (Q368). Where its inflections differ, as a Fetch that may fetch a file or a web page, the
    /// narrowest.
    /// </summary>
    public IReadOnlyList<SDK.Security.PermissionName>? Trust { get; init; }

    /// <summary>Its parameters as bound, one for each kind of parameters its inflections take, for describing them (Q745).</summary>
    public IReadOnlyList<object> Parameters { get; init; } = [];

    /// <summary>How sensitive the messages at it can be, as far as the loader can tell (Q858).</summary>
    public ModuleLevels Levels { get; init; } = ModuleLevels.Unmarked;

    /// <summary>What the link from each module in <see cref="Upstream"/> can carry, in the same order (Q858).</summary>
    public IReadOnlyList<RouteLevel> Routes { get; init; } = [];
}

/// <summary>
/// The template files a pipeline loaded (render.md), and the folders where a name with holes could find one added
/// later, for reloading the pipeline when one changes; with a fingerprint of their text, so a module whose template
/// changed gets it, though its line didn't change.
/// </summary>
/// <param name="Files">The full path of each template file, partials included.</param>
/// <param name="Folders">Folders where a new template file would change what a name with holes reaches.</param>
/// <param name="Fingerprint">A hash of every template's name and text.</param>
public sealed record TemplateFiles(IReadOnlyList<string> Files, IReadOnlyList<string> Folders, string Fingerprint)
{
    /// <summary>For a pipeline that uses no template files.</summary>
    public static TemplateFiles None { get; } = new([], [], "");
}
