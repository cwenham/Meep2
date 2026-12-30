using Meep2.SDK.Library;
using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Compilation;

/// <summary>What names mean while compiling expressions.</summary>
internal sealed class CompileScope
{
    public static readonly CompileScope Empty = new(new Dictionary<string, ConstantValue>(), _ => null, _ => null, []);

    public CompileScope(
        IReadOnlyDictionary<string, ConstantValue> constants,
        Func<string, FamTarget?> fam,
        Func<string, Type?> messageType,
        IReadOnlyCollection<string> moduleNames,
        Func<string, string>? noMessageType = null)
    {
        Constants = constants;
        Fam = fam;
        MessageType = messageType;
        ModuleNames = moduleNames;
        NoMessageType = noMessageType ?? (name => $"There's no message type called {name}.");
    }

    /// <summary>Constants declared with <c>const</c>.</summary>
    public IReadOnlyDictionary<string, ConstantValue> Constants { get; }

    /// <summary>What <c>fam.Name</c> refers to: null if there's no such module.</summary>
    public Func<string, FamTarget?> Fam { get; }

    /// <summary>Message types by name, for <c>is</c>.</summary>
    public Func<string, Type?> MessageType { get; }

    /// <summary>Names that <c>fam</c> can use, for suggestions.</summary>
    public IReadOnlyCollection<string> ModuleNames { get; }

    /// <summary>Why <see cref="MessageType"/> found nothing for a name, in words.</summary>
    public Func<string, string> NoMessageType { get; }

    /// <summary>
    /// Told each name an expression made in this scope reads with <c>fam.X</c>, as it's made: what Record and meep://
    /// keep the content of (Q428). That can't wait for the expression to be compiled, since it isn't for a type of
    /// message the loader doesn't know, as those from another daemon, and compiling stops at the first part that
    /// doesn't fit a type.
    /// </summary>
    public Action<string>? ReadsFam { get; init; }

    /// <summary>
    /// The name expressions give the value they're worked out for: <c>msg</c>, or <c>item</c> for Enumerate's
    /// <c>where=</c>, which is worked out for each of a book's items (library-expansion.md, Q717).
    /// </summary>
    public string MessageName { get; init; } = "msg";

    /// <summary>The sets of choices the pipeline declares (Q927).</summary>
    public DeclaredChoices Choices { get; init; } = DeclaredChoices.None;

    /// <summary>The day weeks start on, which days of the week are ordered from (Q929): Monday, unless <c>week-start</c> says.</summary>
    public DayOfWeek WeekStart { get; init; } = DayOfWeek.Monday;

    /// <summary>
    /// Finds a book in the library by name for <c>library["Book"]</c> (Q732), or null if there's none. Without it,
    /// <c>library</c> is an error.
    /// </summary>
    public Func<string, Book?>? Library { get; init; }

    /// <summary>The library's books' names, for suggestions.</summary>
    public IEnumerable<string> BookNames { get; init; } = [];

    /// <summary>The members of more sensitive ancestors that the line's <c>@expose</c> says its expressions may read (sensitivity.md, Q843).</summary>
    public Exposures Exposed { get; private init; } = Exposures.None;

    /// <summary>This scope, for the expressions on a line with an <c>@expose</c>.</summary>
    public CompileScope Exposing(Exposures exposed) => exposed.IsNone ? this : new(Constants, Fam, MessageType, ModuleNames, NoMessageType)
    {
        MessageName = MessageName,
        Library = Library,
        BookNames = BookNames,
        Choices = Choices,
        WeekStart = WeekStart,
        ReadsFam = ReadsFam,
        Exposed = exposed,
    };

    /// <summary>This scope, for a condition on each of a book's items, which it calls <c>item</c>.</summary>
    public CompileScope ForItems() => new(Constants, Fam, MessageType, ModuleNames, NoMessageType)
    {
        MessageName = "item",
        Library = Library,
        BookNames = BookNames,
        Choices = Choices,
        WeekStart = WeekStart,
    };
}
