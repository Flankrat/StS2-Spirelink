using System.Threading.Tasks;
using Godot;
using System.Collections.Generic;
using System;

namespace STS2Mobile.Launcher;
// Compiles shaders on first launch by collecting materials from resources and scenes,
// rendering them in a SubViewport, then writing a version marker to skip on future launches.
internal sealed partial class ShaderWarmupScreen : Control
{
    // Raising this number makes every install run the warmup again once.
    private const int WarmupVersion = 14;
    // Longest the warmup may take before the game starts anyway. Long, because the first run
    // compiles several hundred particle shaders at up to a second each; the Skip button is
    // the way out for anyone who does not want to wait.
    private const int WarmupTimeBudgetSeconds = 600;
    // The running warmup's deadline, so the Skip button can end it.
    private LauncherMonotonicDeadline _activeDeadline;
    private TaskCompletionSource<bool> _tcs;
    private Label _statusLabel;
    private Label _detailLabel;
    private ProgressBar _progressBar;
    private volatile bool _warmupFinished;
    private bool _previousRenderCrashSuspected;
    internal async Task RunAsync()
    {
        _previousRenderCrashSuspected = PreviousWarmupStatusSuggestsRenderCrash();
        _tcs = new TaskCompletionSource<bool>();
        Initialize();
        await _tcs.Task;
    }

    private async Task RunWarmupAsync(LauncherMonotonicDeadline deadline)
    {
        bool previousRenderCrashSuspected = _previousRenderCrashSuspected;
        var warmup = CreateWarmupRun(deadline);
        WriteWarmupStatus("collecting", "Collecting shader warmup materials");
        var scan = await CollectWarmupMaterialsAsync(warmup.Tree, warmup.Progress, warmup.Deadline);
        var materials = scan.Materials;
        if (warmup.IsOverBudget)
        {
            warmup.CompletePartialAndReport(0, materials.Count);
            // Not marked complete: the scan was cut short (time limit or Skip), so the next
            // game start carries on. Shaders compiled so far stay in the engine's on-disk
            // cache, which makes each retry get further.
            WriteWarmupStatus("completed-deadline", $"Shader warmup reached its {WarmupTimeBudgetSeconds}s deadline after collecting {materials.Count} materials; continuing startup", MergeEvidence(new[] { $"Elapsed ms: {warmup.ElapsedMilliseconds}", "Classification: hard deadline reached during resource scan", }, scan.Diagnostics.ToEvidenceLines()));
            PatchHelper.Log(Message.TimeBudgetReached(WarmupTimeBudgetSeconds));
            return;
        }

        if (materials.Count == 0)
        {
            WriteWarmupStatus("completed", "No shader warmup materials found", scan.Diagnostics.ToEvidenceLines());
            MarkWarmupComplete();
            return;
        }

        var renderPlan = ShaderWarmupRenderPlan.ForMaterialCount(materials.Count, previousRenderCrashSuspected);
        WriteWarmupStatus("rendering", $"Rendering {renderPlan.TargetMaterialCount} of {materials.Count} shader warmup materials using plan {renderPlan.Name}", renderPlan.ToEvidenceLines());
        int rendered = await RenderWarmupMaterialsAsync(warmup.Tree, warmup.Progress, materials, renderPlan, warmup.Deadline);
        if (rendered < materials.Count)
        {
            warmup.CompletePartialAndReport(rendered, materials.Count);
            // Done only if the plan's own target was reached (the crash-recovery plan stops
            // early on purpose). Cut short by the time limit or Skip: try again next start.
            if (rendered >= renderPlan.TargetMaterialCount)
                MarkWarmupComplete();
            WriteWarmupStatus("completed-partial", $"Rendered {rendered} of {materials.Count} shader warmup materials before the {WarmupTimeBudgetSeconds}s budget", MergeEvidence(new[] { $"Elapsed ms: {warmup.ElapsedMilliseconds}", $"Classification: {renderPlan.CompletionClassification()}", }, renderPlan.ToEvidenceLines(), scan.Diagnostics.ToEvidenceLines()));
            return;
        }

        warmup.CompleteAndReport(rendered);
        MarkWarmupComplete();
        WriteWarmupStatus("completed", $"Rendered {rendered} shader warmup materials", MergeEvidence(new[] { $"Elapsed ms: {warmup.ElapsedMilliseconds}", $"Classification: {renderPlan.CompletionClassification()}", }, renderPlan.ToEvidenceLines(), scan.Diagnostics.ToEvidenceLines()));
    }

    private async Task<ShaderWarmupMaterialScanner.ShaderWarmupMaterialScanResult> CollectWarmupMaterialsAsync(SceneTree tree, ShaderWarmupProgress progress, LauncherMonotonicDeadline deadline)
    {
        progress.ShowScanning();
        WriteWarmupStatus("waiting-post-draw", "Waiting before shader resource scan");
        await WaitPostDrawAsync(deadline);
        // The scan runs on its own thread, so it keeps going while the app is off screen; the
        // pump lets the engine start the shader compiles that the scan's loads queue up.
        SetBackgroundEnginePump(true);
        var materials = await BackgroundWorkThread.Run("ShaderWarmupScan", async () =>
        {
            // No scene tree here: its frames stop off screen. Waits use short sleeps instead.
            var scan = await ShaderWarmupMaterialScanner.CollectAsync(null, progress, deadline);
            if (!deadline.IsExpired)
                ShaderWarmupNotification.ScanFinished();
            return scan;
        });
        PatchHelper.Log(Message.Collected(materials.Materials.Count));
        WriteWarmupStatus("collected", $"Collected {materials.Materials.Count} unique shader warmup materials", materials.Diagnostics.ToEvidenceLines());
        return materials;
    }

    private async Task<int> RenderWarmupMaterialsAsync(SceneTree tree, ShaderWarmupProgress progress, List<WarmupMaterial> materials, ShaderWarmupRenderPlan renderPlan, LauncherMonotonicDeadline deadline)
    {
        progress.ShowCompiling();
        var renderer = ShaderWarmupRenderer.ForScreen(this, tree, progress, renderPlan, deadline);
        return await renderer.RenderAsync(materials);
    }

    private static void MarkWarmupComplete() => WriteWarmupVersion();
    private readonly struct ShaderWarmupRenderPlan
    {
        private const int DefaultBatchSize = 8;
        private const int AndroidBatchSize = 1;
        // Materials drawn per two frames in the full Android warmup.
        private const int AndroidFullBatchSize = 4;
        private const int PreviousRenderCrashLimit = 64;
        private ShaderWarmupRenderPlan(string name, string reason, int totalMaterialCount, int targetMaterialCount, int batchSize, bool previousRenderCrashSuspected)
        {
            Name = name;
            Reason = reason;
            TotalMaterialCount = totalMaterialCount;
            TargetMaterialCount = targetMaterialCount;
            BatchSize = batchSize;
            PreviousRenderCrashSuspected = previousRenderCrashSuspected;
        }

        internal string Name { get; }
        internal string Reason { get; }
        internal int TotalMaterialCount { get; }
        internal int TargetMaterialCount { get; }
        internal int BatchSize { get; }
        internal bool PreviousRenderCrashSuspected { get; }
        internal bool IsPartial => TargetMaterialCount < TotalMaterialCount;

        internal static ShaderWarmupRenderPlan ForMaterialCount(int totalMaterialCount, bool previousRenderCrashSuspected)
        {
            int normalizedTotal = Math.Max(0, totalMaterialCount);
            if (OperatingSystem.IsAndroid() && previousRenderCrashSuspected)
            {
                return Create("android-render-crash-recovery", "Previous shader warmup marker stopped during rendering; using a minimal compatibility warmup to avoid a crash loop", normalizedTotal, PreviousRenderCrashLimit, AndroidBatchSize, previousRenderCrashSuspected);
            }

            // Android used to stop at 128 materials when the game had more than 512, which left
            // most shaders to compile mid-game (a stutter the first time each effect appears).
            // Warm all of them, a few per frame. If a driver cannot take it, the previous-crash
            // plan above takes over on the next start, and the time budget still caps the wait.
            if (OperatingSystem.IsAndroid())
            {
                return Create("android-full", "Full shader warmup in small batches so shaders are not compiled mid-game", normalizedTotal, normalizedTotal, AndroidFullBatchSize, previousRenderCrashSuspected);
            }

            return Create("full", "Full shader warmup selected", normalizedTotal, normalizedTotal, DefaultBatchSize, previousRenderCrashSuspected);
        }

        internal string[] ToEvidenceLines() => [$"Render plan: {Name}", $"Render plan reason: {Reason}", $"Render target materials: {TargetMaterialCount}/{TotalMaterialCount}", $"Render batch size: {BatchSize}", $"Previous render crash suspected: {PreviousRenderCrashSuspected}", ];
        internal string CompletionClassification() => IsPartial ? $"{Name}; partial compatibility warmup completed; startup continued" : "full shader warmup completed";
        private static ShaderWarmupRenderPlan Create(string name, string reason, int totalMaterialCount, int requestedTargetMaterialCount, int batchSize, bool previousRenderCrashSuspected)
        {
            int target = Math.Min(Math.Max(0, requestedTargetMaterialCount), totalMaterialCount);
            return new ShaderWarmupRenderPlan(name, reason, totalMaterialCount, target, Math.Max(1, batchSize), previousRenderCrashSuspected);
        }
    }

    private void Initialize()
    {
        ZIndex = 100;
        WriteWarmupStatus("initializing", "Building shader warmup screen");
        try
        {
            var vpSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
            SetAnchorsPreset(LayoutPreset.FullRect);
            Size = vpSize;
            BuildUI(vpSize);
            PatchHelper.Log(Message.ScreenInitialized);
        }
        catch (Exception ex)
        {
            WriteWarmupStatus("ui-build-failed", ex.GetBaseException().Message);
            PatchHelper.Log(Message.ScreenBuildFailed(ex));
            _tcs?.TrySetResult(false);
            return;
        }

        Callable.From(RunWarmup).CallDeferred();
    }

    private void RunWarmup() => _ = RunWarmupTaskAsync();

    // Asks the Android side to keep flushing the engine's rendering commands while the app is
    // off screen (on), or to stop (off). See GodotApp.setBackgroundEnginePump.
    private static void SetBackgroundEnginePump(bool enabled)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        try
        {
            AndroidGodotAppBridge.SetBackgroundEnginePump(enabled ? RenderingServer.Singleton.GetInstanceId() : 0UL);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[ShaderWarmup] Background pump could not be {(enabled ? "started" : "stopped")}: {ex.Message}");
        }
    }

    // Skip button: ends the warmup's deadline, which every step checks, so the game starts
    // within a frame or two. Nothing is marked complete, so the warmup resumes next start.
    private void OnSkipPressed()
    {
        PatchHelper.Log("[ShaderWarmup] Skip pressed; continuing startup, warmup resumes next start");
        if (_statusLabel != null)
            _statusLabel.Text = "Skipping...";
        _activeDeadline?.ExpireNow();
    }
    private async Task RunWarmupTaskAsync()
    {
        _warmupFinished = false;
        var deadline = LauncherMonotonicDeadline.Start(TimeSpan.FromSeconds(WarmupTimeBudgetSeconds));
        _activeDeadline = deadline;
        try
        {
            WriteWarmupStatus("running", "Shader warmup task started");
            await RunWarmupAsync(deadline);
        }
        catch (Exception ex)
        {
            WriteWarmupStatus("failed", ex.GetBaseException().Message);
            PatchHelper.Log(Message.RunFailed(ex));
        }
        finally
        {
            _warmupFinished = true;
            // Finished, cut short or failed: the pump and the notification go away either way.
            SetBackgroundEnginePump(false);
            ShaderWarmupNotification.Clear();
        }

        _tcs?.TrySetResult(true);
    }

    private async Task WaitPostDrawAsync(LauncherMonotonicDeadline deadline)
    {
        await LauncherAsyncYield.FramePostDrawAsync(deadline);
    }

    private readonly struct WarmupCompletion
    {
        internal WarmupCompletion(int materialCount, long elapsedMilliseconds)
        {
            MaterialCount = materialCount;
            ElapsedMilliseconds = elapsedMilliseconds;
        }

        internal int MaterialCount { get; }
        internal long ElapsedMilliseconds { get; }
    }

    private readonly struct WarmupPartialCompletion
    {
        internal WarmupPartialCompletion(int renderedMaterialCount, int totalMaterialCount, long elapsedMilliseconds)
        {
            RenderedMaterialCount = renderedMaterialCount;
            TotalMaterialCount = totalMaterialCount;
            ElapsedMilliseconds = elapsedMilliseconds;
        }

        internal int RenderedMaterialCount { get; }
        internal int TotalMaterialCount { get; }
        internal long ElapsedMilliseconds { get; }
    }

    private readonly struct WarmupRun
    {
        internal WarmupRun(SceneTree tree, ShaderWarmupProgress progress, LauncherMonotonicDeadline deadline)
        {
            Tree = tree;
            Progress = progress;
            Deadline = deadline;
        }

        internal SceneTree Tree { get; }
        internal ShaderWarmupProgress Progress { get; }
        internal LauncherMonotonicDeadline Deadline { get; }
        internal long ElapsedMilliseconds => Deadline.ElapsedMilliseconds;
        internal bool IsOverBudget => Deadline.IsExpired;

        internal void CompleteAndReport(int materialCount)
        {
            var completion = new WarmupCompletion(materialCount, Deadline.ElapsedMilliseconds);
            Progress.Complete(completion);
            PatchHelper.Log(Message.Completed(completion));
        }

        internal void CompletePartialAndReport(int renderedMaterialCount, int totalMaterialCount)
        {
            var completion = new WarmupPartialCompletion(renderedMaterialCount, totalMaterialCount, Deadline.ElapsedMilliseconds);
            Progress.Complete(new WarmupCompletion(renderedMaterialCount, completion.ElapsedMilliseconds));
            PatchHelper.Log(Message.CompletedPartial(completion));
        }
    }

    private WarmupRun CreateWarmupRun(LauncherMonotonicDeadline deadline) => new(GetTree(), CreateProgress(), deadline);
    private ShaderWarmupProgress CreateProgress() => ShaderWarmupProgress.ForLabels(_statusLabel, _detailLabel, _progressBar);
}
