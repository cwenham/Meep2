using Meep2.Shared;

namespace Meep2.Daemon.Subscriptions;

/// <summary>Who a daemon is, as a subscription's <c>hello</c> and <c>GET /</c> say it.</summary>
/// <param name="Id">Its lasting ID (<see cref="HostIdentity.IdOf"/>).</param>
/// <param name="Names">The machine's names.</param>
/// <param name="Addresses">The machine's addresses.</param>
/// <param name="Build">Which build of Meep it is.</param>
/// <param name="ProcessId">The daemon's process.</param>
internal sealed record HostInfo(string Id, IReadOnlyList<string> Names, IReadOnlyList<string> Addresses, MeepBuild Build, int ProcessId);
