using System;
using System.IO;
using Godot;
using STS2Mobile.Launcher;

namespace STS2Mobile.Patches;

// The game's own icon for the "Slay the Spire 2 (Unofficial)" home-screen shortcut
// (UnofficialGameShortcut.java). Spirelink ships no game art: the icon is copied from the
// player's own downloaded game, out of the game's .pck that Godot has mounted in the game process,
// into app-private storage. It never leaves the phone.
internal static class UnofficialGameIcon
{
    // Must match UnofficialGameShortcut.ICON_FILE.
    internal const string FileName = "unofficial-game-icon.png";
    // The game project's own icon setting (res://images/icon_1024.png in the current game).
    private const string ProjectIconSetting = "application/config/icon";
    private const string FallbackIconPath = "res://images/icon_1024.png";
    private const int MaxIconBytes = 8 * 1024 * 1024;
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    internal static string FilePath => Path.Combine(OS.GetDataDir(), FileName);

    // Copies the icon if it is missing or different (a game update). Only works in the game
    // process, where the game's .pck is mounted. True when the file changed.
    internal static bool Refresh()
    {
        try
        {
            var iconPath = ProjectSettings.HasSetting(ProjectIconSetting)
                ? ProjectSettings.GetSetting(ProjectIconSetting).AsString()
                : "";
            if (string.IsNullOrWhiteSpace(iconPath) || !iconPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                iconPath = FallbackIconPath;
            if (!Godot.FileAccess.FileExists(iconPath))
                return false;
            var bytes = Godot.FileAccess.GetFileAsBytes(iconPath);
            // Only a real PNG of a sane size (the Java side decodes it as a bitmap).
            if (bytes == null || bytes.Length < PngSignature.Length || bytes.Length > MaxIconBytes
                || !bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
                return false;

            var target = FilePath;
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                return false;
            new AtomicFileWriter().WriteAllBytes(target, bytes);
            PatchHelper.Log($"[Unofficial] copied the game's icon ({iconPath}, {bytes.Length} bytes) for the home-screen shortcut");
            return true;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Unofficial] game icon not copied: {ex.Message}");
            return false;
        }
    }

    // At the game's main menu: keep the copy current, and give a pinned shortcut a changed icon.
    // offerShortcut: also offer the shortcut, once ever (Android's "Add to home screen?" box);
    // not while the native build's waiting screen is up, since the game restarts after it.
    internal static void RefreshAtHomeScreen(bool offerShortcut)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        if (Refresh() && AndroidGodotAppBridge.IsUnofficialGameIconEnabled())
            AndroidGodotAppBridge.RefreshUnofficialGameShortcut();
        if (offerShortcut)
            AndroidGodotAppBridge.OfferUnofficialGameShortcutOnce();
    }

    // The Settings toggle: copy the icon first, so turning it on can add the shortcut right away.
    internal static void SetEnabled(bool enabled)
    {
        if (enabled)
            Refresh();
        AndroidGodotAppBridge.SetUnofficialGameIconEnabled(enabled);
    }
}
