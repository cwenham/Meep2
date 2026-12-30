using System.Buffers.Binary;
using System.Text;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Messages;

/// <summary>
/// The base type for everything that flows through a pipeline.
/// </summary>
/// <remarks>
/// <para>
/// Messages don't change once they're made. To change one, copy it with <c>with</c>: the copy is a new message,
/// with its own <see cref="Id"/>, whose parent is the original. To turn a message into a different type, create the
/// new message while handling the old one; when it's emitted, the runtime makes it a child of the message being
/// handled.
/// </para>
/// <para>
/// Two messages are equal only when they're the same message, meaning they have the same <see cref="Id"/>.
/// Compare their contents yourself if that's what you need.
/// </para>
/// </remarks>
public abstract record Message
{
    private Parents _parents;
    private long _expires; // a Deadline timestamp, or 0 for never
    private Guid _id;
    private DateTime _created;
    private bool _createdGiven; // whether Created was set, rather than read from the system's clock
    private Sensitivity _sensitivity;

    /// <summary>Runtime state, such as whether an error has been handled.</summary>
    internal int RuntimeFlags;

    /// <summary>
    /// What gates have found about this message's permissions, kept so a gate, or a gate further down that needs the
    /// same permission, doesn't walk its family again. Only the runtime's gates read or write it; a copy starts
    /// without any.
    /// </summary>
    internal object? GateAnswers;

    /// <summary>
    /// The receipts of passthrough modules this message, or what it was made from, went through, for a Confirm below
    /// them (<see cref="Modules.SendReceipt"/>, Q685): null, one, or an array. A copy starts without any; the runtime
    /// gives a new message its parents' when it's emitted.
    /// </summary>
    internal object? ReceiptsValue;

    /// <summary>Creates a message with a new <see cref="Id"/> and no parents.</summary>
    protected Message()
    {
        _created = DateTime.UtcNow;
        _id = NewId(_created);
    }

    /// <summary>Used by <c>with</c>. The copy is a new message whose parent is <paramref name="original"/>.</summary>
    protected Message(Message original)
    {
        ArgumentNullException.ThrowIfNull(original);
        _created = DateTime.UtcNow;
        _id = NewId(_created);
        _parents = new Parents(original);
        _expires = original._expires;
        ExpiresClock = original.ExpiresClock;

        // Its parent makes it at least this sensitive once it's emitted. Benign isn't copied, as the copy may hold
        // something new that nobody has said is harmless.
        _sensitivity = SensitivityLevels.Highest(original._sensitivity, Sensitivity.Unmarked);
    }

    /// <summary>Identifies this message. Ids sort by creation time (UUID version 7).</summary>
    public Guid Id
    {
        get => _id;
        init => _id = value;
    }

    /// <summary>When the message was made, in UTC.</summary>
    /// <remarks>
    /// Read from the system's clock as the message is made. A pipeline running on a clock of its own, as a replay does
    /// (record-replay.md, Q433), stamps it again from that clock when the message is emitted, with a new <see cref="Id"/> to
    /// match, unless the module set it.
    /// </remarks>
    public DateTime Created
    {
        get => _created;
        init
        {
            _created = value;
            _createdGiven = true;
        }
    }

    /// <summary>When the message expires, or null if it never does.</summary>
    /// <remarks>
    /// A message expires no later than its parents. When it's emitted, the runtime sets this to the earliest of its
    /// own value and its parents' values, so a module can bring expiry forward but can't put it back.
    /// </remarks>
    public Deadline? Expires
    {
        get => _expires == 0 ? null : new Deadline(_expires, ExpiresClock);
        init
        {
            _expires = value?.Timestamp ?? 0;
            ExpiresClock = value?.Clock;
        }
    }

    /// <summary>How bad it would be if this message got out, or <see cref="Sensitivity.Unmarked"/> if nobody has said.</summary>
    /// <remarks>
    /// A message is at least as sensitive as its parents. When it's emitted, the runtime sets this to the highest of
    /// theirs and its own: what the module gave it here, or what its verb (<see cref="SensitivityAttribute"/>) and its
    /// line (<c>@sensitivity</c>) say. So a module can raise it but can't lower it: only its line can, with
    /// <c>@lower</c>.
    /// </remarks>
    public Sensitivity Sensitivity
    {
        get => _sensitivity;
        init => _sensitivity = value;
    }

    /// <summary>
    /// The messages this one was made from. Most messages have one. Messages from sources have none, and messages
    /// that combine others, such as a batch, have several.
    /// </summary>
    public Parents Parents
    {
        get => _parents;
        init => _parents = value;
    }

    /// <summary>The first parent, or null if there are none.</summary>
    public Message? Parent => _parents.First;

    /// <summary>The module that emitted this message, or null if it hasn't been emitted.</summary>
    public ModuleInfo? EmittedBy { get; internal set; }

    /// <summary>Finds this message's ancestors by the name of the module that emitted them.</summary>
    public Family Fam => new(this);

    /// <summary>Whether the runtime has stamped this message with its emitter, expiry and tracking.</summary>
    internal bool IsStamped => EmittedBy is not null;

    internal long ExpiresTimestamp
    {
        get => _expires;
        set => _expires = value;
    }

    /// <summary>
    /// The clock <see cref="ExpiresTimestamp"/> is on: the pipeline's that stamped it (Q388), or the system's when null.
    /// </summary>
    internal TimeProvider? ExpiresClock
    {
        get;
        set => field = value is null || ReferenceEquals(value, TimeProvider.System) ? null : value;
    }

    /// <summary>When the message expires as a timestamp on <paramref name="clock"/>, or 0 if it never does.</summary>
    internal long ExpiresOn(TimeProvider clock) =>
        _expires == 0 ? 0 : ReferenceEquals(clock, ExpiresClock ?? TimeProvider.System) ? _expires : new Deadline(_expires, ExpiresClock).TimestampOn(clock);

    /// <summary>The runtime's tracking scopes that this message counts towards, if any.</summary>
    internal TrackingScopes Tracking { get; set; }

    /// <summary>
    /// The leases this message carries: live resources, such as a request waiting for its reply, from this message
    /// or the messages it was made from.
    /// </summary>
    public IEnumerable<Lease> Leases => Lease.In(Tracking);

    internal void SetParents(Parents parents) => _parents = parents;

    internal void SetSensitivity(Sensitivity sensitivity) => _sensitivity = sensitivity;

    /// <summary>Whether <see cref="Created"/> was set by whoever made the message, rather than read from the system's clock.</summary>
    internal bool CreatedGiven => _createdGiven;

    /// <summary>
    /// Stamps the message as made at <paramref name="createdUtc"/> on the pipeline's clock, with a new ID to match, for a
    /// pipeline that doesn't run on the system's clock. Only the runtime calls it, as it emits a message it hasn't stamped.
    /// </summary>
    internal void Restamp(DateTime createdUtc)
    {
        _created = createdUtc;
        _id = NewId(createdUtc);
    }

    /// <summary>Gives a message read back from a recording the ID and time it was recorded with (Q434).</summary>
    internal void Restore(Guid id, DateTime createdUtc)
    {
        _id = id;
        _created = createdUtc;
        _createdGiven = true;
    }

    /// <summary>
    /// Makes a UUID version 7 (RFC 9562): 48 bits of Unix milliseconds, then 74 random bits.
    /// </summary>
    /// <remarks>
    /// <see cref="Guid.CreateVersion7()"/> draws on the operating system's secure random generator, which on macOS
    /// costs about 280 ns and goes through a lock, so modules making messages on different threads queue for it.
    /// Ids only need to be unique, not unpredictable, so this uses .NET's per-thread generator instead.
    /// </remarks>
    internal static Guid NewId(DateTime createdUtc)
    {
        var milliseconds = (createdUtc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
        var randomA = Random.Shared.Next(1 << 12);
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(bytes, milliseconds << 16);
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], Random.Shared.NextInt64());
        bytes[6] = (byte)(0x70 | (randomA >> 8)); // version 7
        bytes[7] = (byte)randomA;
        bytes[8] = (byte)(0x80 | (bytes[8] & 0x3F)); // RFC 9562 variant
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// How the message reads as text, as in a Meeplang template's <c>{msg}</c>: its text content if it has some
    /// (<see cref="IHasText"/>), otherwise its description.
    /// </summary>
    public virtual string ToText() => this is IHasText content ? content.Text : ToString();

    /// <summary>True only when <paramref name="other"/> is the same message.</summary>
    public virtual bool Equals(Message? other) =>
        ReferenceEquals(this, other)
        || (other is not null && EqualityContract == other.EqualityContract && Id == other.Id);

    /// <inheritdoc/>
    public override int GetHashCode() => Id.GetHashCode();

    /// <summary>Prints the message's identity, leaving out its ancestors.</summary>
    protected virtual bool PrintMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append("Id = ").Append(Id);
        if (EmittedBy is not null)
            builder.Append(", EmittedBy = ").Append(EmittedBy);
        return true;
    }
}
