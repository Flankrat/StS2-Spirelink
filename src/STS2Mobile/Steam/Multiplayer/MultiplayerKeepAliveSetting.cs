using System;
using System.IO;
using Godot;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// The "Stay connected in the background" toggle (game settings page, GraphicsSettingsPatches).
// On by default. Off: no foreground service, wake/Wi-Fi locks, notification or away alerts, so
// Android may freeze the app soon after it leaves the screen and the host then drops the player
// (Steam's 20 s connection timeout). The background pump stays on either way: it is cheap and
// still covers short app switches before Android freezes the app.
internal static class MultiplayerKeepAliveSetting
{
    private const string SettingsFile = "multiplayer.cfg";
    private static bool _loaded;
    private static bool _enabled = true;

    // Read on the game thread (ProjectSettings is a Godot API).
    internal static bool Enabled
    {
        get
        {
            Load();
            return _enabled;
        }
    }

    private static string SettingsPath => ProjectSettings.GlobalizePath("user://" + SettingsFile);

    internal static void Set(bool on)
    {
        Load();
        _enabled = on;
        try
        {
            File.WriteAllText(SettingsPath, $"keep_alive={(on ? 1 : 0)}\n");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Keep-alive setting not saved: " + e.GetType().Name);
        }
        // Applies to a session already running, too.
        SteamMultiplayerSession.Current?.SetKeepAliveService(on);
        SteamHostSession.Current?.SetKeepAliveService(on);
    }

    private static void Load()
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            if (!File.Exists(SettingsPath))
                return;
            foreach (var line in File.ReadAllLines(SettingsPath))
            {
                var parts = line.Split('=', 2);
                if (parts.Length == 2 && parts[0].Trim() == "keep_alive")
                    _enabled = parts[1].Trim() != "0";
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Keep-alive setting unreadable: " + e.GetType().Name);
        }
    }
}
