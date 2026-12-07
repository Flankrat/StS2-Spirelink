using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using Godot;

namespace STS2Mobile.Launcher;
internal sealed partial class ShaderWarmupScreen
{
    private static partial class ShaderWarmupMaterialScanner
    {
        private static async Task ScanScenesAsync(WarmupMaterialCollection materials, SceneTree tree, ShaderWarmupProgress progress, LauncherMonotonicDeadline deadline, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            var scenePaths = new List<string>();
            CollectScenePaths(SceneRoot, scenePaths, deadline, diagnostics);
            diagnostics.SceneCount = scenePaths.Count;
            PatchHelper.Log(Message.FoundScenes(scenePaths.Count));
            // Scenes are loaded a few at a time. Each load runs on an engine worker thread, and
            // loading an effect scene is what makes the engine compile its particle shaders, so
            // several loads in flight let that work use more than one CPU core. Everything
            // after an "await" here still runs on the main thread, one piece at a time, so the
            // shared material list needs no locking.
            for (int i = 0; i < scenePaths.Count; i += ParallelSceneLoads)
            {
                if (deadline.IsExpired)
                {
                    PatchHelper.Log(Message.SceneScanStoppedByBudget(i, scenePaths.Count));
                    diagnostics.ScannedSceneCount = i;
                    diagnostics.SceneScanStoppedByBudget = true;
                    diagnostics.MarkDeadlineReached();
                    return;
                }

                int end = Math.Min(i + ParallelSceneLoads, scenePaths.Count);
                var batch = new Task[end - i];
                for (int j = i; j < end; j++)
                    batch[j - i] = ExtractTimedSceneMaterialsAsync(scenePaths[j], materials, tree, deadline, diagnostics);
                await Task.WhenAll(batch);
                if (deadline.IsExpired)
                {
                    diagnostics.ScannedSceneCount = i;
                    diagnostics.SceneScanStoppedByBudget = true;
                    diagnostics.MarkDeadlineReached();
                    return;
                }

                diagnostics.ScannedSceneCount = end;
                await ReportSceneScanProgressIfNeededAsync(tree, progress, end - 1, scenePaths.Count, deadline);
            }
        }

        // Scenes loaded at the same time. Small on purpose: more would mean more memory in use
        // at once and more pressure on the graphics driver.
        private const int ParallelSceneLoads = 4;

        // Same as ExtractSceneMaterialsAsync, but remembers how long the scene took so the
        // warmup status file can name the slowest ones.
        private static async Task ExtractTimedSceneMaterialsAsync(string scenePath, WarmupMaterialCollection materials, SceneTree tree, LauncherMonotonicDeadline deadline, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            var started = System.Environment.TickCount64;
            await ExtractSceneMaterialsAsync(scenePath, materials, tree, deadline, diagnostics);
            diagnostics.RecordSceneDuration(scenePath, System.Environment.TickCount64 - started);
        }

        private static async Task ExtractSceneMaterialsAsync(string scenePath, WarmupMaterialCollection materials, SceneTree tree, LauncherMonotonicDeadline deadline, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            diagnostics.RecordThreadedLoadRequested();
            // Each scene gets its own short time limit. Before, one scene that never finished
            // loading held the scan until the whole warmup budget ran out, so no shader was
            // ever compiled. Now that scene is skipped and the scan carries on.
            var result = await LauncherThreadedResourceLoader.LoadAsync(tree, scenePath, "PackedScene", deadline.CreateChild(PerResourceLoadBudget));
            if (result.Outcome == LauncherThreadedLoadOutcome.DeadlineExceeded && !deadline.IsExpired)
            {
                diagnostics.RecordThreadedLoadTimedOut();
                diagnostics.RecordSceneExtractionFailure(scenePath, $"did not finish loading within {PerResourceLoadBudget.TotalSeconds:F0}s; skipped");
                return;
            }

            if (result.Outcome == LauncherThreadedLoadOutcome.DeadlineExceeded)
            {
                diagnostics.RecordThreadedLoadTimedOut();
                diagnostics.MarkDeadlineReached();
                return;
            }

            if (result.Outcome == LauncherThreadedLoadOutcome.Failed)
            {
                diagnostics.RecordSceneExtractionFailure(scenePath, result.Failure);
                return;
            }

            diagnostics.RecordThreadedLoadCompleted();
            if (result.Resource is not PackedScene packed)
            {
                diagnostics.RecordSceneExtractionFailure(scenePath, $"threaded load returned {result.Resource?.GetType().Name ?? "null"}");
                return;
            }

            await ExtractMaterialsAsync(packed, scenePath, materials, tree, deadline, diagnostics);
        }

        private static async Task ExtractMaterialsAsync(PackedScene packed, string scenePath, WarmupMaterialCollection materials, SceneTree tree, LauncherMonotonicDeadline deadline, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            var state = packed.GetState();
            int nodeCount = state.GetNodeCount();
            for (int nodeIndex = 0; nodeIndex < nodeCount; nodeIndex++)
            {
                if (deadline.IsExpired)
                {
                    diagnostics.MarkDeadlineReached();
                    return;
                }

                int propertyCount = state.GetNodePropertyCount(nodeIndex);
                for (int propertyIndex = 0; propertyIndex < propertyCount; propertyIndex++)
                {
                    var propName = state.GetNodePropertyName(nodeIndex, propertyIndex).ToString();
                    if (!IsMaterialProperty(propName))
                        continue;
                    TryExtractMaterialProperty(state, scenePath, nodeIndex, propertyIndex, propName, materials, diagnostics);
                }

                if ((nodeIndex + 1) % 64 == 0 && !await LauncherAsyncYield.ProcessFrameAsync(tree, deadline))
                {
                    diagnostics.MarkDeadlineReached();
                    return;
                }
            }
        }

        private static bool IsMaterialProperty(string propName) => propName is "material" or "process_material" or "surface_material_override/0";
        private static void TryExtractMaterialProperty(SceneState state, string scenePath, int nodeIndex, int propertyIndex, string propName, WarmupMaterialCollection materials, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            try
            {
                var val = state.GetNodePropertyValue(nodeIndex, propertyIndex);
                if (val.Obj is Resource resource)
                    materials.TryAddResource($"{scenePath}#node{nodeIndex}#{propName}", resource);
            }
            catch (Exception ex)
            {
                diagnostics.RecordPropertyReadFailure(propName, scenePath, ex);
            }
        }

        private static void CollectScenePaths(string dirPath, List<string> paths, LauncherMonotonicDeadline deadline, ShaderWarmupMaterialScanDiagnostics diagnostics)
        {
            VisitFiles(dirPath, (currentDir, fileName) =>
            {
                var cleanName = CleanResourceFileName(fileName);
                if (!IsSceneFile(cleanName))
                    return;
                var cleanPath = CleanResourcePath(currentDir, cleanName);
                if (ShouldSkipScenePathForWarmup(cleanPath))
                    return;
                paths.Add(cleanPath);
            }, deadline, diagnostics);
        }

        private const long SceneProgressIntervalMs = 500;
        private static long _lastSceneProgressTick;

        private static bool ShouldSkipScenePathForWarmup(string scenePath) => scenePath.Contains("/daily_run/", StringComparison.OrdinalIgnoreCase);
        private static async Task ReportSceneScanProgressIfNeededAsync(SceneTree tree, ShaderWarmupProgress progress, int index, int total, LauncherMonotonicDeadline deadline)
        {
            // Every 50 scenes, or as soon as half a second has passed. The last scenes are the
            // visual effects; each one makes the engine compile particle shaders and can take
            // seconds, and with only the every-50 rule the counter sat at "1000 / 1018" for
            // over a minute and looked frozen.
            var now = System.Environment.TickCount64;
            if ((index + 1) % 50 >= ParallelSceneLoads && now - _lastSceneProgressTick < SceneProgressIntervalMs)
                return;
            _lastSceneProgressTick = now;
            progress.ReportSceneScanProgress(index + 1, total);
            await LauncherAsyncYield.ProcessFrameAsync(tree, deadline);
        }
    }
}
