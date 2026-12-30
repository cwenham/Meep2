using Meep2.SDK.Machines;
using Meep2.SDK.Messages;

namespace Meep2.Daemon;

/// <summary>
/// Lists state machines for <c>meep machines</c>: in the daemon, and in <c>meep</c> itself when no daemon is running.
/// </summary>
public static class MachineReports
{
    /// <summary>
    /// Each machine, by model and name. A machine is named from the messages that move it, so one that messages above
    /// <paramref name="reveal"/> have moved is listed without its name, after the others, where its place says nothing of
    /// the name either (sensitivity.md, Q854).
    /// </summary>
    /// <param name="machines">The machines, by model and name.</param>
    /// <param name="model">The model to list, or null for every one.</param>
    /// <param name="reveal">How sensitive the messages that moved a machine may be and still have it named.</param>
    public static IReadOnlyList<MachineDetail> Of(IEnumerable<KeyValuePair<MachineKey, MachineRecord>> machines, string? model, Sensitivity reveal)
    {
        ArgumentNullException.ThrowIfNull(machines);
        return
        [
            .. machines
                .Where(m => model is null || m.Key.Model == model)
                .Select(m => Describe(m.Key, m.Value, SensitivityLevels.IsShown(m.Value.Sensitivity, reveal)))
                .OrderBy(m => m.Model, StringComparer.Ordinal).ThenBy(m => m.Hidden == true)
                .ThenBy(m => m.Hidden == true ? m.Since : default),
        ];
    }

    private static MachineDetail Describe(MachineKey key, MachineRecord record, bool named) =>
        new(key.Model, named ? key.Name : "", record.Value, record.Version, record.Changed, record.Transition)
        {
            Sensitivity = record.Sensitivity > Sensitivity.Unmarked ? SensitivityLevels.NameOf(record.Sensitivity) : null,
            Hidden = named ? null : true,
        };
}
