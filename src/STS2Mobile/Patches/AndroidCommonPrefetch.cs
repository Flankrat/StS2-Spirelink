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
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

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
// 2. Then every character's run assets (PreloadManager.GetRunAssetPaths per character, built
//    once the game's deferred setup has run), the saved run's characters first (read from the
//    main menu's Continue button), so continuing or starting a run finds them loaded.
// Each part stops once the game's own session for it starts, and all of it only uses the load
// slots the game's sessions leave free (AndroidLoadGate), so it never slows the game's loads.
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
    // Run assets per character id entry, set once the game's deferred setup ran.
    private static volatile Dictionary<string, List<string>> _runPaths;
    // The saved run's characters (main menu's Continue), read once the main menu shows its buttons;
    // null until then.
    private static volatile List<string> _savedCharacters;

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
        var refresh = AccessTools.Method(typeof(NMainMenu), "RefreshButtons");
        if (refresh != null)
            harmony.Patch(refresh, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidCommonPrefetch), nameof(RefreshButtonsPostfix))));
        else
            PatchHelper.Log("[CommonPrefetch] NMainMenu.RefreshButtons changed; characters load ahead in the game's order");
    }

    // Main thread: the main menu read the run save for its Continue button. Its characters load
    // ahead first, so tapping Continue finds them loaded.
    private static void RefreshButtonsPostfix(NMainMenu __instance)
    {
        if (_savedCharacters != null)
            return;
        var ids = new List<string>();
        try
        {
            var players = Traverse.Create(__instance).Field("_readRunSaveResult").Property("SaveData").Property("Players").GetValue() as System.Collections.IEnumerable;
            if (players != null)
                foreach (var player in players)
                    if (Traverse.Create(player).Property("CharacterId").Property("Entry").GetValue() is string entry)
                        ids.Add(entry);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] saved run's characters not read: {ex.Message}");
        }
        _savedCharacters = ids;
        SaveLines(SavedRunPath, ids); // the next start loads these characters first
    }

    private static string ListPath => Path.Combine(new Native.NativeModeFiles(OS.GetDataDir()).Image, Native.NativeAtlases.FolderName, ListFile);

    // Main thread, right after the converted textures are mounted (LauncherStartupFlow), before
    // the save sync and the game scene: starts from the list the last start saved.
    internal static void StartEarly(Action<string> log)
    {
        if (!OperatingSystem.IsAndroid() || Volatile.Read(ref _started) != 0)
            return;
        LogPipelineCacheFiles(log);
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
            // The last run's characters, as the last start saw them on the menu's Continue
            // button, with their run lists: loaded right after the menu's own assets.
            _earlyRun = SavedRunPaths();
            _earlyMenu = File.Exists(MenuListPath)
                ? File.ReadAllLines(MenuListPath).Where(l => l.StartsWith("res://", StringComparison.Ordinal)).ToList()
                : null;
            Start(paths, "saved list, before the save sync");
        }
        catch (Exception ex)
        {
            log($"[CommonPrefetch] early start skipped: {ex.Message}");
        }
    }

    // The GPU pipelines Godot saved in earlier starts (user://vulkan/pipelines.*.cache): shows in
    // the log report whether they survive between starts (the engine's own lines come too early
    // for the report's log tail).
    private static void LogPipelineCacheFiles(Action<string> log)
    {
        try
        {
            var folder = Path.Combine(OS.GetUserDataDir(), "vulkan");
            var files = Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>();
            log(files.Length == 0
                ? "[PipelineCache] no saved pipelines on disk"
                : "[PipelineCache] on disk: " + string.Join(", ", files.Select(f =>
                    $"{Path.GetFileName(f)} {new FileInfo(f).Length / 1024} KiB, saved {File.GetLastWriteTimeUtc(f):yyyy-MM-dd HH:mm}Z")));
        }
        catch (Exception ex)
        {
            log($"[PipelineCache] not checked: {ex.Message}");
        }
    }

    // Main thread, end of the game's essential setup: AssetSets can be built now. Saves the list
    // for the next start, and starts here if there was none.
    private static void ExecuteEssentialPostfix()
    {
        _setupDone = true; // the game's text tables and models exist: scenes may load now
        try
        {
            var ready = Volatile.Read(ref _started) != 0 || PrepareAtlases();
            AndroidGameplayAssets.AddToCommon(); // power icons, orbs, ... (needs the converted atlases)
            var paths = CommonPaths();
            SaveList(paths); // also when the build saved one: the game's own setup is the reference
            SaveLines(MenuListPath, AssetSets.MainMenuEssentials.ToList());
            if (ready)
                Start(paths, "after the game's setup");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] not started: {ex.Message}");
        }
    }

    // Main thread, the game's deferred setup (main menu): each character's run assets
    // (PreloadManager.GetRunAssetPaths per character; the shared cards repeat in each list).
    private static void ExecuteDeferredPostfix()
    {
        if (_runPaths != null || Volatile.Read(ref _started) == 0)
            return;
        try
        {
            var method = AccessTools.Method(typeof(PreloadManager), "GetRunAssetPaths")
                ?? throw new InvalidOperationException("PreloadManager.GetRunAssetPaths changed");
            var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var character in ModelDb.AllCharacters)
                if (method.Invoke(null, new object[] { new[] { character }, false }) is IEnumerable<string> paths)
                    lists[character.Id.Entry] = paths.Distinct(StringComparer.Ordinal).ToList();
            _runPaths = lists;
            foreach (var (id, paths) in lists)
                SaveLines(RunListPath(id), paths); // for the next start's early load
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

    // The game's Common session paths: CommonAssets + MainMenuSet (PreloadManager.LoadCommonAndMainMenuAssets),
    // after the menu's first assets (MainMenuEssentials, which the menu waits for: 2.7 s on a phone).
    private static List<string> CommonPaths() =>
        AssetSets.MainMenuEssentials
            .Concat(AssetSets.CommonAssets.Concat(AssetSets.MainMenuSet).OrderBy(p => p, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).ToList();

    private const string SavedRunFile = "saved-run.txt";
    private static string RunListPath(string character) => Path.Combine(Path.GetDirectoryName(ListPath), $"run-{character}.txt");
    private static string SavedRunPath => Path.Combine(Path.GetDirectoryName(ListPath), SavedRunFile);
    private static volatile List<string> _earlyRun; // the saved run's assets, from the last start's files
    // The menu's first assets (AssetSets.MainMenuEssentials, which the menu waits for), from the last start.
    private static string MenuListPath => Path.Combine(Path.GetDirectoryName(ListPath), "menu-assets.txt");
    private static volatile List<string> _earlyMenu;
    // The game's essential setup (OneTimeInitialization.ExecuteEssential) has run.
    private static volatile bool _setupDone;

    // Scenes (and their binary form) can carry C# scripts, whose classes run static setup.
    private static bool IsScene(string path) =>
        path.EndsWith(".tscn", StringComparison.Ordinal) || path.EndsWith(".scn", StringComparison.Ordinal);

    // The saved run's characters' run assets, from files the last start wrote (null if none).
    private static List<string> SavedRunPaths()
    {
        if (!File.Exists(SavedRunPath))
            return null;
        var paths = new List<string>();
        foreach (var id in File.ReadAllLines(SavedRunPath).Where(l => l.Length > 0))
            if (File.Exists(RunListPath(id)))
                paths.AddRange(File.ReadAllLines(RunListPath(id)).Where(l => l.StartsWith("res://", StringComparison.Ordinal)));
        return paths.Count > 0 ? paths.Distinct(StringComparer.Ordinal).ToList() : null;
    }

    // Writes a list next to the converted atlases (whole file or nothing), off the main thread.
    private static void SaveLines(string file, IReadOnlyCollection<string> lines)
    {
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(Path.GetDirectoryName(file)))
                    return;
                if (File.Exists(file) && File.ReadAllLines(file).SequenceEqual(lines))
                    return;
                File.WriteAllLines(file + ".tmp", lines);
                File.Move(file + ".tmp", file, overwrite: true);
            }
            catch (Exception)
            {
                // the next start falls back to the game's own order
            }
        });
    }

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
            // First what the player waits for soonest: the menu's own assets, then the run they
            // can continue (both from the last start's files; on a first start only Common).
            var parts = new List<(string name, List<string> paths, List<Resource> held, Func<bool> stop)>();
            if (_earlyMenu is { Count: > 0 } menu)
                parts.Add(("menu", menu, HeldCommon, () => _commonDone));
            if (_earlyRun is { Count: > 0 } savedRun)
                parts.Add(("saved run, early", savedRun, HeldRun, () => _runDone));
            // Each part loads on until the game's own session for it has completed: the game's
            // sessions keep only a couple of slots meanwhile (AndroidLoadGate.GameBudget).
            parts.Add(("Common", common, HeldCommon, () => _commonDone));
            // Scenes wait for the game's essential setup. Loading a scene with a C# script sets
            // up its class, and some classes read the game's text tables in their static setup
            // (NDailyRunScreen reads LocManager.Instance). Loaded before LocManager exists, that
            // setup failed for good, and the game's own startup then failed with it
            // (TypeInitializationException in AssetSets, "NullReferenceException" at startup):
            // whenever the early prefetch got to those scenes before the game's setup ran.
            // Textures and other plain resources run no game code and load right away.
            foreach (var (name, paths, held, stop) in parts)
                Prefetch(name, paths.Where(p => !IsScene(p)).ToList(), held, stop);
            var setupWait = System.Diagnostics.Stopwatch.StartNew();
            while (!_setupDone && setupWait.Elapsed < TimeSpan.FromMinutes(5))
                Thread.Sleep(20);
            if (!_setupDone)
                return;
            foreach (var (name, paths, held, stop) in parts)
                Prefetch(name + " scenes", paths.Where(IsScene).ToList(), held, stop);
            // The run lists come from the main menu's deferred setup, the saved run's characters
            // from the menu's buttons; usually both there by now.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while ((_runPaths == null || _savedCharacters == null) && !_runDone && waited.Elapsed < TimeSpan.FromMinutes(2))
                Thread.Sleep(50);
            if (_runPaths is not { } run || _runDone)
                return;
            // The saved run's characters first (Continue), then the others; each path once. The
            // saved run's load on until the game's character set is in (it may be loading them
            // right now); the others only until a run starts.
            var saved = _savedCharacters ?? new List<string>();
            var order = run.Keys.OrderBy(id => saved.Contains(id) ? 0 : 1).ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in order)
            {
                var isSaved = saved.Contains(id);
                if (_runDone || (_runStarted && !isSaved))
                    break;
                var paths = run[id].Where(seen.Add).ToList();
                Func<bool> stop = isSaved ? () => _runDone : () => _runStarted;
                Prefetch($"run ({id}{(isSaved ? ", saved run" : "")})", paths, HeldRun, stop);
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[CommonPrefetch] stopped: {ex.Message}");
        }
    }

    // Threaded loads in the slots the game's own sessions leave free (AndroidLoadGate), each held
    // once loaded, until done or stop().
    internal static void Prefetch(string name, List<string> paths, List<Resource> held, Func<bool> stop)
    {
        if (paths.Count == 0)
            return;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var queue = new Queue<string>(paths);
        var loading = new List<string>();
        int loaded = 0, failed = 0;
        AndroidLoadGate.PrefetchStarted(); // the game's sessions keep fewer slots meanwhile
        try
        {
        while ((queue.Count > 0 || loading.Count > 0) && !stop())
        {
            while (loading.Count < AndroidLoadGate.PrefetchBudget && queue.TryDequeue(out var path))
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
        }
        finally
        {
            AndroidLoadGate.PrefetchEnded();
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
        AndroidLoadGate.SetGameInFlight(__instance, 0); // its slots are free for the prefetch again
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
