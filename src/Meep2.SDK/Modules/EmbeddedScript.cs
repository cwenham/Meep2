using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// A script embedded in a pipeline, compiled and sandboxed, for a verb that runs scripts to take as a parameter:
/// written under the parameter (<c>value = lua:</c>), on one line (<c>lua'…'</c>), or named and passed by name, as in
/// <c>value = Fahrenheit</c> or <c>value = Conversions.Fahrenheit</c>. A parameter of this type takes one.
/// </summary>
/// <remarks>
/// Whatever the verb, a module that takes a script is gated on <c>meep.scripts.run</c> for the script's language, as
/// in <c>meep.scripts.run:lua</c>, and on any <c>@permission</c> and <c>@proof</c> a named script carries: a message
/// that doesn't hold them is refused before the module sees it, so the verb doesn't check them itself.
/// </remarks>
public abstract class EmbeddedScript
{
    /// <summary>What it's called in errors: its name, or for one written under a parameter, the parameter's.</summary>
    public abstract string Name { get; }

    /// <summary>The language it's written in, such as <c>lua</c>.</summary>
    public abstract string Language { get; }

    /// <summary>
    /// Runs it for a message and gives back what it returned: null, a bool, a number, text, a list, a dictionary with
    /// text keys, or a value from the message itself.
    /// </summary>
    /// <param name="message">The message it's running for, whose permissions are what it may use.</param>
    /// <param name="context">
    /// The module's context, through which the script's own checks are made, such as reading a file; null for a run
    /// outside a pipeline, which can only compute.
    /// </param>
    /// <exception cref="Security.PermissionDeniedException">
    /// The script tried something its message, or its own <c>holds=</c>, doesn't allow, and didn't catch the refusal:
    /// let it go, and the runtime makes a <see cref="Security.PermissionDenied"/> of it.
    /// </exception>
    /// <exception cref="Exception">It raised an error, ran out of time or memory, or returned something that can't go in a message.</exception>
    public abstract object? Run(Message? message, ModuleContext? context);

    /// <summary>
    /// Runs it for a message, with one more value it reads as <c>state</c>, as a state machine's script reads where its
    /// machine is (change-check.md). Scripts keep nothing between runs (Q424), so what they need comes in this way.
    /// </summary>
    /// <exception cref="NotSupportedException">Its language can't be given a <c>state</c>.</exception>
    public virtual object? Run(Message? message, ModuleContext? context, object? state) =>
        state is null ? Run(message, context) : throw new NotSupportedException($"{Language} scripts can't read a state.");
}
