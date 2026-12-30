using Meep2.SDK.Messages;

namespace Meep2.Meeplang.Loading;

/// <summary>One inflection a module might use, with its parameters filled in.</summary>
internal sealed class Candidate(ModuleRegistration registration, BoundParameters parameters)
{
    public ModuleRegistration Registration { get; } = registration;

    public BoundParameters Parameters { get; } = parameters;

    /// <summary>
    /// Whether what it makes may be made from text from outside the pipeline, so it's trusted with nothing unless the
    /// module's <c>@trust</c> says: an <c>[Untrusted]</c> inflection, or one that makes messages with a script that may
    /// fetch (Q373), or one whose parameters say so, as Enumerate's do with a fetched book (library-expansion.md,
    /// Q750). One that only passes on what it receives, such as a Where, leaves those messages as they were.
    /// </summary>
    public bool Untrusted => Registration.UntrustedWith(Parameters.Value) || (!Registration.OnlyPassesOn && Parameters.Scripts.Any(script => script.Fetches));

    /// <summary>
    /// How sensitive what it makes is by its own nature (<see cref="ModuleRegistration.Sensitivity"/>), or unmarked if
    /// it doesn't say. One that brings in text from outside can't promise that it's benign, nor can one whose script may read files.
    /// </summary>
    public Sensitivity Sensitivity => Untrusted || Parameters.Scripts.Any(script => script.ReadsFiles) ? SensitivityLevels.Highest(Registration.Sensitivity, Sensitivity.Unmarked) : Registration.Sensitivity;

    /// <summary>The inflection's input type. Only modules that handle messages have candidates that are asked.</summary>
    public Type InputType => Registration.InputType ?? typeof(Message);

    /// <summary>
    /// Asked for each message, when the inflection's parameters are worked out per message. Null when they're the
    /// same for every message, because then they were checked when the pipeline loaded.
    /// </summary>
    public Func<Message, string?>? WhyNot { get; set; }
}
