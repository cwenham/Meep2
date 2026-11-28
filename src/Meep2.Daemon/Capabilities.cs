namespace Meep2.Daemon;

/// <summary>
/// What a client of the daemon may do (Q40, Q63): the <c>meep.daemon.*</c> permissions its credential holds, as a gate
/// finds them (phase 7). The daemon's own user, over its local socket, may do everything.
/// </summary>
[Flags]
public enum Capabilities
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary><c>meep.daemon.observe</c>: list pipelines, watch their modules' counts, and tap the messages passing a module.</summary>
    Observe = 1,

    /// <summary><c>meep.daemon.inject</c>: send test messages into a running pipeline (Q72), holding what the client's credential does.</summary>
    Inject = 2,

    /// <summary><c>meep.daemon.control</c>: start, change and stop pipelines, and stop the daemon.</summary>
    Control = 4,

    /// <summary>Everything.</summary>
    All = Observe | Inject | Control,
}
