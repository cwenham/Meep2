namespace Meep2.SDK.Modules;

/// <summary>How messages a module made came into this pipeline, when the module isn't one of its own.</summary>
public enum OriginKind
{
    /// <summary>From another pipeline, over <c>meep://</c>.</summary>
    Meep,

    /// <summary>From a recording, as <c>Replay</c> reads one.</summary>
    Recording,
}

/// <summary>
/// The pipeline a module is in, when it isn't the one that has its messages now: a message's ancestors keep the modules
/// that made them, wherever that was (<see cref="ModuleInfo.Origin"/>).
/// </summary>
/// <remarks>It's what the other pipeline said of itself, for people to look at. Nothing is trusted by it.</remarks>
/// <param name="Kind">How its messages came.</param>
/// <param name="Daemon">The ID of the daemon the pipeline ran in, or null if that isn't known, as for <c>meep run</c>.</param>
/// <param name="Pipeline">The pipeline's name, or null if it wasn't said.</param>
public sealed record ModuleOrigin(OriginKind Kind, string? Daemon, string? Pipeline);
