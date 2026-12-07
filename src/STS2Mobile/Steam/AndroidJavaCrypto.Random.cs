using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace STS2Mobile.Steam;

public static partial class AndroidJavaCrypto
{
    private static readonly object UrandomLock = new();
    private static FileStream _urandom;

    public static byte[] GetRandomBytes(int count)
    {
        var bytes = new byte[count];
        FillRandom(bytes);
        return bytes;
    }

    // Random bytes for Steam session keys and IVs. On Android they come from the kernel's
    // /dev/urandom, the same source Android's own SecureRandom uses. This used to be a SplitMix64
    // generator seeded from the clock, thread id and a counter: fast, but predictable, so a
    // session key (and with it the encrypted Steam connection) could in principle be guessed.
    public static void FillRandom(Span<byte> destination)
    {
        if (!OperatingSystem.IsAndroid())
        {
            RandomNumberGenerator.Fill(destination);
            return;
        }
        lock (UrandomLock)
        {
            _urandom ??= new FileStream("/dev/urandom", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
            var filled = 0;
            while (filled < destination.Length)
            {
                var read = _urandom.Read(destination[filled..]);
                if (read <= 0)
                    throw new CryptographicException("/dev/urandom returned no data.");
                filled += read;
            }
        }
    }
}
