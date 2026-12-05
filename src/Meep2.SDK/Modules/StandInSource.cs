namespace Meep2.SDK.Modules;

/// <summary>
/// A source run in place of a module, as <c>meep run --replay</c> stands the recording in for each module whose
/// messages were recorded (record-replay.md, Q435).
/// </summary>
/// <param name="Create">Makes the source.</param>
/// <param name="Vouched">
/// Whether what it emits is vouched for as the module's own, as a signed recording from a daemon trusted here vouches
/// for what it recorded (Q436): it's then trusted as the module would be. Otherwise it's untrusted input, as a Listen's is.
/// </param>
public sealed record StandInSource(Func<ASource> Create, bool Vouched = false);
