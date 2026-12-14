using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Models;

namespace STS2Mobile.Patches;

// Adds small gameplay assets that the game never preloads to its always-loaded set (Common).
//
// Power icons (PowerModel.BigIcon), orb icons and scenes (OrbModel.AssetPaths) and the energy icons
// used in card text are on none of the game's preload lists. The first time one is needed in a
// room the game loads it on the main thread, then unloads it again at the next room
// (AssetCache.UnloadMissedCacheAssets), so it stalls again in every room: the hitch when a card
// is played. Every preload session the game starts includes AssetSets.CommonAssets, so assets in
// it are loaded behind the loading screens and never unloaded. Adding these there lets the
// game's own cache keep them, with no extra holding code. Plus whatever AndroidMissedAssets
// noticed being loaded on the spot in earlier starts.
internal static class AndroidGameplayAssets
{
    private const string SpriteFonts = "res://images/packed/sprite_fonts/";
    private static bool _added;

    // Main thread, end of OneTimeInitialization.ExecuteEssential (ModelDb is ready), before the
    // game's first Common session and before AndroidCommonPrefetch saves its list.
    internal static void AddToCommon()
    {
        if (_added || !OperatingSystem.IsAndroid() || !Native.NativeAtlases.Ready)
            return;
        _added = true;
        try
        {
            if (AssetSets.CommonAssets is not HashSet<string> common)
            {
                PatchHelper.Log("[GameplayAssets] AssetSets.CommonAssets is no longer a HashSet; not extended");
                return;
            }
            var before = common.Count;
            var extra = new List<string>();
            extra.AddRange(ModelDb.AllPowers.Select(p => p.ResolvedBigIconPath));
            extra.AddRange(ModelDb.Orbs.SelectMany(o => o.AssetPaths));
            extra.AddRange(ResourceLoader.ListDirectory(SpriteFonts)
                .Where(f => f.EndsWith("_energy_icon.png", StringComparison.Ordinal))
                .Select(f => SpriteFonts + f));
            extra.AddRange(AndroidMissedAssets.Saved());
            foreach (var path in extra)
                if (!string.IsNullOrEmpty(path) && ResourceLoader.Exists(path))
                    common.Add(path);
            PatchHelper.Log($"[GameplayAssets] {common.Count - before} gameplay assets added to the always-loaded set");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[GameplayAssets] not added: {ex.Message}");
        }
    }
}
