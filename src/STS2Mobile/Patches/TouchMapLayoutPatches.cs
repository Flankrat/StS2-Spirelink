using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace STS2Mobile.Patches;

// StS1's mobile layout for the map and the top bar (its Settings.isMobile branches in
// MapRoomNode, DungeonMap, Legend/LegendItem, TopPanel, AbstractRelic), applied to StS2 by the
// same mobile/PC RATIOS rather than StS1's absolute numbers. Only with TouchMode on; layout is set
// when the screen is built, so turning Touch mode off takes effect from the next screen/restart.
//
// - Map: columns 10% further apart (StS1 SPACING_X 2.2 vs 2.0), half the random jitter
//   (StS1 13/27, 18/37), so points are easier to tell apart under a finger. The boss icon 9%
//   bigger (StS1 BOSS_W 560 vs 512). Legend 15% bigger (StS1: rows 64 vs 58, labels 1.2x).
//   Bigger map point hit areas are in TouchTargetPatches.
// - Top bar: its icons, HP/gold and potion slots 14% bigger (StS1 potions 64 vs 56, bar taller),
//   kept clear of a camera cut-out (StS1 mobileOffsetX), and the relic row moved down by the
//   extra height (StS1 AbstractRelic START_Y 132 vs 102).
internal static class TouchMapLayoutPatches
{
    private const float MapSpacingX = 2.2f / 2.0f;
    private const float MapJitter = 0.5f;
    private const float BossScale = 560f / 512f;
    private const float LegendScale = 1.15f;
    private const float TopBarScale = 64f / 56f;

    // StS2's own map layout numbers (NMapScreen.SetMap): grid width and left edge.
    private const float GridWidth = 1050f;
    private const float GridLeft = 460f;
    private const float BlitzGridLeft = 530f;

    private static readonly AccessTools.FieldRef<NMapScreen, NBossMapPoint> BossPoint =
        AccessTools.FieldRefAccess<NMapScreen, NBossMapPoint>("_bossPointNode");
    private static readonly AccessTools.FieldRef<NMapScreen, NBossMapPoint> SecondBossPoint =
        AccessTools.FieldRefAccess<NMapScreen, NBossMapPoint>("_secondBossPointNode");
    private static readonly AccessTools.FieldRef<NMapScreen, Control> MapLegend =
        AccessTools.FieldRefAccess<NMapScreen, Control>("_mapLegend");
    private static readonly AccessTools.FieldRef<NRelicInventory, Vector2> RelicOriginalPos =
        AccessTools.FieldRefAccess<NRelicInventory, Vector2>("_originalPos");

    // Set while NMapScreen.SetMap lays the points out (game thread only).
    private static bool _inSetMap;
    private static float _gridCenterX;

    internal static void Apply(Harmony harmony)
    {
        PatchHelper.Patch(harmony, typeof(NMapScreen), "SetMap",
            prefix: PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(SetMapPrefix)),
            postfix: PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(SetMapPostfix)));
        PatchHelper.Patch(harmony, typeof(NMapScreen), "ToCenterAnchoredPosition",
            postfix: PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(AnchoredPositionPostfix)));
        // NextFloat has overloads, so pick (min, max) by its parameter types.
        try
        {
            // Finalizer: always clears the "inside SetMap" flag, even if SetMap throws, so the
            // jitter change can never leak into other NextFloat calls.
            var setMap = AccessTools.Method(typeof(NMapScreen), "SetMap");
            if (setMap != null)
                harmony.Patch(setMap, finalizer: new HarmonyMethod(
                    PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(SetMapFinalizer))));
            var nextFloat = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Random.Rng), "NextFloat",
                new[] { typeof(float), typeof(float) });
            if (nextFloat != null)
                harmony.Patch(nextFloat, postfix: new HarmonyMethod(
                    PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(NextFloatPostfix))));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch map jitter not patched: {ex.GetType().Name}: {ex.Message}");
        }
        PatchHelper.Patch(harmony, typeof(NMapScreen), "_Ready",
            postfix: PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(MapScreenReadyPostfix)));
        PatchHelper.Patch(harmony, typeof(NTopBar), "_Ready",
            postfix: PatchHelper.Method(typeof(TouchMapLayoutPatches), nameof(TopBarReadyPostfix)));
    }

    // ---- Map ----

    // Works out the middle of the point grid for this map (same numbers SetMap uses), so the
    // columns can be spread out around it.
    private static void SetMapPrefix(object map)
    {
        _inSetMap = false;
        try
        {
            if (!TouchMode.Enabled || map == null)
                return;
            var columns = (int)AccessTools.Method(map.GetType(), "GetColumnCount").Invoke(map, null);
            if (columns <= 0)
                return;
            var left = map.GetType().Name.Contains("Blitz") ? BlitzGridLeft : GridLeft;
            var step = GridWidth / columns;
            _gridCenterX = left + (columns - 1) * step * 0.5f;
            _inSetMap = true;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch map spacing: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Each point's layout position goes through here before the paths are drawn, so moving it
    // here moves its paths too.
    private static void AnchoredPositionPostfix(ref Vector2 __result, Vector2 layoutPosition, Vector2 containerSize)
    {
        if (!_inSetMap)
            return;
        __result.X += (layoutPosition.X - _gridCenterX) * (MapSpacingX - 1f);
        _spreadCount++;
    }

    // How many points were spread out in this SetMap (0 means the JIT inlined the tiny
    // ToCenterAnchoredPosition and the patch never ran; logged so a phone log shows it).
    private static int _spreadCount;

    // The map jitter is Rng.NextFloat(-21, 21) / (-25, 25) (half on Blitz maps): halve it.
    private static void NextFloatPostfix(ref float __result, float min, float max)
    {
        if (_inSetMap && Math.Abs(min + max) < 0.001f && max is 21f or 25f or 12.5f)
            __result *= MapJitter;
    }

    // Hands any exception from SetMap back unchanged (only the flag is reset).
    private static Exception SetMapFinalizer(Exception __exception)
    {
        _inSetMap = false;
        return __exception;
    }

    private static void SetMapPostfix(NMapScreen __instance)
    {
        if (!_inSetMap)
            return;
        _inSetMap = false;
        PatchHelper.Log($"[Touch] Map: {_spreadCount} points spread x{MapSpacingX:0.0}");
        _spreadCount = 0;
        try
        {
            GrowInPlace(BossPoint(__instance), BossScale);
            GrowInPlace(SecondBossPoint(__instance), BossScale);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch map boss: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void MapScreenReadyPostfix(NMapScreen __instance)
    {
        try
        {
            if (TouchMode.Enabled)
                GrowInPlace(MapLegend(__instance), LegendScale);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch map legend: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Scales a control by factor while keeping its middle where it was (whatever its pivot).
    private static void GrowInPlace(Control c, float factor)
    {
        if (c == null || !GodotObject.IsInstanceValid(c))
            return;
        var oldScale = c.Scale;
        var newScale = oldScale * factor;
        // A control's middle is at Position + Pivot + (Size/2 - Pivot) * Scale.
        c.Position -= (c.Size * 0.5f - c.PivotOffset) * (newScale - oldScale);
        c.Scale = newScale;
    }

    // ---- Top bar ----

    // The bar's children get their sizes in the first layout pass, so wait one frame.
    private static void TopBarReadyPostfix(NTopBar __instance)
    {
        try
        {
            if (!TouchMode.Enabled)
                return;
            var tree = __instance.GetTree();
            if (tree == null)
                return;
            Action once = null;
            once = () =>
            {
                tree.ProcessFrame -= once;
                try
                {
                    if (GodotObject.IsInstanceValid(__instance))
                        LayOutTopBar(__instance);
                }
                catch (Exception ex)
                {
                    PatchHelper.Log($"Touch top bar: {ex.GetType().Name}: {ex.Message}");
                }
            };
            tree.ProcessFrame += once;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch top bar: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void LayOutTopBar(NTopBar bar)
    {
        var left = bar.LeftContainer;
        var right = bar.RightContainer;
        var bg = bar.GetNodeOrNull<Control>("%BgImage");
        if (left == null || right == null)
            return;
        var (insetLeft, insetRight) = CutoutInsets(bar);
        // Keep clear of a camera cut-out on either side (StS1 mobileOffsetX).
        if (left.GetParent() is not Container)
            left.Position += new Vector2(insetLeft, 0);
        if (right.GetParent() is not Container)
            right.Position -= new Vector2(insetRight, 0);

        // Grow from the outer top corners; shrink the growth if the two sides would meet.
        var scale = TopBarScale;
        var gap = right.GetGlobalRect().Position.X - left.GetGlobalRect().End.X;
        var extraWidth = (left.Size.X * left.Scale.X + right.Size.X * right.Scale.X) * (scale - 1f);
        if (extraWidth > 0 && gap - 16f < extraWidth)
            scale = 1f + Math.Max(0f, gap - 16f) / (extraWidth / (scale - 1f));
        if (scale <= 1.001f)
        {
            PatchHelper.Log("[Touch] Top bar: no room to grow");
            return;
        }
        left.PivotOffset = Vector2.Zero;
        left.Scale *= scale;
        right.PivotOffset = new Vector2(right.Size.X, 0);
        right.Scale *= scale;

        // The bar background and the relic row follow the taller bar.
        var oldHeight = bg != null ? bg.Size.Y * bg.Scale.Y : left.Size.Y * left.Scale.Y / scale;
        if (bg != null)
        {
            bg.PivotOffset = new Vector2(bg.PivotOffset.X, 0);
            bg.Scale = new Vector2(bg.Scale.X, bg.Scale.Y * scale);
        }
        var extraHeight = oldHeight * (scale - 1f);
        var relics = FindRelicInventory(bar.GetParent());
        if (relics != null)
        {
            relics.Position += new Vector2(0, extraHeight);
            ref var original = ref RelicOriginalPos(relics);
            original.Y += extraHeight;
        }
        PatchHelper.Log($"[Touch] Top bar x{scale:0.00}, cut-out {insetLeft:0}/{insetRight:0}, relics +{extraHeight:0}");
    }

    // The relic row lives next to the top bar under the global UI.
    private static NRelicInventory FindRelicInventory(Node root)
    {
        if (root == null)
            return null;
        var queue = new Queue<Node>();
        queue.Enqueue(root);
        var seen = 0;
        while (queue.Count > 0 && seen++ < 2000)
        {
            var node = queue.Dequeue();
            if (node is NRelicInventory relics)
                return relics;
            foreach (var child in node.GetChildren())
                queue.Enqueue(child);
        }
        return null;
    }

    // Left/right screen parts covered by a camera cut-out or system bars, in game units.
    private static (float Left, float Right) CutoutInsets(Control any)
    {
        try
        {
            var viewport = any.GetViewport();
            var safe = DisplayServer.GetDisplaySafeArea();
            var window = DisplayServer.WindowGetSize();
            if (viewport == null || safe.Size.X <= 0 || window.X <= 0)
                return (0f, 0f);
            var size = viewport.GetVisibleRect().Size;
            var unitsPerPixel = size.X / window.X;
            var left = Math.Max(0, safe.Position.X) * unitsPerPixel;
            var right = Math.Max(0, window.X - safe.Position.X - safe.Size.X) * unitsPerPixel;
            return left + right < size.X * 0.25f ? (left, right) : (0f, 0f);
        }
        catch (Exception)
        {
            return (0f, 0f);
        }
    }
}
