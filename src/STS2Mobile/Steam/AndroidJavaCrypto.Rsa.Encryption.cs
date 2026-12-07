using System;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

public static partial class AndroidJavaCrypto
{
    public static byte[] RsaEncrypt(RSA rsa, byte[] data, RSAEncryptionPadding padding)
    {
        if (!OperatingSystem.IsAndroid())
            return rsa.Encrypt(data, padding);

        if (!RsaPublicKeys.TryGetValue(rsa, out var key))
            throw new InvalidOperationException("RSA public key was not imported before encryption");

        // Plain C# (ManagedRsa) rather than Java: the Java route waited for the Godot main
        // thread, which is stopped in the background, so a reconnect there could time out.
        var (modulus, exponent) = key.Components();
        return ManagedRsa.Encrypt(modulus, exponent, data, padding, FillRandom);
    }
}
