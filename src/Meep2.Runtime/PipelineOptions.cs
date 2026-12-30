using Meep2.SDK.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime;

/// <summary>Settings for a whole pipeline.</summary>
public sealed record PipelineOptions
{
    /// <summary>The system defaults.</summary>
    public static PipelineOptions Default { get; } = new();

    /// <summary>
    /// How many messages can wait for each module before the oldest is dropped, unless a module sets its own.
    /// Provisional until benchmarks suggest a better default.
    /// </summary>
    public int BufferSize { get; init; } = 1024;

    /// <summary>
    /// How long a script embedded in the pipeline may run for each message, and how much memory it may use, unless the
    /// module that runs it says otherwise. Meeplang's <c>script-timeout</c> and <c>script-memory</c> under <c>defaults</c>.
    /// </summary>
    public ScriptLimits ScriptLimits { get; init; } = ScriptLimits.Default;

    /// <summary>
    /// The most the pipeline's scripts may ask for, set by whoever runs it, such as the daemon's
    /// <c>script-timeout-limit</c> and <c>script-memory-limit</c> (Q342). A pipeline that asks for more doesn't load.
    /// </summary>
    public ScriptLimits ScriptCeiling { get; init; } = ScriptLimits.Ceiling;

    /// <summary>
    /// After the pipeline is asked to stop, how long messages already in it get to finish. After that, modules are
    /// cancelled and anything still waiting is abandoned. <see cref="Timeout.InfiniteTimeSpan"/> waits forever.
    /// </summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Called with each error that nothing handled, when the error policy says to log it. By default they're written
    /// to standard error. Errors a module answered, such as a Send replying to a request, come here too, with
    /// <see cref="ErrorMessage.AnsweredBy"/> set, unless a module after it handled them (Q100).
    /// </summary>
    public Action<ErrorMessage>? UnhandledError { get; init; }

    /// <summary>
    /// Called with a line for a log for each error that <see cref="UnhandledError"/> would be, as in "error from
    /// Save #2: The disk is full.". The text of an error about a sensitive message is left out (sensitivity.md, Q845), so
    /// a host that keeps a log uses this rather than the error itself, which has all of it.
    /// </summary>
    public Action<string>? LogError { get; init; }

    /// <summary>
    /// How sensitive a message may be for the text of errors about it to be shown in the log, traces and notices, as
    /// whoever runs the pipeline asked: <c>meep run --reveal=compromising</c>. Nothing shows a grave message's.
    /// </summary>
    public Sensitivity Reveal { get; init; } = Sensitivity.Unmarked;

    /// <summary>
    /// The same, as the pipeline itself asks: Meeplang's <c>reveal</c> default. Its own credential has to hold
    /// <see cref="MeepPermissions.SensitivityReveal"/> for the level (Q846), since others may read the log of the host it runs on.
    /// </summary>
    public Sensitivity PipelineReveal { get; init; } = Sensitivity.Unmarked;

    /// <summary>
    /// Where what the pipeline writes to its standard output ends up: a log others may read, unless set, or the terminal of
    /// whoever runs it (sensitivity.md, Q848).
    /// </summary>
    public OutputPlace Output { get; init; }

    /// <summary>
    /// Called with notices about the pipeline itself, such as a branch the error policy stopped or a source it gave
    /// up on. By default they're written to standard error.
    /// </summary>
    public Action<string>? Notice { get; init; }

    /// <summary>What happens when things go wrong. Meeplang's <c>on-error</c> default.</summary>
    public ErrorPolicy ErrorPolicy { get; init; } = ErrorPolicy.Default;

    /// <summary>
    /// How long messages from sources last before they expire, unless the source sets their expiry itself or has
    /// <see cref="NodeOptions.Expires"/>. Messages made from them inherit it. Null means they don't expire.
    /// Meeplang's <c>expires</c> default.
    /// </summary>
    public TimeSpan? Expires { get; init; }

    /// <summary>
    /// How long a host that lists its pipelines, such as the daemon, keeps listing this one after it has finished,
    /// with its final counts and why it stopped (Q111). Zero drops it at once. Meeplang's <c>keep-finished</c> default.
    /// </summary>
    public TimeSpan KeepFinished
    {
        get;
        init => field = value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(KeepFinished), value, "It can't be negative.");
    } = TimeSpan.FromHours(24);

    /// <summary>
    /// The lasting ID of the Meep host running the pipeline, such as the daemon's, which its modules give other Meep
    /// hosts as part of their origin (<see cref="Meep2.SDK.Modules.ModuleContext.Origin"/>). Null for none.
    /// </summary>
    public string? HostId { get; init; }

    /// <summary>
    /// Where <c>Change</c> and <c>Check</c> keep machines: the daemon's own store, which is its Raft group's when it's in
    /// one (change-check.md). Null for memory shared by the whole process.
    /// </summary>
    public Meep2.SDK.Machines.IMachineStore? Machines { get; init; }

    /// <summary>
    /// Where <c>Verify</c> gets the trust store it checks against: this machine's, kept current, in the daemon and
    /// <c>meep run</c>. Null for none, and then nothing verifies, saying why.
    /// </summary>
    public TrustStoreSource? Trust { get; init; }

    /// <summary>
    /// How sensitive databases and files are marked as (sensitivity.md, Q937): this machine's list, kept current, in the
    /// daemon, <c>meep run</c>, <c>meep check</c> and the editor, with what the pipeline's <c>sensitive-databases</c> and
    /// <c>sensitive-files</c> add once it loads. None unless set.
    /// </summary>
    public MarksSource Marks { get; init; } = MarksSource.None;

    /// <summary>
    /// How a module reaches the vault: given who is asking (the module, its pipeline and who vouches for it, and its
    /// plugin), the store bound to them. The host opens the vault on the first read and checks the vault's allow-list
    /// against the asker. Null means there are no secrets, and asking throws.
    /// </summary>
    public Func<SecretAsker, ISecretStore>? SecretStore { get; init; }

    /// <summary>
    /// The pipeline's own <c>#permission</c> directives, which narrow the trust store's definitions for its gates and
    /// its <c>Verify.Permission</c>s (Q257): a narrower scope, only some of the authorities, or more requirements. One
    /// that would widen a definition makes the gates that need it refuse every message, saying why.
    /// </summary>
    public IReadOnlyList<Permission> Permissions { get; init; } = [];

    /// <summary>
    /// The pipeline's own credential (Q252): who vouches for it, and so which of Meep's own permissions its messages
    /// hold. The runtime verifies it when the pipeline starts, and every message a source emits descends from that
    /// verification. None unless the host that builds the pipeline says who vouches for it: the owner, for a file of
    /// their own, or a signer, so a host that forgets gives a pipeline nothing rather than everything.
    /// </summary>
    public PipelineCredential Credential { get; init; } = PipelineCredential.None("whatever built it didn't say who vouches for it");

    /// <summary>
    /// What the pipeline starts with, from its <c>#holds</c> lines: only these of what its credential holds, perhaps
    /// with narrower scopes. Null holds everything its credential does; empty holds nothing.
    /// </summary>
    public IReadOnlyList<PermissionName>? Holds { get; init; }

    /// <summary>
    /// Meep's own folder, which no <c>meep.files.*</c> permission reaches, except its <c>trees</c> folder (Q321): what's
    /// in it changes only through <c>meep trust</c>, <c>Authorise</c>, <c>Revoke</c> and Meep itself. <c>MEEP_HOME</c>,
    /// or <c>~/.meep</c>, unless set. Null for none, as for Meep's own pipelines that load and reload others, which read
    /// pipeline files wherever they are.
    /// </summary>
    public string? MeepFolder { get; init; } = Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } home
        ? home
        : Path.Combine(Meep2.Shared.HomeFolder.Path, ".meep");

    /// <summary>
    /// The names this host answers to besides its own, such as a public DNS name or a proxy's, from the daemon's
    /// <c>meep-names</c> setting (Q282): each a host, or <c>host:port</c>. A signed request or a connection's proof
    /// addressed to one of them is to this host, for every <c>Verify</c>, and <c>audience=</c> adds to them.
    /// </summary>
    public IReadOnlyList<string> MeepNames { get; init; } = [];

    /// <summary>
    /// The daemon client whose credential started the pipeline, if one did rather than the daemon's own user: the
    /// pipeline's own credential then holds no more of Meep's permissions than the client's does, and nothing once the
    /// client's key is revoked. Null for a pipeline the daemon's user, or Meep itself, started.
    /// </summary>
    public PipelineStarter? Starter { get; init; }

    /// <summary>
    /// The clock the pipeline runs on (<see cref="ModuleContext.Time"/>): what its modules read and set their timers
    /// by, its messages' deadlines and <c>@expires</c> follow, and new messages are made at (Q388, Q433). The system's,
    /// unless a test gives a fake one to move on by hand, or <c>meep run --replay</c> the recording's.
    /// </summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Sources to run in place of modules, by the module's number (counting from 1, in the order the pipeline runs
    /// them), as <c>meep run --replay</c> stands <c>Replay</c> in for the modules whose messages were recorded (Q435).
    /// A stand-in keeps its module's name, so <c>fam</c> finds it, and takes nothing in. When any are given, an inlet
    /// none stands in for, such as a Listen, doesn't run: a replay's input comes from the recording alone.
    /// </summary>
    public IReadOnlyDictionary<int, StandInSource>? StandIns { get; init; }

    /// <summary>
    /// The clock <c>Verify</c> checks dates against: credentials', certificates' and grants', and a signed request's
    /// <c>created</c>. The system's unless set, as <c>meep run --replay</c> sets it to the recording's for a signed
    /// recording from a daemon trusted here (Q436). Any other recording's are checked against today, since anyone can
    /// write its times, and a request signature taken from one is then stale.
    /// </summary>
    public TimeProvider? VerifyTime { get; init; }

    /// <summary>
    /// Whether this is a dry run (<c>meep run --dry</c>, Q437): outlets and Run, and with <see cref="DryRun.All"/>
    /// Fetch, don't act, but say what they would have done (<see cref="WouldHave"/>).
    /// </summary>
    public DryRun Dry { get; init; }

    /// <summary>Told what each module a dry run stubs would have done, as <c>meep run --dry</c> writes it out.</summary>
    public Action<WouldHave>? WouldHave { get; init; }

    /// <summary>The text the pipeline was loaded from, if it was loaded from Meeplang (<see cref="ModuleContext.PipelineText"/>).</summary>
    public string? Text { get; init; }

    /// <summary>
    /// The names the pipeline reads with <c>fam.X</c> in its parameters, machines and templates, as the loader found them
    /// (<see cref="ModuleContext.FamNames"/>): what Record keeps the content of in a message's family (Q428, Q448).
    /// </summary>
    public IReadOnlySet<string> FamNames { get; init; } = new HashSet<string>();

    /// <summary>
    /// How the pipeline's state is saved (state-store.md), or null for not at all, when its modules' state is kept in
    /// memory only. The daemon sets it for every pipeline, and <c>meep run</c> with <c>--state</c> (Q423).
    /// </summary>
    public StateSettings? State { get; init; }

    /// <summary>
    /// Whether the pipeline runs as standby (<c>standby = on</c> under <c>defaults</c>, standby.md, Q566): only the
    /// daemon that leads its Raft group runs it, and the others follow its state and take over when it's gone. It needs
    /// <see cref="StandbyGroup"/> and <see cref="State"/>; without them it runs as usual.
    /// </summary>
    public bool Standby { get; init; }

    /// <summary>
    /// For a standby pipeline, how long after it starts running on a member of a group modules such as <c>Expect</c>
    /// hold reports that something didn't come (<c>standby-grace</c> under <c>defaults</c>, Q576): a failover takes a
    /// few seconds in which nothing could be seen. Zero, the default, holds nothing.
    /// </summary>
    public TimeSpan StandbyGrace { get; init; }

    /// <summary>The daemon's Raft group, which says when a standby pipeline runs here. The daemon sets it.</summary>
    public IStandbyGroup? StandbyGroup { get; init; }

    /// <summary>
    /// Whether the pipeline merges its state with the same pipeline on the other members of the daemon's group
    /// (<c>merge = on</c> under <c>defaults</c>, merging.md, Q587): every member that loads it runs it, and their
    /// counters and latest values merge. It needs <see cref="MergeGroup"/> and <see cref="State"/>; without them it runs
    /// as usual, merging with nothing (Q603).
    /// </summary>
    public bool Merge { get; init; }

    /// <summary>How long a removal from a merged pipeline's latest values is kept as a tombstone (<c>merge-tombstones</c>, Q596).</summary>
    public TimeSpan MergeTombstones { get; init; } = TimeSpan.FromDays(7);

    /// <summary>The daemon's Raft group, which a pipeline that says <c>merge = on</c> merges with. The daemon sets it.</summary>
    public IMergeGroup? MergeGroup { get; init; }

    /// <summary>
    /// How many keys a module that remembers something for each key may hold, as Expect does, unless the module says
    /// otherwise (<see cref="ModuleContext.KeyLimit"/>). Meeplang's <c>key-limit</c> default (expect.md, Q384).
    /// </summary>
    public int KeyLimit
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(KeyLimit), value, "It must be at least 1.");
    } = 10_000;

    /// <summary>
    /// The day weeks start on, for schedules counted in weeks, as Interval's "every other week on Sun and Mon".
    /// Meeplang's <c>week-start</c> default; Monday unless set (interval-calendar.md, Q789).
    /// </summary>
    public DayOfWeek WeekStart { get; init; } = DayOfWeek.Monday;

    /// <summary>
    /// The database in Meep's folder that Query, Insert, Update and Delete use when a line names none
    /// (<see cref="ModuleContext.Database"/>); null for the pipeline's own. Meeplang's <c>database</c> default (sql.md, Q777).
    /// </summary>
    public string? Database
    {
        get;
        init => field = value is null ? null : Meep2.SDK.Tables.DatabaseNames.Check(value);
    }
}

/// <summary>A daemon client that started a pipeline: its credential, and Meep's permissions it holds.</summary>
/// <param name="Credential">The client's credential, whose revocation takes the pipeline's own credential away (Q332).</param>
/// <param name="Permissions">Meep's own permissions its credential holds, as the daemon's gate found them.</param>
public sealed record PipelineStarter(Credential Credential, IReadOnlyList<PermissionName> Permissions)
{
    /// <summary>The credential's key ID, for people.</summary>
    public string KeyId => Credential.KeyId;

    /// <summary>The SHA-256 fingerprint of its key.</summary>
    public string KeyFingerprint => Credential.KeyFingerprint;
}
