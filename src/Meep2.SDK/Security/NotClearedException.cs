using Meep2.SDK.Modules;

namespace Meep2.SDK.Security;

/// <summary>
/// Thrown by <see cref="ModuleContext.DemandClear(Messages.Message, Exit)"/> when a message is too sensitive to leave the
/// pipeline where a module would let it out. The runtime catches it and emits a <see cref="NotCleared"/> error about
/// the message, without counting it as the module failing, so a module needn't catch it.
/// </summary>
public sealed class NotClearedException : Exception
{
    /// <summary>Makes the exception.</summary>
    /// <param name="reason">Why, in words, which may name a place the message chose.</param>
    /// <param name="safeReason">The same, without anything the message chose.</param>
    public NotClearedException(string reason, string safeReason)
        : base(reason) => SafeReason = safeReason;

    /// <summary>Why, in words, without anything the message chose, so a log can say it whatever the message is.</summary>
    public string SafeReason { get; }
}
