using System.Numerics;
using System.Text;

namespace OpenStream.Core.Services;

/// <summary>
/// The Vidking payload cipher, ported from the Android engine. The payload is a base64url
/// XOR stream prefixed with "mvm1"; the key stream is derived from the seed and the TMDB id.
/// </summary>
internal static class VidkingCipher
{
    private static readonly uint[] KeySchedule =
    [
        1116352408u, 1899447441u, 3049323471u, 3921009573u,
        961987163u, 1508970993u, 2453635748u, 2870763221u,
        3624381080u, 310598401u, 607225278u, 1426881987u,
        1925078388u, 2162078206u, 2614888103u, 3248222580u,
    ];

    private static readonly uint[] InitialHash = [1732584193u, 4023233417u, 2562383102u, 271733878u];

    private static readonly byte[] Magic = [109, 118, 109, 49];
    private const int SparseSize = 61;
    private const int Rounds = 8;
    private const uint Golden = 2654435769u;

    public static string Decrypt(string encoded, string seed, int mediaId)
    {
        var encrypted = FromBase64Url(encoded);
        var stream = KeyStream(seed, mediaId, encrypted.Length);
        var decrypted = new byte[encrypted.Length];
        for (var index = 0; index < encrypted.Length; index++)
        {
            decrypted[index] = (byte)(encrypted[index] ^ stream[index]);
        }

        if (decrypted.Length < Magic.Length || !decrypted.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidOperationException("The source payload failed its integrity check.");
        }

        return Encoding.UTF8.GetString(decrypted, Magic.Length, decrypted.Length - Magic.Length);
    }

    private static byte[] KeyStream(string seed, int mediaId, int size)
    {
        var state = CreateState(seed, mediaId);
        var bytes = new byte[size];
        var outputIndex = 0;
        var blockIndex = 0;
        while (outputIndex < size)
        {
            var value = Next(state, blockIndex++);
            for (var byteIndex = 0; byteIndex < 4 && outputIndex < size; byteIndex++)
            {
                bytes[outputIndex++] = (byte)(value >> (byteIndex * 8));
            }
        }

        return bytes;
    }

    private static CipherState CreateState(string seed, int mediaId)
    {
        unchecked
        {
            if (HasOddTriangularParity(seed.Length))
            {
                var values = new uint?[256];
                for (var index = 0; index < values.Length; index++)
                {
                    values[index] = (uint)index;
                }

                var cursor = 0;
                for (var index = 0; index < values.Length; index++)
                {
                    cursor = (cursor + (int)values[index]!.Value + seed[index % seed.Length]) & 255;
                    var previous = values[index];
                    values[index] = values[cursor];
                    values[cursor] = previous;
                }

                return new CipherState(values, HashSeed(seed));
            }

            var sparse = new uint?[SparseSize];
            var accumulator = Mix(Fnv(seed) ^ Mix((uint)mediaId ^ Golden));
            for (var round = 0; round < Rounds; round++)
            {
                if (HasEvenTriangularParity(round))
                {
                    var index = (int)(accumulator % SparseSize);
                    accumulator = BitOperations.RotateLeft(accumulator + Golden, 7 + (round & 7));
                    sparse[index] = accumulator ^ Mix(accumulator);
                    accumulator = Mix(accumulator + (uint)index);
                }
                else
                {
                    sparse[round] = KeySchedule[round & 15];
                }
            }

            return new CipherState(sparse, Mix(accumulator ^ 0xA5A5A5A5u));
        }
    }

    private static uint Next(CipherState state, int outputIndex)
    {
        unchecked
        {
            var accumulator = state.Accumulator;
            var stateIndex = (int)(accumulator % SparseSize);
            var stored = state.Values[stateIndex];
            var derived = (stored ?? 0u) ^ (Golden * (uint)(outputIndex + 1));
            var combined = stored is not null
                ? (accumulator ^ derived) | (accumulator & derived)
                : accumulator ^ derived;
            var rotated = BitOperations.RotateLeft(combined + accumulator, stateIndex & 31) ^
                          BitOperations.RotateLeft(accumulator, (stateIndex * 7) & 31);
            var nextAccumulator = Mix(rotated + Golden);
            state.Values[stateIndex] = nextAccumulator;
            state.Accumulator = nextAccumulator;
            return nextAccumulator;
        }
    }

    private static uint Mix(uint input)
    {
        unchecked
        {
            var value = input;
            value ^= value >> 16;
            value *= 2246822507u;
            value ^= value >> 13;
            value *= 3266489909u;
            value ^= value >> 16;
            return value;
        }
    }

    private static uint HashSeed(string seed)
    {
        unchecked
        {
            var value = InitialHash[0];
            for (var index = 0; index < seed.Length; index++)
            {
                value = BitOperations.RotateLeft(value ^ ((uint)seed[index] * KeySchedule[index & 15]), 5);
            }

            return Mix(value);
        }
    }

    private static uint Fnv(string seed)
    {
        unchecked
        {
            var value = 2166136261u;
            foreach (var character in seed)
            {
                value = (value ^ character) * 16777619u;
            }

            return Mix(value);
        }
    }

    private static bool HasEvenTriangularParity(int value) => unchecked(((value * (value + 1)) & 1) == 0);

    private static bool HasOddTriangularParity(int value) => unchecked(((value * (value + 1)) & 1) == 1);

    private static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2:
                text += "==";
                break;
            case 3:
                text += "=";
                break;
        }

        return Convert.FromBase64String(text);
    }

    private sealed class CipherState(uint?[] values, uint accumulator)
    {
        public uint?[] Values { get; } = values;

        public uint Accumulator { get; set; } = accumulator;
    }
}
