using System.Globalization;
using Meep2.Codec.State;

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
    public static StateDetail Read(string folder, string pipeline, bool running, bool entries)
    {
        var saved = StateFolder.Read(folder);
        var containers = saved.Containers
            .OrderBy(c => c.Key.Number).ThenBy(c => c.Key.Inflection, StringComparer.Ordinal).ThenBy(c => c.Key.Name, StringComparer.Ordinal)
            .Select(c => new StateContainerDetail(c.Key.Number, c.Key.Verb, c.Key.Inflection, c.Key.Name, c.Value.Count, c.Value.Bytes, c.Value.Version, c.Value.Changed)
            {
                Shape = c.Value.Shape,
                Entries = entries ? [.. c.Value.DescribeJson(MessageJson.Write).Select(e => new StateEntryDetail(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", e.Value, e.Written))] : null,
            })
            .ToList();
        return new StateDetail(pipeline, folder, running, containers)
        {
            Snapshot = saved.Header?.Written,
            Notices = saved.Notices,
        };
    }

    /// <summary>
    /// Forgets a pipeline's state, or with <paramref name="module"/> one module's: its number, or a verb only one module
    /// has. Returns the containers forgotten, or none when the whole folder was cleared.
    /// </summary>
    /// <exception cref="StateFolderLockedException">Something has the folder open.</exception>
    /// <exception cref="DaemonException">The module isn't one with saved state, or the verb names more than one.</exception>
    public static IReadOnlyList<string> Clear(string folder, string? module)
    {
        if (module is null)
        {
            StateFolder.Clear(folder);
            return [];
        }
        var numbers = StateFolder.Read(folder).Containers.Keys
            .Where(id => int.TryParse(module, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? id.Number == number
                : string.Equals(id.Verb, module, StringComparison.OrdinalIgnoreCase))
            .Select(id => id.Number)
            .Distinct()
            .ToList();
        return numbers switch
        {
            [] => throw new DaemonException(404, $"No module {module} has saved state. meep state show lists those that do."),
            [var only] => [.. StateFolder.Forget(folder, id => id.Number == only).Select(id => id.ToString())],
            _ => throw new DaemonException(400, $"More than one module is {module}: say which by number, one of {string.Join(", ", numbers)}."),
        };
    }
}
