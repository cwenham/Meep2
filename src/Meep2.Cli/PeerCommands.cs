using System.ComponentModel;
using Meep2.Plugins;
using Meep2.Shared;

namespace Meep2.Cli;

/// <summary>
/// <c>meep peer add &lt;host&gt;</c>: makes this daemon and another trust each other for meep://, doing on both machines
/// what would otherwise be done by hand, and showing each step (meep-transport.md, Q467).
/// </summary>
internal static class PeerCommands
{
    public const string AddUsage = "Make this daemon and another trust each other for meep:// as: meep peer add [<user>@]<host> [--recordings].";

    // meep peer add [<user>@]<host> [--recordings]: over SSH.
    public static async Task<int> AddAsync(string[] words, PluginOptions options, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var recordings = words.Contains("--recordings");
        if (words.Where(word => word != "--recordings").ToArray() is not [var destination] || destination.StartsWith('-'))
        {
            await error.WriteLineAsync(AddUsage).ConfigureAwait(false);
            return 2;
        }
        var there = new SshMeep(destination);
        return await new PeerSetup(options, there, output, error).RunAsync(recordings, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The other machine's <c>meep</c>, as <see cref="PeerSetup"/> reaches it: over SSH, or in tests, in this process.</summary>
internal interface IRemoteMeep
{
    /// <summary>The other machine's name, as a person would call it.</summary>
    string Host { get; }

    /// <summary>Runs <c>meep</c> with <paramref name="arguments"/> there, and returns what it said.</summary>
    /// <exception cref="Win32Exception">The program that reaches it isn't there to run.</exception>
    Task<ProgramResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>The command a person would type here to run <c>meep</c> with <paramref name="arguments"/> there.</summary>
    string Manual(IReadOnlyList<string> arguments);
}

/// <summary>
/// The other machine's <c>meep</c> over SSH, with the SSH keys and settings this user has already. It looks in
/// <c>~/.local/bin</c> too, where Meep's installer puts it, since a command run over SSH doesn't read the login profile
/// that adds it to the PATH.
/// </summary>
/// <param name="destination">Where SSH connects: a host, or <c>user@host</c>, or a name from <c>~/.ssh/config</c>.</param>
internal sealed class SshMeep(string destination) : IRemoteMeep
{
    /// <inheritdoc/>
    public string Host { get; } = destination[(destination.LastIndexOf('@') + 1)..];

    /// <inheritdoc/>
    public Task<ProgramResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        ProgramRunner.RunAsync("ssh", ["-o", "ConnectTimeout=15", destination, Command(arguments)], cancellationToken: cancellationToken);

    /// <inheritdoc/>
    /// <remarks>The command is quoted whole, so a shell here passes <c>$HOME</c> and <c>$PATH</c> on to the other machine's.</remarks>
    public string Manual(IReadOnlyList<string> arguments) => $"ssh {destination} {Quote(Command(arguments))}";

    // The command the remote shell runs, each argument quoted for it.
    private static string Command(IReadOnlyList<string> arguments) =>
        "PATH=\"$HOME/.local/bin:$PATH\" meep " + string.Join(' ', arguments.Select(Quote));

    private static string Quote(string word) =>
        word.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '+' or '=' or '@')
            ? word
            : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

/// <summary>
/// The steps of <c>meep peer add</c>: each machine gets a trust store and a peer identity if it hasn't one, then trusts
/// the other's authority. Each step says what it did as it's done; one that fails says why, and what's left to do by
/// hand.
/// </summary>
/// <param name="options">This machine's Meep folder.</param>
/// <param name="there">The other machine's <c>meep</c>.</param>
/// <param name="output">Where each step is told.</param>
/// <param name="error">Where a failure is told.</param>
internal sealed class PeerSetup(PluginOptions options, IRemoteMeep there, TextWriter output, TextWriter error)
{
    private int _step;

    /// <summary>Runs every step, stopping at the first that fails; 0 if all succeeded.</summary>
    /// <param name="recordings">Whether each also trusts the recordings the other signs.</param>
    /// <param name="cancellationToken">Stops it between steps, or kills a command running on the other machine.</param>
    public async Task<int> RunAsync(bool recordings, CancellationToken cancellationToken)
    {
        await output.WriteLineAsync($"Making this machine and {there.Host} trust each other for meep://:").ConfigureAwait(false);
        string[] init = ["trust", "init"];
        string[] peer = ["trust", "peer"];
        string[] authority = ["trust", "authority"];
        if (await HereAsync("the trust store", init, cancellationToken).ConfigureAwait(false) is null
            || await HereAsync("the peer identity", peer, cancellationToken).ConfigureAwait(false) is null
            || await ThereAsync("the trust store", init, cancellationToken).ConfigureAwait(false) is null
            || await ThereAsync("the peer identity", peer, cancellationToken).ConfigureAwait(false) is null)
            return 1;

        // Each authority as "name type key", as the other's add-authority takes it.
        if (await HereAsync("this machine's authority", authority, cancellationToken, quiet: true).ConfigureAwait(false) is not { } ours
            || await ThereAsync($"{there.Host}'s authority", authority, cancellationToken, quiet: true).ConfigureAwait(false) is not { } theirs)
            return 1;
        string[] also = recordings ? ["--recordings"] : [];
        if (await HereAsync($"trusting {there.Host}'s authority", ["trust", "add-authority", .. theirs.Split(' '), .. also], cancellationToken).ConfigureAwait(false) is null
            || await ThereAsync("trusting this machine's authority", ["trust", "add-authority", .. ours.Split(' '), .. also], cancellationToken).ConfigureAwait(false) is null)
            return 1;

        await output.WriteLineAsync($"""
            Done. Each daemon takes the other's meep:// connections now, without a restart. To try it, run a pipeline
            with Listen "meep:///Inbox" on {there.Host}, and one with Send "meep://{there.Host}/Inbox" here.
            """).ConfigureAwait(false);
        return 0;
    }

    // A step on this machine; its first line of output, or null if it failed.
    private async Task<string?> HereAsync(string what, string[] arguments, CancellationToken cancellationToken, bool quiet = false)
    {
        var said = new StringWriter();
        var failed = new StringWriter();
        var code = await MeepCommand.RunAsync(arguments, said, failed, options, cancellationToken).ConfigureAwait(false);
        return await TellAsync("Here", what, new ProgramResult(code, said.ToString(), failed.ToString()), $"meep {string.Join(' ', arguments)}", quiet).ConfigureAwait(false);
    }

    // A step on the other machine; its first line of output, or null if it failed.
    private async Task<string?> ThereAsync(string what, string[] arguments, CancellationToken cancellationToken, bool quiet = false)
    {
        ProgramResult result;
        try
        {
            result = await there.RunAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            result = new ProgramResult(127, "", "ssh isn't installed here, so the other machine can't be reached.");
        }
        return await TellAsync($"On {there.Host}", what, result, there.Manual(arguments), quiet).ConfigureAwait(false);
    }

    // Says how a step went: its first line, or why it failed and how to do it by hand.
    private async Task<string?> TellAsync(string where, string what, ProgramResult result, string manual, bool quiet)
    {
        var first = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (result.Succeeded)
        {
            if (!quiet)
                await output.WriteLineAsync($"{++_step,2}. {where}, {what}: {first}").ConfigureAwait(false);
            return first;
        }
        await error.WriteLineAsync($"""
            {++_step,2}. {where}, {what}, failed: {result.Said}
            Put that right and run meep peer add again; the steps that are done already are left as they are. Or do this
            step by hand, then the rest as `meep peer add` would:
              {manual}
            """).ConfigureAwait(false);
        return null;
    }
}
