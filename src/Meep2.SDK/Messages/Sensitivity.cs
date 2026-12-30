namespace Meep2.SDK.Messages;

/// <summary>
/// How bad it would be if a message got out: into a log, a file someone else can read, or another machine
/// (sensitivity.md). Every message has one (<see cref="Message.Sensitivity"/>), and it only rises from a message to those
/// made from it, unless a line of the pipeline says otherwise. In Meeplang they're written by name, in order from
/// <c>benign</c> to <c>grave</c>, as in <c>Where msg.Sensitivity &lt; compromising</c>.
/// </summary>
/// <remarks>
/// It says how much harm a leak would do, not who a message is for, and nothing about whether its text can be trusted,
/// which is <c>@trust</c>'s.
/// </remarks>
public enum Sensitivity : sbyte
{
    /// <summary>Someone has said there's nothing sensitive in it at all: a bus timetable, a timer's tick.</summary>
    Benign = -1,

    /// <summary>
    /// Nobody has said. It isn't a promise that the message is harmless, so it counts as more sensitive than
    /// <see cref="Benign"/>, and it's what a message has unless something gives it another (Q835).
    /// </summary>
    Unmarked = 0,

    /// <summary>Low-threat details, such as names and email addresses.</summary>
    Delicate = 1,

    /// <summary>High-threat details, such as API keys, passwords, phone numbers, personal photos and chat logs.</summary>
    Compromising = 2,

    /// <summary>For your eyes only, and catastrophic if leaked: medical histories, unpublished vulnerabilities, trade secrets.</summary>
    Classified = 3,

    /// <summary>
    /// Could endanger a life, such as the whereabouts of dissidents. It's for extreme cases, and not to be used
    /// casually: Meep locks everything down round a grave message, and nothing written in a pipeline can let it out.
    /// </summary>
    Grave = 4,
}

/// <summary>How levels of <see cref="Sensitivity"/> combine, and what they're called.</summary>
public static class SensitivityLevels
{
    /// <summary>The level of something made from both: the higher, where <see cref="Sensitivity.Unmarked"/> is above <see cref="Sensitivity.Benign"/>.</summary>
    public static Sensitivity Highest(Sensitivity one, Sensitivity other) => one > other ? one : other;

    /// <summary>
    /// What's been said of one thing in two places, such as a verb and the line it's on: the higher of the two if both
    /// say, and whichever says if only one does, since <see cref="Sensitivity.Unmarked"/> says nothing.
    /// </summary>
    public static Sensitivity Said(Sensitivity one, Sensitivity other) =>
        one == Sensitivity.Unmarked ? other : other == Sensitivity.Unmarked ? one : Highest(one, other);

    /// <summary>The lower of two levels, as of two limits that both hold.</summary>
    public static Sensitivity Lowest(Sensitivity one, Sensitivity other) => one < other ? one : other;

    /// <summary>
    /// Whether something this sensitive may be shown to someone who asked to see messages up to <paramref name="reveal"/>:
    /// what nobody marked always is, and what's grave never is (sensitivity.md, Q846, Q847).
    /// </summary>
    public static bool IsShown(Sensitivity level, Sensitivity reveal) =>
        level <= Sensitivity.Unmarked || (level < Sensitivity.Grave && level <= reveal);

    /// <summary>The level's name as a pipeline writes it: <c>compromising</c>.</summary>
    public static string NameOf(Sensitivity level) => level.ToString().ToLowerInvariant();

    /// <summary>Reads a level's name, in any case.</summary>
    /// <returns>Whether it is one.</returns>
    public static bool TryRead(string? name, out Sensitivity level)
    {
        foreach (var each in Enum.GetValues<Sensitivity>())
        {
            if (NameOf(each).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                level = each;
                return true;
            }
        }
        level = Sensitivity.Unmarked;
        return false;
    }
}
