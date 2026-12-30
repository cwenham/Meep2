using Meep2.Daemon;
using Meep2.Meeplang.Hosting;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Plugins;
using Meep2.Runtime;
using Meep2.Runtime.Machines;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Secrets;
using Meep2.Security;

namespace Meep2.Cli;

/// <summary>
/// <c>meep run</c>'s pipeline, run here: the fixed bootstrap pipeline reads the file, parses it, installs its plugins,
/// builds the pipeline and hosts it, and with <c>--watch</c> the running pipeline follows its file (goal 4). Its
/// exit code says how it ended.
/// </summary>
/// <param name="context">The plugin settings, where to write, and Ctrl+C.</param>
/// <param name="file">The pipeline's file or address.</param>
/// <param name="watch">Whether to reload it whenever its file changes.</param>
/// <param name="hostId">The ID of this run as a Meep host, if it has one.</param>
internal sealed class FileRun(CommandContext context, string file, bool watch, string? hostId)
{
    private readonly ModuleRegistry _registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).AddAssembly(RuntimeModules.Assembly);
    private PipelineWatcher? _watcher;
    private TrustStoreSource? _trust;
    private MarksSource? _marks;
    private LocalMachinesWhenUsed? _machines;
    private SecretStoreProvider? _secrets;
    private ReplayRun? _replay;
    private int _exitCode;

    /// <summary>The recording to run the pipeline on, with <c>--replay</c>, or null to run it live.</summary>
    public string? Replay { get; init; }

    /// <summary>Whether to save the pipeline's state, with <c>--state</c>, in the folder the daemon would use for its name (Q507).</summary>
    public bool SaveState { get; init; }

    /// <summary>Whether it's a dry run, with <c>--dry</c>: what the stubbed modules would have done is written out.</summary>
    public DryRun Dry { get; init; }

    /// <summary>
    /// How sensitive a message may be for the text of errors about it to be shown, with <c>--reveal</c>
    /// (sensitivity.md, Q846). The person running it asked, so the pipeline needs no permission for it.
    /// </summary>
    public Sensitivity Reveal { get; init; } = Sensitivity.Unmarked;

    /// <summary>
    /// Where <c>WriteLine</c> writes, which decides how sensitive a line may be (sensitivity.md, Q848): your own terminal,
    /// or, when the output goes to a file or another program, as a background run's does, the same as a log.
    /// </summary>
    public OutputPlace Output { get; init; } = Console.IsOutputRedirected ? OutputPlace.Log : OutputPlace.Terminal;

    /// <summary>Runs the pipeline until it ends or Ctrl+C. Returns 0, or 1 if it didn't load, 2 for a bad address, 3 if it stopped on an error.</summary>
    public async Task<int> RunAsync()
    {
        _registry.Add<WriteLine, WriteLineParameters>("WriteLine", parameters => new WriteLine(parameters, context.Output));

        // A file on this machine is read as it is; anything else, from its address, checked as it must be (goal 7).
        PipelineAddress address;
        try
        {
            address = PipelineAddress.Parse(file);
        }
        catch (FormatException exception)
        {
            Log(exception.Message);
            return 2;
        }
        if (watch && !address.IsFile)
        {
            Log($"Only a file on this machine can be watched, and {file} isn't one.");
            return 2;
        }
        if (Replay is not null)
        {
            if (!address.IsFile)
            {
                Log($"Only a file on this machine can be replayed into, and {file} isn't one.");
                return 2;
            }
            if ((_replay = ReplayRun.Prepare(file, Replay, Log)) is null)
                return 1;
        }
        try
        {
            await using var pipeline = Bootstrap(address).Build();
            await pipeline.RunAsync(context.Cancellation).ConfigureAwait(false);
            if (_replay?.Replaying is { } replaying)
                await replaying.ConfigureAwait(false);
            return _exitCode;
        }
        finally
        {
            _watcher?.Dispose();
            _trust?.Dispose();
            _machines?.Dispose();
            if (_secrets is not null)
                await _secrets.DisposeAsync().ConfigureAwait(false);
        }
    }

    private PipelineBuilder Bootstrap(PipelineAddress address)
    {
        var plugins = context.Plugins;
        var hosted = HostedOptions(address);
        var builder = new PipelineBuilder("bootstrap", BootstrapOptions());
        builder.Chain(
            address.IsFile
                ? builder.AddSource(() => new Read(new ReadParameters { Path = file }))
                : builder.AddSource(() => new ReadPipeline(address, plugins, Console.In)),
            builder.Add(() => new Parse()),
            builder.Add(() => new Install(_registry, new PluginInstaller(plugins))),
            builder.Add(() => new Build(_registry, hosted)),
            builder.Add(() => new Host(context.Error, running: Running, starting: VaultBeforeStart.Opening(_secrets!, attempts: 3))));
        return builder;
    }

    // Once the pipeline runs: tells meep run --detach so, and with --watch, starts following its file.
    private void Running(BuiltPipeline built)
    {
        Detaching.Running();
        _replay?.Start(built.Pipeline, context.Cancellation);
        if (watch && _watcher is null && built.Live is { } live)
        {
            var path = Path.GetFullPath(file);
            _watcher = new PipelineWatcher(
                path,
                built.Pipeline.Name,
                token => Reloading.ReloadAsync(live, path, _registry, context.Plugins, token),
                Log,
                () => [.. live.Syntax.Included.Select(i => i.Source.Path), .. live.Templates.Files],
                () => live.Templates.Folders);
            Log($"Watching {path} for changes.");
        }
    }

    // The pipeline's own options: its errors and notices go to standard error. The trust store is only read and
    // watched once a Verify asks for it.
    private PipelineOptions HostedOptions(PipelineAddress address)
    {
        var options = LiveOptions(address);
        if (Dry != DryRun.Off)
            options = options with { Dry = Dry, WouldHave = WriteWouldHave };
        return _replay?.Apply(options) ?? options;
    }

    // A dry run's output: what each stubbed module would have done, one a line.
    private void WriteWouldHave(WouldHave would)
    {
        lock (context.Output)
            context.Output.WriteLine(would.ToString());
    }

    private PipelineOptions LiveOptions(PipelineAddress address) => new()
    {
        HostId = hostId,
        MeepFolder = context.Plugins.Home,
        State = SaveState ? new StateSettings { Home = context.Plugins.Home } : null,
        // With --state, machines are kept where a daemon on this Meep folder keeps its own (change-check.md, Q557).
        Machines = SaveState ? _machines ??= new LocalMachinesWhenUsed(LocalMachines.For(context.Plugins.Home)) : null,
        // A file read here earns its credential now; one from elsewhere gets what Build finds on its PipelineText.
        Credential = address.IsFile ? PipelineSources.CredentialForFile(file) : PipelineCredential.None("it came from somewhere that didn't say who vouches for it"),
        Trust = _trust ??= TrustStoreSource.Watching(TrustFolder.In(context.Plugins.Home), Log),
        Marks = _marks ??= MarksSource.In(context.Plugins.Home, Log),
        SecretStore = (_secrets ??= new SecretStoreProvider(VaultOptions()) { Ask = CanAsk ? AskAsync : null }).For,
        LogError = Log,
        Reveal = Reveal,
        Output = Output,
        Notice = Log,
    };

    // Whether the person can be asked about a secret's allow-list (Q675): there's a terminal to ask on and answer from,
    // so not when the pipeline itself came in on standard input.
    private static bool CanAsk => !Console.IsInputRedirected && !Console.IsErrorRedirected;

    // Asks whether a module may read a secret its allow-list doesn't name: for this run, always, or not (Q675).
    private async ValueTask<SecretAnswer> AskAsync(SecretQuestion question, CancellationToken cancellationToken)
    {
        lock (context.Error)
        {
            context.Error.WriteLine(question.ToString());
            context.Error.Write("Allow it? [y] this run, [a] always, [N] no: ");
            context.Error.Flush();
        }
        // Console.ReadLine can't be cancelled, so a stop leaves it waiting on a thread of its own rather than the module.
        var line = await Task.Run(Console.In.ReadLine, CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
        var answer = line?.Trim().ToLowerInvariant() switch
        {
            "y" or "yes" => SecretAnswer.ThisRun,
            "a" or "always" => SecretAnswer.Always,
            _ => SecretAnswer.No,
        };
        Log(answer switch
        {
            SecretAnswer.ThisRun => "Allowed until this run ends.",
            SecretAnswer.Always => $"Added {question.Entry} to the allow-list of {question.Secret.Value}.",
            _ => $"Refused. meep secrets allow {question.Secret.Value} {SecretUse.Of(question.Asker).AllowArguments()} allows it later.",
        });
        return answer;
    }

    // The vault: opened before a pipeline that reads secrets starts, or else on the first secret a module reads, with a
    // passphrase from a systemd credential, MEEP_VAULT_PASSPHRASE_FILE or MEEP_VAULT_PASSPHRASE (VaultPassphrase), or else the
    // terminal, if it needs one.
    private SecretStoreOptions VaultOptions() => new()
    {
        Home = context.Plugins.Home,
        Passphrase = _ => ValueTask.FromResult(VaultPassphrase.FromEnvironment() ?? SecretsCommands.AskHidden("Vault passphrase: ", SecretsCommands.PassphraseInstead)),
    };

    // The bootstrap's: why loading failed, or why the pipeline stopped, sets the exit code.
    private PipelineOptions BootstrapOptions() => new()
    {
        Credential = PipelineCredential.Owner("it's Meep's own, loading a pipeline"),
        MeepFolder = null,
        UnhandledError = e =>
        {
            switch (e)
            {
                case PipelineStoppedMessage:
                    Fail(3, text: null); // the pipeline's notice already said why
                    break;
                case MeeplangErrorMessage meeplang:
                    Fail(1, string.Join(Environment.NewLine, meeplang.Diagnostics));
                    break;
                default:
                    Fail(1, $"error: {e.Error}");
                    break;
            }
        },
        Notice = Log,
    };

    private void Log(string text)
    {
        lock (context.Error)
            context.Error.WriteLine(text);
    }

    private void Fail(int code, string? text)
    {
        Interlocked.CompareExchange(ref _exitCode, code, 0);
        if (text is not null)
            Log(text);
    }
}
