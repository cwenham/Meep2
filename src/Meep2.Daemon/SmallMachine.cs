namespace Meep2.Daemon;

/// <summary>
/// Runtime settings that save memory on a machine with little of it, such as a Raspberry Pi Zero 2 W with 415 MB, at
/// costs a larger machine shouldn't pay. <c>meep daemon install</c> gives them to the service it writes
/// (docs/Design/Chat/memory.md).
/// </summary>
/// <remarks>
/// <para>
/// <c>DOTNET_TieredPGO=0</c> stops .NET compiling an instrumented copy of each busy method before its optimised one.
/// On a Pi Zero 2 W that saved about 6 MB of a busy daemon's 108. It cost a pipeline that's as busy as it can be
/// 10-15% of its messages a second there, and 15-20% on a Pi 4, which has the memory to spare.
/// </para>
/// <para>
/// <c>DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1</c> doesn't load ICU, which saved 5-6 MB. Meeplang formats and compares
/// in the invariant culture already, so only a plugin that sorts or formats by culture notices: it gets the invariant
/// culture's results.
/// </para>
/// <para>
/// <c>MALLOC_ARENA_MAX=2</c> keeps glibc's allocator from making an arena for each thread that allocates: about 2 MB.
/// </para>
/// </remarks>
public static class SmallMachine
{
    /// <summary>Machines with less memory than this, 1 GiB, are small.</summary>
    public const long Threshold = 1L << 30;

    /// <summary>The memory this machine has, or that its container allows, in bytes.</summary>
    public static long Memory => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>Whether a machine with <paramref name="memory"/> bytes is small.</summary>
    public static bool Is(long memory) => memory is > 0 and < Threshold;

    /// <summary>
    /// The variables a daemon on this machine should start with: none on a machine that isn't small, and none that
    /// the environment already sets, so a choice made there stands.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Variables() =>
        Variables(Memory, OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable);

    /// <summary>The variables for a machine with <paramref name="memory"/> bytes, given the variables set now.</summary>
    /// <param name="memory">The machine's memory, in bytes.</param>
    /// <param name="linux">Whether it runs Linux, whose glibc reads <c>MALLOC_ARENA_MAX</c>.</param>
    /// <param name="current">The value of a variable set now, or null.</param>
    public static IReadOnlyDictionary<string, string> Variables(long memory, bool linux, Func<string, string?> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Is(memory))
            return variables;
        variables["DOTNET_TieredPGO"] = "0";
        variables["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        if (linux)
            variables["MALLOC_ARENA_MAX"] = "2";
        foreach (var name in variables.Keys.Where(name => current(name) is not null).ToList())
            variables.Remove(name);
        return variables;
    }
}
