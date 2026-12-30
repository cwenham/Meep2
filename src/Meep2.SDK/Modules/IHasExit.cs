using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>
/// For an inflection that lets something of its messages out of the pipeline: it says where, going by its parameters, so
/// the loader can tell before anything runs whether a sensitive message would be refused there, and it asks for each
/// message as it goes (<see cref="ModuleContext.DemandClear(Messages.Message, Exit)"/>), when it knows for certain
/// (sensitivity.md, Q848, Q852).
/// </summary>
/// <remarks>
/// <para>
/// An outlet, or a verb with <see cref="ChecksPermissionAttribute"/> for sending or writing, that doesn't implement this
/// is asked about by the runtime itself, before each message, as if it let all of the message out in the least safe way
/// it could (<see cref="Exit.Undeclared"/>). So one that sends over an encrypted connection has to say so here before a
/// compromising message can go through it.
/// </para>
/// <para>
/// Only what's let out counts. <c>Fetch "https://example.com/feed"</c> tells the other end nothing about the message that
/// triggered it, so its exit is <see cref="Exit.None"/>; <see cref="Computed{T}.ReadsMessage"/> says which parameters do.
/// </para>
/// </remarks>
/// <typeparam name="TParameters">The inflection's parameters record.</typeparam>
public interface IHasExit<in TParameters>
    where TParameters : class
{
    /// <summary>Where, with these parameters, something of a message would go, or <see cref="Exit.None"/> if nothing would.</summary>
    /// <param name="parameters">The line's parameters.</param>
    /// <param name="forErrors">
    /// Whether it's for the errors the module takes, rather than its other messages: <see cref="Exit.None"/> for a module
    /// that leaves errors alone.
    /// </param>
    static abstract Exit ExitWith(TParameters parameters, bool forErrors);
}
