using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Security;

/// <summary>
/// The error a module emits when a message is too sensitive to leave the pipeline where it would let it out, as a
/// compromising message is for a <c>Send</c> to another machine whose line doesn't say <c>@clear=compromising</c>
/// (sensitivity.md, Q848). Nothing of it was written or sent. It follows the module's error policy, as other errors do,
/// and its parent is the message refused.
/// </summary>
/// <remarks>Only the runtime makes one. A copy made with <c>with</c> is allowed.</remarks>
public sealed record NotCleared : ErrorMessage
{
    /// <summary>Made by the runtime when a module may not let a message out.</summary>
    internal NotCleared(ModuleInfo gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        Gate = gate;
    }

    /// <summary>The module that refused the message.</summary>
    public ModuleInfo Gate { get; }

    /// <summary>Prints the error's identity and text, as an error does.</summary>
    protected override bool PrintMembers(StringBuilder builder) => base.PrintMembers(builder);
}
