using Meep2.SDK.Messages;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep2.SDK.Modules;

/// <summary>
/// What a module uses to talk to its pipeline. The runtime provides it.
/// </summary>
public abstract class ModuleContext
{
    internal ModuleContext()
    {
    }

    /// <summary>The module's place in the pipeline.</summary>
    public abstract ModuleInfo Module { get; }

    /// <summary>
    /// Cancelled when the pipeline is asked to stop. Messages already in the pipeline still get time to finish, so
    /// most modules can ignore this. A module that waits a long time, such as one running another pipeline, can use
    /// it to wind down.
    /// </summary>
    public abstract CancellationToken Stopping { get; }

    /// <summary>
    /// The name of the module's pipeline: its file's name without the extension, such as <c>nextbus</c> for
    /// <c>nextbus.meep</c>. Modules that keep things for their pipeline, such as Learn's classification trees, use it to
    /// tell pipelines apart.
    /// </summary>
    public virtual string PipelineName => "Pipeline";

    /// <summary>
    /// The name of the plugin the module came from, such as <c>Meep.Agents</c>, or null when it isn't known or the
    /// module is Meep's own. The vault's allow-list can name a plugin as well as a pipeline.
    /// </summary>
    public virtual string? PluginName => null;

    /// <summary>
    /// The pipeline's clock. Read the time from it, and make timers and delays with it, rather than from
    /// <see cref="DateTime.UtcNow"/> or <see cref="System.Diagnostics.Stopwatch"/>, so a test can run the module under a
    /// fake clock it moves on by hand. <see cref="FlushAfter"/> follows it too.
    /// </summary>
    public virtual TimeProvider Time => TimeProvider.System;

    /// <summary>
    /// The Meeplang the pipeline was loaded from, or null if it was built another way: what <c>Record</c> writes in a
    /// recording's header, so <c>meep run --replay</c> can match its modules (Q435).
    /// </summary>
    public virtual string? PipelineText => null;

    /// <summary>
    /// Whether only errors reach the module, as its line's <c>@errors</c> says: for a verb that treats an error as one
    /// of its own messages only when it's asked to, as Insert does, which otherwise leaves errors for the error policy
    /// rather than make a table of them (sql.md, Q778).
    /// </summary>
    public virtual bool TakesOnlyErrors => false;

    /// <summary>
    /// The names the pipeline reads with <c>fam.X</c>, in its modules' parameters, its machines and its templates; and
    /// <see cref="AnyFamName"/> if a template reads <c>fam</c> by a value, so it could read any (record-replay.md, Q448).
    /// </summary>
    public virtual IReadOnlySet<string> FamNames => s_noNames;

    /// <summary>
    /// In <see cref="FamNames"/>, says the pipeline could read any ancestor, as a template that reads
    /// <c>fam[msg.Kind]</c> can, so every ancestor counts as named.
    /// </summary>
    public const string AnyFamName = "*";

    private static readonly IReadOnlySet<string> s_noNames = new HashSet<string>();

    /// <summary>
    /// The module's state (state-store.md): the containers it keeps what it remembers in, which the store saves and
    /// restores with the pipeline's state. Without a store, they're kept in memory only.
    /// </summary>
    public virtual Meep2.SDK.State.ModuleState State => _state ??= Meep2.SDK.State.ModuleState.InMemory(Time);

    private Meep2.SDK.State.ModuleState? _state;

    /// <summary>
    /// The vault as the host gives it to this module, bound to its pipeline and plugin, or null if the pipeline has
    /// none. Modules read a secret through <see cref="ReadSecretAsync"/>, which checks <c>meep.secrets.read</c> first.
    /// </summary>
    internal virtual ISecretStore? SecretStore => null;

    /// <summary>
    /// Reads a secret from the vault, if <paramref name="message"/> holds <c>meep.secrets.read</c> for it and the
    /// secret's allow-list names this pipeline or plugin. A module names a secret; it never holds a path to the vault or
    /// a key that opens it. Dispose the lease as soon as the request that needs it is made.
    /// </summary>
    /// <param name="name">The secret's name, such as <c>deepseek</c>.</param>
    /// <param name="message">The message whose credentials count, usually the one being handled, or null for the
    /// pipeline's own credential, as a source has.</param>
    /// <param name="writtenInFull">
    /// Whether the pipeline, or a settings file, named the secret, so no message chose it. Then a module's <c>@trust</c>
    /// above the message, or text from outside, doesn't narrow the check (lineage-holds.md, Q372), so a verb can use a
    /// key the pipeline named on a message from the web. False unless set, so a name a message chose is narrowed.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the vault to open.</param>
    /// <exception cref="PermissionDeniedException">
    /// The message doesn't hold <c>meep.secrets.read</c> for the secret, or the secret's allow-list doesn't name this
    /// pipeline or plugin. The runtime turns it into a refusal, as with any other check.
    /// </exception>
    /// <exception cref="SecretUnavailableException">
    /// There's no vault or no such secret, or the vault is locked or damaged. The runtime emits an error in place of the
    /// message without restarting the module.
    /// </exception>
    public async ValueTask<SecretLease> ReadSecretAsync(SecretName name, Message? message, bool writtenInFull = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var target = PermissionTarget.Of(name.Value) with { WrittenInFull = writtenInFull };
        if (WhyNotHeld(MeepPermissions.SecretsRead, message, target) is { } why)
            throw new PermissionDeniedException(new PermissionName(MeepPermissions.SecretsRead), why);
        var store = SecretStore
            ?? throw new SecretUnavailableException(name.Value, "This pipeline has no vault. Run it with meep run or the daemon, after meep secrets init.");
        return await store.GetAsync(name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A key of the module's plugin's own, for a purpose it names, which Meep makes and keeps in the vault: for hashing or
    /// encrypting what the module keeps, so its file alone doesn't show it (sensitivity.md, Q935). It's no secret anyone
    /// put there, so it needs no permission and nobody allows it; another plugin asking for the same purpose gets another
    /// key. Put <see cref="UsesOwnKeyAttribute"/> on the module's class, so the vault is opened before the pipeline starts.
    /// </summary>
    /// <param name="purpose">What the key is for, such as <c>tree words</c>. The same purpose has the same key each time.</param>
    /// <param name="cancellationToken">Cancels waiting for the vault to open.</param>
    /// <returns>The key, or <see cref="OwnKey.None"/> where there's no vault, so the module does without.</returns>
    /// <exception cref="SecretUnavailableException">There's a vault, and it's locked or damaged, or couldn't be opened.</exception>
    public ValueTask<OwnKey> OwnKeyAsync(string purpose, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return SecretStore?.OwnKeyAsync(purpose, cancellationToken) ?? ValueTask.FromResult(OwnKey.None);
    }

    /// <summary>
    /// Meep's own folder, <c>~/.meep</c> or <c>MEEP_HOME</c>, where the daemon's socket, the trust store, settings
    /// and the vault live. A plugin reads its settings from <c>settings/&lt;plugin&gt;.json</c> here, rather than
    /// guessing a path. A host that gives a pipeline no Meep folder throws.
    /// </summary>
    public virtual string MeepFolder => throw new NotSupportedException("This pipeline has no Meep folder.");

    /// <summary>
    /// How many keys a module that remembers something for each key may hold, as set by <c>key-limit</c> under
    /// <c>defaults</c>, 10,000 unless it's set. A module can take a parameter of its own that overrides it, as Expect's
    /// <c>limit</c> does.
    /// </summary>
    public virtual int KeyLimit => 10_000;

    /// <summary>
    /// The day weeks start on, as set by <c>week-start</c> under <c>defaults</c>, Monday unless it's set: for schedules
    /// counted in weeks (interval-calendar.md, Q789).
    /// </summary>
    public virtual DayOfWeek WeekStart => DayOfWeek.Monday;

    /// <summary>
    /// The database in Meep's folder that the SQL verbs use when a line names none, as set by <c>database</c> under
    /// <c>defaults</c>; or null, for the pipeline's own, named after it (sql.md, Q777).
    /// </summary>
    public virtual string? Database => null;

    /// <summary>
    /// Sends a message to every module downstream. A module that handles messages can only emit while it's
    /// handling one; a new message becomes a child of the message being handled.
    /// </summary>
    /// <remarks>Emitting never waits: if a downstream module's buffer is full, its oldest message is dropped.</remarks>
    public abstract void Emit(Message message);

    /// <summary>
    /// Emits a new message carrying a lease, such as a request waiting for its reply. The lease stays open while the
    /// message, or any message made from it, is in the pipeline, and while anything holds it. A lease can go out
    /// with several messages, such as each line read from one connection.
    /// </summary>
    public abstract void Emit(Message message, Lease lease);

    /// <summary>
    /// Emits a new message and reports when it, and every message made from it, has left the pipeline.
    /// Sources use this to acknowledge or commit what they read.
    /// </summary>
    /// <remarks>
    /// Don't wait for the result inside <c>HandleAsync</c> if messages downstream can come back to this module:
    /// it would be waiting for itself.
    /// </remarks>
    public abstract Task<MessageOutcome> EmitTracked(Message message);

    /// <summary>
    /// Emits a message made from messages that have already finished, such as Expect's <c>Missing</c>, made from the
    /// last message seen for a key long after it went by. It descends from its <see cref="Message.Parents"/> as any
    /// message does, so <c>fam</c>, <c>@trust</c> and the credentials on its lines are theirs; but it doesn't inherit
    /// their leases, which closed when they finished, or their deadlines, which would make it expire before it's sent.
    /// Its own <c>@expires</c>, or none, applies instead. A module that handles messages can call it while handling one
    /// or while flushing; a new message with no parents descends from the message being handled, or while flushing,
    /// from the pipeline's own credential.
    /// </summary>
    public virtual void EmitLater(Message message) =>
        throw new NotSupportedException("Only a module that handles messages can emit a message made from ones that have finished.");

    /// <summary>
    /// Emits a message made from messages that have already finished, as <see cref="EmitLater"/> does, and reports when
    /// it, and every message made from it, has left the pipeline, as <see cref="EmitTracked"/> does.
    /// </summary>
    public virtual Task<MessageOutcome> EmitLaterTracked(Message message) =>
        throw new NotSupportedException("Only a module that handles messages can emit a message made from ones that have finished.");

    /// <summary>
    /// Emits an error in place of the message being handled. Modules use this for failures they expect, such as a
    /// server that doesn't answer, so the runtime doesn't have to replace them.
    /// </summary>
    /// <param name="error">What went wrong, in words, which may quote the message.</param>
    /// <param name="exception">The exception behind it, if there was one.</param>
    /// <param name="safeText">
    /// What can be said of it however sensitive the message is, as in "The disk is full.", quoting nothing of the message
    /// (<see cref="ErrorMessage.SafeText"/>); empty if there's nothing to say.
    /// </param>
    public void EmitError(string error, Exception? exception = null, string safeText = "") =>
        Emit(new ErrorMessage { Error = error, Exception = exception, SafeText = safeText });

    /// <summary>Whether this is a dry run, and which modules it stubs (<c>meep run --dry</c>, Q437).</summary>
    public virtual DryRun Dry => DryRun.Off;

    /// <summary>
    /// In a dry run, says what the module would have done with <paramref name="message"/> instead of doing it: tells
    /// whoever runs the pipeline, as <c>meep run</c> writes it out, and, if <paramref name="emit"/>, emits a
    /// <see cref="WouldHave"/> in place of what the module would have emitted.
    /// </summary>
    /// <param name="message">The message it would have acted on.</param>
    /// <param name="target">What it would have acted on, such as a file or an address, or null if it can't say.</param>
    /// <param name="emit">
    /// Whether to emit it: true for a module whose own messages it stands for; false for a passthrough, whose
    /// messages carry on as they would have.
    /// </param>
    /// <param name="refused">Why it would have been refused (Q445), or null if it would have gone ahead.</param>
    public virtual void WouldHave(Message message, string? target, bool emit = true, string? refused = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (emit)
            Emit(new WouldHave(Module.ToString(), target, message) { Refused = refused });
    }

    /// <summary>
    /// Which of the module's inputs the message being handled came in on, counting from 1 in the order the lines
    /// feeding the module are written (round 3, section 2). A module fed by one line always sees 1; a message sent in
    /// as a test, 0. Zip uses it to tell left from right.
    /// </summary>
    public virtual int Input => 1;

    /// <summary>
    /// Keeps a message after the module has finished handling it, as Batch and Zip do while they wait for the
    /// messages that go with it. It stays in flight, with its leases open, until the module emits a message made from
    /// it (one with it among its <see cref="Message.Parents"/>) or lets it go with <see cref="LetGo"/>.
    /// </summary>
    /// <remarks>
    /// When nothing else is left for the pipeline to do, as when its sources have finished or it's stopping, the
    /// runtime asks each module that keeps messages to flush them (<see cref="AInflection.FlushAsync"/>). Messages
    /// still kept after that are let go as the pipeline halts.
    /// </remarks>
    public virtual void Keep(Message message) =>
        throw new NotSupportedException("Only a module that handles messages can keep them.");

    /// <summary>Stops keeping a message, which then finishes, unless a message made from it is still in flight.</summary>
    public virtual void LetGo(Message message) =>
        throw new NotSupportedException("Only a module that handles messages can keep them.");

    /// <summary>
    /// For a module that gathers back what came from one message, as <c>Batch by fam.Chat</c> does (gather.md): keeps
    /// <paramref name="message"/> as <see cref="Keep"/> does, but stops counting it among what's still being made from
    /// <paramref name="origin"/>, and calls <paramref name="done"/> once nothing made from <paramref name="origin"/> is
    /// left in the pipeline but what's kept this way. <paramref name="done"/> may be called on another thread, and at
    /// most once for each origin; ask for a flush from it. Returns false, keeping nothing, when
    /// <paramref name="message"/> didn't come from <paramref name="origin"/>, or <paramref name="origin"/>'s module
    /// isn't one a parameter of type <see cref="OriginReference"/> names, so its messages don't count what's made from them.
    /// </summary>
    public virtual bool KeepUntilDone(Message message, Message origin, Action done) => false;

    /// <summary>
    /// Calls <paramref name="done"/> once nothing made from <paramref name="origin"/> is left in the pipeline, with how it
    /// all fared, as <c>Changed … per fam.Tick</c> needs to know when a tick's messages have all come (changed.md, Q747).
    /// Unlike <see cref="KeepUntilDone"/>, it keeps nothing. <paramref name="done"/> may be called on another thread, and
    /// at most once for each origin however often this is asked; ask for a flush from it, and hold the pipeline open
    /// until then (<see cref="HoldOpen"/>). Returns false when <paramref name="message"/> didn't come from
    /// <paramref name="origin"/>, or <paramref name="origin"/>'s module isn't one a parameter of type
    /// <see cref="OriginReference"/> names.
    /// </summary>
    public virtual bool WhenDone(Message message, Message origin, Action<MessageOutcome> done) => false;

    /// <summary>
    /// Holds the pipeline open, so it doesn't halt with nothing in flight while the module has something of its own to
    /// wait for, as a <c>Watch</c> that's given its files by messages does (changed.md, Q794). Dispose what it returns to
    /// let go. Stopping the pipeline lets go too, so a module can't keep it from stopping. Does nothing once the pipeline
    /// has halted.
    /// </summary>
    public virtual IDisposable HoldOpen() =>
        throw new NotSupportedException("Only a module that handles messages can hold the pipeline open.");

    /// <summary>
    /// Asks the runtime to flush the module after a while (<see cref="AInflection.FlushAsync"/>), between messages,
    /// as a batch that's due to go out after a second does. A later request replaces an earlier one.
    /// </summary>
    public virtual void FlushAfter(TimeSpan delay) =>
        throw new NotSupportedException("Only a module that handles messages can be flushed.");

    /// <summary>
    /// While flushing, whether it's because nothing else is left for the pipeline to do, as when its sources have
    /// finished or it's stopping: the last chance to emit the messages the module keeps now. A module that then keeps
    /// more, as when one above it lets out a part-filled batch, is flushed again. False for a flush the module asked for
    /// with <see cref="FlushAfter"/>, and while handling a message. When the pipeline is stopping and a module keeps a
    /// message with a lease, it comes before the sources have finished, as one may be waiting for that lease; leases the
    /// module still keeps after it are let go.
    /// </summary>
    public virtual bool Finishing => false;

    /// <summary>
    /// For a module that can emit faster than the modules under it take messages: a source such as
    /// <c>Replay speed=max</c>, or an inflection that emits many messages for one, as <c>Extract</c> does. Waits until
    /// each of those modules has room in its buffer, so emitting doesn't drop the oldest. Completes at once when they
    /// have room.
    /// </summary>
    public virtual ValueTask WaitForRoomAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Signs recordings with this machine's authority key, for <c>Record sign=true</c> (Q436).
    /// </summary>
    /// <exception cref="InvalidOperationException">There's no key to sign with, or it can't be read; the message says why.</exception>
    public virtual IRecordingSigner RecordingSigner() =>
        throw new InvalidOperationException("This pipeline has no trust store, so there's no authority key to sign recordings with.");

    /// <summary>
    /// The name of the authority this machine trusts to sign recordings, whose key is <paramref name="signingKey"/>
    /// (in OpenSSH's form, as a recording's header has it), or null if it trusts none with that key (Q436).
    /// </summary>
    public virtual string? RecordingAuthority(string signingKey) => null;

    /// <summary>
    /// What a meep:// Send or Listen asks about the daemon at the other end: challenges, checks of its answers against
    /// this machine's trust store, and this daemon's own answers (meep-transport.md).
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline has no trust store, so no daemon can be checked.</exception>
    public virtual PeerTrust PeerTrust =>
        throw new InvalidOperationException("This pipeline has no trust store, so it can't check who's at the other end of a meep:// connection.");

    /// <summary>
    /// How many messages the module's buffer holds, as set by <c>buffer</c> under <c>defaults</c>. A module that keeps messages can take
    /// it as its limit on how many to keep, as Zip does (Q131).
    /// </summary>
    public virtual int BufferSize => 1024;

    /// <summary>
    /// Says the module has answered an error for whoever was waiting, such as by sending a reply to the request it
    /// came from. Taking the error then doesn't count as handling it: unless a module after this one handles it, the
    /// error policy logs it, but doesn't count it towards stopping the pipeline (Q100). So a server that answers bad
    /// requests keeps a record of them, and can't be stopped by them.
    /// </summary>
    public void Answered(ErrorMessage error)
    {
        ArgumentNullException.ThrowIfNull(error);
        error.AnsweredBy = Module;
    }

    /// <summary>
    /// Says the module left an error alone, as Send does when it has nowhere sensible to send one. Taking the error
    /// then doesn't count as handling it, even as the last module in its branch, so it still reaches the error policy
    /// unless a module after this one handles it.
    /// </summary>
    public void LeftAlone(ErrorMessage error)
    {
        ArgumentNullException.ThrowIfNull(error);
        error.LeftAloneBy = Module;
    }

    /// <summary>
    /// Refuses <paramref name="message"/> unless it holds <paramref name="permission"/>, for a check finer than
    /// <c>@permission</c>, such as Fetch.File only for files outside its <c>root</c>: every line of the message's
    /// family must pass through a verified credential that holds it, as at a gate. If it doesn't, this throws
    /// <see cref="PermissionDeniedException"/>, which the runtime turns into a <see cref="PermissionDenied"/> error in
    /// place of the message, without counting it as the module failing.
    /// </summary>
    /// <param name="permission">The permission's name, as in <c>meep.files.read</c>, or a name and scope.</param>
    /// <param name="message">The message whose credentials count, usually the one being handled.</param>
    /// <param name="target">
    /// What the module is about to touch, such as a file's full path, which a scoped permission the message holds must
    /// match (<see cref="PermissionName.Allows"/>). Null needs the permission as named.
    /// </param>
    /// <param name="within">
    /// What the part of the module doing this may use, such as a script's <c>holds=</c>, which must allow it too; or null.
    /// </param>
    /// <param name="writtenInFull">
    /// Whether the pipeline wrote the target in full, and whatever else decides what's done to it, so no message chose
    /// them, as a database named on the line with SQL written there (sql.md, Q765). Then a module's <c>@trust</c> above
    /// the message doesn't narrow the check (lineage-holds.md, Q372). False unless set, so a check that doesn't say is
    /// narrowed.
    /// </param>
    /// <exception cref="PermissionDeniedException">The message doesn't hold it.</exception>
    /// <exception cref="FormatException"><paramref name="permission"/> isn't a permission's name.</exception>
    public void Demand(string permission, Message message, string? target = null, Attenuation? within = null, bool writtenInFull = false)
    {
        var on = target is null ? null : PermissionTarget.Of(target) with { WrittenInFull = writtenInFull };
        if ((WhyNotWithin(within, permission, on) ?? WhyNotHeld(permission, message, on)) is { } why)
            throw new PermissionDeniedException(PermissionName.Parse(permission), why);
    }

    /// <summary>
    /// Whether <paramref name="message"/> holds <paramref name="permission"/>, as <see cref="Demand"/> checks, without
    /// refusing it.
    /// </summary>
    /// <exception cref="FormatException"><paramref name="permission"/> isn't a permission's name.</exception>
    public bool Holds(string permission, Message message, string? target = null, Attenuation? within = null) =>
        WhyNotWithin(within, permission, target is null ? null : PermissionTarget.Of(target)) is null && WhyNotHeld(permission, message, target) is null;

    /// <summary>
    /// Refuses unless <paramref name="message"/> may <paramref name="permission"/> the file at <paramref name="path"/>,
    /// as <see cref="Demand"/> does, matching a scoped permission against the path's real form: whole, with symbolic
    /// links and <c>..</c> followed, in the case it has on disk (Q269), and the scope's fixed start read the same way.
    /// Meep's own file verbs call it with <see cref="MeepPermissions.FilesRead"/> or <see cref="MeepPermissions.FilesWrite"/>.
    /// </summary>
    /// <param name="permission">The permission's name, as in <c>meep.files.read</c>.</param>
    /// <param name="message">The message whose credentials count, or null for the pipeline's own credential, as a source has.</param>
    /// <param name="path">The file, as the module will open it.</param>
    /// <param name="within">
    /// What the part of the module doing this may use, such as a script's <c>holds=</c>, which must allow it too; or null.
    /// </param>
    /// <param name="writtenInFull">
    /// Whether the pipeline wrote the path in full, so no message chose it, as <see cref="ComputedText.WrittenInFull"/>
    /// says of the parameter it came from. Then a module's <c>@trust</c> above the message doesn't narrow the check, as it
    /// would for a path the message chose (lineage-holds.md, Q372). False unless set, so a check that doesn't say is
    /// narrowed.
    /// </param>
    /// <param name="carryMark">
    /// Whether what the module makes next is made from the file, so for <see cref="MeepPermissions.FilesRead"/> it's at least
    /// as sensitive as the file is marked (<see cref="SensitivityOf"/>, <see cref="Taken"/>). Set it to false for a file
    /// that's only for the module's own use, as a key or a certificate is, or if the module marks each message itself.
    /// </param>
    /// <exception cref="PermissionDeniedException">The message, or the pipeline, doesn't hold it for this file.</exception>
    /// <exception cref="FormatException"><paramref name="permission"/> isn't a permission's name.</exception>
    public void DemandFile(string permission, Message? message, string path, Attenuation? within = null, bool writtenInFull = false, bool carryMark = true)
    {
        ArgumentNullException.ThrowIfNull(path);
        var file = PermissionTarget.File(Path.GetFullPath(path)) with { WrittenInFull = writtenInFull };
        if ((WhyNotWithin(within, permission, file) ?? WhyNotHeld(permission, message, file)) is { } why)
            throw new PermissionDeniedException(PermissionName.Parse(permission), why);
        if (carryMark && permission == MeepPermissions.FilesRead)
            Taken(SensitivityOf(file.Text));
    }

    /// <summary>
    /// How sensitive what's in the file at <paramref name="path"/> is, as <c>meep mark</c> or the pipeline's
    /// <c>sensitive-files</c> or <c>sensitive-databases</c> says (sensitivity.md, Q841, Q937); or
    /// <see cref="Sensitivity.Unmarked"/> if nothing does.
    /// </summary>
    public virtual Sensitivity SensitivityOf(string path) => Sensitivity.Unmarked;

    /// <summary>
    /// Says that the module has taken in something as sensitive as <paramref name="level"/> other than in a message, such as
    /// the contents of a marked file, so what it makes from it is at least that sensitive: everything it emits for the message
    /// it's handling, errors included, or for a source, everything from now on. <see cref="DemandFile"/> calls it for a file
    /// the module reads. To mark one message alone, set its <see cref="Message.Sensitivity"/> instead.
    /// </summary>
    public virtual void Taken(Sensitivity level)
    {
    }

    /// <summary>
    /// Refuses unless <paramref name="message"/> may <paramref name="permission"/> the network endpoint
    /// <paramref name="host"/> and <paramref name="port"/>, as <see cref="Demand"/> does, and says which addresses the
    /// connection may then reach. A scoped permission is matched against <c>host:port</c>, the host in lower case and its
    /// ASCII form, as in <c>meep.network.send:*.example.com:443</c>; a scope without a port, such as
    /// <c>meep.network.send:*.example.com</c>, allows any. The host is matched as it's written. The scopes
    /// <c>public</c> and <c>private</c> (Q313) are matched against the addresses connected to instead: then this returns
    /// <see cref="NetworkReach.Public"/> or <see cref="NetworkReach.Private"/>, and the module must connect only to an
    /// address in that reach, checked at connect time. Meep's own network verbs call it with
    /// <see cref="MeepPermissions.NetworkSend"/> or <see cref="MeepPermissions.NetworkListen"/>.
    /// </summary>
    /// <param name="permission">The permission's name, as in <c>meep.network.send</c>.</param>
    /// <param name="message">The message whose credentials count, or null for the pipeline's own credential, as a source has.</param>
    /// <param name="host">The host, as the address names it.</param>
    /// <param name="port">The port.</param>
    /// <param name="within">
    /// What the part of the module doing this may use, such as a script's <c>holds=</c>, which must allow it too; or null.
    /// The connection may then reach only addresses both allow.
    /// </param>
    /// <param name="writtenInFull">
    /// Whether the pipeline wrote the host and port in full, so no message chose them, as
    /// <see cref="ComputedText.HostWrittenInFull"/> says of the address. Then a module's <c>@trust</c> above the message
    /// doesn't narrow the check (lineage-holds.md, Q372). False unless set, so a check that doesn't say is narrowed.
    /// </param>
    /// <returns>The addresses the connection may reach: <see cref="NetworkReach.Any"/>, unless only a keyword scope allowed it.</returns>
    /// <exception cref="PermissionDeniedException">The message, or the pipeline, doesn't hold it for this endpoint.</exception>
    /// <exception cref="FormatException"><paramref name="permission"/> isn't a permission's name.</exception>
    public NetworkReach DemandEndpoint(string permission, Message? message, string host, int port, Attenuation? within = null, bool writtenInFull = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        var endpoint = PermissionTarget.Endpoint(host, port) with { WrittenInFull = writtenInFull };
        var held = Reach(host, port, target => WhyNotHeld(permission, message, target with { WrittenInFull = writtenInFull }));
        var allowed = within is null ? NetworkReach.Any : Reach(host, port, target => WhyNotWithin(within, permission, target));
        var reach = held & allowed;
        if (reach != NetworkReach.None)
            return reach;
        var why = held == NetworkReach.None ? WhyNotHeld(permission, message, endpoint) : WhyNotWithin(within, permission, endpoint);
        throw new PermissionDeniedException(PermissionName.Parse(permission), why ?? $"{permission} doesn't allow {host}:{port}.");
    }

    // The addresses a check allows a connection to reach: any, if it allows the endpoint by name or the address it's
    // written as; otherwise public or private addresses by keyword scope (Q313), checked when connecting; or none.
    private static NetworkReach Reach(string host, int port, Func<PermissionTarget, string?> whyNot)
    {
        if (whyNot(PermissionTarget.Endpoint(host, port)) is null)
            return NetworkReach.Any;
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var literal))
        {
            var of = NetworkAddresses.ReachOf(literal);
            return of != NetworkReach.None && whyNot(PermissionTarget.Addresses(of, port)) is null ? NetworkReach.Any : NetworkReach.None;
        }
        var reach = NetworkReach.None;
        foreach (var each in new[] { NetworkReach.Public, NetworkReach.Private })
        {
            if (whyNot(PermissionTarget.Addresses(each, port)) is null)
                reach |= each;
        }
        return reach;
    }

    /// <summary>
    /// Refuses <paramref name="message"/> if it's too sensitive to leave the pipeline by <paramref name="exit"/>, going by
    /// what's usual for such a place, or by the line's <c>@clear</c> (sensitivity.md, Q848). Call it before anything of the
    /// message is written or sent, and only if something of it would be: <c>Fetch "https://example.com/feed"</c> tells the
    /// other end nothing about the message that triggered it. If it refuses, it throws <see cref="NotClearedException"/>,
    /// which the runtime turns into a <see cref="NotCleared"/> error about the message, without counting it as the
    /// module failing. Say where the module lets messages out with <see cref="IHasExit{TParameters}"/> too.
    /// </summary>
    /// <exception cref="NotClearedException">It may not go there.</exception>
    public void DemandClear(Message message, Exit exit)
    {
        ArgumentNullException.ThrowIfNull(message);
        DemandClear(message.Sensitivity, exit);
    }

    /// <summary>
    /// Refuses something as sensitive as <paramref name="level"/> if that's too sensitive to leave the pipeline by
    /// <paramref name="exit"/>, as <see cref="DemandClear(Message, Exit)"/> does for a whole message.
    /// </summary>
    /// <exception cref="NotClearedException">It may not go there.</exception>
    public void DemandClear(Sensitivity level, Exit exit)
    {
        if (exit.Kind != ExitKind.None && WhyNotCleared(level, exit) is { } refusal)
            throw refusal;
    }

    /// <summary>Whether something as sensitive as <paramref name="level"/> may leave the pipeline by <paramref name="exit"/>, as <see cref="DemandClear(Sensitivity, Exit)"/> checks.</summary>
    public bool IsClear(Sensitivity level, Exit exit) => exit.Kind == ExitKind.None || WhyNotCleared(level, exit) is null;

    /// <summary>
    /// The refusal for something as sensitive as <paramref name="level"/> that may not leave the pipeline by
    /// <paramref name="exit"/>, or null if it may. The runtime provides it; on its own, a context lets out only what nobody
    /// has said is sensitive.
    /// </summary>
    internal virtual NotClearedException? WhyNotCleared(Sensitivity level, Exit exit)
    {
        if (level <= Sensitivity.Unmarked)
            return null;
        var why = $"This context isn't part of a pipeline, so nothing says that a {SensitivityLevels.NameOf(level)} message may leave it.";
        return new NotClearedException(why, why);
    }

    /// <summary>
    /// Counts something the module refused for lack of a permission or a proof, without a message to refuse, as a
    /// Listen does when it answers a request with 401 before it reaches the pipeline (Q296). It's added to the module's
    /// <c>denied</c> count, beside the messages its gate refused.
    /// </summary>
    public virtual void CountDenied()
    {
    }

    /// <summary>
    /// The client certificate a TLS handshake proved its peer holds, as a <see cref="Certificate"/> marked
    /// <see cref="Certificate.ProvenByTls"/>, for a Listen that asked for client certificates (Q266 C). Make the messages
    /// from that connection descend from it, so <c>Verify</c> finds it. Only a Listen (a source whose verb's role is
    /// <see cref="VerbRole.Inlet"/>) may call it, and only with the certificate its TLS handshake received.
    /// </summary>
    /// <exception cref="InvalidOperationException">The module isn't a Listen.</exception>
    public Certificate ProvenByTls(System.Security.Cryptography.X509Certificates.X509Certificate2 peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ThrowUnlessInlet("mark a certificate as proven by TLS");
        return Certificate.FromDer(peer.RawData).MarkProvenByTls();
    }

    /// <summary>
    /// A new challenge for a connection, for a Listen with <c>challenge=</c> to send as
    /// <see cref="ConnectionChallenge.ChallengeLine"/>. It can be answered once, within a minute, through
    /// <see cref="ProveConnection"/>. Only a Listen may call it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The module isn't a Listen, or too many challenges are waiting.</exception>
    public string Challenge()
    {
        ThrowUnlessInlet("issue a connection challenge");
        return Challenges.Issue();
    }

    /// <summary>
    /// The proof a client's answer to <paramref name="nonce"/> makes, using up the challenge: make the messages from that
    /// connection descend from it, so <c>Verify</c> can check it. Only a Listen may call it.
    /// </summary>
    /// <param name="nonce">The challenge this Listen sent, from <see cref="Challenge"/>.</param>
    /// <param name="answer">The client's answer line.</param>
    /// <param name="binding">Under TLS, <see cref="ConnectionChallenge.BindingOf"/> this Listen's own certificate; otherwise null.</param>
    /// <param name="tls">The client's certificate, if TLS proved one too (<see cref="ProvenByTls"/>), which the proof then descends from.</param>
    /// <exception cref="FormatException">The answer can't be read, or the challenge isn't outstanding.</exception>
    /// <exception cref="InvalidOperationException">The module isn't a Listen.</exception>
    public ConnectionProof ProveConnection(string nonce, string answer, string? binding, Certificate? tls = null)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(answer);
        ThrowUnlessInlet("accept an answer to a connection challenge");
        var proof = ConnectionProof.From(nonce, answer, binding, encrypted: binding is not null);
        if (tls is not null)
            proof.SetParents(new Parents(tls));
        return proof;
    }

    /// <summary>
    /// The proof for a connection's next messages to descend from, itself descending from the pipeline's own credential
    /// as it is now (Q797): <paramref name="proof"/>, or once a change to the running pipeline has given it another
    /// credential, one like it. A TLS certificate the proof descends from stays between them. Only a Listen may call it.
    /// </summary>
    /// <remarks>
    /// Call it for each message, or batch of them, from a connection that outlasts such changes, and keep what it returns
    /// for the next, so each message descends from the credential the pipeline had when it came. Gates judge a message by
    /// what the pipeline holds now either way (Q811).
    /// </remarks>
    /// <param name="proof">The connection's proof, from <see cref="ProveConnection"/> or this.</param>
    /// <exception cref="InvalidOperationException">The module isn't a Listen.</exception>
    public ConnectionProof UnderPipeline(ConnectionProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ThrowUnlessInlet("make a connection's proof descend from the pipeline's own credential");
        return OwnCredential is { } own ? proof.Under(own) : proof;
    }

    /// <summary>
    /// The client certificate for a connection's next messages to descend from, when TLS proved one and there's no
    /// <see cref="ConnectionProof"/>, itself descending from the pipeline's own credential as it is now: as
    /// <see cref="UnderPipeline(ConnectionProof)"/>. Only a Listen may call it.
    /// </summary>
    /// <param name="tls">The connection's certificate, from <see cref="ProvenByTls"/> or this.</param>
    /// <exception cref="InvalidOperationException">The module isn't a Listen.</exception>
    public Certificate UnderPipeline(Certificate tls)
    {
        ArgumentNullException.ThrowIfNull(tls);
        ThrowUnlessInlet("make a connection's certificate descend from the pipeline's own credential");
        return OwnCredential is { } own ? tls.Under(own) : tls;
    }

    /// <summary>The pipeline's own credential, as verified when it started or last changed. The runtime provides it.</summary>
    internal virtual Message? OwnCredential => null;

    /// <summary>Forgets a challenge that won't be answered, as when its connection closed first.</summary>
    public void ForgetChallenge(string nonce) => Challenges.Forget(nonce);

    /// <summary>Whether the module is a Listen, which may mark what its connections prove. The runtime provides it.</summary>
    internal virtual bool IsInlet => false;

    private void ThrowUnlessInlet(string what)
    {
        if (!IsInlet)
            throw new InvalidOperationException($"Only a Listen may {what}.");
    }

    /// <summary>
    /// Tells whoever runs the pipeline something about the module that isn't a message, such as a connection a Listen
    /// closed before anything came from it: the daemon logs it, and <c>meep run</c> writes it to standard error. It
    /// doesn't go into the pipeline.
    /// </summary>
    /// <param name="text">What to say, to follow the module's name, as in "waits until 07:00".</param>
    /// <param name="quotesMessages">
    /// Whether the text may quote a message the module has taken, or something worked out from one, such as a path. Then
    /// it's left out if any of those messages was delicate or above, as an error's is (sensitivity.md, Q845). True unless
    /// the module says otherwise, so a notice that doesn't say is safe.
    /// </param>
    public virtual void Notice(string text, bool quotesMessages = true)
    {
    }

    // Why what a part of the module may use doesn't allow a permission on a target, or null if it does, or there's
    // nothing narrowing it, or the permission isn't one of Meep's own, which is all an attenuation narrows.
    private string? WhyNotWithin(Attenuation? within, string permission, PermissionTarget? target)
    {
        if (within is null)
            return null;
        var needed = PermissionName.Parse(permission);
        if (!MeepPermissions.IsReserved(needed.Name))
            return null;
        var allowed = within.Holds.Any(held => target is null ? held.Covers(needed) : held.Scope is null ? held.Name == needed.Name : AllowsWithin(held, needed.Name, target));
        return allowed ? null : within.WhyNot(permission, target?.Text);
    }

    /// <summary>
    /// Whether holding a scoped permission allows it on a target, matched as gates match it: a file's scope by its real
    /// form. The runtime provides it; on its own, a scope is matched as written.
    /// </summary>
    internal virtual bool AllowsWithin(PermissionName held, string name, PermissionTarget target) => held.Allows(name, target.Text);

    /// <summary>Why <paramref name="message"/> doesn't hold a permission, or null if it does. The runtime provides it.</summary>
    internal string? WhyNotHeld(string permission, Message message, string? target) =>
        WhyNotHeld(permission, message, target is null ? null : PermissionTarget.Of(target));

    /// <summary>
    /// Why <paramref name="message"/>, or the pipeline's own credential if it's null, doesn't hold a permission on a
    /// target, or null if it does. The runtime provides it.
    /// </summary>
    internal virtual string? WhyNotHeld(string permission, Message? message, PermissionTarget? target) =>
        throw new NotSupportedException("This context isn't part of a pipeline, so there are no credentials to check.");

    /// <summary>
    /// The credentials through which <paramref name="message"/> holds a permission, one for each line of its family, or
    /// none if it doesn't hold it. The runtime provides it, for <c>Authorise</c> to name who authorised a grant.
    /// </summary>
    internal virtual IReadOnlyList<Credential> HeldBy(string permission, Message message) =>
        throw new NotSupportedException("This context isn't part of a pipeline, so there are no credentials to check.");

    /// <summary>
    /// Emits at any time, from any thread, for a module that handles messages, such as one passing on what arrives on a
    /// connection it opened. Take it while handling a message, so what it emits records the inflection doing the work.
    /// Sources emit through the context itself at any time, so they don't need one.
    /// </summary>
    public virtual Outlet Outlet => throw new NotSupportedException("Only a module that handles messages has an outlet.");

    /// <summary>
    /// Counts bytes the module read from the network or wrote to it, for a module that talks to other machines, as
    /// Listen, Fetch and Send do. Count what the module itself reads and writes: the bodies of requests and replies, the
    /// payloads of WebSocket messages, the bytes of a TCP stream. Clients use the counts to show how much goes over each
    /// connection. Safe from any thread, at any time while the pipeline runs.
    /// </summary>
    /// <param name="received">Bytes read.</param>
    /// <param name="sent">Bytes written.</param>
    public virtual void CountBytes(long received, long sent)
    {
    }

    /// <summary>
    /// Says where the module is listening now, such as <c>http://0.0.0.0:8080/hooks/</c>, so tools can tell which of a
    /// host's addresses reach it; null when it stops. A Listen says so once it's bound, and again if it moves.
    /// </summary>
    public virtual void Listening(string? address)
    {
    }

    /// <summary>
    /// Says where the module is listening, and what it serves there, for a protocol another program can speak. A
    /// gateway asks the daemon for these rather than making every pipeline configure an address twice.
    /// </summary>
    /// <param name="address">Where it's bound, as in <c>http://127.0.0.1:7301/mcp/</c>; null when it stops.</param>
    /// <param name="service">The protocol and the vault secret a client must present, or null for a plain listener.</param>
    public virtual void Listening(string? address, ListeningService? service) => Listening(address);

    /// <summary>
    /// The lasting ID of the Meep host the module runs in, such as the daemon's, or null if nothing has given it one.
    /// A Listen answers another Meep with it (<see cref="Peers.HostHeader"/>).
    /// </summary>
    public virtual string? HostId => null;

    /// <summary>
    /// Where <c>Change</c> and <c>Check</c> keep machines (change-check.md): this daemon's disk, its Raft group's log
    /// when it's in one, or, for <c>meep run</c> and tests, memory shared by the whole process.
    /// </summary>
    public virtual Meep2.SDK.Machines.IMachineStore Machines => Meep2.SDK.Machines.MemoryMachines.Shared;

    /// <summary>
    /// Where messages the module sends come from, for another Meep host to count them by (<see cref="Peers"/>): its
    /// host's ID, its pipeline and its key, each escaped as in a URL. Null when the module has no key, as in a pipeline
    /// built without Meeplang, or its host has no ID.
    /// </summary>
    public virtual string? Origin => null;

    /// <summary>
    /// The W3C <c>traceparent</c> for a request made while handling the message being handled, naming the module's own
    /// span, so the host that receives it can continue the trace (<see cref="ContinueTrace"/>). While tracing, a
    /// message whose trace isn't recorded gets one that says so, so the other host doesn't record its part either.
    /// Null when nothing is tracing.
    /// </summary>
    public virtual string? TraceParent => null;

    /// <summary>
    /// Says a message a source is about to emit continues a trace begun elsewhere, as a request from another Meep
    /// host does, by its W3C <c>traceparent</c>. Its span then has that one as its parent, so a collector joins the
    /// two hosts' spans into one trace. Call it before emitting the message. Does nothing unless tracing.
    /// </summary>
    public virtual void ContinueTrace(Message message, string traceParent)
    {
    }

    /// <summary>
    /// The counts for messages arriving from one place, for a module that receives them over the network, as Listen
    /// does: <c>meep://</c> and the origin another Meep host gave (<see cref="Peers.OriginIn"/>), or else the client's
    /// address (<see cref="Peers.ClientOf"/>).
    /// </summary>
    public virtual Tally Arrival(string from) => Tally.None;

    /// <summary>
    /// The counts for messages going to one place, for a module that sends them over the network, as Fetch and Send
    /// do: where it connected, as <see cref="Peers.EndpointOf(Uri)"/> writes it.
    /// </summary>
    public virtual Tally Destination(string endpoint) => Tally.None;

    /// <summary>
    /// Takes the receipt for the message being handled, for a passthrough module that learns only later whether its
    /// work succeeded, as a publisher learns from a broker's confirm (Q685). Settle it with
    /// <see cref="SendReceipt.Confirm"/> or <see cref="SendReceipt.Fail"/>, from any thread; once it's taken, the
    /// runtime doesn't settle it when <c>HandleAsync</c> returns. Returns null when nothing waits for this module (no
    /// <c>Confirm</c> below it), so the module needn't keep track, and for a module that isn't a passthrough.
    /// </summary>
    public virtual SendReceipt? DeferReceipt() => null;

    /// <summary>
    /// The receipts of the passthrough modules above this one that <paramref name="message"/>, or what it was made from,
    /// passed through, for a module that waits for them, as <c>Confirm</c> does (<see cref="WaitsForSendsAttribute"/>,
    /// Q685). Receipts of modules in other branches, which the same message also reached, aren't included.
    /// </summary>
    public virtual IReadOnlyList<SendReceipt> ReceiptsFor(Message message) => [];

    /// <summary>
    /// Things the modules of one pipeline share, by name, such as the connections a Listen has open, which Send reaches
    /// by the Listen's name. A plugin should start its names with its own, so they don't clash.
    /// </summary>
    public virtual System.Collections.Concurrent.ConcurrentDictionary<string, object> Shared =>
        throw new NotSupportedException("This context isn't part of a pipeline.");
}
