using LibGit2Sharp;

namespace Meep2.Git;

/// <summary>Where an edit's commit goes, and what the pipeline's file is in it.</summary>
/// <param name="Parent">The commit it goes on top of.</param>
/// <param name="Text">The file's text: the pipeline's, merged with any other changes there.</param>
/// <param name="OtherChanges">What the pipeline doesn't have of its file's changes, in words, or null if it has them all.</param>
internal sealed record EditPlace(Commit Parent, string Text, string? OtherChanges = null);
