using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;

namespace STS2Mobile.Patches;

// The game preloads its VFX scenes (.tscn under /vfx/) strictly one at a time: each needs at
// least two frames (request, then status) and waits for its load before the next starts.
// Common lists 96 of them and the first run's character session 103 (it repeats Common's),
// which is most of the ~9 s black screen when a run starts soon after the menu appears.
// Here up to MaxInFlight load at once, with the game's own result handling (cache, counter,
// pending-dispose cancel). Only with converted atlases loaded up front (NativeAtlases.Ready):
// the same condition under which the other loads run uncapped, so no loader thread ever builds
// an atlas on demand.
internal static class AndroidVfxPreloadPatches
{
    // One not-yet-loaded VFX scene per loader thread (see AndroidAssetPreloadPatches.RequestUpToLoaderThreads).
    private static int MaxInFlight => AndroidAssetPreloadPatches.LoaderThreads;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // VFX loads in flight per session (the session object itself has room for only one).
    private static readonly ConditionalWeakTable<AssetLoadingSession, List<string>> InFlight = new();
    // AssetCache.CancelPendingDispose is internal: what the game's AddToCache calls.
    private static readonly MethodInfo CancelPendingDispose =
        typeof(AssetCache).GetMethod("CancelPendingDispose", Instance, null, new[] { typeof(Resource) }, null);

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var type = typeof(AssetLoadingSession);
        Require(type, "_vfxScenes", typeof(Queue<string>));
        Require(type, "_vfxLoading", typeof(bool));
        Require(type, "_cache", typeof(ConcurrentDictionary<string, Resource>));
        Require(type, "_assetCache", typeof(AssetCache));
        Require(type, "_totalLoaded", typeof(int));
        var target = type.GetMethod("ProcessVfxQueue", Instance, null, Type.EmptyTypes, null)
            ?? throw new InvalidOperationException("VFX preload: AssetLoadingSession.ProcessVfxQueue changed.");
        if (CancelPendingDispose == null)
            throw new InvalidOperationException("VFX preload: AssetCache.CancelPendingDispose changed.");
        harmony.Patch(target, prefix: new HarmonyMethod(
            PatchHelper.Method(typeof(AndroidVfxPreloadPatches), nameof(ProcessVfxQueuePrefix))));
        PatchHelper.Log($"[AssetPreload] VFX scenes load up to {MaxInFlight} at once (with converted atlases)");
    }

    private static bool ProcessVfxQueuePrefix(AssetLoadingSession __instance, Queue<string> ____vfxScenes,
        ConcurrentDictionary<string, Resource> ____cache, AssetCache ____assetCache, ref int ____totalLoaded,
        ref bool ____vfxLoading)
    {
        if (!Native.NativeAtlases.Ready)
            return true; // the game's one-at-a-time loading
        var loading = InFlight.GetOrCreateValue(__instance);

        // Collect the finished ones, as the game's ProcessVfxQueue + AddToCache do.
        for (var i = loading.Count - 1; i >= 0; i--)
        {
            var path = loading[i];
            switch (ResourceLoader.LoadThreadedGetStatus(path))
            {
                case ResourceLoader.ThreadLoadStatus.Loaded:
                    var resource = ResourceLoader.LoadThreadedGet(path);
                    if (resource == null)
                    {
                        PatchHelper.Log($"[AssetPreload] VFX scene loaded as null: {path}");
                    }
                    else
                    {
                        ____totalLoaded++;
                        if (____assetCache != null)
                            CancelPendingDispose.Invoke(____assetCache, new object[] { resource });
                        ____cache[path] = resource;
                    }
                    loading.RemoveAt(i);
                    break;
                case ResourceLoader.ThreadLoadStatus.InvalidResource:
                case ResourceLoader.ThreadLoadStatus.Failed:
                    PatchHelper.Log($"[AssetPreload] Failed to load VFX scene: {path}");
                    loading.RemoveAt(i);
                    break;
            }
        }

        // Start more, up to the limit; ones already in Godot's cache (loaded ahead) come back at
        // once and don't count.
        var running = 0;
        foreach (var path in loading)
            if (!ResourceLoader.HasCached(path))
                running++;
        while (____vfxScenes.Count > 0)
        {
            var next = ____vfxScenes.Peek();
            var cached = ResourceLoader.HasCached(next);
            if (!cached && running >= MaxInFlight)
                break;
            ____vfxScenes.Dequeue();
            if (____cache.ContainsKey(next))
                continue;
            if (ResourceLoader.LoadThreadedRequest(next, "", false, ResourceLoader.CacheMode.Reuse) == Error.Ok)
            {
                loading.Add(next);
                if (!cached)
                    running++;
            }
            else
                PatchHelper.Log($"[AssetPreload] Error requesting VFX load for path: {next}");
        }

        // The session finishes once the queue is empty and this is false.
        ____vfxLoading = loading.Count > 0;
        return false;
    }

    private static void Require(Type type, string name, Type expected)
    {
        if (type.GetField(name, Instance)?.FieldType != expected)
            throw new InvalidOperationException($"VFX preload: {type.Name}.{name} changed.");
    }
}
