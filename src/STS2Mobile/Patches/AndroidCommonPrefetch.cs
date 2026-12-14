using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Helpers;

namespace STS2Mobile.Patches;

// Starts loading the game's "Common" assets during startup instead of after the main menu.
//
// The game queues Common (~727 assets + 96 VFX scenes) only once the main menu is up
// (NGame.LoadDeferredStartupAssetsAsync), and a run started before it finishes waits for all of
// it behind a black screen. Here the same paths are requested right after the game's essential
// one-time setup (OneTimeInitialization.ExecuteEssential: atlas loader, localization, ModelDb),
// on Godot's loader threads, while the game goes on to its main-menu assets and the menu itself.
// Finished resources are held here, so they sit in Godot's resource cache; when the game's own
// Common session asks for them (CacheMode.Reuse) they're already loaded. Held until that session
// completes; then the game's own cache keeps them, as before.
//
// Only with converted atlases (NativeAtlases.Ready): all atlases are loaded first, so no loader
// thread builds one on demand (AtlasManager isn't thread-safe).
internal static class AndroidCommonPrefetch
{
    // No more loads at a time than Godot has loader threads (6 of 8 on a phone). Requested loads
    // that haven't started yet are already registered as "in progress": any other load that
    // needs one of them (a shared font, material or sub-scene) waits for it, and it only starts
    // once a thread gets to it in the queue. With 64 queued, loads spent most of their time
    // waiting on each other (measured: ~340 s of waiting across threads for one startup).
    private static readonly int MaxInFlight = Math.Clamp(System.Environment.ProcessorCount - 2, 2, 6);
    private static readonly List<Resource> Held = new();
    private static int _started;
    private static volatile bool _released;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var essential = AccessTools.Method(typeof(OneTimeInitialization), nameof(OneTimeInitialization.ExecuteEssential))
            ?? throw new InvalidOperationException("Common prefetch: OneTimeInitialization.ExecuteEssential changed.");
        var process = AccessTools.Method(typeof(AssetLoadingSession), nameof(AssetLoadingSession.Process))
            ?? throw new InvalidOperationException("Common prefetch: AssetLoadingSession.Process changed.");
        if (AccessTools.Field(typeof(AssetLoadingSession), "_name")?.FieldType != typeof(string))
            throw new InvalidOperationException("Common prefetch: AssetLoadingSession._name changed.");
        harmony.Patch(essential, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(ExecuteEssentialPostfix))));
        harmony.Patch(process, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(ProcessPostfix))));
    }

    // Main thread, end of the game's essential setup: AssetSets can be built now (the game builds
    // it right after, for its main-menu assets).
    private static void ExecuteEssentialPostfix()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        try
        {
            if (!Native.NativeAtlases.Install(PatchHelper.Log))
                return; // atlases would build on demand on loader threads: not safe
            MegaCrit.Sts2.Core.Assets.AtlasManager.LoadAllAtlases(); // ~75 ms with converted pages
            // The game's Common session: CommonAssets + MainMenuSet (PreloadManager.LoadCommonAndMainMenuAssets).
            var paths = AssetSets.CommonAssets.Concat(AssetSets.MainMenuSet).Distinct(StringComparer.Ordinal).ToList();
            var thread = new Thread(() => Prefetch(paths))
            {
                IsBackground = true,
                Name = "Spirelink Common prefetch",
            };
            thread.Start();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] not started: {ex.Message}");
        }
    }

    // Background thread: up to MaxInFlight threaded loads at a time, each held once loaded.
    private static void Prefetch(List<string> paths)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var queue = new Queue<string>(paths);
        var loading = new List<string>();
        int loaded = 0, failed = 0;
        try
        {
            while ((queue.Count > 0 || loading.Count > 0) && !_released)
            {
                while (loading.Count < MaxInFlight && queue.TryDequeue(out var path))
                {
                    if (ResourceLoader.LoadThreadedRequest(path, "", false, ResourceLoader.CacheMode.Reuse) == Error.Ok)
                        loading.Add(path);
                    else
                        failed++;
                }
                for (var i = loading.Count - 1; i >= 0; i--)
                {
                    var status = ResourceLoader.LoadThreadedGetStatus(loading[i]);
                    if (status == ResourceLoader.ThreadLoadStatus.InProgress)
                        continue;
                    if (status == ResourceLoader.ThreadLoadStatus.Loaded && ResourceLoader.LoadThreadedGet(loading[i]) is { } resource)
                    {
                        lock (Held)
                            if (!_released)
                                Held.Add(resource);
                        loaded++;
                    }
                    else
                    {
                        failed++; // the game's own session loads it (and reports it) later
                    }
                    loading.RemoveAt(i);
                }
                Thread.Sleep(4);
            }
            PatchHelper.Log($"[CommonPrefetch] {loaded} of {paths.Count} Common assets loaded ahead in {started.ElapsedMilliseconds} ms"
                + (failed > 0 ? $" ({failed} left to the game)" : "") + (_released ? "; stopped, the game's own load finished first" : ""));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] stopped: {ex.Message}");
        }
    }

    // The game's Common session finished: its own cache holds everything now.
    private static void ProcessPostfix(AssetLoadingSession __instance, string ____name)
    {
        if (_released || ____name != "Common" || !__instance.IsCompleted)
            return;
        _released = true;
        lock (Held)
            Held.Clear();
    }
}
