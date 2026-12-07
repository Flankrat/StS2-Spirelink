using System;

namespace STS2Mobile.Launcher;

// Mirrors the game download into Android's notification area (and, through it, keeps the app
// running in the background while downloading; see DownloadKeepAliveService.java).
// Every call is safe to make on any platform: off Android it does nothing.
internal static class DownloadNotification
{
    // Android rate-limits notification updates, and progress events arrive many times a second.
    private const long MinUpdateIntervalMs = 1000;

    private static long _lastProgressTick;
    private static bool _progressShown;
    // Last state sent (progress, paused, done, failed, clear); used by ClearUnlessPaused.
    private static string _lastState = "clear";

    // Called for every progress event; forwards at most one update a second.
    internal static void Progress(double percentage, string text)
    {
        var now = Environment.TickCount64;
        if (_progressShown && now - _lastProgressTick < MinUpdateIntervalMs)
            return;

        _lastProgressTick = now;
        _progressShown = true;
        // Any real progress shows at least 1%, so the bar is a true progress bar from the start
        // (0 means "amount not known yet" and shows the moving busy bar instead).
        var percent = percentage > 0 ? (int)Math.Clamp(Math.Round(percentage), 1, 100) : 0;
        Send("progress", percent, text);
    }

    internal static void Paused()
        => Finish("paused", "Open StS2 Spirelink to resume.");

    internal static void Done()
        => Finish("done", "Open StS2 Spirelink to play.");

    internal static void Failed()
        => Finish("failed", "Open StS2 Spirelink to try again.");

    // Removes the notification without leaving a result behind (for example after a cancel),
    // unless the last thing shown was "paused": pausing stops the download through the same
    // cancel path, and the player should still see that it is paused.
    internal static void ClearUnlessPaused()
    {
        if (_lastState == "paused")
            return;
        Finish("clear", "");
    }

    private static void Finish(string state, string text)
    {
        _progressShown = false;
        Send(state, 0, text);
    }

    private static void Send(string state, int percent, string text)
    {
        _lastState = state;
        if (!OperatingSystem.IsAndroid())
            return;

        try
        {
            AndroidGodotAppBridge.UpdateDownloadNotification(state, percent, text);
        }
        catch (Exception ex)
        {
            // The notification is a convenience; never let it disturb the download.
            PatchHelper.Log($"[Launcher] Download notification update failed: {ex.Message}");
        }
    }
}
