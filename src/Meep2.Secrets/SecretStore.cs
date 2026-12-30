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
/// Open a store once per process, keep it while pipelines need it, and dispose it to zero the master key. A read looks
/// at the file first and reads it again if another process has changed it, so <c>meep secrets allow</c> and
/// <c>set</c> reach a running daemon. A write takes an exclusive lock, reads the file again under it, changes that, and
/// replaces the file atomically, so two processes writing at once don't lose either change; a reader sees the old
/// version or the new one.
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

    // The secret that modules' own keys are derived from (OwnKeyAsync). No secret's name starts with _, so no pipeline or
    // command can name it. It's kept as the others are, so that rotating the master key leaves what it gives the same.
    private const string OwnKeyName = "_own-key";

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

    // How long a writer waits for another process to finish writing the vault.
    private static readonly TimeSpan s_lockWait = TimeSpan.FromSeconds(5);

    private readonly SecretStoreOptions _options;

    // One reader or writer at a time in this process, so a read never sees a master key being zeroed or swapped.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VaultFile _vault;
    private FileStamp _stamp;
    private byte[]? _masterKey;

    private SecretStore(SecretStoreOptions options, VaultFile vault, FileStamp stamp, byte[] masterKey)
    {
        _options = options;
        _vault = vault;
        _stamp = stamp;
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
            var store = new SecretStore(options, vault, default, master);
            using (await store.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                if (File.Exists(options.File))
                    throw new SecretStoreException($"There's already a vault at {options.File}. Open it with meep secrets list.");
                await store.WriteVaultAsync(vault, master, cancellationToken).ConfigureAwait(false);
            }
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

        var (vault, stamp) = await ReadVaultAsync(options, cancellationToken).ConfigureAwait(false);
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
        return new SecretStore(options, vault, stamp, master);
    }

    /// <summary>The vault's metadata, without values. Throws <see cref="SecretLockedException"/> if it's locked.</summary>
    public async ValueTask<IReadOnlyList<SecretInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            await RefreshAsync(force: false, cancellationToken).ConfigureAwait(false);
            return
            [
                .. _vault.Secrets
                    .Where(secret => secret.Name != OwnKeyName)
                    .OrderBy(secret => secret.Name, StringComparer.Ordinal)
                    .Select(secret => new SecretInfo(secret.Name, secret.Provider, secret.Created, secret.Updated, [.. secret.Allow])),
            ];
        }
        finally
        {
            _gate.Release();
        }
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
        return ReadAsync(name.Value, use, cancellationToken);
    }

    /// <summary>
    /// Reads a secret whatever its allow-list says, because the person running the pipeline allowed it at the terminal
    /// for this run (Q675). Only the host's own provider calls this, after asking.
    /// </summary>
    internal ValueTask<SecretLease> GetAllowedForThisRunAsync(SecretName name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ReadAsync(name.Value, use: null, cancellationToken);
    }

    /// <summary>
    /// Whether the vault has the key that modules' own keys come from (<see cref="OwnKeyAsync"/>), which the list of secrets
    /// leaves out, for <c>meep secrets doctor</c> to say.
    /// </summary>
    public async ValueTask<bool> HasOwnKeyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            await RefreshAsync(force: false, cancellationToken).ConfigureAwait(false);
            return Find(_vault, OwnKeyName) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The key a plugin has for a purpose of its own (<see cref="OwnKey"/>), derived from a random one that's put in the
    /// vault the first time any is asked for. It isn't derived from the master key, which <see cref="RotateAsync"/> changes.
    /// </summary>
    /// <param name="plugin">The plugin's name, or empty for a module that comes from none.</param>
    /// <param name="purpose">What it's for.</param>
    /// <param name="cancellationToken">Cancels waiting for the vault.</param>
    /// <exception cref="SecretStoreException">The vault is locked or damaged.</exception>
    internal async ValueTask<OwnKey> OwnKeyAsync(string plugin, string purpose, CancellationToken cancellationToken)
    {
        SecretLease root;
        try
        {
            root = await ReadAsync(OwnKeyName, use: null, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretNotFoundException)
        {
            // Another process may have made it meanwhile, which is then the one to use.
            await ChangeAsync((vault, master) =>
            {
                if (Find(vault, OwnKeyName) is not null)
                    return vault;
                var made = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
                try
                {
                    return Replacing(vault, OwnKeyName, Sealed(vault, master, OwnKeyName, made, new SecretMetadata()));
                }
                finally
                {
                    VaultCrypto.Zero(made);
                }
            }, cancellationToken).ConfigureAwait(false);
            root = await ReadAsync(OwnKeyName, use: null, cancellationToken).ConfigureAwait(false);
        }
        using (root)
        {
            var key = VaultCrypto.DeriveKey(root.Bytes.Span, $"meep-own-key:1\n{plugin}\n{purpose}");
            try
            {
                return new OwnKey(key);
            }
            finally
            {
                VaultCrypto.Zero(key);
            }
        }
    }

    // Reads a secret, checking its allow-list against use unless use is null.
    private async ValueTask<SecretLease> ReadAsync(string name, SecretUse? use, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            await RefreshAsync(force: false, cancellationToken).ConfigureAwait(false);
            var secret = Find(_vault, name)
                ?? throw new SecretNotFoundException($"There's no secret called \"{name}\". Run meep secrets set {name} to add it.");
            if (use is { } asking && !Allows(secret, asking))
                throw new SecretAccessDeniedException(WhyDenied(secret, asking));

            var key = SecretKey(MasterKey, _vault.Id, secret.Name);
            try
            {
                var plaintext = VaultCrypto.Open(
                    key,
                    VaultCrypto.FromBase64(secret.Nonce),
                    VaultCrypto.FromBase64(secret.Ciphertext),
                    VaultCrypto.FromBase64(secret.Tag),
                    Aad(secret.Name, _vault.Id));
                return new VaultSecretLease(plaintext);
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
        finally
        {
            _gate.Release();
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
        await ChangeAsync((vault, master) => Replacing(vault, name.Value, Sealed(vault, master, name.Value, value.Span, metadata)), cancellationToken).ConfigureAwait(false);
    }

    // A secret as the vault keeps it, encrypted under its own key, with the date an earlier one of its name was made.
    private VaultSecret Sealed(VaultFile vault, byte[] master, string name, ReadOnlySpan<byte> value, SecretMetadata metadata)
    {
        var now = _options.Time.GetUtcNow();
        var key = SecretKey(master, vault.Id, name);
        try
        {
            var sealedBytes = VaultCrypto.Seal(key, value, Aad(name, vault.Id));
            return new VaultSecret
            {
                Name = name,
                Provider = metadata.Provider,
                Created = Find(vault, name)?.Created ?? now,
                Updated = now,
                Allow = [.. metadata.Allow],
                Nonce = VaultCrypto.Base64(sealedBytes.Nonce),
                Ciphertext = VaultCrypto.Base64(sealedBytes.Ciphertext),
                Tag = VaultCrypto.Base64(sealedBytes.Tag),
            };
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
        await ChangeAsync((vault, _) =>
        {
            var existing = Find(vault, name.Value)
                ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
            var secret = existing with
            {
                Provider = metadata.Provider,
                Allow = [.. metadata.Allow],
                Updated = _options.Time.GetUtcNow(),
            };
            return Replacing(vault, name.Value, secret);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds one entry to a secret's allow-list, if it isn't there already, without reading or replacing its value or
    /// its other entries: under the vault's lock, so another process's change made meanwhile is kept.
    /// </summary>
    /// <exception cref="SecretNotFoundException">There's no secret with that name.</exception>
    /// <exception cref="ArgumentException">The entry isn't one (<see cref="AllowEntry"/>).</exception>
    public async ValueTask AllowAsync(SecretName name, string entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!AllowEntry.TryParse(entry, out var parsed, out var why))
            throw new ArgumentException(why, nameof(entry));
        var text = parsed.ToString();
        await ChangeAsync((vault, _) =>
        {
            var existing = Find(vault, name.Value)
                ?? throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
            if (existing.Allow.Contains(text, StringComparer.OrdinalIgnoreCase))
                return vault;
            return Replacing(vault, name.Value, existing with
            {
                Allow = [.. existing.Allow, text],
                Updated = _options.Time.GetUtcNow(),
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a secret. Throws <see cref="SecretNotFoundException"/> if there's no such secret.</summary>
    public async ValueTask RemoveAsync(SecretName name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        await ChangeAsync((vault, _) =>
        {
            if (Find(vault, name.Value) is null)
                throw new SecretNotFoundException($"There's no secret called \"{name.Value}\".");
            return Replacing(vault, name.Value, replacement: null);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a new master key, re-encrypts every secret under it, and wraps it with each wrapper the vault already has.
    /// The values are unchanged.
    /// </summary>
    public async ValueTask RotateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            using var held = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            await RefreshAsync(force: true, cancellationToken).ConfigureAwait(false);
            await RotateLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Rotates the master key, with the gate and the file's lock held and the vault just read.
    private async ValueTask RotateLockedAsync(CancellationToken cancellationToken)
    {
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

    /// <summary>
    /// Zeroes the master key. Reading a secret after this throws until the vault is opened again. Waits for a read or
    /// write in progress to finish, so it never zeroes a key in use.
    /// </summary>
    public async ValueTask LockAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _masterKey, null) is { } key)
                VaultCrypto.Zero(key);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => LockAsync();

    private byte[] MasterKey => _masterKey ?? throw new SecretLockedException(LockedMessage);

    private static VaultSecret? Find(VaultFile vault, string name) =>
        vault.Secrets.FirstOrDefault(secret => string.Equals(secret.Name, name, StringComparison.OrdinalIgnoreCase));

    // The vault with the secret called name taken out, and replacement added if there is one.
    private static VaultFile Replacing(VaultFile vault, string name, VaultSecret? replacement) => vault with
    {
        Secrets =
        [
            .. vault.Secrets.Where(one => !string.Equals(one.Name, name, StringComparison.OrdinalIgnoreCase)),
            .. replacement is null ? [] : new[] { replacement },
        ],
    };

    /// <summary>
    /// Changes the vault as another process may have left it: takes the gate and the file's lock, reads the file again,
    /// applies <paramref name="change"/> to what it read, and writes the result.
    /// </summary>
    private async ValueTask ChangeAsync(Func<VaultFile, byte[], VaultFile> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUnlocked();
            using var held = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            await RefreshAsync(force: true, cancellationToken).ConfigureAwait(false);
            var next = change(_vault, MasterKey);
            await WriteVaultAsync(next, MasterKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads the file again if it has changed since this store last read or wrote it, or always if
    /// <paramref name="force"/>. If another process rotated the master key, or made the vault again, its wrapper is
    /// opened again (the Keychain asks no one; a passphrase vault asks as it did when it was opened). The metadata is
    /// checked before anything read is used, so a file changed outside Meep is refused rather than believed.
    /// </summary>
    private async ValueTask RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && FileStamp.Of(_options.File) == _stamp)
            return;
        var (vault, stamp) = await ReadVaultAsync(_options, cancellationToken).ConfigureAwait(false);
        byte[]? master = null;
        if (vault.Id != _vault.Id || !SameWrappers(vault, _vault))
            master = await UnwrapAsync(vault, _options, cancellationToken).ConfigureAwait(false);
        try
        {
            VerifyMetadata(vault, master ?? MasterKey);
        }
        catch
        {
            if (master is not null)
                VaultCrypto.Zero(master);
            throw;
        }
        if (master is not null && Interlocked.Exchange(ref _masterKey, master) is { } old)
            VaultCrypto.Zero(old);
        _vault = vault;
        _stamp = stamp;
    }

    private static bool SameWrappers(VaultFile one, VaultFile other) =>
        one.Wrappers.Count == other.Wrappers.Count && one.Wrappers.Zip(other.Wrappers).All(pair => pair.First == pair.Second);

    /// <summary>Reads and checks the shape of the vault file, and when it was last written.</summary>
    /// <summary>
    /// Whether opening the vault on this machine needs a passphrase: it has only a passphrase wrapper, or a Keychain one
    /// this machine can't use. False if there's no vault. For <c>meep daemon install</c>, which sets up where the
    /// daemon gets it (Q677).
    /// </summary>
    public static async ValueTask<bool> NeedsPassphraseAsync(SecretStoreOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(options.File))
            return false;
        var (vault, _) = await ReadVaultAsync(options, cancellationToken).ConfigureAwait(false);
        var keychain = vault.Wrappers.Any(one => one.Kind == KeychainWrapper.Kind) && OperatingSystem.IsMacOS();
        return !keychain && vault.Wrappers.Any(one => one.Kind == PassphraseWrapper.Kind);
    }

    private static async ValueTask<(VaultFile Vault, FileStamp Stamp)> ReadVaultAsync(SecretStoreOptions options, CancellationToken cancellationToken)
    {
        VaultFile? vault;
        FileStamp stamp;
        try
        {
            await using var stream = new FileStream(options.File, FileMode.Open, FileAccess.Read, FileShare.Read);
            stamp = FileStamp.Of(stream);
            vault = await JsonSerializer.DeserializeAsync<VaultFile>(stream, s_json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SecretStoreException($"There's no vault at {options.File}. Run meep secrets init first.", exception);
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
        return (vault, stamp);
    }

    private static bool Allows(VaultSecret secret, SecretUse use) =>
        secret.Allow.Any(text => AllowEntry.TryParse(text, out var entry, out _) && entry.Matches(use));

    private static string WhyDenied(VaultSecret secret, SecretUse use)
    {
        var who = use.Pipeline is { Length: > 0 } pipeline
            ? $"the pipeline \"{pipeline}\"" + (use.Unvouched ? ", which nobody vouches for" : use.PipelineKey is { } key ? $" vouched for by {key}" : "")
            : use.Plugin is { Length: > 0 } plugin
                ? $"the plugin \"{plugin}\"" + (use.PluginKey is null ? ", which no key you trust signed" : "")
                : "this caller";
        return use.AllowArguments() is { } arguments
            ? $"The secret \"{secret.Name}\" isn't allowed for {who}. Run meep secrets allow {secret.Name} {arguments} to allow it."
            : $"The secret \"{secret.Name}\" isn't allowed for {who}, and no allow entry but * could name it.";
    }

    private static void ValidateAllow(IReadOnlyList<string>? allow)
    {
        if (allow is null)
            throw new ArgumentException("A secret's allow-list can't be null.", nameof(allow));
        foreach (var entry in allow)
        {
            if (!AllowEntry.TryParse(entry, out _, out var why))
                throw new ArgumentException(why, nameof(allow));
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

    // Writes the vault, with the file's lock already held.
    private async ValueTask WriteVaultAsync(VaultFile vault, byte[] masterKey, CancellationToken cancellationToken)
    {
        var withMac = vault with { MetadataMac = VaultCrypto.Base64(MetadataMac(vault, masterKey)) };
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
        _stamp = FileStamp.Of(_options.File);
    }

    // The vault's lock file, held exclusively, waiting a few seconds for another process that's writing.
    private async ValueTask<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFolders.File;
        var started = _options.Time.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(_options.Lock, options);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException($"The vault's folder, {_options.Folder}, isn't writable.", exception);
            }
            catch (IOException exception) when (_options.Time.GetElapsedTime(started) >= s_lockWait)
            {
                throw new SecretStoreException("Another meep process has been writing the vault for a while. Try again.", exception);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void Narrow(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
            File.SetUnixFileMode(path, PrivateFolders.File);
    }
}

/// <summary>When a file was last written, and how long it is: enough to tell that another process replaced it.</summary>
internal readonly record struct FileStamp(DateTime Written, long Length)
{
    /// <summary>The stamp of the file at <paramref name="path"/>, or the empty stamp if there's none.</summary>
    public static FileStamp Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : default;
    }

    /// <summary>The stamp of the file <paramref name="stream"/> has open, which a rename can't change under it.</summary>
    public static FileStamp Of(FileStream stream) => new(File.GetLastWriteTimeUtc(stream.SafeFileHandle), stream.Length);
}
