using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

// AES (FIPS-197) in plain C#, used for Steam's connection encryption and depot chunk decryption
// on Android.
//
// Why not Java's AES as before: the Java route runs through AndroidBridgeDispatcher, which waits
// for the Godot main thread. While the app is in the background that thread is stopped, so the
// Steam heartbeat (which encrypts every message) waited up to 180 s and its timeout escaped an
// unhandled SteamKit timer callback, killing the app with SIGABRT. Base project's validation
// record ("stopped-frame crypto failure") reproduced exactly that. Plain C# never waits on
// another thread.
//
// Table-based: four 1 KB lookup tables per direction, built once from the S-box. Verified in
// tests against the FIPS-197 vectors and against .NET's own AES for every mode/padding pair the
// launcher uses.
internal static class ManagedAes
{
    private const int BlockSize = 16;

    private static readonly byte[] SBox = new byte[256];
    private static readonly byte[] InvSBox = new byte[256];
    private static readonly uint[] Te0 = new uint[256], Te1 = new uint[256], Te2 = new uint[256], Te3 = new uint[256];
    private static readonly uint[] Td0 = new uint[256], Td1 = new uint[256], Td2 = new uint[256], Td3 = new uint[256];

    static ManagedAes()
    {
        // S-box from the multiplicative inverse in GF(2^8) plus the affine transform.
        byte p = 1, q = 1;
        do
        {
            p = (byte)(p ^ (p << 1) ^ ((p & 0x80) != 0 ? 0x1B : 0));
            q ^= (byte)(q << 1);
            q ^= (byte)(q << 2);
            q ^= (byte)(q << 4);
            if ((q & 0x80) != 0)
                q ^= 0x09;
            var x = (byte)(q ^ Rotl8(q, 1) ^ Rotl8(q, 2) ^ Rotl8(q, 3) ^ Rotl8(q, 4));
            SBox[p] = (byte)(x ^ 0x63);
        } while (p != 1);
        SBox[0] = 0x63;
        for (var i = 0; i < 256; i++)
            InvSBox[SBox[i]] = (byte)i;

        for (var i = 0; i < 256; i++)
        {
            uint s = SBox[i];
            var e = (Mul(s, 2) << 24) | (s << 16) | (s << 8) | Mul(s, 3);
            Te0[i] = e;
            Te1[i] = Ror(e, 8);
            Te2[i] = Ror(e, 16);
            Te3[i] = Ror(e, 24);
            uint v = InvSBox[i];
            var d = (Mul(v, 14) << 24) | (Mul(v, 9) << 16) | (Mul(v, 13) << 8) | Mul(v, 11);
            Td0[i] = d;
            Td1[i] = Ror(d, 8);
            Td2[i] = Ror(d, 16);
            Td3[i] = Ror(d, 24);
        }
    }

    private static byte Rotl8(byte x, int shift) => (byte)((x << shift) | (x >> (8 - shift)));
    private static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

    // Multiplication in GF(2^8).
    private static uint Mul(uint a, uint b)
    {
        uint result = 0;
        while (b != 0)
        {
            if ((b & 1) != 0)
                result ^= a;
            a = (a << 1) ^ ((a & 0x80) != 0 ? 0x11Bu : 0);
            b >>= 1;
        }
        return result & 0xFF;
    }

    // The whole operation, same contract as the old Java bridge: "encrypt"/"decrypt", "ECB"/"CBC",
    // PKCS7 or no padding.
    internal static byte[] Crypt(string operation, string mode, PaddingMode padding, byte[] key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        var encrypt = operation == "encrypt";
        var cbc = mode switch
        {
            "CBC" => true,
            "ECB" => false,
            _ => throw new NotSupportedException("Unsupported AES mode: " + mode),
        };
        if (padding is not (PaddingMode.PKCS7 or PaddingMode.None))
            throw new NotSupportedException("Unsupported AES padding: " + padding);
        if (cbc && iv.Length != BlockSize)
            throw new CryptographicException("AES-CBC needs a 16-byte IV.");
        var schedule = new Schedule(key, encrypt);

        if (encrypt)
        {
            var padded = padding == PaddingMode.PKCS7 ? data.Length / BlockSize * BlockSize + BlockSize : data.Length;
            if (padding == PaddingMode.None && data.Length % BlockSize != 0)
                throw new CryptographicException("The input is not a whole number of AES blocks.");
            var output = new byte[padded];
            data.CopyTo(output);
            for (var i = data.Length; i < padded; i++)
                output[i] = (byte)(padded - data.Length);
            Span<byte> chain = stackalloc byte[BlockSize];
            if (cbc)
                iv.CopyTo(chain);
            for (var offset = 0; offset < padded; offset += BlockSize)
            {
                var block = output.AsSpan(offset, BlockSize);
                if (cbc)
                    for (var i = 0; i < BlockSize; i++)
                        block[i] ^= chain[i];
                schedule.EncryptBlock(block);
                if (cbc)
                    block.CopyTo(chain);
            }
            return output;
        }
        else
        {
            if (data.Length % BlockSize != 0)
                throw new CryptographicException("The input is not a whole number of AES blocks.");
            var output = data.ToArray();
            Span<byte> chain = stackalloc byte[BlockSize];
            Span<byte> saved = stackalloc byte[BlockSize];
            if (cbc)
                iv.CopyTo(chain);
            for (var offset = 0; offset < output.Length; offset += BlockSize)
            {
                var block = output.AsSpan(offset, BlockSize);
                if (cbc)
                    block.CopyTo(saved);
                schedule.DecryptBlock(block);
                if (cbc)
                {
                    for (var i = 0; i < BlockSize; i++)
                        block[i] ^= chain[i];
                    saved.CopyTo(chain);
                }
            }
            if (padding == PaddingMode.None)
                return output;
            // PKCS7: last byte is the pad length; every pad byte must equal it.
            if (output.Length == 0)
                throw new CryptographicException("Padding is invalid.");
            var pad = output[^1];
            if (pad is 0 or > BlockSize || pad > output.Length)
                throw new CryptographicException("Padding is invalid.");
            for (var i = output.Length - pad; i < output.Length; i++)
                if (output[i] != pad)
                    throw new CryptographicException("Padding is invalid.");
            return output.AsSpan(0, output.Length - pad).ToArray();
        }
    }

    // Expanded key: round keys as big-endian words (decryption keys in reverse order, with
    // InvMixColumns applied to the middle rounds, the "equivalent inverse cipher").
    private sealed class Schedule
    {
        private readonly uint[] _keys;
        private readonly int _rounds;

        internal Schedule(byte[] key, bool encrypt)
        {
            if (key == null || key.Length is not (16 or 24 or 32))
                throw new CryptographicException("AES keys are 16, 24 or 32 bytes.");
            var nk = key.Length / 4;
            _rounds = nk + 6;
            var w = new uint[4 * (_rounds + 1)];
            for (var i = 0; i < nk; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(4 * i));
            uint rcon = 1;
            for (var i = nk; i < w.Length; i++)
            {
                var t = w[i - 1];
                if (i % nk == 0)
                {
                    t = SubWord((t << 8) | (t >> 24)) ^ (rcon << 24);
                    rcon = Mul(rcon, 2);
                }
                else if (nk > 6 && i % nk == 4)
                {
                    t = SubWord(t);
                }
                w[i] = w[i - nk] ^ t;
            }
            if (encrypt)
            {
                _keys = w;
                return;
            }
            _keys = new uint[w.Length];
            for (var round = 0; round <= _rounds; round++)
            {
                for (var j = 0; j < 4; j++)
                {
                    var k = w[4 * (_rounds - round) + j];
                    if (round > 0 && round < _rounds)
                        k = Td0[SBox[k >> 24]] ^ Td1[SBox[(k >> 16) & 0xFF]] ^ Td2[SBox[(k >> 8) & 0xFF]] ^ Td3[SBox[k & 0xFF]];
                    _keys[4 * round + j] = k;
                }
            }
        }

        private static uint SubWord(uint x)
            => ((uint)SBox[x >> 24] << 24) | ((uint)SBox[(x >> 16) & 0xFF] << 16) | ((uint)SBox[(x >> 8) & 0xFF] << 8) | SBox[x & 0xFF];

        internal void EncryptBlock(Span<byte> block)
        {
            var k = _keys;
            var s0 = BinaryPrimitives.ReadUInt32BigEndian(block) ^ k[0];
            var s1 = BinaryPrimitives.ReadUInt32BigEndian(block[4..]) ^ k[1];
            var s2 = BinaryPrimitives.ReadUInt32BigEndian(block[8..]) ^ k[2];
            var s3 = BinaryPrimitives.ReadUInt32BigEndian(block[12..]) ^ k[3];
            var r = 4;
            for (var round = 1; round < _rounds; round++, r += 4)
            {
                var t0 = Te0[s0 >> 24] ^ Te1[(s1 >> 16) & 0xFF] ^ Te2[(s2 >> 8) & 0xFF] ^ Te3[s3 & 0xFF] ^ k[r];
                var t1 = Te0[s1 >> 24] ^ Te1[(s2 >> 16) & 0xFF] ^ Te2[(s3 >> 8) & 0xFF] ^ Te3[s0 & 0xFF] ^ k[r + 1];
                var t2 = Te0[s2 >> 24] ^ Te1[(s3 >> 16) & 0xFF] ^ Te2[(s0 >> 8) & 0xFF] ^ Te3[s1 & 0xFF] ^ k[r + 2];
                var t3 = Te0[s3 >> 24] ^ Te1[(s0 >> 16) & 0xFF] ^ Te2[(s1 >> 8) & 0xFF] ^ Te3[s2 & 0xFF] ^ k[r + 3];
                s0 = t0; s1 = t1; s2 = t2; s3 = t3;
            }
            // Last round: SubBytes and ShiftRows only.
            BinaryPrimitives.WriteUInt32BigEndian(block, Last(SBox, s0, s1, s2, s3) ^ k[r]);
            BinaryPrimitives.WriteUInt32BigEndian(block[4..], Last(SBox, s1, s2, s3, s0) ^ k[r + 1]);
            BinaryPrimitives.WriteUInt32BigEndian(block[8..], Last(SBox, s2, s3, s0, s1) ^ k[r + 2]);
            BinaryPrimitives.WriteUInt32BigEndian(block[12..], Last(SBox, s3, s0, s1, s2) ^ k[r + 3]);
        }

        internal void DecryptBlock(Span<byte> block)
        {
            var k = _keys;
            var s0 = BinaryPrimitives.ReadUInt32BigEndian(block) ^ k[0];
            var s1 = BinaryPrimitives.ReadUInt32BigEndian(block[4..]) ^ k[1];
            var s2 = BinaryPrimitives.ReadUInt32BigEndian(block[8..]) ^ k[2];
            var s3 = BinaryPrimitives.ReadUInt32BigEndian(block[12..]) ^ k[3];
            var r = 4;
            for (var round = 1; round < _rounds; round++, r += 4)
            {
                var t0 = Td0[s0 >> 24] ^ Td1[(s3 >> 16) & 0xFF] ^ Td2[(s2 >> 8) & 0xFF] ^ Td3[s1 & 0xFF] ^ k[r];
                var t1 = Td0[s1 >> 24] ^ Td1[(s0 >> 16) & 0xFF] ^ Td2[(s3 >> 8) & 0xFF] ^ Td3[s2 & 0xFF] ^ k[r + 1];
                var t2 = Td0[s2 >> 24] ^ Td1[(s1 >> 16) & 0xFF] ^ Td2[(s0 >> 8) & 0xFF] ^ Td3[s3 & 0xFF] ^ k[r + 2];
                var t3 = Td0[s3 >> 24] ^ Td1[(s2 >> 16) & 0xFF] ^ Td2[(s1 >> 8) & 0xFF] ^ Td3[s0 & 0xFF] ^ k[r + 3];
                s0 = t0; s1 = t1; s2 = t2; s3 = t3;
            }
            BinaryPrimitives.WriteUInt32BigEndian(block, Last(InvSBox, s0, s3, s2, s1) ^ k[r]);
            BinaryPrimitives.WriteUInt32BigEndian(block[4..], Last(InvSBox, s1, s0, s3, s2) ^ k[r + 1]);
            BinaryPrimitives.WriteUInt32BigEndian(block[8..], Last(InvSBox, s2, s1, s0, s3) ^ k[r + 2]);
            BinaryPrimitives.WriteUInt32BigEndian(block[12..], Last(InvSBox, s3, s2, s1, s0) ^ k[r + 3]);
        }

        private static uint Last(byte[] box, uint a, uint b, uint c, uint d)
            => ((uint)box[a >> 24] << 24) | ((uint)box[(b >> 16) & 0xFF] << 16) | ((uint)box[(c >> 8) & 0xFF] << 8) | box[d & 0xFF];
    }
}
