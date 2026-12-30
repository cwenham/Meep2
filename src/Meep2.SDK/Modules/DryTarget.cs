using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>
/// A verb a dry run stubs (<see cref="DryRun"/>) that can say what it would have acted on, worked out as it works it
/// out when it acts, and check the permissions it would check then (record-replay.md, Q445, Q446). Its stub asks it
/// for each message, so a Save says the file with <c>root=</c> and <c>~</c> applied, and a message that doesn't hold
/// <c>meep.files.write</c> for it is reported as refused. Without it, a stub names the verb's main parameter as
/// written, and checks only what the verb requires of every message.
/// </summary>
public interface IDryTarget
{
    /// <summary>
    /// What this module would do with <paramref name="message"/>, without doing it: what it would act on, and whether it,
    /// or the permissions it checks, would refuse. Nothing is sent, written or read.
    /// </summary>
    /// <exception cref="EvaluationException">Something in its parameters couldn't be worked out for the message.</exception>
    DryAction Dry(Message message, ModuleContext context);
}

/// <summary>What a module a dry run stubs would have done with a message (<see cref="IDryTarget"/>).</summary>
/// <param name="Target">What it would have acted on, as it would name it: a file's full path, or an address.</param>
public sealed record DryAction(string? Target)
{
    /// <summary>
    /// Why it would have been refused, as a message that doesn't hold a permission is, or a Save refuses a path outside
    /// its <c>root=</c>; or null if it would have gone ahead.
    /// </summary>
    public string? Refused { get; init; }

    /// <summary>
    /// What a module would act on, checked with <paramref name="demand"/>, which demands what the module would demand
    /// (<see cref="ModuleContext.DemandFile"/>, <see cref="ModuleContext.DemandEndpoint"/>,
    /// <see cref="ModuleContext.DemandClear(Message, Exit)"/>): refused, with why, if it throws
    /// <see cref="PermissionDeniedException"/> or <see cref="NotClearedException"/>.
    /// </summary>
    public static DryAction Demanding(string? target, Action demand)
    {
        ArgumentNullException.ThrowIfNull(demand);
        try
        {
            demand();
            return new DryAction(target);
        }
        catch (PermissionDeniedException denied)
        {
            return new DryAction(target) { Refused = denied.Reason };
        }
        catch (NotClearedException notCleared)
        {
            return new DryAction(target) { Refused = notCleared.Message };
        }
    }
}
