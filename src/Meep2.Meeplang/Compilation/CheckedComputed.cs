using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Compilation;

/// <summary>Checks expressions against message types, minding which messages each is worked out for.</summary>
internal static class CheckedComputed
{
    /// <summary>Whether the parameter is worked out for messages of this type.</summary>
    public static bool IsUsedFor(this ICheckedComputed computed, Type messageType) =>
        computed.ForErrors is not { } errors || errors == typeof(ErrorMessage).IsAssignableFrom(messageType);

    /// <summary>
    /// Whether messages of this type can go into the module as far as this parameter is concerned. A filter's
    /// condition takes every message that isn't an error, and the filter drops those it doesn't fit; one a message needn't
    /// have a value for (<see cref="ICheckedComputed.WhenGiven"/>) takes any.
    /// </summary>
    public static bool Fits(this ICheckedComputed computed, Type messageType) =>
        !computed.IsUsedFor(messageType) || computed.WhenGiven || computed.AppliesTo(messageType) || computed.Drops(messageType);

    /// <summary>
    /// Whether a filter drops messages of this type because its condition doesn't fit them (Q362). Errors it doesn't
    /// fit still go past it, as past any module, to whatever handles them.
    /// </summary>
    public static bool Drops(this ICheckedComputed computed, Type messageType) =>
        computed.IsFilter && !typeof(ErrorMessage).IsAssignableFrom(messageType) && computed.IsUsedFor(messageType) && !computed.AppliesTo(messageType);

    /// <summary>
    /// The types a filter lets through from messages of this type, after its tests of msg's type narrow them (Q479):
    /// <c>Where msg is JsonMessage</c> lets no Tick through. The type comes back as it is when there's nothing to
    /// narrow: for an expression that isn't a filter's condition, or a message it isn't worked out for or doesn't fit
    /// (an error it doesn't fit goes past the filter, and anything else is dropped, as <see cref="Drops"/> says).
    /// </summary>
    public static IReadOnlyList<Type> LetsThrough(this ICheckedComputed computed, Type messageType) =>
        computed.IsFilter && computed.IsUsedFor(messageType) && computed.AppliesTo(messageType)
            ? computed.NarrowedFrom(messageType)
            : [messageType];

    /// <summary>Whether a filter can let through messages of this type at this level (<see cref="ICheckedComputed.CanBeTrueAt"/>).</summary>
    public static bool LetsThrough(this ICheckedComputed computed, Type messageType, Sensitivity level) =>
        !computed.IsFilter || !computed.IsUsedFor(messageType) || !computed.AppliesTo(messageType) || computed.CanBeTrueAt(messageType, level);
}
