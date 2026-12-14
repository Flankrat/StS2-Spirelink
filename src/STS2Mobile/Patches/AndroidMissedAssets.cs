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

// Remembers the assets the game had to load on the spot, so the next start loads them ahead.
//
// The game preloads what its lists name (Common, the character set, the act, the room), but some
// assets aren't on any list: orb scenes, power icons, some card effects. When one is needed it
// loads right then, on the main thread (AssetCache.LoadAsset logs "Asset not cached"): a hitch
// mid-play, e.g. the first time a card is played. On a desktop CPU that is barely noticeable; on
// a phone it's a visible stall. Each such path is added to a list next to the converted atlases
// (so a game update drops it with them), and AndroidCommonPrefetch loads the list during startup
// and keeps those assets loaded. The list fills up as more of the game is played.
internal static class AndroidMissedAssets
{
    private const string ListFile = "missed-assets.txt";
    private const int MaxEntries = 600; // a few MB of small assets at most

    // Loaded ahead and kept for the whole session: the game's cache doesn't keep these itself.
    internal static readonly List<Resource> Held = new();
    private static readonly ConcurrentDictionary<string, bool> Known = new(StringComparer.Ordinal);
    private static readonly object WriteLock = new();
    private static bool _loaded;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var target = AccessTools.Method(typeof(AssetCache), "LoadAsset", new[] { typeof(string) })
            ?? throw new InvalidOperationException("Missed assets: AssetCache.LoadAsset changed.");
        harmony.Patch(target, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidMissedAssets), nameof(LoadAssetPostfix))));
    }

    private static string ListPath => Path.Combine(new Native.NativeModeFiles(OS.GetDataDir()).Image, Native.NativeAtlases.FolderName, ListFile);

    // The saved list (asset paths only), also remembered as known so they aren't added twice.
    internal static List<string> Saved()
    {
        try
        {
            var list = ListPath;
            var paths = File.Exists(list)
                ? File.ReadAllLines(list).Where(line => line.StartsWith("res://", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList()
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
    private static void LoadAssetPostfix(string path, Resource __result)
    {
        if (__result == null || string.IsNullOrEmpty(path) || !Native.NativeAtlases.Ready)
            return;
        if (!_loaded)
            Saved();
        if (Known.Count >= MaxEntries || !Known.TryAdd(path, true))
            return;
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
