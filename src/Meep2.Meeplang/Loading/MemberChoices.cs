namespace Meep2.Meeplang.Loading;

/// <summary>The choices a message's member can be, when it's an enumeration's.</summary>
/// <param name="Member">The member, after its message type's name, as in <c>FileEvent.Event</c>.</param>
/// <param name="Choices">The choices' names as a pipeline writes them, in order from the lowest.</param>
public sealed record MemberChoices(string Member, IReadOnlyList<string> Choices);
