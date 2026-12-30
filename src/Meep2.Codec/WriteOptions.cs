using Meep2.SDK.Modules;

namespace Meep2.Codec;

/// <summary>How much of a message's family is written with content (Q428, matching state.md's Q415).</summary>
public enum FamilyRule
{
    /// <summary>
    /// Ancestors as stubs, except those the pipeline names in a <c>fam.X</c>, which keep their content: what a
    /// pipeline can read, and nothing else. The default.
    /// </summary>
    Named,

    /// <summary>Every ancestor with its content.</summary>
    Full,

    /// <summary>Every ancestor as a stub, whatever the pipeline reads.</summary>
    Stubs,
}

/// <summary>What's written of where the modules that made the messages are (message-origins.md).</summary>
public enum OriginRule
{
    /// <summary>
    /// The daemon, pipeline and key of modules in other pipelines, and nothing of this pipeline's own: for its saved
    /// state, which it reads back itself. The default.
    /// </summary>
    Others,

    /// <summary>That too, and the keys of this pipeline's own modules, for a reader that's told which pipeline it is.</summary>
    All,

    /// <summary>Only which modules are in other pipelines, not which: for a peer that may not be told (S11).</summary>
    Hidden,
}

/// <summary>What a <see cref="SegmentWriter"/> writes of each message, and how.</summary>
public sealed record WriteOptions
{
    /// <summary>The headers left out of a recording unless <c>redact=none</c> (Q431).</summary>
    public static IReadOnlySet<string> SecretHeaders => SDK.Messages.SecretHeaders.Names;

    /// <summary>The defaults: 1 MB bodies, secret headers left out, ancestors named by <c>fam</c> with content.</summary>
    public static WriteOptions Default { get; } = new();

    /// <summary>
    /// The longest text or bytes written whole, in bytes (<c>bodies=</c>, Q430): a longer one is cut there, with its
    /// whole length and a SHA-256 hash. 1 MB unless set.
    /// </summary>
    public long Bodies { get; init; } = 1024 * 1024;

    /// <summary>
    /// The keys whose values are written as <c>[left out]</c> in any dictionary a message holds with text for keys, such
    /// as its headers, matched without regard to case (<c>redact=</c>, Q431). <see cref="SecretHeaders"/> unless set.
    /// </summary>
    public IReadOnlySet<string> Redact { get; init; } = SecretHeaders;

    /// <summary>How much of each message's family has its content written.</summary>
    public FamilyRule Family { get; init; } = FamilyRule.Named;

    /// <summary>
    /// The names the pipeline reads with <c>fam.X</c>, whose ancestors keep their content under
    /// <see cref="FamilyRule.Named"/>; with <see cref="ModuleContext.AnyFamName"/>, every ancestor does (Q448).
    /// </summary>
    public IReadOnlySet<string> FamNames { get; init; } = new HashSet<string>();

    /// <summary>
    /// Whether ancestors more sensitive than the message being written, as above an <c>@lower</c>, are written with content
    /// as other ancestors are. Without it they're stubs, whatever the rule, so what goes on to a file or another daemon
    /// is no more sensitive than the message says it is (sensitivity.md, Q843). A pipeline's own saved state keeps them,
    /// for its <c>@expose</c> to read after a restart.
    /// </summary>
    public bool MoreSensitiveAncestors { get; init; }

    /// <summary>What to say of where the modules that made the messages are.</summary>
    public OriginRule Origins { get; init; }

    /// <summary>The clock the messages' expiry is measured on: the pipeline's.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The most bytes a segment holds before it closes: 4 MB unless set.</summary>
    public int SegmentBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Whether <paramref name="module"/>'s messages keep their content as ancestors.</summary>
    internal bool NamedByFam(ModuleInfo module) =>
        FamNames.Contains(ModuleContext.AnyFamName)
        || (module.Name is { } name
            ? FamNames.Contains(name)
            : FamNames.Contains(module.Verb) || (module.Inflection is { } inflection && FamNames.Contains(inflection)));
}
