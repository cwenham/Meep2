using Meep2.Modules;
using Meep2.Plugins;
using Meep2.SDK.Messages;
using Meep2.Shared;

namespace Meep2.Cli;

/// <summary>The meep command line, separate from Program so it can be tested in-process.</summary>
public static class MeepCommand
{
    private const string Usage = """
        Usage:
          meep run [--dev] [--watch] [--state] [--otlp <url>] [--sample <share>] [--meep-host-public] [--meep-hosts <hosts>] [--reveal <level>] [--detach] <pipeline>
                                                Run a pipeline until it halts, or until Ctrl+C. It's a file,
                                                - for standard input, an https:// URL, or a file in Git, as
                                                git+https://host/repo.git#file.meep@ref. One from a URL or Git
                                                needs a signature from a key you trust (meep sign), or a pin:
                                                #sha256=… on a URL, a commit's full SHA as Git's ref.
                                                --dev loads unsigned plugins from this machine.
                                                --watch changes the running pipeline when the file changes.
                                                --state saves its modules' state, as the daemon does, in
                                                ~/.meep/state/<name>, and carries it over from the last run.
                                                --otlp sends spans and metrics to an OpenTelemetry collector.
                                                --sample records that share of traces: 0.1 unless it says (1 is all).
                                                --meep-host-public tells clients anywhere this run's ID, when they
                                                ask a Listen, not only those on private addresses.
                                                --meep-hosts gives these hosts, known to be Meep, where messages
                                                come from, as studio.local,10.0.0.5:8080.
                                                --reveal=compromising shows the text of errors about messages up to
                                                that level of sensitivity, which is hidden otherwise.
                                                --detach runs it in the background, with its output in a log.
          meep run --replay <file.meeprec> [--dry[=all]] <pipeline.meep>
                                                Run a pipeline on recorded messages, on the recording's clock: the
                                                modules they were recorded from are stood in for by the recording.
                                                A * in the recording's file name replays each it matches, in order.
                                                --dry stubs outlets and Run, which say what they would have done;
                                                --dry=all stubs Fetch too.
          meep check [--verbose] <pipeline> ...   Load pipelines without running them, and say what's wrong with
                                                them, as the editor would, and what their modules' parameters
                                                mean, such as when an Interval's schedule ticks next.
                                                --verbose adds how sensitive the messages at each module can be.
          meep daemon [--dev] [--otlp <url>] [--sample <share>] [--meep-host-public] [--meep-hosts <hosts>] [--socket-group <group>] [--config <file>] [<file.meep> ...]
                                                Run the daemon, which hosts pipelines, until Ctrl+C. It starts
                                                the files given, and those its settings file lists.
                                                --socket-group lets that group's members connect to its socket,
                                                with credentials.
          meep daemon install [--system --user <name>] [options] [<file.meep> ...]
                                                Run the daemon as a service that starts when you log in, or with
                                                --system --user, run by root, one that starts with this machine
                                                and runs as that user, with its Meep folder in their home
          meep daemon uninstall [--system]      Stop and remove the service
          meep daemon stop                      Stop the daemon
          meep daemon client <name> --permission meep.daemon.observe [--permission …] [--folder <folder>] [--valid <time>]
                                                Make a key and a credential for a client of the daemon, issued by
                                                this machine's authority, in ~/.meep/clients/<name> unless
                                                --folder says, and show how a client uses them
          meep daemon socket                    Show the daemon's socket, in full, and its ID, a line each,
                                                as for ssh host meep daemon socket before ssh -L; MEEP_DAEMON's
                                                if it's set
          meep daemon listener [--config <file>] [--json]
                                                Show where the daemon takes clients from other machines, and the
                                                certificate it shows them, for setting one up over SSH: the
                                                running daemon's, or what its settings say if none is running.
                                                --json has the certificate itself.
          The commands below reach the daemon on its local socket, as its own user. To reach one elsewhere, or
          as anyone else, set MEEP_DAEMON to its https:// address, MEEP_CREDENTIAL and MEEP_IDENTITY to a
          credential holding meep.daemon.observe, .inject or .control and its key, and for mutual TLS,
          MEEP_CLIENT_CERTIFICATE and MEEP_CLIENT_KEY; MEEP_DAEMON_CA trusts the daemon's certificate by its
          authority, or itself.
          meep start [--dev] [--watch] <pipeline>
                                                Start a pipeline in the daemon, from any address meep run takes;
                                                - sends standard input, named with --name <name>
          meep list                             List the daemon's pipelines, and those that ended recently
          meep stop <pipeline>                  Stop one of them, letting its messages finish
          meep reload <pipeline> [--force]      Change a running pipeline to match its file, plugins included.
                                                --force goes ahead though it undoes edits not in the file.
          meep source <pipeline>                Show the text a running pipeline runs from
          meep edit <pipeline> <module> <edit> [--message <text>] [--branch <name>] [--no-save]
                                                Edit a running pipeline, and commit its file to pending, signed
                                                with your SSH key, or write the file if it isn't in Git. The edit
                                                is one of: set <name>=<value>, set <value>,
                                                set @<modifier>[=<value>], unset [<name> | @<modifier>],
                                                rename [<name>], add <module line>, insert <module line>,
                                                remove or remove-branch. In place of a module, defaults and
                                                const take set <name>=<value> and unset <name>, and plugin
                                                takes add <address> and remove <name>.
          meep stats <pipeline> [--watch]       Show each module's counts, once or every second
          meep tap <pipeline> <module> [--where <condition>] [--sample <share>] [--reveal=<level>]
                                                Show the messages passing a module, until Ctrl+C. What's in
                                                messages marked delicate or above is hidden, unless --reveal
                                                gives their level.
          meep inject <pipeline> <module> <text> [--json]
                                                Send a test message into a module
          meep keys trust <name> <type> <key>   Trust plugins signed with someone's SSH key,
          meep keys trust <name> <file.pub>       as their .pub file has it,
          meep keys trust github:<user>           or as their GitHub account has it
          meep keys list                        Show the keys you trust
          meep feeds add <https:// address or folder>
                                                Install #plugin nuget: lines from this NuGet feed too, searched
                                                before nuget.org
          meep feeds remove <feed>              Stop using a NuGet feed; nuget.org is one too
          meep feeds list                       Show the NuGet feeds, in the order they're searched.
                                                MEEP_NUGET_FEEDS, feeds separated by ;, is used in their place
                                                while it's set
          meep trust init [--name <name>]        Set up the trust store, ~/.meep/trust, with this machine's own
                                                authority key, which issues credentials and signs grants
                                                and recordings
          meep trust add-authority <name> <type> <key> [--grants] [--recordings]
          meep trust add-authority <name> <ca.pub> [--grants] [--recordings]
                                                Trust credentials issued by an SSH certificate authority's key,
                                                with --grants, the grants it signs, and with --recordings,
                                                its recordings
          meep trust add-root <file.pem> [<name>]
                                                Trust X.509 certificates that chain to this root or CA
          meep trust revoke <thing> [--key]     Revoke a credential, key, grant ID or certificate, or add a .krl
                                                or .crl list. --key revokes a credential's key, not its serial.
          meep trust issue <key.pub> [--id <name>] [--principals <a,b>] [--valid <+52w>] [--permission <p>]... [--bearer] [--out <file>]
                                                Issue a credential for a key with this machine's authority,
                                                using ssh-keygen. It's valid for 52 weeks unless --valid says.
          meep trust peer [--vouch] [--valid <+52w>]
                                                Make this daemon's peer identity, for meep:// between daemons: a key,
                                                and a credential from this machine's authority that may send and
                                                receive. --vouch lets other daemons believe proofs it passes on.
          meep trust authority                  Show this machine's authority, as another machine's
                                                meep trust add-authority takes it
          meep trust list                       Show what the trust store holds
          meep trust tidy                       Take out expired grants, and revocations of what has expired
          meep peer add [<user>@]<host> [--recordings]
                                                Make this daemon and the one on <host> trust each other for
                                                meep://, over SSH: each gets a trust store and a peer identity
                                                if it hasn't one, and trusts the other's authority. With
                                                --recordings, each trusts the other's recordings too.
          meep sign <folder or files> [--key <private key>]
                                                Sign a plugin's files, or .meep pipeline files, with your SSH key,
                                                using ssh-keygen
          meep pin <file.meep> ...              Pin the files a pipeline includes on their #include lines, and
                                                show its own SHA-256, for #sha256= on its URL
          meep state show <pipeline> [--json] [--reveal=<level>]
                                                Show each module's saved state: its containers, how many entries
                                                and bytes each holds, and when it last changed. --json writes it
                                                all as JSON, entries included, but for what marked messages left
                                                there, which needs --reveal.
          meep state clear <pipeline> [--module <number or verb> | --removed]
                                                Forget a pipeline's saved state, or one module's, or what's kept
                                                from modules taken out of it. A pipeline the daemon is running is
                                                stopped, cleared and started again.
          meep machines [--model <name>] [--json] [--reveal=<level>]
                                                List the daemon's state machines, and where each is
          meep machines forget <model> [<name>] Forget one machine, or every machine of a model
          meep mark database <name or path> <level> [--lower]
                                                Say how sensitive a database is, for every pipeline: delicate,
                                                compromising, classified or grave. What's read from it is at least
                                                that sensitive, and nothing above that is written to it. A name is
                                                one of Meep's databases; a path has a / in it. Lowering a mark
                                                needs --lower. Benign is for a place that's public, where
                                                nothing else may be written.
          meep mark files <pattern> <level> [--lower]
                                                The same, for the files a path or a quoted pattern names
          meep mark list                        Show what's marked, and as what
          meep mark remove database <name or path>
          meep mark remove files <pattern>      Take a mark away
          meep raft init [--address <meep://host:port>] [--heartbeat <200ms>] [--election <2s>]
                                                Make a Raft group of one: this daemon
          meep raft add <host> [--witness]      Add the daemon on <host> as a learner, then a voter or witness
          meep raft remove <member>             Take a member out of the group
          meep raft lead <member>               Hand leadership to a voter; run it on the leader
          meep raft status [--json]             Show the group, its leader, and each member's log and clock
          meep raft members                     List the members
          meep raft note <text>                 Write a note to the group's log; meep raft notes shows them
          meep raft leave [--force]             Leave the group; --force forgets it without asking
          meep replay <file.meeprec>            Show what a recording made by Record holds
          meep replay --print [--from <time>] [--to <time>] <file.meeprec>
                                                Write its messages as JSON, one a line, for reading or for jq
          meep lsp                              Run the language server for editors, over standard input and output
          meep secrets init [--keychain | --passphrase]
                                                Make the vault in ~/.meep/secrets; macOS uses the Keychain by default
          meep secrets set <name> [--provider <p>] [--allow <a,b>] [--stdin]
                                                Store or replace a secret; the value is asked for, hidden
          meep secrets list                     Show the secrets' names, providers and allow-lists
          meep secrets allow <name> --pipeline <a,b> | --plugin <a,b> | --all
                                                Let pipelines or plugins use a secret
          meep secrets remove <name>            Delete a secret
          meep secrets rotate                   Make a new master key and re-encrypt every secret
          meep secrets doctor                   Check the vault's permissions and wrappers
          meep --version                        Show the version
          meep --help                           Show this help
        """;

    /// <summary>
    /// Runs a command. Returns the exit code: 0 if it ran, 1 if the pipeline file couldn't be read or loaded, 2 for
    /// bad usage, and 3 if the pipeline's error policy stopped it. Errors the pipeline leaves unhandled are written to
    /// <paramref name="error"/>, with notices such as a branch the error policy stopped, and don't change the exit
    /// code (Q84).
    /// </summary>
    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken) =>
        RunAsync(args, output, error, home: null, cancellationToken);

    /// <summary>
    /// Runs a command, with <paramref name="home"/> as Meep's folder instead of <c>MEEP_HOME</c> or <c>~/.meep</c>,
    /// for tests.
    /// </summary>
    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, string? home, CancellationToken cancellationToken) =>
        RunAsync(args, output, error, home is null ? PluginOptions.ForUser() : new PluginOptions { Home = home }, cancellationToken);

    /// <summary>Runs a command with these plugin settings, for tests. <c>--dev</c> turns developer mode on.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, PluginOptions plugins, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(plugins);
        var context = new CommandContext(plugins, output, error, cancellationToken);
        return args switch
        {
            ["--help"] or ["-h"] or ["help"] => await WriteAsync(output, Usage, 0).ConfigureAwait(false),
            ["--version"] or ["version"] => await WriteAsync(output, $"meep {Build.Version} on .NET {Environment.Version}", 0).ConfigureAwait(false),
            ["run", .. var rest] => await RunAsync(context, rest).ConfigureAwait(false),
            ["check", .. var files] when files.Any(f => f != "--verbose") => await CheckCommand.RunAsync(files, context.Options(), output, cancellationToken).ConfigureAwait(false),
            ["check", ..] => await WriteAsync(error, CheckCommand.Usage, 2).ConfigureAwait(false),
            ["daemon", "install", .. var rest] => ServiceTarget.Parse(rest, error) is { } target && HostSettings.Parse(target.Rest, error) is { Detach: false } install
                ? await DaemonCommands.InstallAsync(target, install, context.Options(), output, error, cancellationToken).ConfigureAwait(false)
                : 2,
            ["daemon", "client", var name, .. var rest] => await DaemonCommands.ClientCredentialAsync(name, rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["daemon", "socket"] => await DaemonCommands.SocketAsync(context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["daemon", "listener", .. var rest] => await ListenerCommand.RunAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["daemon", "uninstall"] => await DaemonCommands.UninstallAsync(false, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["daemon", "uninstall", "--system"] => await DaemonCommands.UninstallAsync(true, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["daemon", .. var rest] when rest is not ["stop"] => await DaemonAsync(context, rest).ConfigureAwait(false),
            ["daemon", "stop"] or ["start", ..] or ["list"] or ["stop", _] or ["stats", ..] or ["tap", ..] or ["inject", ..] or ["reload", ..] or ["source", _] or ["edit", ..] =>
                await ClientAsync(context, args).ConfigureAwait(false),
            ["keys", "trust", .. var key] when key.Length > 0 => await KeysCommands.TrustAsync(key, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["keys", "trust"] => await WriteAsync(error, KeysCommands.TrustUsage, 2).ConfigureAwait(false),
            ["keys", "list"] => await KeysCommands.ListAsync(context.Options(), output, error).ConfigureAwait(false),
            ["feeds", "add", var feed] => await FeedsCommands.AddAsync(feed, context.Options(), output, error).ConfigureAwait(false),
            ["feeds", "remove", var feed] => await FeedsCommands.RemoveAsync(feed, context.Options(), output, error).ConfigureAwait(false),
            ["feeds", "list"] => await FeedsCommands.ListAsync(context.Options(), output, error).ConfigureAwait(false),
            ["feeds", ..] => await WriteAsync(error, FeedsCommands.Usage, 2).ConfigureAwait(false),
            ["trust", "init"] => await TrustCommands.InitAsync(null, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "init", "--name", var name] => await TrustCommands.InitAsync(name, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "add-authority", .. var rest] when rest.Length > 0 =>
                await TrustCommands.AddAuthorityAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "add-authority"] => await WriteAsync(error, TrustCommands.AddAuthorityUsage, 2).ConfigureAwait(false),
            ["trust", "add-root", var file] => await TrustCommands.AddRootAsync(file, null, context.Options(), output, error).ConfigureAwait(false),
            ["trust", "add-root", var file, var name] => await TrustCommands.AddRootAsync(file, name, context.Options(), output, error).ConfigureAwait(false),
            ["trust", "add-root", ..] => await WriteAsync(error, TrustCommands.AddRootUsage, 2).ConfigureAwait(false),
            ["trust", "revoke", .. var rest] => await TrustCommands.RevokeAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "issue", .. var rest] => await TrustCommands.IssueAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "peer", .. var rest] => await TrustCommands.PeerAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["trust", "list"] => await TrustCommands.ListAsync(context.Options(), output, error).ConfigureAwait(false),
            ["trust", "authority"] => await TrustCommands.AuthorityAsync(context.Options(), output, error).ConfigureAwait(false),
            ["peer", "add", .. var rest] => await PeerCommands.AddAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["peer", ..] => await WriteAsync(error, PeerCommands.AddUsage, 2).ConfigureAwait(false),
            ["trust", "tidy"] => await TrustCommands.TidyAsync(context.Options(), output, error).ConfigureAwait(false),
            ["sign", .. var rest] when rest is [.., "--key", _] && rest.Length > 2 =>
                await KeysCommands.SignAsync(rest[..^2], rest[^1], context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["sign", .. var rest] when rest.Length > 0 && !rest.Contains("--key") =>
                await KeysCommands.SignAsync(rest, keyPath: null, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["pin", .. var rest] when rest.Length > 0 => await Pinning.PinAsync(rest, output, error).ConfigureAwait(false),
            ["state", .. var rest] => await StateCommands.RunAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["machines", .. var rest] => await MachinesCommands.RunAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["mark", .. var rest] => await new MarkCommand(context).RunAsync(rest).ConfigureAwait(false),
            ["raft", .. var rest] => await RaftCommands.RunAsync(rest, context.Options(), output, error, cancellationToken).ConfigureAwait(false),
            ["replay", .. var rest] => await ReplayCommands.RunAsync(rest, context.Options().Home, output, error).ConfigureAwait(false),
            ["secrets", .. var rest] => await SecretsCommands.RunAsync(rest, context.Options().Home, output, error, cancellationToken).ConfigureAwait(false),
            ["lsp"] => await LspAsync(context).ConfigureAwait(false),
            [] => await WriteAsync(error, Usage, 2).ConfigureAwait(false),
            _ => await NotUnderstoodAsync(error, args).ConfigureAwait(false),
        };
    }

    private static async Task<int> WriteAsync(TextWriter writer, string text, int code)
    {
        await writer.WriteLineAsync(text).ConfigureAwait(false);
        return code;
    }

    private static async Task<int> NotUnderstoodAsync(TextWriter error, string[] args)
    {
        await error.WriteLineAsync($"meep doesn't understand: {string.Join(' ', args)}").ConfigureAwait(false);
        await error.WriteLineAsync(Usage).ConfigureAwait(false);
        return 2;
    }

    // meep run: runs one pipeline here, or in the background with --detach.
    private static async Task<int> RunAsync(CommandContext context, string[] rest)
    {
        if (HostSettings.Parse(rest, context.Error) is not { Files: [_], Config: null } run)
            return await WriteAsync(context.Error, "meep run takes one pipeline file, with --dev, --watch, --state, --otlp <url>, --sample <share>, --meep-host-public, --meep-hosts <hosts>, --detach, --reveal <level>, --replay <recording> or --dry.", 2).ConfigureAwait(false);
        if ((run.Replay is not null || run.Dry != Meep2.SDK.Modules.DryRun.Off) && (run.Detach || run.Watch))
            return await WriteAsync(context.Error, "meep run --replay and --dry run in the foreground and don't follow their file, so they can't have --detach or --watch.", 2).ConfigureAwait(false);
        if ((run.Replay is not null || run.Dry != Meep2.SDK.Modules.DryRun.Off) && run.State)
            return await WriteAsync(context.Error, "meep run --replay and --dry don't save state: they'd overwrite what a real run saved.", 2).ConfigureAwait(false);
        if (run.Detach)
            return await Detaching.StartAsync(run, context.Plugins.Home, context.Output, context.Error, context.Cancellation).ConfigureAwait(false);
        // A run is a Meep host of its own, with an ID for this run: other Meep hosts count what it sends by
        // it, and its spans and metrics carry it as service.instance.id.
        var instance = Guid.NewGuid().ToString();
        using var telemetry = Telemetry.Start(run.Otlp, run.Sample, instance);
        if (run.MeepHostPublic)
            MeepHosts.AnswerAnyone = true;
        MeepHosts.Configure(run.MeepHosts);
        return await new FileRun(context with { Plugins = context.Options(run.DeveloperMode) }, run.Files[0], run.Watch, instance) { Replay = run.Replay, Dry = run.Dry, Reveal = run.Reveal, SaveState = run.State }.RunAsync().ConfigureAwait(false);
    }

    // meep daemon: runs the daemon in the foreground.
    private static async Task<int> DaemonAsync(CommandContext context, string[] rest)
    {
        if (HostSettings.Parse(rest, context.Error) is not { Detach: false, Reveal: Sensitivity.Unmarked } daemon)
            return await WriteAsync(context.Error, "meep daemon takes pipeline files to start, with --dev, --otlp <url>, --sample <share>, --meep-host-public, --meep-hosts <hosts>, --socket-group <group> or --config <file>. To run it in the background, use meep daemon install.", 2).ConfigureAwait(false);
        // meep daemon status, say: a command there isn't, rather than a pipeline to start a daemon for.
        if (daemon.Files.FirstOrDefault(IsWordNotFile) is { } word)
            return await WriteAsync(context.Error, $"There's no command meep daemon {word}, nor a pipeline file called {word}. meep daemon runs the daemon, meep daemon socket says whether it's running and where, and meep list says what it runs.", 2).ConfigureAwait(false);
        return await DaemonCommands.RunAsync(daemon, context.Options(daemon.DeveloperMode), context.Output, context.Error, context.Cancellation).ConfigureAwait(false);
    }

    // A word alone, as a command is, with no file of that name: a pipeline's file has an extension or a folder.
    private static bool IsWordNotFile(string word) => word.All(c => char.IsAsciiLetter(c) || c == '-') && !File.Exists(word);

    // The commands that ask the daemon for something.
    private static async Task<int> ClientAsync(CommandContext context, string[] args)
    {
        var code = await DaemonCommands.ClientAsync(args, context.Options(), context.Output, context.Error, context.Cancellation).ConfigureAwait(false);
        return code >= 0 ? code : await NotUnderstoodAsync(context.Error, args).ConfigureAwait(false);
    }

    // The language server for editors: LSP over standard input and output.
    private static async Task<int> LspAsync(CommandContext context)
    {
        await using var input = Console.OpenStandardInput();
        await using var stdout = Console.OpenStandardOutput();
        return await new LanguageServer(input, stdout, context.Options() with { Offline = true }).RunAsync(context.Cancellation).ConfigureAwait(false);
    }

    /// <summary>Which build of Meep this is.</summary>
    internal static MeepBuild Build { get; } = MeepBuild.Of(typeof(MeepCommand).Assembly);
}
