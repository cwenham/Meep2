namespace Meep2.SDK.State;

/// <summary>How a module's state container is kept (state-store.md).</summary>
public sealed record StateOptions
{
    /// <summary>No shape and no time limit.</summary>
    public static StateOptions Default { get; } = new();

    /// <summary>
    /// What shapes the state, written from the parameters that change what it means, such as Expect's
    /// <c>by=</c>. Saved state of another shape is dropped when the container is opened, with a notice (Q501). Leave out
    /// parameters the state carries on through, such as how often a key is expected.
    /// </summary>
    public string? Shape { get; init; }

    /// <summary>
    /// How long an entry is kept without being written, after which it's removed and the map's
    /// <see cref="StateMap{TKey, TValue}.Expired"/> is told. Null keeps entries until they're removed.
    /// </summary>
    public TimeSpan? Ttl
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Ttl), "A time limit must be longer than zero.");
    }
}
