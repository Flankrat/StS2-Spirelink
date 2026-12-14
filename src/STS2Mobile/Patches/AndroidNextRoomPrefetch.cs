using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Runs;

namespace STS2Mobile.Patches;

// Loads the next fights' monsters while the player is still in the current room.
//
// The game loads a combat room's encounter (its scene and monsters) only after the room is chosen,
// behind the black screen ("Combat Room" session, ~0.45 s on a phone). But the act already knows
// its next normal, elite and boss encounters (RoomSet.NextNormalEncounter etc.; it only counts
// visits), so once a room or act has finished loading, those encounters' scenes and every monster
// they can spawn (EncounterModel.AllPossibleMonsters) are loaded here in the background, in the
// load slots the game leaves free (AndroidLoadGate). When the next room is chosen, its session
// finds them already loaded. Held only until then; the room's background (picked by its own RNG)
// is left to the game.
internal static class AndroidNextRoomPrefetch
{
    private static readonly ConditionalWeakTable<AssetLoadingSession, object> Seen = new();
    private static readonly List<Resource> Held = new();
    private static int _generation;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var process = AccessTools.Method(typeof(AssetLoadingSession), nameof(AssetLoadingSession.Process))
            ?? throw new InvalidOperationException("Next room prefetch: AssetLoadingSession.Process changed.");
        harmony.Patch(process, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidNextRoomPrefetch), nameof(ProcessPostfix))));
    }

    // Main thread: a game session finished. After a room or act: load the next fights ahead.
    private static void ProcessPostfix(AssetLoadingSession __instance, string ____name)
    {
        if (!__instance.IsCompleted || ____name == null || !Native.NativeAtlases.Ready)
            return;
        if (Seen.TryGetValue(__instance, out _))
            return;
        Seen.Add(__instance, null);
        var room = ____name.EndsWith(" Room", StringComparison.Ordinal);
        if (!room && !____name.StartsWith("Act=", StringComparison.Ordinal))
            return;
        // The room that just loaded is in the game's cache now: what was held for it can go.
        var generation = Interlocked.Increment(ref _generation);
        lock (Held)
            Held.Clear();
        List<string> paths;
        try
        {
            paths = NextEncounterPaths();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[NextRoom] next fights not loaded ahead: {ex.Message}");
            return;
        }
        if (paths.Count == 0)
            return;
        new Thread(() => AndroidCommonPrefetch.Prefetch("next fights", paths, Held,
            () => Volatile.Read(ref _generation) != generation))
        { IsBackground = true, Name = "Spirelink next room prefetch" }.Start();
    }

    // Main thread: the scenes and monster assets of the act's next normal, elite and boss fights,
    // minus what is already loaded.
    private static List<string> NextEncounterPaths()
    {
        var rooms = Traverse.Create(RunManager.Instance).Property("State").Property("Act").Field("_rooms");
        if (rooms.GetValue() == null)
            return new List<string>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var next in new[] { "NextNormalEncounter", "NextEliteEncounter", "NextBossEncounter" })
        {
            try
            {
                var encounter = rooms.Property(next).GetValue();
                if (encounter == null)
                    continue;
                var e = Traverse.Create(encounter);
                if (e.Property("HasScene").GetValue() is true && e.Property("ScenePath").GetValue() is string scene)
                    paths.Add(scene);
                if (e.Property("ExtraAssetPaths").GetValue() is IEnumerable<string> extra)
                    paths.UnionWith(extra);
                if (e.Property("AllPossibleMonsters").GetValue() is IEnumerable monsters)
                    foreach (var monster in monsters)
                        if (Traverse.Create(monster).Property("AssetPaths").GetValue() is IEnumerable<string> assets)
                            paths.UnionWith(assets);
            }
            catch (Exception)
            {
                // that fight loads as before
            }
        }
        var loaded = PreloadManager.Cache.GetLoadedCacheAssets();
        return paths.Where(p => !string.IsNullOrEmpty(p) && !loaded.Contains(p) && ResourceLoader.Exists(p)).ToList();
    }
}
