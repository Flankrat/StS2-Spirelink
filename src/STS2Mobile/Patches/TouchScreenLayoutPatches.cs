using System;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;

namespace STS2Mobile.Patches;

// StS1 mobile layout for popups and speech bubbles (its Settings.isMobile branches), on StS2's
// equivalents. Gated on TouchMode.Enabled; applied when the popup or bubble is built.
//
// - Yes/No popups (StS1 ConfirmPopup: buttons 240x110 instead of 160x70, title 1.2x, description
//   in a bigger font and a 380 wide box instead of 240): StS2's NVerticalPopup (used by the
//   game's yes/no popups) is scaled up as a whole around its content, 1.35x, which grows the
//   buttons, title and text together without re-laying them out. Kept on screen.
// - Speech and thought bubbles (StS1 SpeechBubble / ShopSpeechBubble / MegaSpeechBubble /
//   InfiniteSpeechBubble: 1.15x, and their text line spacing 18/15 and 33/30): StS2's
//   NSpeechBubbleVfx and NThoughtBubbleVfx contents are drawn 1.15x larger. Their own
//   animations tween other nodes (the bubble sprite, the root), so scaling "Contents" stacks.
internal static class TouchScreenLayoutPatches
{
    private const float PopupScale = 1.35f;   // between StS1's 1.2x title and ~1.5x buttons
    private const float BubbleScale = 1.15f;  // StS1: Settings.scale * 1.15F
    private const float ScreenMargin = 0.02f; // keep the scaled popup this far from the edges

    internal static void Apply(Harmony harmony)
    {
        var asm = typeof(MegaCrit.Sts2.Core.Nodes.NGame).Assembly;
        Patch(harmony, asm, "NVerticalPopup", nameof(PopupReadyPostfix));
        Patch(harmony, asm, "NSpeechBubbleVfx", nameof(BubbleReadyPostfix));
        Patch(harmony, asm, "NThoughtBubbleVfx", nameof(BubbleReadyPostfix));
    }

    private static void Patch(Harmony harmony, Assembly asm, string typeName, string postfix)
    {
        var type = FindType(asm, typeName);
        if (type == null)
        {
            PatchHelper.Log($"[TouchLayout] {typeName} not found, not patched");
            return;
        }
        PatchHelper.Patch(harmony, type, "_Ready",
            postfix: PatchHelper.Method(typeof(TouchScreenLayoutPatches), postfix));
    }

    // ---- Yes/No popups ----

    private static void PopupReadyPostfix(Control __instance)
    {
        try
        {
            if (!TouchMode.Enabled)
                return;
            var popup = __instance;
            // The text is set after _Ready (SetText), so measure once now and again a frame later.
            Callable.From(() => ScalePopup(popup)).CallDeferred();
            if (popup.GetTree() is { } tree)
            {
                Action once = null;
                once = () =>
                {
                    tree.ProcessFrame -= once;
                    ScalePopup(popup);
                };
                tree.ProcessFrame += once;
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchLayout] Popup skipped: " + e.GetType().Name);
        }
    }

    // Scales the popup around the middle of its content (title, text, buttons), as much as
    // PopupScale allows while the content stays on screen.
    private static void ScalePopup(Control popup)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(popup) || !popup.IsInsideTree())
                return;
            popup.Scale = Vector2.One; // measure unscaled
            var content = ContentRect(popup);
            if (content.Size.X <= 0 || content.Size.Y <= 0)
                return;
            var screen = popup.GetViewportRect().Size;
            var c = content.GetCenter();
            var half = content.Size * 0.5f;
            var fit = Mathf.Min(
                Mathf.Min(c.X - screen.X * ScreenMargin, screen.X * (1 - ScreenMargin) - c.X) / half.X,
                Mathf.Min(c.Y - screen.Y * ScreenMargin, screen.Y * (1 - ScreenMargin) - c.Y) / half.Y);
            var scale = Mathf.Clamp(Mathf.Min(PopupScale, fit), 1f, PopupScale);
            // Pivot = content centre in the popup's own coordinates.
            popup.PivotOffset = popup.GetGlobalTransform().AffineInverse() * c;
            popup.Scale = Vector2.One * scale;
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchLayout] Popup scale skipped: " + e.GetType().Name);
        }
    }

    // Union of the popup's visible parts (the scene's Header, Description, YesButton, NoButton).
    private static Rect2 ContentRect(Control popup)
    {
        Rect2? union = null;
        foreach (var name in new[] { "Header", "Description", "YesButton", "NoButton" })
        {
            if (popup.GetNodeOrNull<Control>(name) is not { } part || !part.Visible)
                continue;
            var r = part.GetGlobalRect();
            union = union?.Merge(r) ?? r;
        }
        return union ?? new Rect2();
    }

    // ---- Speech / thought bubbles ----

    private static void BubbleReadyPostfix(Control __instance)
    {
        try
        {
            if (!TouchMode.Enabled)
                return;
            if (Traverse.Create(__instance).Field("_contents").GetValue() is Node2D contents)
                contents.Scale *= BubbleScale;
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchLayout] Bubble skipped: " + e.GetType().Name);
        }
    }

    private static Type FindType(Assembly asm, string shortName)
    {
        try
        {
            return asm.GetTypes().FirstOrDefault(t => t.Name == shortName);
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.FirstOrDefault(t => t != null && t.Name == shortName);
        }
    }
}
