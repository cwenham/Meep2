namespace Meep2.Modules;

/// <summary>A <see cref="BayesTree"/> as it's saved: each class's document count and word counts.</summary>
internal sealed record SavedTree(Dictionary<string, SavedClass> Classes)
{
    /// <summary>
    /// Which key the words are hashed with (<see cref="WordHash.Id"/>), so that a tree whose key isn't here is known to be
    /// one. Left out where they're kept as they are.
    /// </summary>
    public string? HashedWith { get; init; }
}

/// <summary>One class of a saved tree.</summary>
internal sealed record SavedClass(long Documents, Dictionary<string, long> Words)
{
    /// <summary>
    /// How sensitive the class's name is, as <c>compromising</c>, if it came from a message that was delicate or above
    /// (sensitivity.md, Q934). Left out for a class a pipeline wrote, or one from before levels.
    /// </summary>
    public string? NameFrom { get; init; }
}
