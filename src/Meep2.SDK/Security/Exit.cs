using System.Net;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Security;

/// <summary>
/// Where a module lets something of a message out of the pipeline: a log, a file, another machine. A module names it as
/// it asks whether a message may go there (<see cref="ModuleContext.DemandClear(Messages.Message, Exit)"/>), and says what
/// its line's would be, before any message comes, with <see cref="IHasExit{TParameters}"/> (sensitivity.md, Q848).
/// </summary>
public readonly record struct Exit
{
    private Exit(ExitKind kind) => Kind = kind;

    /// <summary>What kind of place it is, which decides how sensitive a message may go there.</summary>
    public ExitKind Kind { get; }

    /// <summary>The place, for people, such as <c>example.com</c> or a file's path; or empty, if it isn't known.</summary>
    public string Place
    {
        get => field ?? "";
        init;
    }

    /// <summary>Whether a message chose the place, so it isn't named where the message is hidden, as in a log.</summary>
    public bool ChosenByMessage { get; init; }

    /// <summary>
    /// Whether the connection to it is encrypted. From <see cref="Messages.Sensitivity.Compromising"/> up, nothing leaves the
    /// machine by one that isn't.
    /// </summary>
    public bool Encrypted { get; init; }

    /// <summary>
    /// Whether the place isn't known until a message comes, and may turn out to be this machine, so the loader can only warn
    /// about what would be refused if it isn't.
    /// </summary>
    public bool MayDiffer { get; init; }

    /// <summary>
    /// Whether it may turn out that nothing leaves, as for a <c>Fetch msg.Path</c>, whose address may be a file's. Then the
    /// loader says nothing about it, and each message is checked as it comes.
    /// </summary>
    public bool MayBeNone { get; init; }

    /// <summary>
    /// The file it is, for a file or a database, so the mark on it can be looked up; or <see cref="FilePlace.Unknown"/>.
    /// </summary>
    public FilePlace File { get; init; }

    /// <summary>
    /// How sensitive the file is marked as (<c>meep mark</c>), which is then the most sensitive message it may have
    /// (sensitivity.md, Q937); or <see cref="Messages.Sensitivity.Unmarked"/> if it has no mark. The runtime and the loader
    /// look it up: a module only says which <see cref="File"/> it is.
    /// </summary>
    public Messages.Sensitivity Mark { get; init; }

    /// <summary>Nothing of the message goes anywhere.</summary>
    public static Exit None => default;

    /// <summary>
    /// The pipeline's standard output: your own terminal under <c>meep run</c>, or the log of whatever hosts the pipeline,
    /// which others may read.
    /// </summary>
    public static Exit Output { get; } = new(ExitKind.Output);

    /// <summary>What a module has learned, which keeps what it's taught for good, and doesn't show it on its line (Q933).</summary>
    public static Exit Learned { get; } = new(ExitKind.Learned);

    /// <summary>What a module has learned, kept in a file of its own, whose mark says how much of it that may have.</summary>
    public static Exit LearnedIn(FilePlace file) => Learned with { File = file };

    /// <summary>
    /// What Meep saves of a module's work on this machine, so a restart carries on from it, as the store of a daemon's
    /// state machines is when it's in no group. Everything but a grave message may be in it (Q854).
    /// </summary>
    public static Exit State { get; } = new(ExitKind.State);

    /// <summary>
    /// The other daemons of this one's group, which a pipeline's state is copied to when it says <c>standby = on</c> or
    /// <c>merge = on</c>, and which keep its state machines (sensitivity.md, Q854). Daemons only connect to each other
    /// encrypted.
    /// </summary>
    public static Exit OtherDaemons { get; } = To("the group's other daemons", encrypted: true, writtenInFull: true);

    /// <summary>A file, a database or anything else kept on this machine's disk.</summary>
    /// <param name="place">Its path or its name.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote that in full, so no message chose it.</param>
    public static Exit Disk(string place, bool writtenInFull = false) =>
        new(ExitKind.Disk) { Place = place, ChosenByMessage = !writtenInFull };

    /// <summary>A file or a database on this machine's disk, which <c>meep mark</c> may say how sensitive it is.</summary>
    /// <param name="file">Which file.</param>
    /// <param name="place">Its path or its name, for people.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote that in full, so no message chose it.</param>
    public static Exit Disk(FilePlace file, string place, bool writtenInFull = false) => Disk(place, writtenInFull) with { File = file };

    /// <summary>An address on the network, encrypted if its scheme is https, wss or meep.</summary>
    /// <param name="address">The address.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote its host in full, so no message chose it.</param>
    public static Exit To(Uri address, bool writtenInFull = false)
    {
        ArgumentNullException.ThrowIfNull(address);
        return To(address.IdnHost, Encrypts(address.Scheme), writtenInFull);
    }

    /// <summary>A host on the network, or this machine itself for a loopback address.</summary>
    /// <param name="host">The host's name or address.</param>
    /// <param name="encrypted">Whether the connection to it is encrypted.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote the host in full, so no message chose it.</param>
    public static Exit To(string host, bool encrypted, bool writtenInFull = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new(IsThisMachine(host) ? ExitKind.ThisMachine : ExitKind.Network) { Place = host, Encrypted = encrypted, ChosenByMessage = !writtenInFull };
    }

    /// <summary>
    /// Back to the client of a request, or down a connection it opened, for anything that serves them: this machine for a
    /// client at a loopback address, and otherwise another. If a proxy on this machine passed the request on, and says so
    /// in its headers, the client is taken to be on another machine (sensitivity.md, Q967). Wherever the proxy is, the
    /// client's connection is no more private than it says (Q1003). It's what <c>Listen</c>'s replies go by, and what an
    /// <see cref="Messages.IReplyLease"/> can give as its <see cref="Messages.IReplyLease.Exit"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any of <c>Forwarded</c>, <c>X-Forwarded-For</c>, <c>X-Forwarded-Proto</c>, <c>X-Forwarded-Host</c>, <c>X-Real-IP</c>
    /// and <c>Via</c> shows a proxy (Q1002). It must also say <c>https</c>, for every hop it lists, in <c>Forwarded</c>'s
    /// <c>proto</c> or in <c>X-Forwarded-Proto</c>, and in both if it sends both (Q1008), or its client's connection is taken
    /// not to be encrypted. A proxy on this machine that adds none of them can't be told from a client here.
    /// </para>
    /// <para>
    /// With .NET's <c>HttpListener</c>, it's
    /// <c>Exit.ToClient(request.RemoteEndPoint?.Address, request.IsSecureConnection, name => request.Headers[name])</c>.
    /// </para>
    /// </remarks>
    /// <param name="address">
    /// The address the connection comes from, which is a proxy's if there's one between; or null if it isn't known, when the
    /// client is taken to be on another machine.
    /// </param>
    /// <param name="encrypted">Whether that connection is encrypted.</param>
    /// <param name="header">
    /// Looks up one of the request's headers by its name, whatever the case: its value, with commas between them if it was
    /// sent several times, or null if the request doesn't have it.
    /// </param>
    public static Exit ToClient(IPAddress? address, bool encrypted, Func<string, string?> header)
    {
        ArgumentNullException.ThrowIfNull(header);
        var proxied = ProxyHeaders.ArePresent(header);
        var encryptedToProxy = proxied && ProxyHeaders.SayEncrypted(header);
        var encryptedAllTheWay = encrypted && (!proxied || encryptedToProxy);
        if (address is null)
            return Somewhere(encryptedAllTheWay);
        var client = To(Peers.ClientOf(address), encryptedAllTheWay);
        // Between a proxy here and the server, nothing leaves the machine, so that connection needn't be encrypted.
        return proxied && client.Kind == ExitKind.ThisMachine
            ? Somewhere(encryptedToProxy) with { Place = $"whoever is behind the proxy at {client.Place}", ChosenByMessage = true }
            : client;
    }

    /// <summary>
    /// Where an address leads, as far as the pipeline wrote it, before any message comes: for
    /// <see cref="IHasExit{TParameters}"/>. Its host is known if it's written in full, as in
    /// <c>https://example.com/?who={msg.Name}</c>.
    /// </summary>
    public static Exit To(Computed<string> address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var written = address.WrittenStart;
        var start = written.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
            return Somewhere(encrypted: true);
        var end = written.AsSpan(start + 3).IndexOfAny('/', '?', '#');
        if (end < 0 && address.ReadsMessage || !Uri.TryCreate(end < 0 ? written : written[..(start + 3 + end)], UriKind.Absolute, out var uri))
            return Somewhere(Encrypts(written[..start]));
        return To(uri, writtenInFull: true);
    }

    /// <summary>
    /// Somewhere on the network that isn't known until a message comes, such as wherever a reply goes. It's taken to be
    /// off this machine.
    /// </summary>
    /// <param name="encrypted">Whether the connection to it is encrypted, or may be.</param>
    public static Exit Somewhere(bool encrypted) => new(ExitKind.Network) { Encrypted = encrypted, MayDiffer = true };

    /// <summary>Anywhere at all, for something that may send what it's given wherever it likes, as a script that can use the network may.</summary>
    public static Exit Anywhere { get; } = new(ExitKind.Elsewhere);

    /// <summary>
    /// Where a script, or anything else that may use only what <paramref name="holds"/> lists, could send what it's given:
    /// <see cref="Anywhere"/> if it lists <c>meep.network.send</c>, unless that's only for this machine's own addresses, and
    /// <see cref="None"/> if it doesn't list it (Q849).
    /// </summary>
    public static Exit Allowed(Attenuation holds)
    {
        ArgumentNullException.ThrowIfNull(holds);
        var sends = holds.Holds.Where(held => held.Name == MeepPermissions.NetworkSend).ToList();
        if (sends.Count == 0)
            return None;
        return sends.TrueForAll(held => held.Scope is { } scope && IsThisMachine(HostOf(scope.Pattern)))
            ? new Exit(ExitKind.ThisMachine)
            : Anywhere;
    }

    // The host of a network permission's scope, as in localhost:8080 or [::1]:8080.
    private static string HostOf(string scope)
    {
        if (scope.StartsWith('['))
            return scope[..(scope.IndexOf(']') + 1)];
        // More than one colon is an IPv6 address without a port.
        var port = scope.IndexOf(':');
        return port < 0 || scope.IndexOf(':', port + 1) >= 0 ? scope : scope[..port];
    }

    /// <summary>
    /// What to take a module's exit to be when its class doesn't say (<see cref="IHasExit{TParameters}"/>), going by what
    /// it does declare: one that checks <c>meep.network.send</c> sends over a connection that may not be encrypted, an
    /// outlet may let a message out anywhere, and one that checks <c>meep.files.write</c> or <c>meep.data.write</c> writes
    /// to the disk. <see cref="None"/> for one that says, which checks for itself, and for any other.
    /// </summary>
    public static Exit Undeclared(Type moduleType)
    {
        ArgumentNullException.ThrowIfNull(moduleType);
        if (Array.Exists(moduleType.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IHasExit<>)))
            return None;
        var checks = Attribute.GetCustomAttributes(moduleType, typeof(ChecksPermissionAttribute), inherit: false)
            .Cast<ChecksPermissionAttribute>().Select(c => c.Permission).ToHashSet(StringComparer.Ordinal);
        if (checks.Contains(MeepPermissions.NetworkSend))
            return Somewhere(encrypted: false) with { MayDiffer = false };
        if (Attribute.GetCustomAttribute(moduleType, typeof(RoleAttribute), inherit: false) is RoleAttribute { Role: VerbRole.Outlet })
            return Anywhere;
        return checks.Contains(MeepPermissions.FilesWrite) || checks.Contains(MeepPermissions.DataWrite)
            ? new Exit(ExitKind.Disk)
            : None;
    }

    // Whether an address with this scheme is always encrypted.
    private static bool Encrypts(string scheme) =>
        scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) || scheme.Equals("meep", StringComparison.OrdinalIgnoreCase);

    // Whether a host is this machine by its loopback address or name. Any other name counts as another machine, even one
    // that happens to lead back here, since what a name leads to can change.
    private static bool IsThisMachine(string host)
    {
        var name = host.Trim('[', ']').TrimEnd('.');
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address));
    }
}

/// <summary>A kind of place a message can leave its pipeline for (<see cref="Exit"/>).</summary>
public enum ExitKind
{
    /// <summary>Nowhere: nothing of the message leaves.</summary>
    None = 0,

    /// <summary>The pipeline's standard output: a terminal, or a log.</summary>
    Output,

    /// <summary>This machine's disk: a file, a database, a recording.</summary>
    Disk,

    /// <summary>A module's learned state, which keeps what it's taught for good.</summary>
    Learned,

    /// <summary>What Meep saves of a module's work, so a restart carries on from it.</summary>
    State,

    /// <summary>Another program on this machine, over a loopback address.</summary>
    ThisMachine,

    /// <summary>Another machine.</summary>
    Network,

    /// <summary>Anywhere: nothing says where.</summary>
    Elsewhere,
}
