namespace Meep2.Runtime;

/// <summary>
/// Where what a pipeline writes to its standard output ends up, as <c>WriteLine</c>'s lines do, which decides how
/// sensitive they may be (sensitivity.md, Q848).
/// </summary>
public enum OutputPlace
{
    /// <summary>The log of whatever hosts the pipeline, such as the daemon's, which others may read.</summary>
    Log = 0,

    /// <summary>Your own terminal, as under <c>meep run</c>.</summary>
    Terminal,

    /// <summary>
    /// It isn't known yet, as when a file is only checked: the loader warns of what a log couldn't have. If the pipeline
    /// runs all the same, it counts as a <see cref="Log"/>.
    /// </summary>
    Undecided,
}
