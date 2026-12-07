using System;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

// RSA public-key encryption (RFC 8017) in plain C#, for the two places Steam needs it on Android:
// the session key when a connection is set up, and the password at sign-in. Same reason as
// ManagedAes: the Java route waited for the Godot main thread, which is stopped while the app is
// in the background, so a reconnect there could time out and kill the app. Public-key operations
// only (no private keys ever exist on the phone); OAEP with SHA-1 and PKCS#1 v1.5 padding, the
// two SteamKit uses.
internal static class ManagedRsa
{
    // Fills a buffer with secure random bytes (AndroidJavaCrypto.FillRandom on the phone).
    internal delegate void RandomFill(Span<byte> destination);

    // Modulus and exponent from a DER SubjectPublicKeyInfo:
    // SEQUENCE { SEQUENCE { OID rsaEncryption, NULL }, BIT STRING { SEQUENCE { n, e } } }.
    internal static (byte[] Modulus, byte[] Exponent) ParseSubjectPublicKeyInfo(ReadOnlySpan<byte> der)
    {
        var outer = new AsnReader(der.ToArray(), AsnEncodingRules.DER).ReadSequence();
        var algorithm = outer.ReadSequence();
        var oid = algorithm.ReadObjectIdentifier();
        if (oid != "1.2.840.113549.1.1.1")
            throw new CryptographicException("Not an RSA public key: " + oid);
        var keyBits = outer.ReadBitString(out _);
        var key = new AsnReader(keyBits, AsnEncodingRules.DER).ReadSequence();
        var modulus = key.ReadIntegerBytes().ToArray();
        var exponent = key.ReadIntegerBytes().ToArray();
        return (TrimLeadingZeros(modulus), TrimLeadingZeros(exponent));
    }

    internal static byte[] Encrypt(byte[] modulus, byte[] exponent, ReadOnlySpan<byte> message, RSAEncryptionPadding padding, RandomFill random)
    {
        modulus = TrimLeadingZeros(modulus);
        var k = modulus.Length;
        byte[] encoded;
        if (padding == RSAEncryptionPadding.OaepSHA1)
            encoded = OaepSha1(k, message, random);
        else if (padding == RSAEncryptionPadding.Pkcs1)
            encoded = Pkcs1(k, message, random);
        else
            throw new NotSupportedException("Unsupported RSA padding: " + padding);

        // c = m^e mod n, written as exactly k big-endian bytes.
        var n = new BigInteger(modulus, isUnsigned: true, isBigEndian: true);
        var e = new BigInteger(exponent, isUnsigned: true, isBigEndian: true);
        var m = new BigInteger(encoded, isUnsigned: true, isBigEndian: true);
        var c = BigInteger.ModPow(m, e, n).ToByteArray(isUnsigned: true, isBigEndian: true);
        var output = new byte[k];
        c.CopyTo(output, k - c.Length);
        return output;
    }

    // EME-OAEP with SHA-1 and an empty label.
    private static byte[] OaepSha1(int k, ReadOnlySpan<byte> message, RandomFill random)
    {
        const int hLen = 20;
        if (message.Length > k - 2 * hLen - 2)
            throw new CryptographicException("Message too long for RSA-OAEP.");
        var db = new byte[k - hLen - 1];
        ManagedSha1.Hash(ReadOnlySpan<byte>.Empty).CopyTo(db, 0); // lHash
        db[db.Length - message.Length - 1] = 0x01;
        message.CopyTo(db.AsSpan(db.Length - message.Length));
        var seed = new byte[hLen];
        random(seed);
        Xor(db, Mgf1(seed, db.Length));
        Xor(seed, Mgf1(db, hLen));
        var em = new byte[k];
        seed.CopyTo(em, 1);
        db.CopyTo(em, 1 + hLen);
        return em;
    }

    // EME-PKCS1-v1_5: 00 02 <non-zero random> 00 <message>.
    private static byte[] Pkcs1(int k, ReadOnlySpan<byte> message, RandomFill random)
    {
        if (message.Length > k - 11)
            throw new CryptographicException("Message too long for RSA PKCS#1.");
        var em = new byte[k];
        em[1] = 0x02;
        var ps = em.AsSpan(2, k - message.Length - 3);
        random(ps);
        Span<byte> one = stackalloc byte[1];
        for (var i = 0; i < ps.Length; i++)
        {
            while (ps[i] == 0)
            {
                random(one);
                ps[i] = one[0];
            }
        }
        message.CopyTo(em.AsSpan(k - message.Length));
        return em;
    }

    private static byte[] Mgf1(byte[] seed, int length)
    {
        var mask = new byte[length];
        var input = new byte[seed.Length + 4];
        seed.CopyTo(input, 0);
        for (uint counter = 0, offset = 0; offset < length; counter++)
        {
            input[^4] = (byte)(counter >> 24);
            input[^3] = (byte)(counter >> 16);
            input[^2] = (byte)(counter >> 8);
            input[^1] = (byte)counter;
            var block = ManagedSha1.Hash(input);
            var take = (int)Math.Min(block.Length, length - offset);
            Array.Copy(block, 0, mask, offset, take);
            offset += (uint)take;
        }
        return mask;
    }

    private static void Xor(byte[] target, byte[] mask)
    {
        for (var i = 0; i < target.Length; i++)
            target[i] ^= mask[i];
    }

    private static byte[] TrimLeadingZeros(byte[] value)
    {
        var start = 0;
        while (start < value.Length - 1 && value[start] == 0)
            start++;
        return start == 0 ? value : value[start..];
    }
}
