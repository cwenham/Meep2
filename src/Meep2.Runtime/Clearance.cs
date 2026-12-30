using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Runtime;

/// <summary>
/// How sensitive a message a module may let out of the pipeline: what's <see cref="Usual"/> for the place it would go, or
/// exactly what its line says with Meeplang's <c>@clear=compromising</c>, below what's usual as well as above it
/// (sensitivity.md, Q848, Q859).
/// </summary>
public sealed record Clearance
{
    private Clearance(Sensitivity most, bool isUsual)
    {
        Most = most;
        IsUsual = isUsual;
    }

    /// <summary>What's usual for each kind of place.</summary>
    public static Clearance Usual { get; } = new(Sensitivity.Delicate, isUsual: true);

    /// <summary>Anything as sensitive as <paramref name="most"/>, or less, and nothing above it, wherever it would go.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="most"/> is grave, which nothing lets out.</exception>
    public static Clearance UpTo(Sensitivity most) =>
        most < Sensitivity.Grave ? new(most, isUsual: false) : throw new ArgumentOutOfRangeException(nameof(most), most, "Nothing lets a grave message out.");

    /// <summary>Whether it's what's usual for each kind of place, rather than what a line says.</summary>
    public bool IsUsual { get; }

    /// <summary>
    /// The most sensitive message it lets out: anywhere, for what a line says, or for what's usual, everywhere. Some places
    /// may usually have more (<see cref="At"/>).
    /// </summary>
    public Sensitivity Most { get; }

    /// <summary>
    /// The most sensitive message it lets out by an exit, before counting what the way there needs. A file or a database
    /// that's marked (<see cref="Exit.Mark"/>) may have what it's marked as in place of what's usual, and no more than that
    /// whatever the line says (sensitivity.md, Q937).
    /// </summary>
    public Sensitivity At(Exit exit, OutputPlace output)
    {
        var most = IsUsual ? UsualAt(exit, output) : Most;
        if (exit.Mark == Sensitivity.Unmarked)
            return most;
        return IsUsual ? exit.Mark : SensitivityLevels.Lowest(Most, exit.Mark);
    }

    private static Sensitivity UsualAt(Exit exit, OutputPlace output) =>
        exit.Kind switch
        {
            ExitKind.Output => output == OutputPlace.Terminal ? Sensitivity.Classified : Sensitivity.Delicate,
            // Another program on this machine is no further away than a file it could read.
            ExitKind.Disk or ExitKind.ThisMachine => Sensitivity.Compromising,
            ExitKind.State => Sensitivity.Classified,
            ExitKind.None => Sensitivity.Grave,
            _ => Sensitivity.Delicate,
        };

    /// <summary>What stops a message as sensitive as <paramref name="level"/> from leaving by an exit, if anything does.</summary>
    /// <param name="level">How sensitive it is.</param>
    /// <param name="exit">Where it would go.</param>
    /// <param name="output">Where the pipeline's standard output goes.</param>
    public ExitBarrier To(Sensitivity level, Exit exit, OutputPlace output)
    {
        if (exit.Kind == ExitKind.None)
            return ExitBarrier.None;
        if (level >= Sensitivity.Grave)
            return ExitBarrier.Grave;
        if (level >= Sensitivity.Compromising && exit is { Kind: ExitKind.Network, Encrypted: false })
            return ExitBarrier.NotEncrypted;
        if (level > At(exit, output))
            return ExitBarrier.NotCleared;
        return level == Sensitivity.Classified && exit.Kind is ExitKind.Network or ExitKind.Elsewhere ? ExitBarrier.NeedsPermission : ExitBarrier.None;
    }
}

/// <summary>What stops a message from leaving its pipeline (<see cref="Clearance.To"/>).</summary>
public enum ExitBarrier
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>It's grave, and nothing lets a grave message out.</summary>
    Grave,

    /// <summary>It would go to another machine over a connection that isn't encrypted, which no line can allow from compromising up.</summary>
    NotEncrypted,

    /// <summary>It's more sensitive than is usual there, or than the line's <c>@clear</c> says.</summary>
    NotCleared,

    /// <summary>
    /// It's classified and would leave the machine, so the pipeline has to hold
    /// <see cref="MeepPermissions.SensitivitySend"/> for that; if it does, nothing stops it.
    /// </summary>
    NeedsPermission,
}
