namespace Meep2.SDK.Modules;

/// <summary>
/// Names the Meeplang verb a module class is an inflection of, such as <c>Fetch</c>.
/// </summary>
/// <remarks>
/// <para>The module class needs a public constructor that takes its parameters record, or none if it has no parameters.</para>
/// <para>
/// A verb can have several inflections, each a class of its own: <c>Fetch</c> has <c>HTTP</c> and <c>File</c>.
/// The runtime gives each message to the inflection with the most specific input type, and parameters can choose
/// between inflections too (see <see cref="IChosenByParameters{TParameters}"/>). In Meeplang, <c>Fetch.HTTP</c>
/// names one, as does the inflection's name alone when no other verb has an inflection of that name.
/// </para>
/// <para>A verb's inflections must agree on whether they're sources, and on whether they're passthrough modules.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class VerbAttribute(string name) : Attribute
{
    /// <summary>The verb's name in Meeplang.</summary>
    public string Name { get; } = name;

    /// <summary>The inflection's name, such as <c>HTTP</c>. Defaults to the class name.</summary>
    public string? Inflection { get; init; }

    /// <summary>
    /// Another name the verb answers to, such as <c>Authorize</c> for <c>Authorise</c>. A pipeline may write either,
    /// and tools and errors use the one written. Give it on every inflection of the verb.
    /// </summary>
    public string? Alias { get; init; }

    /// <summary>
    /// How the verb is written, for a verb whose inflections have different parameters, said when a line fits none
    /// of them equally well, rather than one inflection's complaints: written to follow the verb's name, as in "takes
    /// one of a JSONPath, split=, regex=, xpath= or csv=, so it knows how to read the text". Give it on any inflection.
    /// </summary>
    public string? Usage { get; init; }
}

/// <summary>
/// What a verb does with messages, in a word, so tools can show it without knowing every verb's name: a drawing of a
/// pipeline gives each role its own shape, for instance. Most verbs needn't say: a source's role is
/// <see cref="Source"/>, a module that routes messages to copies of a branch (<see cref="IRouteMessages"/>) is a
/// <see cref="Router"/>, and any other's is <see cref="Step"/>. Declare another with <see cref="RoleAttribute"/>.
/// </summary>
public enum VerbRole
{
    /// <summary>
    /// Anything else: takes messages in and does something with them, such as fetching, reshaping, combining or
    /// classifying them. The role of a module that handles messages, unless it routes them or declares another.
    /// </summary>
    Step = 0,

    /// <summary>A source that makes messages itself, as Interval and Read do. The role of any source that doesn't declare <see cref="Inlet"/>.</summary>
    Source,

    /// <summary>A source whose messages come in from outside the pipeline, as Listen's do from the network. Declared.</summary>
    Inlet,

    /// <summary>Passes on some of the messages it receives, unchanged, and drops the rest, as Where does. Declared.</summary>
    Filter,

    /// <summary>Sends messages out of the pipeline, as Send, Save and WriteLine do. Declared.</summary>
    Outlet,

    /// <summary>
    /// Receives another module's messages without being indented under it, as Tap does, so a drawing can show it as
    /// a wire from that module. Declared.
    /// </summary>
    Tap,

    /// <summary>
    /// Spreads messages over copies of the branch beneath it, as Distribute does. The role of a module that
    /// implements <see cref="IRouteMessages"/>, and only of one that does.
    /// </summary>
    Router,
}

/// <summary>
/// Declares a verb's <see cref="VerbRole"/>, when what the class already says doesn't give it: <c>[Role(VerbRole.Inlet)]</c>
/// on a source that receives messages from outside, <c>[Role(VerbRole.Outlet)]</c> on a module that sends messages out
/// of the pipeline, or <c>[Role(VerbRole.Filter)]</c> on a module that passes on only some of its messages. Put it beside <see cref="VerbAttribute"/>, on every inflection of the verb, since a verb's
/// inflections must agree on their role.
/// </summary>
/// <remarks>
/// <see cref="VerbRole.Source"/> and <see cref="VerbRole.Inlet"/> are for sources only, and the other roles for
/// modules that handle messages. <see cref="VerbRole.Filter"/> also needs <see cref="EmitsInputAttribute"/>, since
/// a filter passes on what it receives, and <see cref="VerbRole.Router"/> needs <see cref="IRouteMessages"/>.
/// </remarks>
/// <param name="role">The verb's role.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RoleAttribute(VerbRole role) : Attribute
{
    /// <summary>The verb's role.</summary>
    public VerbRole Role { get; } = role;
}

/// <summary>
/// Declares that an inflection brings in text from outside the pipeline, written by people its author doesn't vouch
/// for, as a web request, a fetched page or a server's reply are. What it makes, and everything made from that, is
/// trusted with nothing of what was verified before it, the pipeline's own permissions included: it can trigger what
/// the pipeline wrote in full, such as a <c>Save</c> to a file named in full, but can't choose a file, a host or a
/// script's call, or pass a gate, unless the line's <c>@trust</c> lists what to trust it with, or is <c>@trust=all</c>
/// (lineage-holds.md, Q368 and Q372). A credential verified below it, as by <c>Verify</c>, counts in full, so a person
/// can vouch for the text again.
/// </summary>
/// <remarks>
/// Put it on each inflection that brings text in, not on the verb: Fetch.HTTP has it and Fetch.File doesn't. It
/// narrows what the inflection makes, errors included, and not the messages it passes on as they are.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class UntrustedAttribute : Attribute;

/// <summary>
/// Declares that an inflection follows instructions in the text it's given, as one that asks a language model does, so
/// whoever wrote the text has a say in what it makes (sensitivity.md, Q856). Text from outside can then talk it into
/// putting something sensitive that it was given too into what it makes, whatever the pipeline's author told it. So the
/// loader warns where text from outside and sensitive messages both reach it, and a line below it sends off the machine.
/// </summary>
/// <remarks>
/// It's usually <see cref="UntrustedAttribute"/> too, as what a model answers is written by nobody the author vouches for.
/// A verb that reads text by rules, such as Extract or Classify, follows no instructions in it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class FollowsInstructionsAttribute : Attribute;

/// <summary>
/// Declares that an inflection asks for a key of its own (<see cref="ModuleContext.OwnKeyAsync"/>), so a host opens the
/// vault, if there is one, before the pipeline starts, and any passphrase is asked for before its output begins. A vault
/// that can't be opened doesn't stop the pipeline, since the module says what it does without the key.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class UsesOwnKeyAttribute : Attribute;

/// <summary>
/// Declares how sensitive what an inflection makes is by its own nature, before counting what it's made from
/// (sensitivity.md, Q840): <c>[Sensitivity(Sensitivity.Compromising)]</c> on a plugin that reads a mailbox, or
/// <c>[Sensitivity(Sensitivity.Benign)]</c> on one that adds nothing of its own, so that what it makes is exactly as
/// sensitive as what it was made from. A line's <c>@sensitivity</c> can only raise it.
/// </summary>
/// <remarks>
/// Without it, nobody has said, so what the inflection makes is at least <see cref="Messages.Sensitivity.Unmarked"/>,
/// even when it's made from something benign. Don't declare <see cref="Messages.Sensitivity.Benign"/> on an inflection
/// that brings in something its messages don't have, such as a file, a page or a row.
/// </remarks>
/// <param name="level">The level.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SensitivityAttribute(Messages.Sensitivity level) : Attribute
{
    /// <summary>The level.</summary>
    public Messages.Sensitivity Level { get; } = level;

    /// <summary>What a module's class declares, or <see cref="Messages.Sensitivity.Unmarked"/> if it declares nothing.</summary>
    public static Messages.Sensitivity Of(Type moduleType)
    {
        ArgumentNullException.ThrowIfNull(moduleType);
        return ((SensitivityAttribute?)GetCustomAttribute(moduleType, typeof(SensitivityAttribute), inherit: false))?.Level ?? Messages.Sensitivity.Unmarked;
    }
}

/// <summary>
/// Marks an inflection whose messages arrive with ancestors made in another pipeline, as <c>Listen "meep://…"</c> and
/// <c>Replay</c> do, so <c>fam.X</c> below it may name a module of that pipeline, not this one. Such a name is checked
/// only as the pipeline runs: until a message with an ancestor of that name arrives, <c>fam.X</c> finds nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class BringsFamilyAttribute : Attribute;

/// <summary>
/// Marks a source whose messages the modules below it never drop, as <c>Replay</c>'s: their buffers hold what comes
/// when they're full, rather than dropping the oldest, and each module above them waits for room before it takes
/// another message (record-replay.md, Q447). A replay that lost messages wouldn't be a faithful one. A module fed by
/// such a source and a live one too holds everything that comes, from either.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LosslessAttribute : Attribute;

/// <summary>
/// Marks a verb that waits for the passthrough modules above it, such as <c>Send</c>, to finish with each message, as
/// <c>Confirm</c> does (Q685). The loader asks the runtime to give each message that passes through those modules a
/// <see cref="SendReceipt"/>, which this verb reads with <see cref="ModuleContext.ReceiptsFor"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WaitsForSendsAttribute : Attribute;

/// <summary>
/// A source's parameters that can ask for what <see cref="LosslessAttribute"/> gives always: when <see cref="Lossless"/>
/// is true, the modules below the source never drop its messages. A meep:// Listen takes <c>lossless=true</c> this way
/// (meep-transport.md, Q468): a Listen runs for good, so it's left to the pipeline's author, who can see whether anything
/// else feeds the same modules.
/// </summary>
public interface ILosslessParameters
{
    /// <summary>Whether the modules below never drop.</summary>
    bool Lossless { get; }
}

/// <summary>
/// Marks the parameter written straight after the verb, without a name: the URL in <c>Fetch "https://…"</c>.
/// A parameters record can have at most one.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PositionalAttribute : Attribute;

/// <summary>
/// Marks a parameter that names a file or folder the module reads or writes, as Save's path and its <c>root=</c> do. A
/// path written in full in the pipeline, or the folder its fixed start names before a <c>{…}</c> hole or a wildcard,
/// is refused when the pipeline loads if it's in Meep's own folder, which no pipeline may read or write, whatever it
/// holds, except its <c>trees</c> folder (Q753). The module still checks each file it opens with
/// <see cref="ModuleContext.DemandFile"/>, which refuses the rest when it runs. The parameter is text, or a
/// <see cref="Computed{T}"/> of text; a URL with a scheme other than <c>file</c> isn't a path, so it's left alone.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class FilePathAttribute : Attribute
{
    /// <summary>
    /// The name of another parameter, a folder, that a relative path starts from, as <c>Root</c> for Save's path; or
    /// null for the current folder.
    /// </summary>
    public string? RelativeTo { get; init; }
}

/// <summary>
/// Declares a message type a module emits, so the loader can check expressions against it.
/// Errors don't need declaring: any module can emit them.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class EmitsAttribute(Type messageType) : Attribute
{
    /// <summary>The message type.</summary>
    public Type MessageType { get; } = messageType;

    /// <summary>
    /// The name of a <c>bool</c> parameter that turns these messages on, as <c>connections=true</c> does for
    /// Listen.TCP's connection messages. Without it, the module may always emit them.
    /// </summary>
    public string? When { get; init; }
}

/// <summary>
/// Marks a parameter worked out only for errors, such as <c>error-reply</c> on a Send that replies. When a parameters record has
/// one, its other parameters worked out per message are only for messages that aren't errors. So an expression
/// written for one kind doesn't keep the other kind out of the module, as it otherwise would (Q69).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ForErrorsAttribute : Attribute;

/// <summary>
/// Marks a parameter worked out per message that a message needn't have a value for, such as <c>add</c> on a
/// <c>Watch</c> that takes messages (changed.md, Q792). Members it reads that aren't there give null, as if written with
/// <c>?.</c>, and a message whose type it doesn't fit still goes into the module, which checks
/// <see cref="Computed{T}.AppliesTo"/> before <see cref="Computed{T}.Evaluate"/>. It must still fit some type that can
/// reach the module, so a mistyped name is reported when the pipeline loads.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class WhenGivenAttribute : Attribute;

/// <summary>
/// Marks a filter's condition, such as <c>Where</c>'s. A message whose type the condition doesn't fit goes into the
/// module and is dropped, as one the condition is false for, instead of skipping the module, so a filter only lets
/// through what passes it (Q362). The module drops it by checking <see cref="Computed{T}.AppliesTo"/> before
/// <see cref="Computed{T}.Evaluate"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class FilterConditionAttribute : Attribute;

/// <summary>
/// Declares that a module passes on messages it receives, as a filter does, so its output has the same types as
/// its input.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EmitsInputAttribute : Attribute;

/// <summary>
/// Declares that an inflection's <see cref="IChosenByParameters{TParameters}.WhyNot"/> looks at each message, not only
/// at the parameters, so it's asked for every message rather than once when the pipeline loads. Verify uses it: its
/// inflections take a credential, a certificate or a permission, whether the message is one or <c>from=</c> reads one
/// from it, so neither the message's type nor the parameters alone can choose.
/// </summary>
/// <remarks>
/// The inflections of such a verb usually all take <see cref="Messages.Message"/>, and between them take every
/// message, so that one of them always accepts it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ChosenForEachMessageAttribute : Attribute;

/// <summary>
/// A parameter that names another module in the pipeline, as <c>Tap Schedule</c> does. The loader connects the
/// named module to this one, so everything it emits arrives here.
/// </summary>
/// <param name="Name">The module's name.</param>
public sealed record ModuleReference(string Name);

/// <summary>
/// Adds a book to the library that Enumerate reads from and expressions look up, as in <c>Enumerate "Countries"</c> or
/// <c>library["Countries"][0]</c>. Put it on a public static property or field whose type is one of:
/// <list type="bullet">
/// <item>an <see cref="IReadOnlyList{T}"/> of strings, one item of plain text to each entry;</item>
/// <item>an <see cref="IReadOnlyList{T}"/> of a record derived from <see cref="Library.BookItem"/>, whose public properties
/// are the items' fields (library-expansion.md, Q714);</item>
/// <item>a <see cref="Library.Book"/>, such as a <see cref="Library.ListBook{T}"/> or a book of your own that generates its
/// items, whose <see cref="Library.Book.Name"/> must be the name given here.</item>
/// </list>
/// </summary>
/// <remarks>
/// A plugin's books join the others, and can also be reached by the plugin's name, as in <c>"Transit.Stops"</c>. The
/// member is read when a pipeline names the book, not when the plugin loads, so a large book can load itself lazily.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = false)]
public sealed class LibraryBookAttribute(string name) : Attribute
{
    /// <summary>The book's name, such as <c>Countries</c>.</summary>
    public string Name { get; } = name;
}


/// <summary>
/// Says whether a verb's state can merge with the same verb's on other daemons, in a pipeline that says
/// <c>merge = on</c> (merging.md, Q598). A verb that says <c>[StateMerges(false)]</c>, such as <c>Batch</c> or
/// <c>Interval</c>, is refused in a merged pipeline unless it's given <c>@state=local</c> or <c>@state=none</c>.
/// Verbs that don't say are taken to merge what can, and keep the rest on each daemon.
/// </summary>
/// <remarks>A verb whose parameters decide it says so on them instead, with <see cref="IStateMergesByParameters"/>.</remarks>
/// <param name="merges">Whether its state merges.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class StateMergesAttribute(bool merges) : Attribute
{
    /// <summary>Whether its state merges.</summary>
    public bool Merges { get; } = merges;
}

/// <summary>
/// For parameters that decide whether a verb keeps state that can't merge with other daemons', as
/// <see cref="StateMergesAttribute"/> says for one that always does: <c>Watch</c> remembers its files only with
/// <c>existing=changed</c> (changed.md, Q706).
/// </summary>
public interface IStateMergesByParameters
{
    /// <summary>Whether, with these parameters, its state merges, or it keeps none.</summary>
    bool StateMerges { get; }
}

/// <summary>
/// Says an inflection keeps its state under another inflection's name, so a module that turns from one into the other
/// when the pipeline is edited keeps what it remembers: <c>Watch</c> does as it starts or stops taking messages
/// (changed.md, Q791). Both must keep the same things under the same names.
/// </summary>
/// <param name="inflection">The other inflection of the verb.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class KeepsStateAsAttribute(string inflection) : Attribute
{
    /// <summary>The inflection whose name its state is kept under.</summary>
    public string Inflection { get; } = inflection;
}
