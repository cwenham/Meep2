using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meep2.Daemon;
using Meep2.Plugins;

namespace Meep2.Cli;

/// <summary>
/// <c>meep daemon listener</c>: where the daemon takes clients from other machines, and the certificate it shows them,
/// so a client set up over SSH can check that certificate against what the host itself says (daemon-listener.md).
/// </summary>
internal static class ListenerCommand
{
    private const string Usage = "meep daemon listener [--config <file>] [--json]";

    /// <summary>
    /// Shows the running daemon's, or if none is running, what its settings say. <c>--config</c> reads that settings file
    /// without asking a daemon.
    /// </summary>
    public static async Task<int> RunAsync(string[] words, PluginOptions plugins, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? config = null;
        var json = false;
        for (var i = 0; i < words.Length; i++)
        {
            switch (words[i])
            {
                case "--json": json = true; break;
                case "--config" when i + 1 < words.Length: config = words[++i]; break;
                default:
                    await error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 2;
            }
        }
        try
        {
            if (config is not null && !File.Exists(config))
                throw new FormatException($"There's no settings file {Path.GetFullPath(config)}.");
            var listener = (config is null ? await AskAsync(plugins, error, cancellationToken).ConfigureAwait(false) : null)
                ?? await ListenerReport.OfAsync(DaemonConfig.Load(config ?? DaemonConfig.DefaultPath(plugins.Home)), plugins.Home, cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(listener, DaemonJson.Default.ListenerInfo) : Describe(listener)).ConfigureAwait(false);
            return 0;
        }
        catch (FormatException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        catch (Exception exception) when (exception is DaemonException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 1;
        }
    }

    // What the running daemon says, or null if its settings are to be read instead: none is running here, or it's from
    // before it could say. MEEP_DAEMON's daemon may be another machine's, so nothing here stands in for its answer.
    private static async Task<ListenerInfo?> AskAsync(PluginOptions plugins, TextWriter error, CancellationToken cancellationToken)
    {
        var isOwn = Environment.GetEnvironmentVariable("MEEP_DAEMON") is not { Length: > 0 };
        try
        {
            using var client = new DaemonClient(DaemonConnection.FromEnvironment(plugins.Home));
            return await client.ListenerAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonException exception) when (isOwn && exception.Status is (0 or 404))
        {
            await error.WriteLineAsync(exception.Status == 0
                ? "No daemon is running, so this is what its settings say."
                : "The daemon running is from before it could say, so this is what its settings say now.").ConfigureAwait(false);
            return null;
        }
    }

    private static string Describe(ListenerInfo listener)
    {
        if (listener.Listen is null)
            return "The daemon takes clients on its socket alone. To take them from other machines, set listen and certificate in its settings file.";
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"The daemon takes clients with credentials at {listener.Listen}, which may be reached as:");
        foreach (var address in listener.Addresses ?? [])
            text.AppendLine(CultureInfo.InvariantCulture, $"  {address}");
        text.AppendLine(listener.ClientCertificate switch
        {
            "required" => "A client must also show a certificate from a root in the trust store.",
            "optional" => "A client may also show a certificate, which must be from a root in the trust store.",
            _ => "It asks for no client certificate.",
        });
        var chain = listener.Chain is { Count: > 0 } more ? $", with {more.Count} more between it and its root" : "";
        text.Append(CultureInfo.InvariantCulture, $"Its certificate has the SHA-256 {listener.Fingerprint} and runs out on {listener.Expires:yyyy-MM-dd}{chain}. --json has it in full.");
        return text.ToString();
    }
}
