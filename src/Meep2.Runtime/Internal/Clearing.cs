using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime.Internal;

/// <summary>
/// Whether a pipeline's messages may leave it where its modules would let them out (sensitivity.md, Q848–Q851): the guard
/// at every exit. A module asks before it writes or sends (<see cref="ModuleContext.DemandClear(Message, Exit)"/>), and
/// the runtime asks for a module that doesn't say it does (<see cref="Exit.Undeclared"/>).
/// </summary>
internal sealed class Clearing(Pipeline pipeline)
{
    private static readonly PermissionName s_send = new(MeepPermissions.SensitivitySend);

    /// <summary>
    /// The refusal for something as sensitive as <paramref name="level"/> that <paramref name="node"/> may not let out by
    /// <paramref name="exit"/>, or null if it may.
    /// </summary>
    public NotClearedException? WhyNot(Node node, ModuleInfo module, Sensitivity level, Exit exit)
    {
        var clearance = node.Options.Clear;
        // Only a place marked benign refuses an unmarked message without the line saying so.
        if (level <= Sensitivity.Unmarked && clearance.IsUsual && (level == Sensitivity.Benign || exit.File.Kind == FilePlaceKind.Unknown || !pipeline.Marks.AnyPublic))
            return null;
        exit = exit with { Mark = pipeline.Marks.LimitOf(exit.File) };
        // State machines may be kept where other daemons have them too.
        if (exit.Kind == ExitKind.State && pipeline.Options.Machines is { } machines)
            exit = machines.KeptIn;
        var barrier = clearance.To(level, exit, pipeline.Options.Output);
        if (barrier == ExitBarrier.None)
        {
            // What's learned in a pipeline that says merge = on goes to its other daemons too (Q933).
            return exit.Kind == ExitKind.Learned && pipeline.Options.Merge && node.Options.State != StateKeeping.Local
                ? WhyNot(node, module, level, Exit.OtherDaemons)
                : null;
        }
        string? notHeld = null;
        if (barrier == ExitBarrier.NeedsPermission
            && (notHeld = pipeline.Gates.WhyNot(pipeline.Credential, s_send, PermissionTarget.Level(level), default)) is null)
        {
            return null;
        }

        string Why(string place) => barrier switch
        {
            ExitBarrier.Grave => $"{module} was given a grave message, and nothing lets one out of the pipeline.",
            ExitBarrier.NotEncrypted when exit.Place.Length == 0 =>
                $"{module} was given a {Name(level)} message to send, but doesn't say that its connection is encrypted, as it must be from compromising up.",
            ExitBarrier.NotEncrypted => $"{module} can't send a {Name(level)} message to {Or(place, "where it would go")}, since the connection isn't encrypted, as it must be from compromising up.",
            ExitBarrier.NeedsPermission => $"{module} can't send a {Name(level)} message to {Or(place, "another machine")}: {notHeld}",
            _ when exit.Mark == Sensitivity.Benign =>
                $"{module} can't {Act(exit.Kind, $"{(level == Sensitivity.Unmarked ? "an" : "a")} {Name(level)} message", place)}: {Or(place, "the file")} is marked benign, so only what's been called benign goes there. If nothing in it is private, say so where it's made, with @sensitivity=benign, or @lower=benign once the details are out.",
            _ when exit.Mark != Sensitivity.Unmarked && exit.Mark < level && (clearance.IsUsual || exit.Mark <= clearance.Most) =>
                $"{module} can't {Act(exit.Kind, $"a {Name(level)} message", place)}: {Or(place, "the file")} is marked {Name(exit.Mark)}, so nothing above that goes there. If it may, raise its mark with meep mark. If not, take the details out above it, and say so with @lower.",
            _ when !clearance.IsUsual => $"{module} lets out nothing above {Name(clearance.Most)}, as its line says @clear={Name(clearance.Most)}, and this message is {Name(level)}.",
            _ => $"{module} isn't cleared to {Act(exit.Kind, $"a {Name(level)} message", place)}. If that's all right, write @clear={Name(level)} on its line{OrMark(exit, level, place)}. If not, take the details out above it, and say so with @lower.",
        };
        return new NotClearedException(Why(exit.Place), Why(exit.ChosenByMessage ? "" : exit.Place));
    }

    /// <summary>
    /// What becomes of a message a module may not let out: a <see cref="NotCleared"/> error in its place. An error about a
    /// message too sensitive to go there passes the module by instead, so it still finds whatever handles errors, and
    /// refusals don't pile up on each other; the pipeline says so the first time.
    /// </summary>
    public void Refused(InflectionNode node, ModuleInfo module, Message message, NotClearedException refusal)
    {
        if (message is not ErrorMessage error)
        {
            pipeline.Emit(node, module, new NotCleared(module) { Error = refusal.Message, SafeText = refusal.SafeReason }, defaultParent: message);
            return;
        }
        if (node.FirstErrorNotCleared())
            pipeline.Notify($"Errors about {Name(error.Sensitivity)} messages pass {module} by: {refusal.SafeReason}");
        pipeline.PassBy(node, error);
    }

    // What a module would do with "a compromising message", and where.
    private static string Act(ExitKind kind, string message, string place) => kind switch
    {
        ExitKind.Output => $"write {message} to the pipeline's output, which is a log or a file, not your terminal",
        ExitKind.Disk => $"save {message}{(place.Length > 0 ? $" to {place}" : "")}",
        ExitKind.State => $"remember {message} where a restart would find it",
        ExitKind.Learned => $"learn from {message}, whose words the tree would keep for good",
        ExitKind.ThisMachine or ExitKind.Network => $"send {message}{(place.Length > 0 ? $" to {place}" : "")}",
        _ => $"let out {message}",
    };

    // For a database, that marking it does as much, and covers what's read back from it too. Only one the pipeline named is
    // named, since a message's choice may be private.
    private string OrMark(Exit exit, Sensitivity level, string place) =>
        exit.File.IsDatabase && place.Length > 0 ? $", or mark the database with meep mark {pipeline.Marks.Naming(exit.File)} {Name(level)}" : "";

    private static string Or(string place, string otherwise) => place.Length > 0 ? place : otherwise;

    private static string Name(Sensitivity level) => SensitivityLevels.NameOf(level);
}
