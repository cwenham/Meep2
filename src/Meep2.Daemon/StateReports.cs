using System.Globalization;
using Meep2.Codec.State;
using Meep2.SDK.Messages;

namespace Meep2.Daemon;

/// <summary>
/// Reads and clears pipelines' state folders for <c>meep state show</c> and <c>meep state clear</c>: in the daemon, and
/// in <c>meep</c> itself when no daemon is running.
/// </summary>
public static class StateReports
{
    /// <summary>What a pipeline's state folder holds, without opening it to write.</summary>
    /// <param name="folder">The pipeline's state folder.</param>
    /// <param name="pipeline">The pipeline's name.</param>
    /// <param name="running">Whether it's running now.</param>
    /// <param name="entries">Whether to list each container's entries too.</param>
    /// <param name="reveal">
    /// How sensitive a container may be and still have its entries listed (sensitivity.md, Q847). Both an entry's key and
    /// its value may be worked out from a message.
    /// </param>
    public static StateDetail Read(string folder, string pipeline, bool running, bool entries, Sensitivity reveal = Sensitivity.Unmarked)
    {
        var saved = StateFolder.Read(folder);
        List<StateContainerDetail> Describe(IReadOnlyDictionary<ContainerId, SavedContainer> containers) => containers
            .OrderBy(c => c.Key.Number).ThenBy(c => c.Key.Inflection, StringComparer.Ordinal).ThenBy(c => c.Key.Name, StringComparer.Ordinal)
            .Select(c => new StateContainerDetail(c.Key.Number, c.Key.Verb, c.Key.Inflection, c.Key.Name, c.Value.Count, c.Value.Bytes, c.Value.Version, c.Value.Changed)
            {
                Shape = c.Value.Shape,
                Sensitivity = c.Value.Sensitivity > Sensitivity.Unmarked ? SensitivityLevels.NameOf(c.Value.Sensitivity) : null,
                Hidden = entries && !SensitivityLevels.IsShown(c.Value.Sensitivity, reveal) ? true : null,
                Entries = entries && SensitivityLevels.IsShown(c.Value.Sensitivity, reveal) ? [.. c.Value.DescribeJson((writer, message) => MessageJson.Write(writer, message, reveal)).Select(e => new StateEntryDetail(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", e.Value, e.Written))] : null,
            })
            .ToList();
        return new StateDetail(pipeline, folder, running, Describe(saved.Containers))
        {
            SetAside = [.. saved.Aside.Groups.Select(g => new SetAsideDetail(g.Origin.Since, g.Origin.Until, Describe(g.Containers)))],
            Snapshot = saved.Header?.Written,
            Notices = saved.Notices,
        };
    }

    /// <summary>
    /// Forgets a pipeline's state, or with <paramref name="module"/> one module's: its number, or a verb only one module
    /// has, or with <paramref name="removed"/> only what was set aside from modules taken out of it (Q796). Returns the
    /// containers forgotten, or none when the whole folder was cleared.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Something has the folder open.</exception>
    /// <exception cref="DaemonException">The module isn't one with saved state, or the verb names more than one.</exception>
    public static IReadOnlyList<string> Clear(string folder, string? module, bool removed = false)
    {
        if (removed)
        {
            if (module is not null)
                throw new DaemonException(400, "Clear one module's state or what was set aside from modules taken out, not both at once.");
            return StateFolder.ForgetSetAside(folder) is { Count: > 0 } gone
                ? [.. gone.Select(id => id.ToString())]
                : throw new DaemonException(404, "Nothing is set aside from modules taken out of it.");
        }
        if (module is null)
        {
            StateFolder.Clear(folder);
            return [];
        }
        bool IsIt(ContainerId id) => int.TryParse(module, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? id.Number == number
            : string.Equals(id.Verb, module, StringComparison.OrdinalIgnoreCase);
        var saved = StateFolder.Read(folder);
        var numbers = saved.Containers.Keys
            .Where(IsIt)
            .Select(id => id.Number)
            .Distinct()
            .ToList();
        return numbers switch
        {
            [] when saved.Aside.Groups.Any(g => g.Containers.Keys.Any(IsIt)) =>
                throw new DaemonException(404, $"Module {module} isn't in the pipeline now. What's kept from modules taken out of it is forgotten with --removed."),
            [] => throw new DaemonException(404, $"No module {module} has saved state. meep state show lists those that do."),
            [var only] => [.. StateFolder.Forget(folder, id => id.Number == only).Select(id => id.ToString())],
            _ => throw new DaemonException(400, $"More than one module is {module}: say which by number, one of {string.Join(", ", numbers)}."),
        };
    }

    /// <summary>
    /// A container's report with what the running pipeline knows of it: its kind, and for one that merges, how many
    /// daemons wrote to it, its tombstones, and how many of its keys this daemon owns (merging.md, Q601).
    /// </summary>
    public static StateContainerDetail WithLive(StateContainerDetail detail, IReadOnlyList<Meep2.Runtime.LiveContainer> live)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(live);
        var match = live.FirstOrDefault(l => l.Module == detail.Module && l.Verb == detail.Verb && l.Inflection == detail.Inflection && l.Container.Name == detail.Name);
        if (match is null)
            return detail;
        var container = match.Container;
        if (!match.Merges)
            return detail with { Kind = container.Kind };
        return detail with
        {
            Kind = container.Kind,
            Writers = container.Writers,
            Tombstones = container.Kind == "latest" ? container.Tombstones : null,
            OwnedHere = container.KeysNow().Count(key => match.Owners.Owns(key)),
        };
    }
}
