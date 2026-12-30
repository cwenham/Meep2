namespace Meep2.SDK.Security;

/// <summary>
/// Meep's own permissions, for what Meep does on the machine (phase 6): reading and writing files, listening and
/// sending on the network, reading and writing databases, running scripts, and the daemon's capabilities. Their names start with <c>meep.</c>, which
/// is kept for them, so they can't clash with names people make.
/// </summary>
/// <remarks>
/// <para>
/// Meep defines them itself, with no requirements, so they're defined without a trust store (Q279). A
/// <c>#permission meep.…</c> line in the trust store's <c>permissions.meep</c>, or in a pipeline, narrows Meep's
/// definition, as a pipeline's line narrows any other.
/// </para>
/// <para>
/// File permissions are scoped by path, as in <c>meep.files.write:~/notes/**</c>, matched against the path's real
/// form: whole, with symbolic links and <c>..</c> followed, in the case it has on disk (Q269). Network permissions are
/// scoped by host and port, as in <c>meep.network.send:*.example.com:443</c>, or <c>meep.network.listen:localhost</c>
/// for any port; see <see cref="PermissionTarget.Endpoint(string, int)"/>.
/// </para>
/// </remarks>
public static class MeepPermissions
{
    /// <summary>The start of every name Meep keeps for its own permissions.</summary>
    public const string Prefix = "meep.";

    /// <summary>Reading a file: Read, Fetch.File, and Learn and Classify with <c>file=</c>.</summary>
    public const string FilesRead = "meep.files.read";

    /// <summary>Writing a file: Save, Learn saving its tree, and Forget.</summary>
    public const string FilesWrite = "meep.files.write";

    /// <summary>Listening on the network: every Listen.</summary>
    public const string NetworkListen = "meep.network.listen";

    /// <summary>Sending on the network to an address of the pipeline's choosing: Fetch.HTTP, and Send.HTTP, TCP and WebSocket.</summary>
    public const string NetworkSend = "meep.network.send";

    /// <summary>
    /// Reading a database in Meep's folder, scoped by its name, as in <c>meep.data.read:shop</c>: Query (sql.md, Q760). A
    /// database named by its file is checked with <see cref="FilesRead"/> instead.
    /// </summary>
    public const string DataRead = "meep.data.read";

    /// <summary>
    /// Writing a database in Meep's folder, scoped by its name, as in <c>meep.data.write:shop</c>: Insert, Update and
    /// Delete, which also make the database and its tables (Q760). One named by its file is checked with <see cref="FilesWrite"/>.
    /// </summary>
    public const string DataWrite = "meep.data.write";

    /// <summary>Running a script embedded in a pipeline, scoped by its language, as in <c>meep.scripts.run:lua</c>.</summary>
    public const string ScriptsRun = "meep.scripts.run";

    /// <summary>
    /// Reading a secret from the vault, scoped by the secret's name, as in <c>meep.secrets.read:deepseek</c>. The
    /// vault's own allow-list is the effective gate; this tells pipelines and the verb catalogue what a verb touches.
    /// </summary>
    public const string SecretsRead = "meep.secrets.read";

    /// <summary>Writing a secret, for a verb that stores a refreshed token. Not one of a pipeline's own permissions.</summary>
    public const string SecretsWrite = "meep.secrets.write";

    /// <summary>Watching the daemon: its pipelines, counts and taps. A daemon client's credential must hold it.</summary>
    public const string DaemonObserve = "meep.daemon.observe";

    /// <summary>Sending messages into the daemon's pipelines. A daemon client's credential must hold it.</summary>
    public const string DaemonInject = "meep.daemon.inject";

    /// <summary>Starting, stopping and changing the daemon's pipelines. A daemon client's credential must hold it.</summary>
    public const string DaemonControl = "meep.daemon.control";

    /// <summary>
    /// Sending into another daemon's inboxes over meep://, scoped by inbox, as in <c>meep.peer.send:Frames</c>. The
    /// sending daemon's credential must hold it, and the receiving daemon checks it (meep-transport.md, Q453).
    /// </summary>
    public const string PeerSend = "meep.peer.send";

    /// <summary>
    /// Being sent to over meep://, scoped by the host name a sender writes, as in <c>meep.peer.receive:pi.local</c>. The
    /// receiving daemon's credential must hold it, and the sending daemon checks it (Q453).
    /// </summary>
    public const string PeerReceive = "meep.peer.receive";

    /// <summary>
    /// Being believed about connections and TLS handshakes only the sending daemon saw: the proofs in the families of
    /// the messages it sends over meep:// (Q454, applying Q416).
    /// </summary>
    public const string PeerVouch = "meep.peer.vouch";

    /// <summary>
    /// Reading a pipeline's saved state through the daemon, scoped by the pipeline's name, as in
    /// <c>meep.state.read:greenhouse</c> (state-store.md): <c>meep state show</c>.
    /// </summary>
    public const string StateRead = "meep.state.read";

    /// <summary>Clearing a pipeline's saved state through the daemon, scoped by its name: <c>meep state clear</c>.</summary>
    public const string StateWrite = "meep.state.write";

    /// <summary>
    /// Showing what's said of a sensitive message where it leaves the pipeline by itself, such as an error's text in the
    /// log: <c>reveal</c> under <c>defaults</c> (sensitivity.md, Q846). It's scoped by the highest level it may show, as in
    /// <c>meep.sensitivity.reveal:compromising</c>, which covers the levels below it too. Without a scope that's classified:
    /// nothing shows a grave message.
    /// </summary>
    public const string SensitivityReveal = "meep.sensitivity.reveal";

    /// <summary>
    /// Saying that something is less sensitive than what it was made from: <c>@lower</c>, and <c>@expose</c> for what's
    /// read of a more sensitive ancestor (sensitivity.md, Q844). It's scoped by the highest level it may lower from, as in
    /// <c>meep.sensitivity.lower:compromising</c>, which covers the levels below it too. Without a scope that's classified:
    /// nothing lowers a grave message.
    /// </summary>
    public const string SensitivityLower = "meep.sensitivity.lower";

    /// <summary>
    /// Sending a classified message to another machine, which a line's <c>@clear=classified</c> asks for and whoever vouches
    /// for the pipeline has to agree to (sensitivity.md, Q850). It's asked of the pipeline's own credential. Its only scope
    /// is <c>classified</c>, as in <c>meep.sensitivity.send:classified</c>: less sensitive messages need only <c>@clear</c>,
    /// and nothing lets a grave one out.
    /// </summary>
    public const string SensitivitySend = "meep.sensitivity.send";

    /// <summary>Every permission Meep defines, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } =
        [FilesRead, FilesWrite, NetworkListen, NetworkSend, DataRead, DataWrite, ScriptsRun, SecretsRead, SecretsWrite, DaemonObserve, DaemonInject, DaemonControl, PeerSend, PeerReceive, PeerVouch, StateRead, StateWrite, SensitivityReveal, SensitivityLower, SensitivitySend];

    /// <summary>
    /// What a pipeline's own credential holds when it holds anything (Q252): every permission for what a pipeline does on
    /// the machine. Not the daemon's, which are for the daemon's clients rather than its pipelines.
    /// </summary>
    public static IReadOnlyList<PermissionName> ForPipelines { get; } =
        [new(FilesRead), new(FilesWrite), new(NetworkListen), new(NetworkSend), new(DataRead), new(DataWrite), new(ScriptsRun), new(SecretsRead), new(SensitivityReveal), new(SensitivityLower), new(SensitivitySend)];

    private static readonly Dictionary<string, Permission> s_definitions =
        All.ToDictionary(name => name, name => new Permission(new PermissionName(name)), StringComparer.Ordinal);

    /// <summary>Whether <paramref name="name"/>, without any scope, starts with <c>meep.</c>, the prefix Meep keeps.</summary>
    public static bool IsReserved(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith(Prefix, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="name"/>, without any scope, is one of Meep's own permissions.</summary>
    public static bool IsMeeps(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return s_definitions.ContainsKey(name);
    }

    /// <summary>Meep's own definition of <paramref name="name"/>, with no requirements, or null if it isn't one of Meep's.</summary>
    public static Permission? Definition(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return s_definitions.GetValueOrDefault(name);
    }

    /// <summary>
    /// Why <paramref name="name"/> can't be used, if it starts with <c>meep.</c> but isn't one of Meep's own, such as a
    /// misspelling; or null if it's fine.
    /// </summary>
    public static string? WhyNotKnown(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!IsReserved(name) || IsMeeps(name))
            return null;
        return $"Meep has no permission called {name}: names starting {Prefix} are Meep's own, and Meep has {string.Join(", ", All)}.";
    }

    /// <summary>
    /// Why <paramref name="permission"/> can't be used: its name isn't one Meep knows (<see cref="WhyNotKnown(string)"/>),
    /// or its scope can't be one of that permission's, as a level's has to name a level; or null if it's fine.
    /// </summary>
    public static string? WhyNotKnown(PermissionName permission)
    {
        ArgumentNullException.ThrowIfNull(permission);
        return WhyNotKnown(permission.Name) ?? (LevelScopes.Uses(permission.Name) ? LevelScopes.WhyNot(permission.Name, permission.Scope) : null);
    }
}
