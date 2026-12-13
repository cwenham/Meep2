using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Meep2.Secrets;

/// <summary>
/// The macOS Keychain wrapper: a random key-encryption key in the login Keychain, and the vault's master key wrapped
/// under it in <c>vault.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// The Keychain item is a generic password with service <c>meep.vault</c> and account the vault's ID, holding a random
/// 32-byte key. The master key is never in the Keychain; it is AES-256-GCM under that key, with the nonce and sealed
/// key in the vault file. That keeps the vault file's write atomic: rotating the master key changes only the file, not
/// the Keychain. It also means the vault file alone is useless, and the Keychain item alone holds no secret.
/// </para>
/// <para>
/// This uses the login Keychain, the API an unsigned command-line tool can reach. The data protection Keychain, which
/// enforces <c>WhenUnlockedThisDeviceOnly</c> per item and uses the Secure Enclave, needs a signed app with a
/// keychain-access-groups entitlement; an unsigned <c>meep</c> gets <c>errSecMissingEntitlement</c>. A signed release
/// can add it later as a second wrapper kind without changing the vault.
/// </para>
/// </remarks>
internal static class KeychainWrapper
{
    /// <summary>The wrapper's <see cref="VaultWrapper.Kind"/>.</summary>
    public const string Kind = "keychain";

    private const string Service = "meep.vault";
    private const uint Utf8 = 0x08000100;
    private const int Success = 0;
    private const int DuplicateItem = -25299;
    private const int ItemNotFound = -25300;
    private const int AuthFailed = -25293;
    private const int InteractionNotAllowed = -25308;

    private static readonly Lazy<Symbols> s_symbols = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Whether this machine has a Keychain this wrapper can use: only macOS.</summary>
    public static bool IsAvailable => OperatingSystem.IsMacOS();

    /// <summary>Wraps <paramref name="masterKey"/> under a Keychain-held key, making that key if it isn't there.</summary>
    public static VaultWrapper Wrap(ReadOnlySpan<byte> masterKey, string vaultId)
    {
        EnsureMac();
        var key = GetOrCreateKey(vaultId);
        try
        {
            var sealedBytes = VaultCrypto.Seal(key, masterKey, Aad(vaultId));
            var wrapped = new byte[sealedBytes.Ciphertext.Length + sealedBytes.Tag.Length];
            sealedBytes.Ciphertext.CopyTo(wrapped, 0);
            sealedBytes.Tag.CopyTo(wrapped, sealedBytes.Ciphertext.Length);
            return new VaultWrapper
            {
                Kind = Kind,
                Kdf = "none",
                Nonce = VaultCrypto.Base64(sealedBytes.Nonce),
                Wrapped = VaultCrypto.Base64(wrapped),
            };
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    /// <summary>Unwraps the master key with the Keychain-held key.</summary>
    /// <exception cref="SecretStoreException">The item is missing, the Keychain refused it, or the sealed key is damaged.</exception>
    public static byte[] Unwrap(VaultWrapper wrapper, string vaultId)
    {
        EnsureMac();
        var key = ReadKey(vaultId)
            ?? throw new SecretStoreException($"The vault's Keychain item (\"{Service}\", \"{vaultId}\") is missing. Restore it from a backup, or open a vault that uses a passphrase.");
        try
        {
            var wrapped = VaultCrypto.FromBase64(wrapper.Wrapped);
            if (wrapped.Length <= VaultCrypto.TagSize)
                throw new SecretStoreException("The vault's Keychain wrapper is damaged: the wrapped key is too short.");
            return VaultCrypto.Open(
                key,
                VaultCrypto.FromBase64(wrapper.Nonce),
                wrapped.AsSpan(0, wrapped.Length - VaultCrypto.TagSize),
                wrapped.AsSpan(wrapped.Length - VaultCrypto.TagSize),
                Aad(vaultId));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            throw new SecretStoreException("The vault's Keychain key doesn't open it. The item may belong to another vault, or be damaged.", exception);
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    /// <summary>Deletes the vault's Keychain item. Does nothing if it isn't there.</summary>
    public static void DeleteKey(string vaultId)
    {
        EnsureMac();
        using var cf = new CfScope();
        var status = SecItemDelete(Query(cf, vaultId, returnData: false));
        if (status is not (Success or ItemNotFound))
            throw Error(status);
    }

    private static byte[]? ReadKey(string vaultId)
    {
        using var cf = new CfScope();
        var status = SecItemCopyMatching(Query(cf, vaultId, returnData: true), out var found);
        if (status == ItemNotFound)
            return null;
        if (status != Success)
            throw Error(status);
        try
        {
            var length = (int)CFDataGetLength(found);
            var bytes = new byte[length];
            Marshal.Copy(CFDataGetBytePtr(found), bytes, 0, length);
            if (length != VaultCrypto.KeySize)
            {
                VaultCrypto.Zero(bytes);
                throw new SecretStoreException($"The vault's Keychain item is {length} bytes, not {VaultCrypto.KeySize}. Run meep secrets doctor.");
            }
            return bytes;
        }
        finally
        {
            CFRelease(found);
        }
    }

    private static byte[] GetOrCreateKey(string vaultId)
    {
        if (ReadKey(vaultId) is { } existing)
            return existing;
        var key = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        var status = AddKey(vaultId, key);
        if (status == Success)
            return key;
        if (status == DuplicateItem)
        {
            VaultCrypto.Zero(key);
            return ReadKey(vaultId) ?? throw new SecretStoreException("The vault's Keychain item vanished while it was being made. Try again.");
        }
        VaultCrypto.Zero(key);
        throw Error(status);
    }

    private static int AddKey(string vaultId, ReadOnlySpan<byte> key)
    {
        var s = s_symbols.Value;
        using var cf = new CfScope();
        var service = cf.Keep(CfString(Service));
        var account = cf.Keep(CfString(vaultId));
        var data = cf.Keep(CfData(key));
        var attributes = cf.Keep(CfDictionary(
            [s.Class, s.AttrService, s.AttrAccount, s.ValueData, s.AttrAccessible],
            [s.ClassGenericPassword, service, account, data, s.AccessibleWhenUnlockedThisDeviceOnly]));
        return SecItemAdd(attributes, IntPtr.Zero);
    }

    private static IntPtr Query(CfScope cf, string vaultId, bool returnData)
    {
        var s = s_symbols.Value;
        var service = cf.Keep(CfString(Service));
        var account = cf.Keep(CfString(vaultId));
        return returnData
            ? cf.Keep(CfDictionary(
                [s.Class, s.AttrService, s.AttrAccount, s.ReturnData, s.MatchLimit],
                [s.ClassGenericPassword, service, account, s.BooleanTrue, s.MatchLimitOne]))
            : cf.Keep(CfDictionary(
                [s.Class, s.AttrService, s.AttrAccount],
                [s.ClassGenericPassword, service, account]));
    }

    private static void EnsureMac()
    {
        if (!OperatingSystem.IsMacOS())
            throw new SecretStoreException("The Keychain wrapper is for macOS. Use a passphrase on this machine.");
    }

    private static SecretStoreException Error(int status) => status switch
    {
        InteractionNotAllowed => new SecretStoreException("The Keychain is locked. Unlock it and try again."),
        AuthFailed => new SecretStoreException("The Keychain refused meep access to the vault's key. Allow it in Keychain Access, or run meep secrets doctor."),
        ItemNotFound => new SecretStoreException("The vault's Keychain item is missing."),
        -34018 => new SecretStoreException("This build isn't signed for the data protection Keychain; run meep from a signed build, or use a passphrase vault."),
        _ => new SecretStoreException($"The Keychain returned {status} ({StatusName(status)})."),
    };

    private static string StatusName(int status) => status switch
    {
        Success => "errSecSuccess",
        DuplicateItem => "errSecDuplicateItem",
        ItemNotFound => "errSecItemNotFound",
        InteractionNotAllowed => "errSecInteractionNotAllowed",
        AuthFailed => "errSecAuthFailed",
        -34018 => "errSecMissingEntitlement",
        -50 => "errSecParam",
        _ => "see SecBase.h",
    };

    private static byte[] Aad(string vaultId) => Encoding.UTF8.GetBytes("meep-keychain:" + vaultId);

    private static IntPtr CfString(string text) =>
        CFStringCreateWithCString(IntPtr.Zero, text, Utf8);

    // CFDataCreate copies the bytes, so the key is passed where it is rather than copied to an array that isn't zeroed.
    private static IntPtr CfData(ReadOnlySpan<byte> bytes) =>
        CFDataCreate(IntPtr.Zero, ref System.Runtime.InteropServices.MemoryMarshal.GetReference(bytes), bytes.Length);

    private static IntPtr CfDictionary(IntPtr[] keys, IntPtr[] values) =>
        CFDictionaryCreate(IntPtr.Zero, keys, values, keys.Length, IntPtr.Zero, IntPtr.Zero);

    private static Symbols Load()
    {
        var security = NativeLibrary.Load("/System/Library/Frameworks/Security.framework/Security");
        var core = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        IntPtr FromSecurity(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(security, name));
        IntPtr FromCore(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(core, name));
        return new Symbols(
            FromSecurity("kSecClass"),
            FromSecurity("kSecClassGenericPassword"),
            FromSecurity("kSecAttrService"),
            FromSecurity("kSecAttrAccount"),
            FromSecurity("kSecValueData"),
            FromSecurity("kSecAttrAccessible"),
            FromSecurity("kSecAttrAccessibleWhenUnlockedThisDeviceOnly"),
            FromSecurity("kSecReturnData"),
            FromSecurity("kSecMatchLimit"),
            FromSecurity("kSecMatchLimitOne"),
            FromCore("kCFBooleanTrue"));
    }

    private sealed record Symbols(
        IntPtr Class,
        IntPtr ClassGenericPassword,
        IntPtr AttrService,
        IntPtr AttrAccount,
        IntPtr ValueData,
        IntPtr AttrAccessible,
        IntPtr AccessibleWhenUnlockedThisDeviceOnly,
        IntPtr ReturnData,
        IntPtr MatchLimit,
        IntPtr MatchLimitOne,
        IntPtr BooleanTrue);

    /// <summary>Keeps the Core Foundation objects made for one call, and releases them together.</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<IntPtr> _objects = [];

        public IntPtr Keep(IntPtr value)
        {
            if (value != IntPtr.Zero)
                _objects.Add(value);
            return value;
        }

        public void Dispose()
        {
            foreach (var value in _objects)
                CFRelease(value);
            _objects.Clear();
        }
    }

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDataCreate(IntPtr allocator, ref byte bytes, nint length);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern nint CFDataGetLength(IntPtr data);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDataGetBytePtr(IntPtr data);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecItemAdd(IntPtr attributes, IntPtr result);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecItemDelete(IntPtr query);
}
