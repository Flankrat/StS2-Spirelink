using System;
using System.IO;
using Godot;

namespace STS2Mobile.Patches;

// The one switch for every touch-screen change, like StS1's "Touchscreen Enabled" setting
// (Settings.isTouchScreen / isMobile there). Every touch patch checks TouchMode.Enabled instead
// of only "is this Android", so the player can turn them all off in Settings > Graphics and play
// with the plain PC behaviour (e.g. with a mouse or controller). On by default on Android.
//
// Behaviour patches read it on every use, so they follow the switch at once; layout changes are
// made when a screen is built, so those follow it from the next screen / restart.
internal static class TouchMode
{
    private const string SettingsFile = "spirelink_touch.cfg";
    private static bool _loaded;
    private static bool _enabled = true;

    // True when touch-screen behaviour and layout should be used. Like StS1 (CInputListener /
    // SteamInputDetect set isTouchScreen = false on controller input; leaving controller mode
    // restores the setting), it reads as off while a gamepad drives the game, so touch-only rules
    // (confirm-to-buy, tap-to-inspect, mouse parking) don't get in the controller's way.
    internal static bool Enabled
    {
        get
        {
            if (!OperatingSystem.IsAndroid())
                return false;
            Load();
            return _enabled && !ControllerActive;
        }
    }

    // The game is navigating with a gamepad (it switches back on mouse/touch input).
    private static bool ControllerActive
    {
        get
        {
            try
            {
                return MegaCrit.Sts2.Core.Nodes.CommonUi.NControllerManager.Instance?.IsUsingDirectionalNavigation == true;
            }
            catch
            {
                return false; // not created yet (early startup)
            }
        }
    }

    // The saved setting itself (for the Settings toggle), on any platform.
    internal static bool Setting { get { Load(); return _enabled; } }

    internal static void Set(bool on)
    {
        Load();
        _enabled = on;
        try
        {
            // All-or-nothing, so a crash mid-write can't leave an empty settings file.
            STS2Mobile.Launcher.AtomicFileWriter.WriteAllText(SettingsPath, $"touch_mode={(on ? 1 : 0)}\n", durable: false);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMode] Setting not saved: " + e.GetType().Name);
        }
        PatchHelper.Log("[TouchMode] " + (on ? "on" : "off"));
    }

    private static string SettingsPath => ProjectSettings.GlobalizePath("user://" + SettingsFile);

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
                if (parts.Length == 2 && parts[0].Trim() == "touch_mode")
                    _enabled = parts[1].Trim() == "1";
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMode] Setting unreadable: " + e.GetType().Name);
        }
    }
}
