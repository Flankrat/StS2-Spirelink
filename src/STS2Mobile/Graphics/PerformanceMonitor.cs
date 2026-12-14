using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Godot;

namespace STS2Mobile.Graphics;

// In-game performance overlay and frame-time log, both off by default and switched in the game's
// Graphics settings. They answer "what kind of stutter is this": a steady low frame rate (too
// much work every frame), single long frames (loading, shader compiles, garbage collection) or a
// rate that drops after a few minutes (the phone heating up and slowing down).
//
// The overlay shows, refreshed twice a second: frames per second, average and worst frame time,
// the render scale and size, and the screen's refresh rate. The log writes one line per second
// to user://logs/frame-times.csv with the same numbers plus how many frames took more than twice
// the target time, so a whole play session can be read back afterwards.
internal sealed partial class PerformanceMonitor : CanvasLayer
{
    private const string SettingsFile = "spirelink_performance.cfg";
    private const long MaxLogBytes = 4 * 1024 * 1024; // then the old log becomes .old.csv

    private static PerformanceMonitor _current;
    private static bool _loaded;
    private static bool _overlay;
    private static bool _frameLog;

    // Separate windows: the overlay summarizes half a second, the log one second.
    private readonly List<double> _overlayMs = new(128);
    private readonly List<double> _logMs = new(256);
    private Label _label;
    private double _sinceOverlay;
    private double _sinceLog;
    private StreamWriter _log;
    private ulong _lastFrameUsec;

    internal static bool OverlayEnabled
    {
        get
        {
            Load();
            return _overlay;
        }
    }

    internal static bool FrameLogEnabled
    {
        get
        {
            Load();
            return _frameLog;
        }
    }

    internal static string LogPath => ProjectSettings.GlobalizePath("user://logs/frame-times.csv");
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
                if (parts.Length != 2)
                    continue;
                var on = parts[1].Trim() == "1";
                if (parts[0].Trim() == "overlay")
                    _overlay = on;
                else if (parts[0].Trim() == "frame_log")
                    _frameLog = on;
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Performance settings unreadable: " + e.GetType().Name);
        }
    }

    internal static void SetOverlay(bool on)
    {
        Load();
        _overlay = on;
        Save();
        if (GodotObject.IsInstanceValid(_current))
            _current.ApplySettings();
    }

    internal static void SetFrameLog(bool on)
    {
        Load();
        _frameLog = on;
        Save();
        if (GodotObject.IsInstanceValid(_current))
            _current.ApplySettings();
    }

    private static void Save()
    {
        try
        {
            File.WriteAllText(SettingsPath, $"overlay={(_overlay ? 1 : 0)}\nframe_log={(_frameLog ? 1 : 0)}\n");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Performance settings not saved: " + e.GetType().Name);
        }
    }

    // Called once the game is running.
    internal static void Attach(Window root)
    {
        if (GodotObject.IsInstanceValid(_current) || root == null)
            return;
        // Above the game's own layers; keeps counting while the game is paused.
        _current = new PerformanceMonitor { Name = "SpirelinkPerformanceMonitor", Layer = 128, ProcessMode = ProcessModeEnum.Always };
        // Events, not _Ready/_Process/_ExitTree overrides: this assembly has no Godot source
        // generators, so Godot never calls overrides on our node classes (found on a phone,
        // Dec 7 2026: the overlay's _Ready never ran). RenderScale works the same way.
        _current.Ready += _current.OnReady;
        _current.TreeExiting += _current.OnExit;
        root.CallDeferred(Node.MethodName.AddChild, _current);
    }

    private void OnReady()
    {
        PatchHelper.Log("[Graphics] Performance monitor ready");
        Load();
        _label = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, // never takes touches from the game
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        // Top right, below the game's top bar: the top left has the menu's profile button and the
        // combat top bar. The label grows to the left from the right edge.
        _label.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        _label.GrowHorizontal = Control.GrowDirection.Begin;
        _label.OffsetRight = -16;
        _label.OffsetTop = GetViewport().GetVisibleRect().Size.Y * 0.08f;
        _label.AddThemeFontSizeOverride("font_size", 22);
        _label.AddThemeColorOverride("font_color", new Color(1, 1, 1));
        _label.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0));
        _label.AddThemeConstantOverride("outline_size", 6);
        AddChild(_label);
        ApplySettings();
        // Every frame, also while the game is paused (process_frame is emitted regardless).
        _lastFrameUsec = Time.GetTicksUsec();
        GetTree().ProcessFrame += OnFrame;
    }

    private void ApplySettings()
    {
        if (_label == null)
            return; // not in the tree yet: OnReady applies them
        _label.Visible = _overlay;
        if (_frameLog && _log == null)
            OpenLog();
        else if (!_frameLog && _log != null)
            CloseLog();
        _overlayMs.Clear();
        _logMs.Clear();
        _sinceOverlay = _sinceLog = 0;
    }

    // Frame time measured here, since there is no _Process delta without an override.
    private void OnFrame()
    {
        var now = Time.GetTicksUsec();
        var delta = (now - _lastFrameUsec) / 1_000_000.0;
        _lastFrameUsec = now;
        LogJitIfChanged(now, delta);
        if (!_overlay && !_frameLog)
            return;
        var ms = delta * 1000.0;
        if (_overlay)
        {
            _overlayMs.Add(ms);
            _sinceOverlay += delta;
            if (_sinceOverlay >= 0.5)
            {
                _label.Text = OverlayText(PerformanceMath.Summarize(_overlayMs, _sinceOverlay, Engine.MaxFps));
                _overlayMs.Clear();
                _sinceOverlay = 0;
            }
        }
        if (_frameLog)
        {
            _logMs.Add(ms);
            _sinceLog += delta;
            if (_sinceLog >= 1.0)
            {
                WriteLogLine(PerformanceMath.Summarize(_logMs, _sinceLog, Engine.MaxFps));
                _logMs.Clear();
                _sinceLog = 0;
            }
        }
    }

    // JIT (first-run compiling) cost, for deciding whether precompiling the game (AOT) is worth
    // it: every 10 s, if the JIT compiled anything new, logs how many methods and how long it
    // took in total, plus the frames slower than 50 ms in that window (stutter candidates).
    private ulong _lastJitLogUsec;
    private long _lastJitCount;
    private int _slowFramesSinceJitLog;
    private bool _jitInfoUnsupported;

    // What happened during each frame slower than 50 ms (Android only): methods the JIT compiled,
    // garbage collections, GPU pipelines built, and assets the game loaded on the spot. Says which
    // of them causes a stutter instead of guessing. At most 30 lines per 10 s.
    private long _frameJitCount;
    private double _frameJitMs;
    private int _frameGc0, _frameGc2;
    private ulong _framePipelines;
    private int _frameSpotLoads;
    private double _frameSpotMs;
    private int _slowFrameLines;

    private void ExplainSlowFrame(double delta)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var jit = System.Runtime.JitInfo.GetCompiledMethodCount();
        var jitMs = System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds;
        var gc0 = GC.CollectionCount(0);
        var gc2 = GC.CollectionCount(2);
        var pipelines = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsCanvas)
            + RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsMesh)
            + RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsSurface)
            + RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsDraw)
            + RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsSpecialization);
        var (spotLoads, spotMs) = Patches.AndroidMissedAssets.SpotLoads;
        if (delta > 0.05 && _frameJitCount > 0 && _slowFrameLines < 30)
        {
            _slowFrameLines++;
            PatchHelper.Log(string.Format(CultureInfo.InvariantCulture,
                "[SlowFrame] {0:0} ms: JIT +{1} methods {2:0} ms, GC gen0 +{3} gen2 +{4}, pipelines +{5}, on-the-spot loads +{6} {7:0} ms",
                delta * 1000, jit - _frameJitCount, jitMs - _frameJitMs, gc0 - _frameGc0, gc2 - _frameGc2,
                pipelines - _framePipelines, spotLoads - _frameSpotLoads, spotMs - _frameSpotMs));
        }
        _frameJitCount = jit;
        _frameJitMs = jitMs;
        _frameGc0 = gc0;
        _frameGc2 = gc2;
        _framePipelines = pipelines;
        _frameSpotLoads = spotLoads;
        _frameSpotMs = spotMs;
    }

    private void LogJitIfChanged(ulong now, double delta)
    {
        if (_jitInfoUnsupported)
            return;
        try
        {
            if (delta > 0.05)
                _slowFramesSinceJitLog++;
            ExplainSlowFrame(delta);
            if (now - _lastJitLogUsec < 10_000_000)
                return;
            _lastJitLogUsec = now;
            _slowFrameLines = 0;
            var count = System.Runtime.JitInfo.GetCompiledMethodCount();
            if (count == _lastJitCount)
                return;
            var time = System.Runtime.JitInfo.GetCompilationTime();
            PatchHelper.Log(string.Format(CultureInfo.InvariantCulture,
                "[JIT] methods={0} (+{1}) total={2:0} ms, slow frames (>50 ms) in last 10 s: {3}",
                count, count - _lastJitCount, time.TotalMilliseconds, _slowFramesSinceJitLog));
            _lastJitCount = count;
            _slowFramesSinceJitLog = 0;
        }
        catch (Exception)
        {
            // JitInfo not supported by this runtime: stop asking.
            _jitInfoUnsupported = true;
        }
    }

    private static string OverlayText(PerformanceMath.FrameSummary s)
    {
        var size = RenderScale.RenderSize;
        var hz = DisplayServer.ScreenGetRefreshRate();
        return string.Format(CultureInfo.InvariantCulture,
            "{0:0} fps  {1:0.0} ms (worst {2:0.0})\nrender {3}% {4}x{5}  {6:0} Hz",
            s.Fps, s.AverageMs, s.WorstMs, RenderScale.Percent, size.X, size.Y, hz);
    }

    private void OpenLog()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            // One old log is kept; it never grows past a few MB.
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                File.Move(LogPath, Path.ChangeExtension(LogPath, ".old.csv"), overwrite: true);
            var isNew = !File.Exists(LogPath);
            _log = new StreamWriter(LogPath, append: true) { AutoFlush = true };
            if (isNew)
                _log.WriteLine("utc,fps,avg_ms,worst_ms,slow_frames,render_percent,fps_limit,refresh_hz");
            PatchHelper.Log("[Graphics] Frame-time log on: " + LogPath);
        }
        catch (Exception e)
        {
            _log = null;
            PatchHelper.Log("[Graphics] Frame-time log failed to open: " + e.GetType().Name);
        }
    }

    private void CloseLog()
    {
        _log?.Dispose();
        _log = null;
        PatchHelper.Log("[Graphics] Frame-time log off");
    }

    private void WriteLogLine(PerformanceMath.FrameSummary s)
    {
        try
        {
            _log?.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:O},{1:0.0},{2:0.00},{3:0.00},{4},{5},{6},{7:0}",
                DateTime.UtcNow, s.Fps, s.AverageMs, s.WorstMs, s.SlowFrames, RenderScale.Percent, Engine.MaxFps,
                DisplayServer.ScreenGetRefreshRate()));
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Frame-time log stopped: " + e.GetType().Name);
            CloseLog();
        }
    }

    private void OnExit()
    {
        GetTree().ProcessFrame -= OnFrame;
        CloseLog();
        if (ReferenceEquals(_current, this))
            _current = null;
    }
}
