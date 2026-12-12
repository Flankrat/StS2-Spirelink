using System;
using System.IO;
using Godot;

namespace STS2Mobile.Launcher;

// The "Slay the Spire 2 (Unofficial)" home-screen icon (UnofficialGameActivity.java) leaves a
// marker file and opens the launcher. With a fresh marker the launcher starts the game by itself
// once it would show "Ready to play" (online, or offline with a valid ownership marker), so the
// icon behaves like opening the game. When Steam sign-in is needed but the game can still start
// offline, the game starts anyway and offers the sign-in in-game (UnofficialGameOverlay).
// Anything else (first download, repair, no ownership) shows the launcher as usual.
internal static class DirectGameLaunch
{
    private const string MarkerFileName = "direct-launch.request"; // UnofficialGameActivity.DIRECT_LAUNCH_MARKER
    private const string SessionFileName = "direct-launch.session"; // read by the game
    // An older marker is left over from a tap that never reached the launcher: ignore it.
    private static readonly TimeSpan MaxMarkerAge = TimeSpan.FromMinutes(2);

    private static bool _requested;

    // Reads (and removes) the icon's marker; call once when the launcher's session flow starts.
    internal static void ReadRequest()
    {
        try
        {
            var marker = Path.Combine(OS.GetDataDir(), MarkerFileName);
            if (!File.Exists(marker))
                return;
            var fresh = long.TryParse(File.ReadAllText(marker).Trim(), out var millis)
                && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(millis) < MaxMarkerAge;
            File.Delete(marker);
            _requested = fresh;
            PatchHelper.Log($"[Launcher] Unofficial game icon: direct launch {(fresh ? "requested" : "marker too old, ignored")}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] Unofficial game icon marker could not be read: {ex.Message}");
        }
    }

    // True once: the launcher should start the game now instead of waiting for Play.
    // signInWanted: the game should offer Steam sign-in (the launcher could not sign in).
    internal static bool TryTake(bool signInWanted)
    {
        if (!_requested)
            return false;
        _requested = false;
        try
        {
            File.WriteAllText(Path.Combine(OS.GetDataDir(), SessionFileName), signInWanted ? "sign-in" : "ok");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] Unofficial game session marker could not be written: {ex.Message}");
        }
        PatchHelper.Log($"[Launcher] Unofficial game icon: starting the game{(signInWanted ? " (Steam sign-in offered in-game)" : "")}");
        return true;
    }

    // Presses Play for the player (the normal Play path: AutoLaunchRequested is the restart
    // recovery path and needs an Android restart request), shortly after the launcher has
    // finished starting up.
    internal static void PressPlaySoon(Action pressPlay)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        tree.CreateTimer(0.5).Timeout += () => pressPlay();
    }

    // The launcher needs the player after all: forget the request.
    internal static void Cancel()
    {
        if (_requested)
            PatchHelper.Log("[Launcher] Unofficial game icon: the launcher needs the player; not starting the game by itself");
        _requested = false;
    }

    internal static bool Requested => _requested;

    // In the game: what the launcher left for this start (null: not a direct launch). Removed
    // after reading, so a later normal start shows nothing.
    internal static string TakeGameSession()
    {
        try
        {
            var path = Path.Combine(OS.GetDataDir(), SessionFileName);
            if (!File.Exists(path))
                return null;
            var text = File.ReadAllText(path).Trim();
            File.Delete(path);
            return text;
        }
        catch
        {
            return null;
        }
    }
}
