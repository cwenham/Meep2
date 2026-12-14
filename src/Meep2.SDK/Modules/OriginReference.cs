using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// A parameter naming the module whose messages are gathered back, as <c>Batch by fam.Chat</c> names <c>Chat</c>: what
/// came from each of its messages, through any modules between, is gathered into one batch (gather.md). Written as
/// <c>fam.</c> and the module's name, or its name alone, and checked when the pipeline loads. Naming a module here
/// makes each message it emits count what's made from it, so the gathering module can tell when nothing more will come.
/// </summary>
public sealed class OriginReference
{
    private OriginReference(string module) => Module = module;

    /// <summary>The module's name.</summary>
    public string Module { get; }

    /// <summary>Names a module.</summary>
    public static OriginReference Named(string module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        return new(module);
    }

    /// <summary>The message the named module emitted that <paramref name="message"/> came from, or null if it didn't come from one.</summary>
    public Message? Of(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.EmittedBy?.IsCalled(Module) == true ? message : message.Fam[Module];
    }

    /// <summary>The module's name, as <c>fam.</c> and the name.</summary>
    public override string ToString() => "fam." + Module;
}
