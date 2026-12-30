using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.SDK.Modules;
using Meep2.Security;

namespace Meep2.Runtime.Internal;

/// <summary>
/// What a module's context forwards to its place in the pipeline, the same for sources and for modules that handle
/// messages.
/// </summary>
/// <typeparam name="TNode">The kind of place the module has, so each context reaches its own node's members.</typeparam>
internal abstract class NodeContext<TNode>(TNode node) : ModuleContext, IPipelineContext
    where TNode : Node
{
    public PipelineOptions Options => node.Pipeline.Options;

    /// <summary>The module's place in the pipeline.</summary>
    protected TNode Node => node;

    public override ModuleInfo Module => node.Info;

    public override CancellationToken Stopping => node.Pipeline.StoppingToken;

    public override string PipelineName => node.Pipeline.Name;

    public override string? PluginName => node.Instances.FirstOrDefault()?.GetType().Assembly.GetName().Name;

    private ISecretStore? _secrets;

    // The secrets this module has read, by name: a token it announces must be one of them (Q679).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _secretsRead = new(StringComparer.Ordinal);

    internal override ISecretStore? SecretStore =>
        _secrets ??= Options.SecretStore?.Invoke(Asker()) is { } store ? new RecordingSecretStore(store, _secretsRead) : null;

    // Who the vault is told is asking: the pipeline and who vouches for it, as its verification has it (with the client
    // that started it), and the plugin and the key that signed it, from its load context (Q674).
    private SecretAsker Asker()
    {
        var type = node.Instances.FirstOrDefault()?.GetType();
        return new SecretAsker(PipelineName, node.Pipeline.Credential.Subject as PipelineCredential ?? Options.Credential, Module)
        {
            Plugin = type?.Assembly.GetName().Name,
            PluginKey = type is null ? null : (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(type.Assembly) as IPluginOrigin)?.SignerKey,
        };
    }

    public override string? Database => node.Pipeline.Options.Database;

    public override bool TakesOnlyErrors => node.Options.Errors == ErrorDelivery.Only;

    public override string MeepFolder => Options.MeepFolder
        ?? throw new NotSupportedException("This pipeline has no Meep folder, so a plugin can't read its settings.");

    public override TimeProvider Time => node.Pipeline.Options.Time;

    public override int KeyLimit => node.Pipeline.Options.KeyLimit;

    public override DayOfWeek WeekStart => node.Pipeline.Options.WeekStart;

    public override string? PipelineText => node.Pipeline.Options.Text;

    public override IReadOnlySet<string> FamNames => node.Pipeline.Options.FamNames;

    public override DryRun Dry => node.Pipeline.Options.Dry;

    public override Meep2.SDK.State.ModuleState State => node.StateFor(Module.Inflection);

    public override void WouldHave(Message message, string? target, bool emit = true, string? refused = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var would = new WouldHave(Module.ToString(), target, message) { Refused = refused };
        node.Pipeline.Options.WouldHave?.Invoke(node.Pipeline.Discretion.Of(would));
        if (emit)
            Emit(would);
    }

    public override IRecordingSigner RecordingSigner()
    {
        if (node.Pipeline.Options.Trust?.Current is not { } store)
            return base.RecordingSigner();
        try
        {
            return store.Folder.RecordingSigner();
        }
        catch (TrustStoreException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
    }

    public override PeerTrust PeerTrust =>
        node.Pipeline.Options.Trust is { } trust
            ? new PipelinePeerTrust(trust, node.Pipeline.Options.MeepNames)
            : base.PeerTrust;

    public override string? RecordingAuthority(string signingKey)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        if (node.Pipeline.Options.Trust?.Current is not { } store)
            return null;
        try
        {
            return store.RecordingAuthority(PublicKey.Parse("the recording's signer", signingKey))?.Name;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public override System.Collections.Concurrent.ConcurrentDictionary<string, object> Shared => node.Pipeline.Shared;

    public override void CountBytes(long received, long sent) => node.Counters.CountBytes(received, sent);

    public override void Listening(string? address) => node.PeerCounts.ListeningAt = address is null ? null : new PeerCounts.ListeningPlace(address, null);

    public override void Listening(string? address, ListeningService? service)
    {
        // A token the module hasn't read isn't announced: otherwise a module could have the gateway send it another
        // pipeline's token, which it couldn't read itself (Q679).
        if (address is not null && service?.Token is { } token
            && !(SecretName.TryParse(token, out var name) && _secretsRead.ContainsKey(name.Value)))
        {
            node.Pipeline.Notify($"{Module} in {PipelineName} said {address} takes the secret \"{token}\" as its token, but hasn't read that secret, so it isn't listed for discovery.");
            service = null;
        }
        node.PeerCounts.ListeningAt = address is null ? null : new PeerCounts.ListeningPlace(address, service);
    }

    // A module's store, noting each secret it reads.
    private sealed class RecordingSecretStore(ISecretStore inner, System.Collections.Concurrent.ConcurrentDictionary<string, bool> read) : ISecretStore
    {
        public async ValueTask<SecretLease> GetAsync(SecretName name, CancellationToken cancellationToken)
        {
            var lease = await inner.GetAsync(name, cancellationToken).ConfigureAwait(false);
            read[name.Value] = true;
            return lease;
        }

        public ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

        public ValueTask<OwnKey> OwnKeyAsync(string purpose, CancellationToken cancellationToken) => inner.OwnKeyAsync(purpose, cancellationToken);
    }

    public override string? HostId => node.Pipeline.Options.HostId;

    public override Meep2.SDK.Machines.IMachineStore Machines => node.Pipeline.Options.Machines ?? base.Machines;

    public override string? Origin => node.Origin;

    public override Tally Arrival(string from) => node.PeerCounts.ArrivalFrom(from);

    public override Tally Destination(string endpoint) => node.PeerCounts.DestinationAt(endpoint);

    public override void CountDenied() => node.Counters.Denied();

    public override void Notice(string text, bool quotesMessages = true) =>
        node.Pipeline.Notify($"{node.Info} {node.Pipeline.Discretion.Notice(node, text, quotesMessages)}");

    public override Sensitivity SensitivityOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return node.Pipeline.Marks.Of(path);
    }

    /// <summary>
    /// Makes a new message at least as sensitive as <paramref name="taken"/>, what the module took other than in a message.
    /// Its line's <c>@lower</c> still counts after that, as it does for what a message brings.
    /// </summary>
    protected static void Raise(Message message, Sensitivity taken)
    {
        if (taken > Sensitivity.Unmarked && taken > message.Sensitivity && !message.IsStamped)
            message.SetSensitivity(taken);
    }

    internal override string? WhyNotHeld(string permission, Message? message, PermissionTarget? target) =>
        node.Pipeline.Gates.WhyNot(message ?? node.Pipeline.Credential, Named(permission), target, Proofs);

    internal override NotClearedException? WhyNotCleared(Sensitivity level, Exit exit) =>
        node.Pipeline.Clearing.WhyNot(node, Module, level, exit);

    internal override Message? OwnCredential => node.Pipeline.Credential;

    internal override bool AllowsWithin(PermissionName held, string name, PermissionTarget target) =>
        Targets.Allows(held, name, Targets.Lazy(target));

    // Permissions as verbs name them, read once each: a verb checks the same few for every message.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PermissionName> s_named = new(StringComparer.Ordinal);

    private static PermissionName Named(string permission)
    {
        if (s_named.TryGetValue(permission, out var named))
            return named;
        named = PermissionName.Parse(permission);
        if (s_named.Count < 1024)
            s_named.TryAdd(permission, named);
        return named;
    }

    internal override IReadOnlyList<Credential> HeldBy(string permission, Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var gates = node.Pipeline.Gates;
        var store = gates.Store;
        var basis = gates.Resolve(PermissionName.Parse(permission), store, Proofs);
        if (store is null || basis.Problem is not null)
            return [];
        return gates.Lines(store).Holders(message, new Requirement(basis.Permission) { Name = basis.Name, Proofs = basis.Proofs });
    }

    // The kinds of proof the module's checks need: its inflection's, or the line's @proof.
    private ProofSet Proofs => node is InflectionNode inflection ? inflection.Proofs : ProofSet.Of(node.Options.Proofs);
}

/// <summary>A module's context that reaches its pipeline's options, for the runtime's own verbs, such as <c>Verify</c>.</summary>
internal interface IPipelineContext
{
    /// <summary>The pipeline's options.</summary>
    PipelineOptions Options { get; }
}
