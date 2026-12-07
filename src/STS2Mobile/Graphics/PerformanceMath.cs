using System;
using System.Collections.Generic;

namespace STS2Mobile.Graphics;

// The pure maths behind RenderScale and PerformanceMonitor, kept out of the Godot node classes so
// unit tests can run it without the engine.
internal static class PerformanceMath
{
    internal const int MinRenderPercent = 25;
    internal const int MaxRenderPercent = 100;

    // Snaps to 5% steps inside the allowed range.
    internal static int ClampRenderPercent(int value)
        => Math.Clamp((int)Math.Round(value / 5.0) * 5, MinRenderPercent, MaxRenderPercent);

    internal readonly record struct FrameSummary(int Frames, double Fps, double AverageMs, double WorstMs, int SlowFrames);

    // Frames over a window of `seconds`; "slow" means more than twice
    // the target frame time (the FPS limit, or 60 when there is none, i.e. targetFps 0).
    internal static FrameSummary Summarize(IReadOnlyList<double> frameMs, double seconds, int targetFps)
    {
        if (frameMs.Count == 0 || seconds <= 0)
            return new FrameSummary(0, 0, 0, 0, 0);
        var slowLimit = 2000.0 / (targetFps > 0 ? targetFps : 60);
        double sum = 0, worst = 0;
        var slow = 0;
        foreach (var ms in frameMs)
        {
            sum += ms;
            worst = Math.Max(worst, ms);
            if (ms > slowLimit)
                slow++;
        }
        return new FrameSummary(frameMs.Count, frameMs.Count / seconds, sum / frameMs.Count, worst, slow);
    }
}
