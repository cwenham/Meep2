using Meep2.Codec.State;
using Meep2.Runtime.Internal;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime.State;

/// <summary>
/// Which of a pipeline's state may be copied to its other daemons, as it is with <c>standby = on</c> and
/// <c>merge = on</c>: not that of a module that says <c>@state=local</c> (standby.md, Q580), nor what's too sensitive for
/// the module's line to let out, from compromising up without <c>@clear</c> (sensitivity.md, Q854).
/// </summary>
/// <remarks>Used only while the store's flush is held.</remarks>
internal sealed class StateCopies(Pipeline pipeline)
{
    /// <summary>
    /// Why the daemons that follow must start again, without the state of a module that they've had some of; null when
    /// they needn't. What they have of it would be old by the time they took over.
    /// </summary>
    public string? Withdrawn { get; private set; }

    /// <summary>The followers have started again.</summary>
    public void Restarted() => Withdrawn = null;

    /// <summary>Whether a container's chunk may be sent.</summary>
    public bool Allow(StateChunkInfo chunk)
    {
        if (chunk.IsSetAside)
            return !chunk.IsLocal && WithoutClearing(chunk.Sensitivity); // its line is gone, so nothing can clear it
        if (chunk.Id.Number == SavedModuleState.SharedNumber)
            return true; // what's learned, which was cleared for the other daemons one message at a time (Q933)
        if (pipeline.Nodes.FirstOrDefault(n => n.Info.Number == chunk.Id.Number) is not { } node)
            return WithoutClearing(chunk.Sensitivity);
        if (node.Spec.Options.State == StateKeeping.Local || node.StateStaysHere)
            return false;
        if (pipeline.Clearing.WhyNot(node, node.Info, chunk.Sensitivity, Exit.OtherDaemons) is null)
            return true;
        if (node.KeepStateHere())
        {
            var level = SensitivityLevels.NameOf(chunk.Sensitivity);
            Withdrawn = $"{node.Info}'s state is no longer copied";
            pipeline.Notify($"{node.Info} has taken a {level} message, so its state is no longer copied to the group's other daemons, and one that takes over starts without it. If they may have it, write @clear={level} on its line{(chunk.Sensitivity == Sensitivity.Classified ? $", which needs {MeepPermissions.SensitivitySend}:{level}" : "")}. If not, @state=local says so.");
        }
        return false;
    }

    // Whether it's no more sensitive than what usually goes to another machine.
    private static bool WithoutClearing(Sensitivity level) => level < Sensitivity.Compromising;
}
