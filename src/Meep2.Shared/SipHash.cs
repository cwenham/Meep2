using System.Buffers.Binary;
using System.Numerics;

namespace Meep2.Shared;

/// <summary>
/// SipHash-2-4, a hash with a key, made for short texts: without the key, nobody can work out what a text's hash would
/// be, or test a guess against one (sensitivity.md, Q935). .NET has none of its own.
/// </summary>
/// <remarks>
/// It's as Jean-Philippe Aumasson and Daniel J. Bernstein published it in 2012, giving 64 bits from a key of 128.
/// It keeps words from being read, and isn't for passwords or signatures.
/// </remarks>
public static class SipHash
{
    /// <summary>The key's length, in bytes.</summary>
    public const int KeySize = 16;

    /// <summary>The hash of <paramref name="data"/> under <paramref name="key"/>, which is <see cref="KeySize"/> bytes.</summary>
    public static ulong Of(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, KeySize);
        var k0 = BinaryPrimitives.ReadUInt64LittleEndian(key);
        var k1 = BinaryPrimitives.ReadUInt64LittleEndian(key[8..]);
        var state = new State(k0 ^ 0x736f6d6570736575, k1 ^ 0x646f72616e646f6d, k0 ^ 0x6c7967656e657261, k1 ^ 0x7465646279746573);

        var last = (ulong)data.Length << 56;
        for (; data.Length >= 8; data = data[8..])
            state.Take(BinaryPrimitives.ReadUInt64LittleEndian(data));
        for (var i = 0; i < data.Length; i++)
            last |= (ulong)data[i] << (8 * i);
        state.Take(last);
        return state.Finish();
    }

    private struct State(ulong v0, ulong v1, ulong v2, ulong v3)
    {
        public void Take(ulong word)
        {
            v3 ^= word;
            Round();
            Round();
            v0 ^= word;
        }

        public ulong Finish()
        {
            v2 ^= 0xff;
            Round();
            Round();
            Round();
            Round();
            return v0 ^ v1 ^ v2 ^ v3;
        }

        private void Round()
        {
            v0 += v1;
            v1 = BitOperations.RotateLeft(v1, 13) ^ v0;
            v0 = BitOperations.RotateLeft(v0, 32);
            v2 += v3;
            v3 = BitOperations.RotateLeft(v3, 16) ^ v2;
            v0 += v3;
            v3 = BitOperations.RotateLeft(v3, 21) ^ v0;
            v2 += v1;
            v1 = BitOperations.RotateLeft(v1, 17) ^ v2;
            v2 = BitOperations.RotateLeft(v2, 32);
        }
    }
}
