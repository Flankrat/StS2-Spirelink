using System;
using Godot;

namespace STS2Mobile.Launcher;

internal static partial class LauncherStartupStatus
{
    private static float CalculateAndroidScale(Vector2 viewportSize)
    {
        var shortEdge = Math.Max(1f, Math.Min(viewportSize.X, viewportSize.Y));
        return Math.Clamp(shortEdge / ReferenceShortEdge, AndroidMinimumScale, AndroidMaximumScale);
    }

    private static float CalculateAndroidPanelWidth(Vector2 viewportSize, float margin)
    {
        var safeWidth = Math.Max(1f, viewportSize.X - margin * 2f);
        return safeWidth * AndroidWidthRatio;
    }

    // How much of the left and right screen edges is covered by system bars or a camera
    // cut-out, in viewport units. In landscape the navigation bar sits on a side edge, and
    // the status card used to run underneath it.
    private static (float Left, float Right) CalculateHorizontalSafeInsets(Vector2 viewportSize)
    {
        try
        {
            var safeArea = DisplayServer.GetDisplaySafeArea();
            var windowSize = DisplayServer.WindowGetSize();
            if (safeArea.Size.X <= 0 || windowSize.X <= 0)
                return (0f, 0f);

            // The safe area is in screen pixels; the viewport may use a different scale.
            var unitsPerPixel = viewportSize.X / windowSize.X;
            var left = Math.Max(0, safeArea.Position.X) * unitsPerPixel;
            var right = Math.Max(0, windowSize.X - safeArea.Position.X - safeArea.Size.X) * unitsPerPixel;
            // Ignore nonsense values rather than squeezing the card to nothing.
            return left + right < viewportSize.X * 0.5f ? (left, right) : (0f, 0f);
        }
        catch (Exception)
        {
            return (0f, 0f);
        }
    }
}
