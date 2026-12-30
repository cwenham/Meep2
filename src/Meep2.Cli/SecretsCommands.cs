using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Meep2.SDK.Secrets;
using Meep2.Secrets;

namespace Meep2.Cli;

/// <summary>meep secrets: the vault in ~/.meep/secrets, its passphrase and its allow-lists.</summary>
internal static class SecretsCommands
{
    public const string Usage = """
        Usage:
          meep secrets init [--keychain | --passphrase]
                                                Make the vault in ~/.meep/secrets; macOS uses the Keychain by default
          meep secrets set <name> [--provider <p>] [--allow <a,b>] [--stdin]
                                                Store or replace a secret; the value is asked for, hidden
          meep secrets list                     Show the secrets' names, providers and allow-lists
          meep secrets allow <name> --pipeline <a,b> [--by <key>] | --plugin <a,b> [--by <key>] | --signer <key> | --all
                                                Let pipelines or plugins use a secret. A pipeline is your own
                                                unless --by names the key that signed or started it; --signer
                                                allows every pipeline that key vouches for
          meep secrets remove <name>            Delete a secret
          meep secrets rotate                   Make a new master key and re-encrypt every secret
          meep secrets doctor                   Check the vault's permissions and wrappers
        A key is its name in allowed_signers or its fingerprint, SHA256:….
        In a script, give the passphrase in a file named by MEEP_VAULT_PASSPHRASE_FILE, or in MEEP_VAULT_PASSPHRASE,
        instead of being asked for it.
        """;

    public static Task<int> RunAsync(string[] args, string home, TextWriter output, TextWriter error, CancellationToken cancellationToken) =>
        args switch
        {
            ["init", .. var rest] => GuardAsync(() => InitAsync(rest, home, output, cancellationToken), error),
            ["set", var name, .. var rest] => GuardAsync(() => SetAsync(name, rest, home, output, cancellationToken), error),
            ["list"] => GuardAsync(() => ShowAsync(home, output, cancellationToken), error),
            ["allow", var name, .. var rest] => GuardAsync(() => AllowAsync(name, rest, home, output, cancellationToken), error),
            ["remove", var name] => GuardAsync(() => RemoveAsync(name, home, output, cancellationToken), error),
            ["rotate"] => GuardAsync(() => RotateAsync(home, output, cancellationToken), error),
            ["doctor"] => GuardAsync(() => DoctorAsync(home, output, error, cancellationToken), error),
            _ => WriteAsync(error, Usage, 2),
        };

    private static async Task<int> InitAsync(string[] rest, string home, TextWriter output, CancellationToken cancellationToken)
    {
        CheckFlags(rest, "--keychain", "--passphrase");
        if (rest.Contains("--keychain") && rest.Contains("--passphrase"))
            throw new FormatException("meep secrets init takes --keychain or --passphrase, not both.");
        var wrapper = rest.Contains("--passphrase")
            ? SecretWrapper.Passphrase
            : rest.Contains("--keychain")
                ? SecretWrapper.Keychain
                : SecretWrapper.Auto;
        if (wrapper == SecretWrapper.Keychain && !OperatingSystem.IsMacOS())
            throw new SecretStoreException("--keychain is for macOS. Use --passphrase on this machine.");
        var options = NewVaultOptions(home, wrapper);
        await using var store = await SecretStore.CreateAsync(options, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Made the vault at {options.File}, with its key in the {store.WrapperKind} wrapper. Add a secret with meep secrets set <name>.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> SetAsync(string nameText, string[] rest, string home, TextWriter output, CancellationToken cancellationToken)
    {
        CheckFlags(rest, "--provider", "--allow", "--stdin");
        var name = new SecretName(nameText);
        var provider = Flag(rest, "--provider");
        var names = SignerNames.In(home);
        var allow = Values(rest, "--allow").Select(names.Entry).ToList();
        var hasAllow = rest.Contains("--allow");
        if (hasAllow && allow.Count == 0)
            throw new FormatException("meep secrets set --allow needs at least one entry, such as --allow pipeline:newsletter.");
        var stdin = rest.Contains("--stdin");

        var (options, _) = OpenOptions(home);
        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var existing = (await store.ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(info => info.Name == name.Value);
        var value = stdin
            ? (await Console.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).TrimEnd('\r', '\n')
            : AskValue(name.Value);
        if (value.Length == 0)
            throw new SecretStoreException("A secret needs a value.");

        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            await store.SetAsync(name, bytes, new SecretMetadata
            {
                Provider = provider ?? existing?.Provider,
                Allow = hasAllow ? allow : existing?.Allowed ?? [],
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        await output.WriteLineAsync($"Stored {name.Value} in {options.File}.").ConfigureAwait(false);
        var effective = hasAllow ? allow : existing?.Allowed;
        if (effective is not { Count: > 0 })
            await output.WriteLineAsync($"Nobody may use it yet. Allow a pipeline with meep secrets allow {name.Value} --pipeline <name>.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ShowAsync(string home, TextWriter output, CancellationToken cancellationToken)
    {
        var (options, _) = OpenOptions(home);
        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var secrets = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        if (secrets.Count == 0)
        {
            await output.WriteLineAsync($"The vault at {options.File} has no secrets. Add one with meep secrets set <name>.").ConfigureAwait(false);
            return 0;
        }

        var names = SignerNames.In(home);
        string AllowedText(SecretInfo info) =>
            info.Allowed.Count == 0 ? "(nobody)" : string.Join(", ", info.Allowed.Select(names.Show));
        var nameWidth = Math.Max(4, secrets.Max(info => info.Name.Length));
        var providerWidth = Math.Max(8, secrets.Max(info => info.Provider?.Length ?? 0));
        var allowedWidth = Math.Max(7, secrets.Max(info => AllowedText(info).Length));
        await output.WriteLineAsync($"{"NAME".PadRight(nameWidth)}  {"PROVIDER".PadRight(providerWidth)}  {"ALLOWED".PadRight(allowedWidth)}  UPDATED").ConfigureAwait(false);
        foreach (var info in secrets)
        {
            var updated = info.Updated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            await output.WriteLineAsync($"{info.Name.PadRight(nameWidth)}  {(info.Provider ?? "-").PadRight(providerWidth)}  {AllowedText(info).PadRight(allowedWidth)}  {updated}").ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> AllowAsync(string nameText, string[] rest, string home, TextWriter output, CancellationToken cancellationToken)
    {
        CheckFlags(rest, "--pipeline", "--plugin", "--by", "--signer", "--all");
        var name = new SecretName(nameText);
        var pipelines = Values(rest, "--pipeline");
        var plugins = Values(rest, "--plugin");
        var signers = Values(rest, "--signer");
        var by = Flag(rest, "--by");
        var all = rest.Contains("--all");
        var kinds = (pipelines.Count > 0 ? 1 : 0) + (plugins.Count > 0 ? 1 : 0) + (signers.Count > 0 ? 1 : 0) + (all ? 1 : 0);
        if (kinds > 1)
            throw new FormatException("meep secrets allow takes --pipeline, --plugin, --signer or --all, not several.");
        if (kinds == 0)
            throw new FormatException(Usage);
        if (by is not null && pipelines.Count == 0 && plugins.Count == 0)
            throw new FormatException("--by names who vouches for a --pipeline or --plugin.");

        // Who vouches, as a fingerprint: the vault never holds a key's name, which allowed_signers can change.
        var names = SignerNames.In(home);
        var key = by is null ? null : "@" + names.Fingerprint(by);
        List<string> entries =
        [
            .. pipelines.Select(pipeline => $"pipeline:{pipeline}{key}"),
            .. plugins.Select(plugin => $"plugin:{plugin}{key}"),
            .. signers.Select(signer => $"signer:{names.Fingerprint(signer)}"),
        ];
        entries = [.. entries.Select(entry => AllowEntry.Parse(entry).ToString())];

        var (options, _) = OpenOptions(home);
        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var info = (await store.ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(one => one.Name == name.Value)
            ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
        if (all)
            await store.UpdateMetadataAsync(name, new SecretMetadata { Provider = info.Provider, Allow = ["*"] }, cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
            await store.AllowAsync(name, entry, cancellationToken).ConfigureAwait(false);
        var now = (await store.ListAsync(cancellationToken).ConfigureAwait(false)).First(one => one.Name == name.Value);
        await output.WriteLineAsync($"{name.Value} may be used by {string.Join(", ", now.Allowed.Select(names.Show))}.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RemoveAsync(string nameText, string home, TextWriter output, CancellationToken cancellationToken)
    {
        var name = new SecretName(nameText);
        var (options, _) = OpenOptions(home);
        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await store.RemoveAsync(name, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Removed {name.Value}.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RotateAsync(string home, TextWriter output, CancellationToken cancellationToken)
    {
        var (options, _) = OpenOptions(home);
        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        await store.RotateAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync("Made a new master key and re-encrypted every secret.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> DoctorAsync(string home, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var (options, _) = OpenOptions(home);
        if (!File.Exists(options.File))
        {
            await error.WriteLineAsync($"There's no vault at {options.File}. Run meep secrets init.").ConfigureAwait(false);
            return 1;
        }

        await using var store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var secrets = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Vault: {options.File}").ConfigureAwait(false);
        await output.WriteLineAsync($"Wrapper: {store.WrapperKind}").ConfigureAwait(false);
        await output.WriteLineAsync($"Secrets: {secrets.Count}").ConfigureAwait(false);
        await output.WriteLineAsync($"Meep's own key: {(await store.HasOwnKeyAsync(cancellationToken).ConfigureAwait(false) ? "yes, which the words in Learn's trees are hashed with" : "none yet")}").ConfigureAwait(false);
        var problem = false;
        if (!OperatingSystem.IsWindows())
        {
            var fileMode = File.GetUnixFileMode(options.File);
            var folderMode = File.GetUnixFileMode(options.Folder);
            var fileOk = fileMode == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var folderOk = folderMode == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            problem = !fileOk || !folderOk;
            await output.WriteLineAsync($"Permissions: file {Octal(fileMode)}, folder {Octal(folderMode)} {(problem ? "(should be 600 and 700)" : "(the user's alone)")}").ConfigureAwait(false);
        }
        await output.WriteLineAsync($"Backup: {(File.Exists(options.Backup) ? "yes" : "none yet")}").ConfigureAwait(false);
        return problem ? 1 : 0;
    }

    private static SecretStoreOptions NewVaultOptions(string home, SecretWrapper wrapper)
    {
        var held = VaultPassphrase.FromEnvironment();
        string Get()
        {
            if (!string.IsNullOrEmpty(held))
                return held;
            var first = AskHidden("New vault passphrase: ", PassphraseInstead);
            var again = AskHidden("Again: ", PassphraseInstead);
            if (first != again)
                throw new SecretStoreException("The passphrases don't match.");
            if (first.Length == 0)
                throw new SecretStoreException("A vault needs a passphrase.");
            held = first;
            return held;
        }
        return new SecretStoreOptions { Home = home, Wrapper = wrapper, Passphrase = _ => ValueTask.FromResult(Get()) };
    }

    private static (SecretStoreOptions Options, Func<string> Passphrase) OpenOptions(string home)
    {
        var held = VaultPassphrase.FromEnvironment();
        string Get()
        {
            if (!string.IsNullOrEmpty(held))
                return held;
            held = AskHidden("Vault passphrase: ", PassphraseInstead);
            return held;
        }
        var options = new SecretStoreOptions { Home = home, Passphrase = _ => ValueTask.FromResult(Get()) };
        return (options, Get);
    }

    private static string AskValue(string name)
    {
        var first = AskHidden($"Value for {name} (hidden): ", "Give the value on standard input with --stdin.");
        var again = AskHidden("Again: ", "Give the value on standard input with --stdin.");
        if (first != again)
            throw new SecretStoreException("The values don't match.");
        return first;
    }

    /// <summary>What to do instead of typing the vault's passphrase, where there's no terminal to type it on.</summary>
    internal const string PassphraseInstead = $"Give the vault's passphrase as {VaultPassphrase.Places}.";

    // Asks on the terminal without echoing, or says what to do instead where there's no terminal.
    internal static string AskHidden(string prompt, string instead)
    {
        if (Console.IsInputRedirected)
            throw new SecretStoreException($"There's no terminal to ask on. {instead}");
        Console.Error.Write(prompt);
        var chars = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0)
                    chars.RemoveAt(chars.Count - 1);
                continue;
            }
            if (!char.IsControl(key.KeyChar))
                chars.Add(key.KeyChar);
        }
        return new string([.. chars]);
    }

    private static string Octal(UnixFileMode mode) => Convert.ToString((int)mode, 8);

    private static void CheckFlags(string[] args, params string[] flags)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg.Length == 0 || arg[0] != '-')
                continue;
            if (!flags.Contains(arg, StringComparer.Ordinal))
                throw new FormatException($"meep secrets doesn't understand {arg}.\n{Usage}");
            if (arg is not ("--stdin" or "--all"))
                index++;
        }
    }

    private static string? Flag(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (args[index] == name)
                return args[index + 1];
        }
        return null;
    }

    private static List<string> Values(string[] args, string name)
    {
        var values = new List<string>();
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (args[index] != name)
                continue;
            values.AddRange(args[index + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            index++;
        }
        return values;
    }

    private static async Task<int> GuardAsync(Func<Task<int>> command, TextWriter error)
    {
        try
        {
            return await command().ConfigureAwait(false);
        }
        catch (SecretStoreException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 1;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> WriteAsync(TextWriter writer, string text, int code)
    {
        await writer.WriteLineAsync(text).ConfigureAwait(false);
        return code;
    }
}
