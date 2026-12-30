namespace Meep2.Client;

/// <summary>A daemon's state machines, as <c>meep machines</c> lists them (change-check.md, Q561).</summary>
/// <param name="Store">Where they're kept: <c>group g1</c>, or <c>this daemon</c>.</param>
/// <param name="Models">Each model's name, with the model it means now.</param>
/// <param name="Machines">Each machine, in order of model and name.</param>
public sealed record MachineList(string Store, IReadOnlyList<MachineModelDetail> Models, IReadOnlyList<MachineDetail> Machines);

/// <summary>A model's name and which model it means now (Q550).</summary>
/// <param name="Name">The model's name.</param>
/// <param name="Hash">The hash of the model in use.</param>
/// <param name="By">Which pipeline, on which daemon, loaded it last.</param>
public sealed record MachineModelDetail(string Name, string Hash, string By);

/// <summary>Where one machine is.</summary>
/// <param name="Model">Its model's name.</param>
/// <param name="Name">Its name, or empty if it's <see cref="Hidden"/>.</param>
/// <param name="Value">Its state's chain, as <c>radio:station2</c>.</param>
/// <param name="Moves">How many moves it has made.</param>
/// <param name="Since">When it last moved, in UTC.</param>
/// <param name="Transition">Its last move's ID.</param>
public sealed record MachineDetail(string Model, string Name, string Value, long Moves, DateTime Since, Guid Transition)
{
    /// <summary>
    /// How sensitive the messages that moved it were, by name, if any was marked (sensitivity.md, Q854). Its name is
    /// worked out from them.
    /// </summary>
    public string? Sensitivity { get; init; }

    /// <summary>True if its name was left out, as it's more sensitive than was asked to be revealed.</summary>
    public bool? Hidden { get; init; }
}

/// <summary>What <c>meep machines forget</c> did.</summary>
/// <param name="Store">Where they were kept.</param>
/// <param name="Model">The model.</param>
/// <param name="Name">The machine, or null for every machine of the model.</param>
/// <param name="Forgotten">How many it forgot.</param>
public sealed record MachinesForgotten(string Store, string Model, string? Name, int Forgotten);
