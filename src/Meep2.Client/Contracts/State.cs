namespace Meep2.Client;

/// <summary>A pipeline's saved state, as <c>meep state show</c> lists it (state-store.md), read from its files.</summary>
/// <param name="Pipeline">The pipeline's name.</param>
/// <param name="Folder">Its state folder.</param>
/// <param name="Running">Whether the daemon is running it now, in which case its changes of the last second may not be written yet.</param>
/// <param name="Containers">Each module's containers, by module number, then name.</param>
public sealed record StateDetail(string Pipeline, string Folder, bool Running, IReadOnlyList<StateContainerDetail> Containers)
{
    /// <summary>
    /// The state of modules taken out of the pipeline, kept in case they're put back (<c>state-keep-removed</c>, Q796),
    /// oldest first.
    /// </summary>
    public IReadOnlyList<SetAsideDetail> SetAside { get; init; } = [];

    /// <summary>When its newest snapshot was written, in UTC, or null if it has none.</summary>
    public DateTime? Snapshot { get; init; }

    /// <summary>What reading it found to say, such as a damaged file kept aside.</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>For a standby pipeline: whether it runs here or follows another member, and how far along (standby.md, Q582).</summary>
    public StandbyStatus? Standby { get; init; }

    /// <summary>For a merged pipeline running here: whom it merges with (merging.md, Q601).</summary>
    public MergeStatus? Merging { get; init; }
}

/// <summary>State set aside from modules taken out of a pipeline at one time.</summary>
/// <param name="Since">When they were taken out, in UTC.</param>
/// <param name="Until">When their state is forgotten, in UTC, unless they're put back.</param>
/// <param name="Containers">Their containers, by the numbers the modules had.</param>
public sealed record SetAsideDetail(DateTime Since, DateTime Until, IReadOnlyList<StateContainerDetail> Containers);

/// <summary>One container of a module's state.</summary>
/// <param name="Module">The module's number in the pipeline's text.</param>
/// <param name="Verb">Its verb.</param>
/// <param name="Inflection">Its inflection, if it has more than one.</param>
/// <param name="Name">The container's name, as the module opened it.</param>
/// <param name="Count">How many entries it holds.</param>
/// <param name="Bytes">What its entries take to write.</param>
/// <param name="Version">Its version, one more for each change written.</param>
/// <param name="Changed">When it last changed, in UTC.</param>
public sealed record StateContainerDetail(int Module, string Verb, string? Inflection, string Name, int Count, long Bytes, long Version, DateTime Changed)
{
    /// <summary>What decides whether its entries still fit the module's parameters, if it says.</summary>
    public string? Shape { get; init; }

    /// <summary>
    /// What kind of container it is, while the pipeline runs here: <c>map</c> or <c>value</c>, which stay on this
    /// daemon, or <c>counters</c> or <c>latest</c>, which merge (merging.md, Q601).
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>For one that merges: how many daemons have written to it.</summary>
    public int? Writers { get; init; }

    /// <summary>For latest values: how many removals it holds as tombstones (Q596).</summary>
    public int? Tombstones { get; init; }

    /// <summary>For one that merges, in a merged pipeline: how many of its keys this daemon owns (Q592).</summary>
    public int? OwnedHere { get; init; }

    /// <summary>
    /// How sensitive what it holds may be, by name, if any of what its module has taken was marked (sensitivity.md, Q951).
    /// </summary>
    public string? Sensitivity { get; init; }

    /// <summary>
    /// True if its entries were asked for and left out, as they're more sensitive than was asked to be revealed.
    /// </summary>
    public bool? Hidden { get; init; }

    /// <summary>Its entries, when asked for (<c>--json</c>).</summary>
    public IReadOnlyList<StateEntryDetail>? Entries { get; init; }
}

/// <summary>One entry of a container.</summary>
/// <param name="Key">Its key, as text.</param>
/// <param name="Value">
/// Its value as JSON: numbers, text, lists and fields as they are, times in UTC as ISO 8601, durations as Meeplang
/// writes them, bytes in base64, and each message it holds whole, as a tap shows messages.
/// </param>
/// <param name="Written">When it was written, in UTC.</param>
public sealed record StateEntryDetail(string Key, System.Text.Json.JsonElement Value, DateTime Written);

/// <summary>What <c>meep state clear</c> did.</summary>
/// <param name="Pipeline">The pipeline's name.</param>
/// <param name="Forgotten">The containers it forgot, as <c>Interval #2 tick</c>; empty when the whole folder was cleared.</param>
/// <param name="Restarted">Whether the pipeline was running, and so was stopped and started again (Q506).</param>
public sealed record StateCleared(string Pipeline, IReadOnlyList<string> Forgotten, bool Restarted);
