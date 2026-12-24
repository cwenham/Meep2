namespace Meep2.Client;

/// <summary>Counts for one module since its pipeline started, as the daemon's API reports them.</summary>
/// <param name="Received">Messages that reached the module for it to handle: those put in its buffer, and those its gate refused.</param>
/// <param name="Handled">Messages the module handled without throwing.</param>
/// <param name="Emitted">Messages the module emitted, new ones and errors, not counting ones it passed on unchanged.</param>
/// <param name="Passed">Messages the module passed on unchanged.</param>
/// <param name="Dropped">Messages dropped from a full buffer, or that arrived after its branch stopped.</param>
/// <param name="Filtered">Messages that stopped here because the module's options exclude them.</param>
/// <param name="Failed">Times the module threw.</param>
/// <param name="Restarts">Times the runtime replaced the module with a fresh one.</param>
/// <param name="Expired">Messages that expired before the module could take them.</param>
/// <param name="Refused">Messages that none of the module's inflections takes.</param>
/// <param name="Queued">Messages waiting in the module's buffer now.</param>
/// <param name="Denied">Messages refused for lack of a permission, which are in <paramref name="Received"/> too, and requests a Listen refused, which aren't.</param>
public readonly record struct ModuleStats(
    long Received,
    long Handled,
    long Emitted,
    long Passed,
    long Dropped,
    long Filtered,
    long Failed,
    long Restarts,
    long Expired,
    long Refused,
    long Queued,
    long Denied = 0);
