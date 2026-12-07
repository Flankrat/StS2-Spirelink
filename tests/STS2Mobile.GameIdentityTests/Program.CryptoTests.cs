using System;
using System.Security.Cryptography;
using STS2Mobile.Steam;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // The Android crypto that no longer waits on the Godot thread: AES must match FIPS-197 and
    // .NET's AES byte for byte, RSA output must decrypt with a real private key.
    private static void ManagedCryptoMatchesDotNet()
    {
        var plain = Convert.FromHexString("00112233445566778899aabbccddeeff");
        Equal("69c4e0d86a7b0430d8cdb78070b4c55a", Convert.ToHexString(ManagedAes.Crypt("encrypt", "ECB", PaddingMode.None,
            Convert.FromHexString("000102030405060708090a0b0c0d0e0f"), default, plain)).ToLowerInvariant(), "FIPS-197 AES-128");
        Equal("8ea2b7ca516745bfeafc49904b496089", Convert.ToHexString(ManagedAes.Crypt("encrypt", "ECB", PaddingMode.None,
            Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"), default, plain)).ToLowerInvariant(), "FIPS-197 AES-256");

        var random = new Random(7);
        for (var trial = 0; trial < 300; trial++)
        {
            var key = new byte[new[] { 16, 24, 32 }[trial % 3]];
            var iv = new byte[16];
            var data = new byte[random.Next(0, 100)];
            random.NextBytes(key);
            random.NextBytes(iv);
            random.NextBytes(data);
            using var aes = Aes.Create();
            aes.Key = key;
            foreach (var cbc in new[] { false, true })
            {
                var expected = cbc ? aes.EncryptCbc(data, iv, PaddingMode.PKCS7) : aes.EncryptEcb(data, PaddingMode.PKCS7);
                var actual = ManagedAes.Crypt("encrypt", cbc ? "CBC" : "ECB", PaddingMode.PKCS7, key, iv, data);
                Equal(Convert.ToHexString(expected), Convert.ToHexString(actual), "AES encrypt matches .NET");
                var back = ManagedAes.Crypt("decrypt", cbc ? "CBC" : "ECB", PaddingMode.PKCS7, key, iv, expected);
                Equal(Convert.ToHexString(data), Convert.ToHexString(back), "AES decrypt matches .NET");
            }
        }
        Throws<CryptographicException>(() => ManagedAes.Crypt("decrypt", "CBC", PaddingMode.PKCS7, new byte[16], new byte[16], new byte[16]),
            "Bad padding is rejected");

        using var rsa = RSA.Create(2048);
        var (modulus, exponent) = ManagedRsa.ParseSubjectPublicKeyInfo(rsa.ExportSubjectPublicKeyInfo());
        Equal(Convert.ToHexString(rsa.ExportParameters(false).Modulus), Convert.ToHexString(modulus), "Modulus read from SubjectPublicKeyInfo");
        var secret = new byte[32];
        random.NextBytes(secret);
        foreach (var padding in new[] { RSAEncryptionPadding.OaepSHA1, RSAEncryptionPadding.Pkcs1 })
        {
            var cipher = ManagedRsa.Encrypt(modulus, exponent, secret, padding, RandomNumberGenerator.Fill);
            Equal(256, cipher.Length, "RSA output is the key size");
            Equal(Convert.ToHexString(secret), Convert.ToHexString(rsa.Decrypt(cipher, padding)), "RSA decrypts with the private key (" + padding + ")");
        }
    }
}
