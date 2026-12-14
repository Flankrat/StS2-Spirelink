using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;

namespace STS2Mobile.Patches;

// Remembers the small gameplay assets the game had to load on the spot, so later starts add them
// to its always-loaded set (AndroidGameplayAssets).
//
// Some assets are on none of the game's preload lists. When one is needed, AssetCache.LoadAsset
// loads it right then on the main thread ("Asset not cached") and the game unloads it again at
// the next room (UnloadMissedCacheAssets): a stall every room, e.g. when a card is played. Known
// kinds (power icons, orbs, energy icons) are added up front by AndroidGameplayAssets; this list
// catches the rest. Only images and VFX/orb scenes are recorded: screens and other big scenes the
// game loads on purpose when opened (main menu, dev console) are left to it. The list sits next to
// the converted atlases, so a game update drops it with them.
internal static class AndroidMissedAssets
{
    private const string ListFile = "missed-assets.txt";
    private const int MaxEntries = 400;

    private static readonly ConcurrentDictionary<string, bool> Known = new(StringComparer.Ordinal);
    private static readonly object WriteLock = new();
    private static volatile bool _loaded;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var target = AccessTools.Method(typeof(AssetCache), "LoadAsset", new[] { typeof(string) })
            ?? throw new InvalidOperationException("Missed assets: AssetCache.LoadAsset changed.");
        harmony.Patch(target,
            prefix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidMissedAssets), nameof(LoadAssetPrefix))),
            postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidMissedAssets), nameof(LoadAssetPostfix))));
    }

    // Count and main-thread time of on-the-spot loads so far (PerformanceMonitor's slow-frame log).
    private static int _spotLoads;
    private static double _spotMs;
    internal static (int count, double ms) SpotLoads => (_spotLoads, _spotMs);

    private static void LoadAssetPrefix(out long __state) => __state = System.Diagnostics.Stopwatch.GetTimestamp();

    private static string ListPath => Path.Combine(new Native.NativeModeFiles(OS.GetDataDir()).Image, Native.NativeAtlases.FolderName, ListFile);

    // Worth keeping loaded: images, and VFX or orb scenes (small, used mid-play).
    internal static bool Worth(string path) =>
        path.StartsWith("res://images/", StringComparison.Ordinal)
        || (path.EndsWith(".tscn", StringComparison.Ordinal)
            && (path.Contains("/vfx/", StringComparison.Ordinal) || path.Contains("/orbs/", StringComparison.Ordinal)));

    // The saved list, filtered (an older build saved every path).
    internal static List<string> Saved()
    {
        try
        {
            var list = ListPath;
            var paths = File.Exists(list)
                ? File.ReadAllLines(list).Where(Worth).Distinct(StringComparer.Ordinal).ToList()
                : new List<string>();
            foreach (var path in paths)
                Known.TryAdd(path, true);
            _loaded = true;
            return paths;
        }
        catch (Exception)
        {
            return new List<string>();
        }
    }

    // Main thread: the game just loaded an asset on the spot. Saved off the main thread.
    private static void LoadAssetPostfix(string path, Resource __result, long __state)
    {
        _spotLoads++;
        _spotMs += System.Diagnostics.Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        if (__result == null || string.IsNullOrEmpty(path) || !Native.NativeAtlases.Ready || !Worth(path))
            return;
        if (!_loaded)
            Saved();
        if (Known.Count >= MaxEntries || !Known.TryAdd(path, true))
            return;
        PatchHelper.Log($"[MissedAssets] {path} was loaded on the spot; loaded ahead from the next start");
        Task.Run(() =>
        {
            try
            {
                var list = ListPath;
                if (!Directory.Exists(Path.GetDirectoryName(list)))
                    return;
                lock (WriteLock)
                    File.AppendAllLines(list, new[] { path });
            }
            catch (Exception)
            {
                // not remembered this time; it is noticed again next time
            }
        });
    }
}
