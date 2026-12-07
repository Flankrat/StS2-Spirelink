using System;

namespace STS2Mobile.Launcher;

// Mirrors the first-start shader compile into Android's notification area, next to the
// on-screen bar. It reuses the download notification's Java side (DownloadNotifier.java)
// with its own states, "shaders" and "shaders-clear", so the two never overwrite each other.
// Every call is safe on any platform: off Android it does nothing.
internal static class ShaderWarmupNotification
{
    // Android rate-limits notification updates; one a second is plenty for a progress bar.
    private const long MinUpdateIntervalMs = 1000;

    private static long _lastProgressTick;
    private static bool _shown;

    // Called for every progress step of the warmup; forwards at most one update a second,
    // plus the final 100% so the bar is seen to finish.
    internal static void Progress(double percentage, string text)
    {
        var now = Environment.TickCount64;
        if (_shown && percentage < 100 && now - _lastProgressTick < MinUpdateIntervalMs)
            return;

        _lastProgressTick = now;
        _shown = true;
        // At least 1%: 0 means "amount unknown" on the Java side and shows a busy bar instead.
        var percent = (int)Math.Clamp(Math.Round(percentage), 1, 100);
        Send("shaders", percent, text);
    }

    // The scan half is done. The rest needs the app on screen, so say so; if the app is on
    // screen, the compile progress replaces this text within a second.
    internal static void ScanFinished()
    {
        _lastProgressTick = Environment.TickCount64;
        _shown = true;
        Send("shaders", 50, "Scan done. Open StS2 Spirelink to finish.");
    }

    // Removes the notification when the warmup ends, whichever way it ended.
    internal static void Clear()
    {
        if (!_shown)
            return;
        _shown = false;
        Send("shaders-clear", 0, "");
    }

    private static void Send(string state, int percent, string text)
    {
        if (!OperatingSystem.IsAndroid())
            return;

        try
        {
            AndroidGodotAppBridge.UpdateDownloadNotification(state, percent, text);
        }
        catch (Exception ex)
        {
            // The notification is a convenience; never let it disturb the warmup.
            PatchHelper.Log($"[ShaderWarmup] Notification update failed: {ex.Message}");
        }
    }
}
