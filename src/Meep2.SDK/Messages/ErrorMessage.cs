using System.Text;
using Meep2.SDK.Modules;
using Meep2.SDK.Tables;

namespace Meep2.SDK.Messages;

/// <summary>
/// Reports that something went wrong. The runtime emits one when a module throws, with the message it was handling
/// as the parent; modules can also emit their own.
/// </summary>
/// <remarks>
/// <para>
/// Errors travel downstream like other messages, but skip any module that doesn't take them, so they reach the
/// modules that do. Any module that accepts <see cref="Message"/> takes errors, unless the pipeline says otherwise.
/// </para>
/// <para>
/// An error is handled once a module takes it in and doesn't pass that same error on to a module after it. So the
/// last module in a branch handles any error it takes. Errors that reach the end of the pipeline unhandled go to the
/// error policy.
/// </para>
/// <para>
/// A module can also answer an error for whoever was waiting, as a Send replying to a request does
/// (<see cref="Modules.ModuleContext.Answered"/>). Its own taking of the error doesn't count as handling it then:
/// unless a module after it handles the error, the error policy logs it, but doesn't count it towards stopping the
/// pipeline (Q100). A module that leaves an error alone (<see cref="Modules.ModuleContext.LeftAlone"/>) doesn't handle
/// it either.
/// </para>
/// </remarks>
[Table("Errors")]
public record ErrorMessage : Message
{
    private const int HandledFlag = 1;

    /// <summary>What went wrong, in words.</summary>
    public required string Error { get; init; }

    /// <summary>
    /// What can be said of it wherever errors are shown, however sensitive the message it's about is, as in "The disk is
    /// full."; or empty, if the module that made it doesn't say. The log and traces leave out <see cref="Error"/> for a
    /// message that's delicate or above, as it may quote the message, and show this instead (sensitivity.md, Q845). So it
    /// must never quote the message, or anything worked out from it, such as a path.
    /// </summary>
    [NotStored]
    public string SafeText { get; init; } = "";

    /// <summary>The exception behind the error, if there was one.</summary>
    [NotStored]
    public Exception? Exception { get; init; }

    /// <summary>The module that answered the error for whoever was waiting, such as a Send replying to a request, or null.</summary>
    [NotStored]
    public ModuleInfo? AnsweredBy { get; internal set; }

    /// <summary>The module that last took the error and left it alone (<see cref="Modules.ModuleContext.LeftAlone"/>), or null.</summary>
    [NotStored]
    public ModuleInfo? LeftAloneBy { get; internal set; }

    internal bool IsHandled => (Volatile.Read(ref RuntimeFlags) & HandledFlag) != 0;

    internal void MarkHandled() => Interlocked.Or(ref RuntimeFlags, HandledFlag);

    /// <summary>Prints the error's identity and text, leaving out the exception's stack trace.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Error = ").Append(Error);
        return true;
    }
}
