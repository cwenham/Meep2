using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using Meep2.SDK.Secrets;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// How a <see cref="BayesTree"/> keeps its words: hashed with a key from the vault, so the tree's file alone doesn't show
/// them (sensitivity.md, Q935), or as they are where there's no vault. A tree only asks whether two words are the same,
/// so it answers the same either way.
/// </summary>
internal sealed class WordHash
{
    private readonly byte[] _key;

    private WordHash(byte[] key, string id)
    {
        _key = key;
        Id = id;
    }

    /// <summary>Keeps words as they are.</summary>
    public static WordHash None { get; } = new([], "");

    /// <summary>Which key it hashes with, as a tree's file names it, or empty for <see cref="None"/>.</summary>
    public string Id { get; }

    /// <summary>Whether words are kept as they are.</summary>
    public bool IsNone => Id.Length == 0;

    /// <summary>Whether words are hashed with a key that isn't here, so none can be looked up.</summary>
    public bool IsMissing => !IsNone && _key.Length == 0;

    /// <summary>Hashes words with this key, or keeps them as they are if there's none.</summary>
    public static WordHash With(OwnKey key)
    {
        if (key.IsNone)
            return None;
        var words = key.Bytes[..SipHash.KeySize].ToArray();
        // The key's name is the hash of something that's never a word.
        return new WordHash(words, Hash(words, "\u001F"));
    }

    /// <summary>For a tree whose file says its words were hashed with the key called <paramref name="id"/>.</summary>
    public static WordHash Missing(string id) => new([], id);

    /// <summary>What a tree keeps for a word: 11 letters and digits for a hashed one.</summary>
    /// <exception cref="InvalidOperationException">The key is missing.</exception>
    public string Of(string word) =>
        IsNone ? word
        : IsMissing ? throw new InvalidOperationException("The tree's words are hashed with a key that isn't here.")
        : Hash(_key, word);

    private static string Hash(byte[] key, string word)
    {
        Span<byte> hash = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(hash, SipHash.Of(key, MemoryMarshal.AsBytes(word.AsSpan())));
        return Base64Url.EncodeToString(hash);
    }
}

/// <summary>What came of offering a tree a way to keep its words (<see cref="BayesTree.KeepWords"/>).</summary>
internal enum WordsKept
{
    /// <summary>It keeps them that way already, or has none yet.</summary>
    AsOffered,

    /// <summary>It kept them as they are, and has hashed them now.</summary>
    HashedNow,

    /// <summary>They're hashed, and no key was offered.</summary>
    NeedKey,

    /// <summary>They're hashed with another key.</summary>
    NeedAnotherKey,
}
