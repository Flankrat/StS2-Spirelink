using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;

namespace STS2Mobile.Patches;

// Loads the assets the game needs for a run during startup, instead of after the main menu.
//
// The game queues "Common" (~727 assets + 96 VFX scenes) only once the main menu is up, and a run
// waits for all of it, then for its character set ("characters=X"), behind a black screen.
// Here, on Godot's loader threads, while the game does its own startup:
// 1. Common, as early as possible. Its path list (AssetSets) can only be built once the game's
//    one-time setup has run, so each run saves it (next to the converted atlases, so a game
//    update drops it with them) and the next start begins from that file right after the
//    converted textures are mounted, before the save sync with Steam (~3 s of waiting on the
//    network) and the game scene. Without the file (first start after a build), it starts after
//    OneTimeInitialization.ExecuteEssential, as before.
// 2. Then every character's run assets (PreloadManager.GetRunAssetPaths for all characters,
//    built once the game's deferred setup has run), so continuing or starting a run with any
//    character finds them loaded.
// Finished resources are held here, so they sit in Godot's resource cache; when the game's own
// sessions ask for them (CacheMode.Reuse) they're already loaded. Common is held until the game's
// Common session completes, the run assets until a "characters=" session does; from then on the
// game's own cache keeps what it uses, as before.
//
// Only with converted atlases (NativeAtlases.Ready): all atlases are loaded first, so no loader
// thread builds one on demand (AtlasManager isn't thread-safe). The game's only custom Resource
// type (LocalizedTexture) runs no code when loaded, so loading before its setup is safe.
internal static class AndroidCommonPrefetch
{
    private const string ListFile = "common-assets.txt";
    // No more loads at a time than Godot has loader threads (6 of 8 on a phone). Requested loads
    // that haven't started yet are already registered as "in progress": any other load that
    // needs one of them (a shared font, material or sub-scene) waits for it, and it only starts
    // once a thread gets to it in the queue. With 64 queued, loads spent most of their time
    // waiting on each other (measured: ~340 s of waiting across threads for one startup).
    private static readonly int MaxInFlight = Math.Clamp(System.Environment.ProcessorCount - 2, 2, 6);
    private static readonly List<Resource> HeldCommon = new();
    private static readonly List<Resource> HeldRun = new();
    private static int _started;
    private static volatile bool _commonDone; // the game's Common session completed
    private static volatile bool _runDone;    // a "characters=" session completed
    // The game's own session for a part has started: from then on it requests the rest itself,
    // so the prefetch stops adding requests (two sets of requests for the same paths only make
    // loads wait on each other; measured: the character set took 4.8 s instead of 1 s).
    private static volatile bool _commonStarted;
    private static volatile bool _runStarted;
    private static volatile List<string> _runPaths; // set once the game's deferred setup ran

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var essential = AccessTools.Method(typeof(OneTimeInitialization), nameof(OneTimeInitialization.ExecuteEssential))
            ?? throw new InvalidOperationException("Common prefetch: OneTimeInitialization.ExecuteEssential changed.");
        var deferred = AccessTools.Method(typeof(OneTimeInitialization), nameof(OneTimeInitialization.ExecuteDeferred))
            ?? throw new InvalidOperationException("Common prefetch: OneTimeInitialization.ExecuteDeferred changed.");
        var process = AccessTools.Method(typeof(AssetLoadingSession), nameof(AssetLoadingSession.Process))
            ?? throw new InvalidOperationException("Common prefetch: AssetLoadingSession.Process changed.");
        if (AccessTools.Field(typeof(AssetLoadingSession), "_name")?.FieldType != typeof(string))
            throw new InvalidOperationException("Common prefetch: AssetLoadingSession._name changed.");
        harmony.Patch(essential, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(ExecuteEssentialPostfix))));
        harmony.Patch(deferred, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(ExecuteDeferredPostfix))));
        harmony.Patch(process, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(ProcessPostfix))));
    }

    private static string ListPath => Path.Combine(new Native.NativeModeFiles(OS.GetDataDir()).Image, Native.NativeAtlases.FolderName, ListFile);

    // Main thread, right after the converted textures are mounted (LauncherStartupFlow), before
    // the save sync and the game scene: starts from the list the last start saved.
    internal static void StartEarly(Action<string> log)
    {
        if (!OperatingSystem.IsAndroid() || Volatile.Read(ref _started) != 0)
            return;
        try
        {
            var list = ListPath;
            if (!File.Exists(list))
                return; // first start after a build: starts after the game's setup instead
            var paths = File.ReadAllLines(list).Where(line => line.StartsWith("res://", StringComparison.Ordinal)).ToList();
            if (paths.Count == 0 || !PrepareAtlases())
                return;
            // The game registers its atlas sprite loader in ExecuteEssential; sprite paths
            // (res://images/atlases/<atlas>.sprites/...) need it now. Registering a second one
            // later is harmless: the first that recognizes a path loads it.
            ResourceLoader.AddResourceFormatLoader(new AtlasResourceLoader(), atFront: true);
            Start(paths, "saved list, before the save sync");
        }
        catch (Exception ex)
        {
            log($"[CommonPrefetch] early start skipped: {ex.Message}");
        }
    }

    // Main thread, end of the game's essential setup: AssetSets can be built now. Saves the list
    // for the next start, and starts here if there was none.
    private static void ExecuteEssentialPostfix()
    {
        try
        {
            var paths = CommonPaths();
            SaveList(paths); // also when the build saved one: the game's own setup is the reference
            if (Volatile.Read(ref _started) == 0 && PrepareAtlases())
                Start(paths, "after the game's setup");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] not started: {ex.Message}");
        }
    }

    // Main thread, the game's deferred setup (main menu): every character's run assets.
    private static void ExecuteDeferredPostfix()
    {
        if (_runPaths != null || Volatile.Read(ref _started) == 0)
            return;
        try
        {
            var method = AccessTools.Method(typeof(PreloadManager), "GetRunAssetPaths");
            if (method?.Invoke(null, new object[] { ModelDb.AllCharacters, false }) is IEnumerable<string> paths)
                _runPaths = paths.Distinct(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] run assets not loaded ahead: {ex.Message}");
        }
    }

    // Converted atlas pages in, all atlases loaded: no loader thread will build one on demand.
    private static bool PrepareAtlases()
    {
        if (!Native.NativeAtlases.Install(PatchHelper.Log))
            return false;
        AtlasManager.LoadAllAtlases(); // ~75 ms with converted pages; the game's later calls skip loaded ones
        return true;
    }

    // The game's Common session paths: CommonAssets + MainMenuSet (PreloadManager.LoadCommonAndMainMenuAssets).
    private static List<string> CommonPaths() =>
        AssetSets.CommonAssets.Concat(AssetSets.MainMenuSet).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();

    // Native build (background thread): writes the list into the new image, so the very first
    // start after a build already starts early. The build runs once the game has reached its
    // home screen (NativeModeStartup.AtHomeScreen), so the game's setup has run and AssetSets
    // is the same list it uses. A failure only means the first start saves the list instead.
    internal static void WriteListForBuild(string imageDirectory, Action<string> log)
    {
        try
        {
            var folder = Path.Combine(imageDirectory, Native.NativeAtlases.FolderName);
            if (!Directory.Exists(folder))
                return; // no converted atlases: nothing starts early
            var paths = CommonPaths();
            File.WriteAllLines(Path.Combine(folder, ListFile), paths);
            log($"[CommonPrefetch] list of {paths.Count} Common assets saved with the native image");
        }
        catch (Exception ex)
        {
            log($"[CommonPrefetch] list not saved with the native image; the first start saves it: {ex.GetBaseException().Message}");
        }
    }

    private static void SaveList(List<string> paths)
    {
        try
        {
            var file = ListPath;
            if (!Directory.Exists(Path.GetDirectoryName(file)))
                return; // no converted atlases: nothing would start early anyway
            if (File.Exists(file) && File.ReadAllLines(file).SequenceEqual(paths))
                return;
            File.WriteAllLines(file + ".tmp", paths);
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] list not saved: {ex.Message}");
        }
    }

    private static void Start(List<string> paths, string when)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        PatchHelper.Log($"[CommonPrefetch] loading {paths.Count} Common assets ahead ({when})");
        new Thread(() => Run(paths)) { IsBackground = true, Name = "Spirelink asset prefetch" }.Start();
    }

    // Background thread: Common, then the run assets once their list exists.
    private static void Run(List<string> common)
    {
        try
        {
            Prefetch("Common", common, HeldCommon, () => _commonStarted);
            // The run list comes from the main menu's deferred setup; usually there by now.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (_runPaths == null && !_runStarted && waited.Elapsed < TimeSpan.FromMinutes(2))
                Thread.Sleep(50);
            if (_runPaths is { } run && !_runStarted)
                Prefetch("run (all characters)", run, HeldRun, () => _runStarted);
            // Assets the game loaded on the spot in earlier starts (not in any of its preload
            // lists): loaded now and kept, so they don't stall the game mid-play.
            var missed = AndroidMissedAssets.Saved();
            if (missed.Count > 0)
                Prefetch("missed before", missed, AndroidMissedAssets.Held, () => false);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] stopped: {ex.Message}");
        }
    }

    // Up to MaxInFlight threaded loads at a time, each held once loaded, until done or stop().
    private static void Prefetch(string name, List<string> paths, List<Resource> held, Func<bool> stop)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var queue = new Queue<string>(paths);
        var loading = new List<string>();
        int loaded = 0, failed = 0;
        while ((queue.Count > 0 || loading.Count > 0) && !stop())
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
                    lock (held)
                        if (!stop())
                            held.Add(resource);
                    loaded++;
                }
                else
                {
                    failed++; // the game's own session loads it (and reports it) later
                }
                loading.RemoveAt(i);
            }
            Thread.Sleep(2);
        }
        PatchHelper.Log($"[CommonPrefetch] {name}: {loaded} of {paths.Count} assets loaded ahead in {started.ElapsedMilliseconds} ms"
            + (failed > 0 ? $" ({failed} left to the game)" : "") + (stop() ? "; the game's own load took over the rest" : ""));
    }

    // A game session finished: its own cache holds everything it loaded now.
    private static void ProcessPostfix(AssetLoadingSession __instance, string ____name)
    {
        if (____name == "Common")
            _commonStarted = true;
        else if (____name != null && ____name.StartsWith("characters=", StringComparison.Ordinal))
            _runStarted = true;
        if (!__instance.IsCompleted)
            return;
        if (!_commonDone && ____name == "Common")
        {
            _commonDone = true;
            lock (HeldCommon)
                HeldCommon.Clear();
        }
        else if (!_runDone && ____name != null && ____name.StartsWith("characters=", StringComparison.Ordinal))
        {
            _runDone = true;
            lock (HeldRun)
                HeldRun.Clear();
        }
    }
}
