using STS2Mobile.Graphics;
using STS2Mobile.Patches;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // Phone performance settings: render scale steps, FPS list additions, frame statistics.
    private static void GraphicsPerformanceMath()
    {
        Equal(100, PerformanceMath.ClampRenderPercent(140), "Never above 100%");
        Equal(25, PerformanceMath.ClampRenderPercent(5), "Never below 25%");
        Equal(70, PerformanceMath.ClampRenderPercent(72), "5% steps");

        var options = GraphicsSettingsPatches.WithPhoneFpsOptions(new[] { "24", "30", "59", "60", "120" });
        Equal("24,30,40,45,59,60,120", string.Join(",", options), "40 and 45 slot in after 30");
        Equal(7, GraphicsSettingsPatches.WithPhoneFpsOptions(options).Count, "Adding twice changes nothing");

        // One second at 60 FPS target: 58 frames of 16 ms and two of 40 ms (slow: over 33.3 ms).
        var frames = new System.Collections.Generic.List<double>();
        for (var i = 0; i < 58; i++)
            frames.Add(16);
        frames.Add(40);
        frames.Add(40);
        var summary = PerformanceMath.Summarize(frames, 1.0, 60);
        Equal(60, summary.Frames, "Frame count");
        Equal(2, summary.SlowFrames, "Two slow frames");
        Equal(40.0, summary.WorstMs, "Worst frame");
        Equal(0, PerformanceMath.Summarize(frames, 1.0, 30).SlowFrames, "At 30 FPS a 40 ms frame is on time");
        Equal(0, PerformanceMath.Summarize(new double[0], 1.0, 60).Frames, "Empty window");
    }
}
