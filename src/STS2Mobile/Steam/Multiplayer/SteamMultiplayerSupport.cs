using System;
using System.IO;
using System.Runtime.CompilerServices;
using Godot;

namespace STS2Mobile.Steam.Multiplayer;

// The account the launcher signed in with (account name + refresh token, never a password).
internal static class SteamMultiplayerCredentials
{
    internal static bool TryGet(out string accountName, out string refreshToken)
    {
        string account = null, token = null;
        try
        {
            var store = new SteamCredentialStore(AppPaths.AppPrivateDataDir);
            store.Load();
            store.TryUseCredentials((a, t) => { account = a; token = t; });
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Saved Steam sign-in unreadable: " + e.GetType().Name);
        }
        accountName = account;
        refreshToken = token;
        return !string.IsNullOrEmpty(account) && !string.IsNullOrEmpty(token);
    }
}

// Points the transport at libsts2_gns.so by absolute path. Android installs it in the app's
// native library folder; loading it by bare name is not reliable from the .NET runtime.
internal static class SteamMultiplayerLibrary
{
    internal static void Prepare()
    {
        if (OperatingSystem.IsAndroid())
        {
            var path = AndroidGodotAppBridge.GetNativeLibraryPath("libsts2_gns.so")?.Trim();
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
                throw new MultiplayerException("library", "Android did not report where the app's native libraries are.");
            if (!File.Exists(path))
                throw new MultiplayerException("library", "The Steam networking library is missing from this app build. Reinstall the app.");
            NativeGns.LibraryPath = path;
        }
        try
        {
            NativeGns.CheckAvailability();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new MultiplayerException("library", "The Steam networking library could not be loaded. Reinstall the app.", e);
        }
    }
}

// Awaiting GameThread.Switch() continues on Godot's main thread. Game services (the handshake,
// the join screen) must only be touched there; Steam answers arrive on other threads.
internal static class GameThread
{
    private static int _threadId;

    internal static void Initialize() => _threadId = System.Environment.CurrentManagedThreadId;

    internal static Awaiter Switch() => new();

    internal readonly struct Awaiter : INotifyCompletion
    {
        public Awaiter GetAwaiter() => this;

        public bool IsCompleted => _threadId != 0 && System.Environment.CurrentManagedThreadId == _threadId;

        public void OnCompleted(Action continuation) => Callable.From(continuation).CallDeferred();

        public void GetResult() { }
    }
}
