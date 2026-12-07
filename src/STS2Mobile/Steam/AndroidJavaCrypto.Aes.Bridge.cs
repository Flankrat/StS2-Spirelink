using System;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

public static partial class AndroidJavaCrypto
{
    // AES on Android, in plain C# (ManagedAes). It used to go through Java via
    // AndroidBridgeDispatcher, which waits for the Godot main thread; in the background that
    // thread is stopped, so Steam's heartbeat encryption timed out after 180 s and the unhandled
    // timeout killed the app (SIGABRT). The name stays for the callers in this class.
    private static byte[] AesCryptAndroid(
        string operation,
        string mode,
        PaddingMode paddingMode,
        byte[] key,
        ReadOnlySpan<byte> iv,
        ReadOnlySpan<byte> data
    )
        => ManagedAes.Crypt(operation, mode, paddingMode, key, iv, data);
}
