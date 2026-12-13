using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meep2.SDK.Secrets;
using Meep2.Shared;

namespace Meep2.Secrets;

/// <summary>
/// The vault in <c>~/.meep/secrets</c>: a random master key, wrapped by the platform or a passphrase, and each secret
/// encrypted under a key derived from it.
/// </summary>
/// <remarks>
/// <para>
/// The vault file holds no plaintext values. A secret's key is HKDF-SHA256 of the master key, with its name and the
/// vault's ID, and its value is AES-256-GCM under that key. A MAC over the metadata stops a writer from widening an
/// allow-list without the master key.
/// </para>
/// <para>
/// Open a store once per process, keep it while pipelines need it, and dispose it to zero the master key. Writes take
/// an exclusive lock and replace the file atomically; a reader sees the old version or the new one.
/// </para>
/// <para>
/// This protects the vault at rest: another user, a backup, a stolen disk. It does not protect against malware running
/// as the user, or a trusted plugin asking for a secret its allow-list permits.
/// </para>
/// </remarks>
public sealed class SecretStore : IAsyncDisposable
{
    /// <summary>The largest value a secret may hold: 64 KiB, which is far more than any token needs.</summary>
    public const int MaxSecretBytes = 64 * 1024;

    /// <summary>The vault's random ID, which also names its Keychain item.</summary>
    public string Id => _vault.Id;

    /// <summary>How the master key is wrapped: <c>keychain</c>, <c>passphrase</c>, or <c>none</c> if there's no vault.</summary>
    public string WrapperKind => _vault.Wrappers.Count > 0 ? _vault.Wrappers[0].Kind : "none";

    private const string PipelinePrefix = "pipeline:";
    private const string PluginPrefix = "plugin:";
    private const string LockedMessage = "The vault is locked. Open it again with meep secrets list.";

    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions s_canonicalJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SecretStoreOptions _options;
    private VaultFile _vault;
    private byte[]? _masterKey;

    private SecretStore(SecretStoreOptions options, VaultFile vault, byte[] masterKey)
    {
        _options = options;
        _vault = vault;
        _masterKey = masterKey;
    }

    /// <summary>Makes a new vault, with no secrets.</summary>
    /// <exception cref="SecretStoreException">There's already a vault, or the passphrase can't be got.</exception>
    public static async ValueTask<SecretStore> CreateAsync(SecretStoreOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        PrivateFolders.Create(options.Folder);
        if (File.Exists(options.File))
            throw new SecretStoreException($"There's already a vault at {options.File}. Open it with meep secrets list.");

        var master = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        var id = Guid.NewGuid().ToString("N");
        VaultWrapper? wrapper = null;
        try
        {
            wrapper = await CreateWrapperAsync(options, master, id, cancellationToken).ConfigureAwait(false);
            var vault = new VaultFile
            {
                Id = id,
                Created = options.Time.GetUtcNow(),
                Wrappers = [wrapper],
            };
            var store = new SecretStore(options, vault, master);
            await store.WriteVaultAsync(vault, master, cancellationToken).ConfigureAwait(false);
            return store;
        }
        catch
        {
            if (wrapper?.Kind == KeychainWrapper.Kind)
            {
                try
                {
                    KeychainWrapper.DeleteKey(id);
                }
                catch (SecretStoreException)
                {
                    // The vault wasn't made; a leftover Keychain item is harmless and doctor can show it.
                }
            }
            VaultCrypto.Zero(master);
            throw;
        }
    }

    /// <summary>Opens the vault with its Keychain or passphrase wrapper.</summary>
    /// <exception cref="SecretStoreException">There's no vault, the wrapper can't be opened, or the vault is damaged.</exception>
    public static async ValueTask<SecretStore> OpenAsync(SecretStoreOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(options.File))
            throw new SecretStoreException($"There's no vault at {options.File}. Run meep secrets init first.");
        PrivateFolders.Narrow(options.Folder);

        VaultFile? vault;
        try
        {
            await using var stream = new FileStream(options.File, FileMode.Open, FileAccess.Read, FileShare.Read);
            vault = await JsonSerializer.DeserializeAsync<VaultFile>(stream, s_json, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new SecretStoreException($"The vault at {options.File} isn't readable. Run meep secrets doctor.", exception);
        }
        if (vault is null)
            throw new SecretStoreException($"The vault at {options.File} is empty. Run meep secrets doctor.");
        if (vault.Version != 1)
            throw new SecretStoreException($"The vault at {options.File} is version {vault.Version}, which this Meep doesn't know.");
        if (string.IsNullOrEmpty(vault.Id))
            throw new SecretStoreException("The vault has no ID. Run meep secrets doctor.");

        var master = await UnwrapAsync(vault, options, cancellationToken).ConfigureAwait(false);
        try
        {
            VerifyMetadata(vault, master);
        }
        catch
        {
            VaultCrypto.Zero(master);
            throw;
        }
        return new SecretStore(options, vault, master);
    }

    /// <summary>The vault's metadata, without values. Throws <see cref="SecretLockedException"/> if it's locked.</summary>
    public ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUnlocked();
        IReadOnlyList<SecretInfo> list =
        [
            .. _vault.Secrets
                .OrderBy(secret => secret.Name, StringComparer.Ordinal)
                .Select(secret => new SecretInfo(secret.Name, secret.Provider, secret.Created, secret.Updated, [.. secret.Allow])),
        ];
        return ValueTask.FromResult(list);
    }

    /// <summary>
    /// Reads a secret, if the vault is unlocked and the pipeline or plugin asking is on its allow-list.
    /// </summary>
    /// <exception cref="SecretNotFoundException">There's no secret with that name.</exception>
    /// <exception cref="SecretAccessDeniedException">The pipeline or plugin isn't on its allow-list.</exception>
    /// <exception cref="SecretLockedException">The vault is locked.</exception>
    /// <exception cref="SecretStoreException">The value can't be decrypted: the vault may be damaged.</exception>
    public ValueTask<SecretLease> GetAsync(SecretName name, SecretUse use, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUnlocked();
        var secret = Find(name.Value)
            ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\". Run meep secrets set {name.Value} to add it.");
        if (!Allows(secret, use))
            throw new SecretAccessDeniedException(WhyDenied(secret, use));

        var key = SecretKey(MasterKey, _vault.Id, secret.Name);
        try
        {
            var plaintext = VaultCrypto.Open(
                key,
                VaultCrypto.FromBase64(secret.Nonce),
                VaultCrypto.FromBase64(secret.Ciphertext),
                VaultCrypto.FromBase64(secret.Tag),
                Aad(secret.Name, _vault.Id));
            return ValueTask.FromResult<SecretLease>(new VaultSecretLease(plaintext));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            throw new SecretStoreException($"The secret \"{secret.Name}\" couldn't be decrypted. The vault may be damaged; run meep secrets doctor.", exception);
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    /// <summary>Stores a secret, or replaces it if it's already there.</summary>
    /// <exception cref="SecretLockedException">The vault is locked.</exception>
    /// <exception cref="ArgumentException">The value is too large, or an allow entry isn't one.</exception>
    public async ValueTask SetAsync(SecretName name, ReadOnlyMemory<byte> value, SecretMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(metadata);
        if (value.Length > MaxSecretBytes)
            throw new ArgumentException($"A secret may be at most {MaxSecretBytes} bytes; this one is {value.Length}.", nameof(value));
        ValidateAllow(metadata.Allow);
        EnsureUnlocked();

        var now = _options.Time.GetUtcNow();
        var existing = Find(name.Value);
        var allow = metadata.Allow;
        var key = SecretKey(MasterKey, _vault.Id, name.Value);
        try
        {
            var sealedBytes = VaultCrypto.Seal(key, value.Span, Aad(name.Value, _vault.Id));
            var secret = new VaultSecret
            {
                Name = name.Value,
                Provider = metadata.Provider,
                Created = existing?.Created ?? now,
                Updated = now,
                Allow = [.. allow],
                Nonce = VaultCrypto.Base64(sealedBytes.Nonce),
                Ciphertext = VaultCrypto.Base64(sealedBytes.Ciphertext),
                Tag = VaultCrypto.Base64(sealedBytes.Tag),
            };
            var next = _vault with
            {
                Secrets = [.. _vault.Secrets.Where(one => !string.Equals(one.Name, name.Value, StringComparison.OrdinalIgnoreCase)), secret],
            };
            await WriteVaultAsync(next, MasterKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    /// <summary>Changes a secret's provider and allow-list without reading or replacing its value.</summary>
    /// <exception cref="SecretNotFoundException">There's no secret with that name.</exception>
    /// <exception cref="SecretLockedException">The vault is locked.</exception>
    public async ValueTask UpdateMetadataAsync(SecretName name, SecretMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateAllow(metadata.Allow);
        EnsureUnlocked();
        var existing = Find(name.Value)
            ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
        var secret = existing with
        {
            Provider = metadata.Provider,
            Allow = [.. metadata.Allow],
            Updated = _options.Time.GetUtcNow(),
        };
        var next = _vault with
        {
            Secrets = [.. _vault.Secrets.Where(one => !string.Equals(one.Name, name.Value, StringComparison.OrdinalIgnoreCase)), secret],
        };
        await WriteVaultAsync(next, MasterKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a secret. Throws <see cref="SecretNotFoundException"/> if there's no such secret.</summary>
    public async ValueTask RemoveAsync(SecretName name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        EnsureUnlocked();
        _ = Find(name.Value) ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
        var next = _vault with
        {
            Secrets = [.. _vault.Secrets.Where(one => !string.Equals(one.Name, name.Value, StringComparison.OrdinalIgnoreCase))],
        };
        await WriteVaultAsync(next, MasterKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a new master key, re-encrypts every secret under it, and wraps it with each wrapper the vault already has.
    /// The values are unchanged.
    /// </summary>
    public async ValueTask RotateAsync(CancellationToken cancellationToken = default)
    {
        EnsureUnlocked();
        var oldMaster = MasterKey;
        var newMaster = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        try
        {
            var wrappers = new List<VaultWrapper>(_vault.Wrappers.Count);
            foreach (var existing in _vault.Wrappers)
            {
                switch (existing.Kind)
                {
                    case KeychainWrapper.Kind:
                        wrappers.Add(KeychainWrapper.Wrap(newMaster, _vault.Id));
                        break;
                    case PassphraseWrapper.Kind:
                        var passphrase = await PassphraseAsync(_options, cancellationToken).ConfigureAwait(false);
                        wrappers.Add(PassphraseWrapper.Wrap(passphrase, newMaster, _vault.Id, _options.Iterations));
                        break;
                }
            }
            if (wrappers.Count == 0)
                throw new SecretStoreException("The vault has no wrapper this Meep can rotate. Run meep secrets doctor.");

            var secrets = new List<VaultSecret>(_vault.Secrets.Count);
            foreach (var secret in _vault.Secrets)
            {
                var oldKey = SecretKey(oldMaster, _vault.Id, secret.Name);
                var newKey = SecretKey(newMaster, _vault.Id, secret.Name);
                byte[]? plaintext = null;
                try
                {
                    plaintext = VaultCrypto.Open(
                        oldKey,
                        VaultCrypto.FromBase64(secret.Nonce),
                        VaultCrypto.FromBase64(secret.Ciphertext),
                        VaultCrypto.FromBase64(secret.Tag),
                        Aad(secret.Name, _vault.Id));
                    var sealedBytes = VaultCrypto.Seal(newKey, plaintext, Aad(secret.Name, _vault.Id));
                    secrets.Add(secret with
                    {
                        Nonce = VaultCrypto.Base64(sealedBytes.Nonce),
                        Ciphertext = VaultCrypto.Base64(sealedBytes.Ciphertext),
                        Tag = VaultCrypto.Base64(sealedBytes.Tag),
                    });
                }
                catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
                {
                    throw new SecretStoreException($"The secret \"{secret.Name}\" couldn't be decrypted, so the vault can't be rotated. Run meep secrets doctor.", exception);
                }
                finally
                {
                    VaultCrypto.Zero(oldKey);
                    VaultCrypto.Zero(newKey);
                    if (plaintext is not null)
                        VaultCrypto.Zero(plaintext);
                }
            }

            var next = _vault with { Wrappers = wrappers, Secrets = secrets };
            await WriteVaultAsync(next, newMaster, cancellationToken).ConfigureAwait(false);
            _masterKey = newMaster;
            VaultCrypto.Zero(oldMaster);
        }
        catch
        {
            VaultCrypto.Zero(newMaster);
            throw;
        }
    }

    /// <summary>Zeroes the master key. Reading a secret after this throws until the vault is opened again.</summary>
    public ValueTask LockAsync()
    {
        if (Interlocked.Exchange(ref _masterKey, null) is { } key)
            VaultCrypto.Zero(key);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => LockAsync();

    private byte[] MasterKey => _masterKey ?? throw new SecretLockedException(LockedMessage);

    private VaultSecret? Find(string name) =>
        _vault.Secrets.FirstOrDefault(secret => string.Equals(secret.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool Allows(VaultSecret secret, SecretUse use)
    {
        foreach (var entry in secret.Allow)
        {
            if (entry == "*")
                return true;
            if (use.Pipeline is { Length: > 0 } pipeline
                && entry.StartsWith(PipelinePrefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry[PipelinePrefix.Length..], pipeline, StringComparison.OrdinalIgnoreCase))
                return true;
            if (use.Plugin is { Length: > 0 } plugin
                && entry.StartsWith(PluginPrefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry[PluginPrefix.Length..], plugin, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string WhyDenied(VaultSecret secret, SecretUse use)
    {
        var who = use.Pipeline is { Length: > 0 } pipeline
            ? $"the pipeline \"{pipeline}\""
            : use.Plugin is { Length: > 0 } plugin
                ? $"the plugin \"{plugin}\""
                : "this caller";
        var add = use.Pipeline is { Length: > 0 } named
            ? $"--pipeline {named}"
            : use.Plugin is { Length: > 0 } namedPlugin
                ? $"--plugin {namedPlugin}"
                : "--pipeline <name>";
        return $"The secret \"{secret.Name}\" isn't allowed for {who}. Run meep secrets allow {secret.Name} {add} to allow it.";
    }

    private static void ValidateAllow(IReadOnlyList<string>? allow)
    {
        if (allow is null)
            throw new ArgumentException("A secret's allow-list can't be null.", nameof(allow));
        foreach (var entry in allow)
        {
            if (string.IsNullOrWhiteSpace(entry))
                throw new ArgumentException("An allow entry can't be empty.", nameof(allow));
            if (entry == "*")
                continue;
            if (entry.StartsWith(PipelinePrefix, StringComparison.OrdinalIgnoreCase) && entry.Length > PipelinePrefix.Length)
                continue;
            if (entry.StartsWith(PluginPrefix, StringComparison.OrdinalIgnoreCase) && entry.Length > PluginPrefix.Length)
                continue;
            throw new ArgumentException($"\"{entry}\" isn't an allow entry: write *, pipeline:<name> or plugin:<name>.", nameof(allow));
        }
    }

    private static byte[] SecretKey(byte[] master, string vaultId, string name) =>
        VaultCrypto.DeriveKey(master, $"meep-secret:{name}:1", Encoding.UTF8.GetBytes(vaultId));

    private static byte[] Aad(string name, string vaultId) => Encoding.UTF8.GetBytes($"{name}\n1\n{vaultId}");

    private void EnsureUnlocked()
    {
        if (_masterKey is null)
            throw new SecretLockedException(LockedMessage);
    }

    private static async ValueTask<VaultWrapper> CreateWrapperAsync(SecretStoreOptions options, byte[] master, string id, CancellationToken cancellationToken)
    {
        if (options.Wrapper == SecretWrapper.Keychain)
        {
            if (!OperatingSystem.IsMacOS())
                throw new SecretStoreException("The Keychain wrapper is for macOS. Use a passphrase on this machine.");
            return KeychainWrapper.Wrap(master, id);
        }
        if (options.Wrapper == SecretWrapper.Auto && OperatingSystem.IsMacOS() && KeychainWrapper.IsAvailable)
        {
            try
            {
                return KeychainWrapper.Wrap(master, id);
            }
            catch (SecretStoreException)
            {
                try
                {
                    KeychainWrapper.DeleteKey(id);
                }
                catch (SecretStoreException)
                {
                    // Nothing was made, or the item is already gone.
                }
            }
        }
        var passphrase = await PassphraseAsync(options, cancellationToken).ConfigureAwait(false);
        return PassphraseWrapper.Wrap(passphrase, master, id, options.Iterations);
    }

    private static async ValueTask<byte[]> UnwrapAsync(VaultFile vault, SecretStoreOptions options, CancellationToken cancellationToken)
    {
        var keychain = vault.Wrappers.FirstOrDefault(one => one.Kind == KeychainWrapper.Kind);
        var passphrase = vault.Wrappers.FirstOrDefault(one => one.Kind == PassphraseWrapper.Kind);
        if (keychain is not null)
        {
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    return KeychainWrapper.Unwrap(keychain, vault.Id);
                }
                catch (SecretStoreException) when (passphrase is not null)
                {
                    // The Keychain item is gone or refused: the passphrase wrapper can still open it.
                }
            }
            else if (passphrase is null)
            {
                throw new SecretStoreException("The vault's key is in the macOS Keychain. Open it on the Mac that made it, or use a passphrase vault.");
            }
        }
        if (passphrase is null)
            throw new SecretStoreException("The vault has no wrapper this Meep can open. Run meep secrets doctor.");
        var phrase = await PassphraseAsync(options, cancellationToken).ConfigureAwait(false);
        return PassphraseWrapper.Unwrap(passphrase, phrase, vault.Id);
    }

    private static async ValueTask<string> PassphraseAsync(SecretStoreOptions options, CancellationToken cancellationToken)
    {
        if (options.Passphrase is null)
            throw new SecretStoreException("This Meep has no way to ask for a vault passphrase. Run meep secrets from a terminal.");
        var passphrase = await options.Passphrase(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(passphrase))
            throw new SecretStoreException("A vault needs a passphrase.");
        return passphrase;
    }

    private static byte[] MetadataMac(VaultFile vault, byte[] master)
    {
        var key = VaultCrypto.DeriveKey(master, "meep-metadata");
        try
        {
            var canonical = new
            {
                version = vault.Version,
                id = vault.Id,
                secrets = vault.Secrets
                    .OrderBy(secret => secret.Name, StringComparer.Ordinal)
                    .Select(secret => new
                    {
                        name = secret.Name,
                        provider = secret.Provider,
                        created = secret.Created,
                        updated = secret.Updated,
                        allow = secret.Allow.OrderBy(entry => entry, StringComparer.Ordinal).ToArray(),
                    })
                    .ToArray(),
            };
            return VaultCrypto.Mac(key, JsonSerializer.SerializeToUtf8Bytes(canonical, s_canonicalJson));
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    private static void VerifyMetadata(VaultFile vault, byte[] master)
    {
        if (string.IsNullOrEmpty(vault.MetadataMac))
            throw new SecretStoreException("The vault has no metadata MAC. Run meep secrets doctor.");
        byte[] actual;
        try
        {
            actual = VaultCrypto.FromBase64(vault.MetadataMac);
        }
        catch (FormatException exception)
        {
            throw new SecretStoreException("The vault's metadata MAC is damaged. Run meep secrets doctor.", exception);
        }
        if (!CryptographicOperations.FixedTimeEquals(MetadataMac(vault, master), actual))
            throw new SecretStoreException("The vault's metadata has been changed outside Meep. Run meep secrets doctor.");
    }

    private async ValueTask WriteVaultAsync(VaultFile vault, byte[] masterKey, CancellationToken cancellationToken)
    {
        var withMac = vault with { MetadataMac = VaultCrypto.Base64(MetadataMac(vault, masterKey)) };
        using var held = AcquireLock();
        var temp = _options.File + ".tmp";
        await using (var stream = new FileStream(temp, PrivateFolders.NewFile(FileMode.Create)))
        {
            await JsonSerializer.SerializeAsync(stream, withMac, s_json, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        if (File.Exists(_options.File))
        {
            File.Copy(_options.File, _options.Backup, overwrite: true);
            Narrow(_options.Backup);
        }
        File.Move(temp, _options.File, overwrite: true);
        Narrow(_options.File);
        _vault = withMac;
    }

    private FileStream AcquireLock()
    {
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = PrivateFolders.File;
            return new FileStream(_options.Lock, options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SecretStoreException("Another meep process is writing the vault, or its folder isn't writable. Try again.", exception);
        }
    }

    private static void Narrow(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
            File.SetUnixFileMode(path, PrivateFolders.File);
    }
}
