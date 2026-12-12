using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace STS2Mobile.Patches;

// Bigger touch targets and combat numbers on Android, after StS1's mobile port (Settings.isMobile):
// it made creature hitboxes 17% wider, map node hitboxes about 1.8x, Yes/No popup buttons 1.5x,
// potion slots a bit bigger, and drew HP/block/power numbers about 25-30% bigger.
//
// Hit areas: a finger is far less precise than a mouse, but growing a game control's own Size
// moves what is laid out from it (a creature's health bar, power row and VFX all read its
// Hitbox). So instead each control gets an invisible, bigger child "touch pad" centred on it,
// with MouseFilter.Pass. Godot (4.2+) counts the mouse entering a child as entering the parent,
// and a click on a Pass child is passed up to the parent's _GuiInput, so the game's own
// hover/press code sees a bigger control while nothing about its layout or look changes.
// The pad is the parent's first child, so the parent's real children stay on top of it.
//
// Numbers: the labels are auto-sized MegaLabels (they pick the font size that fits their box),
// so a bigger font override would be undone. They are scaled as a whole around their centre
// instead. This stacks with the text size setting (FontScale), which changes font sizes.
internal static class TouchTargetPatches
{
    private const string PadName = "SpirelinkTouchPad";

    // Hit area growth (width, height), relative to the control's own size.
    private static readonly Vector2 CreaturePad = new(1.17f, 1.0f);  // StS1: hb_w *= 1.17
    private static readonly Vector2 MapPointPad = new(1.6f, 1.6f);   // StS1: 114 vs 64 (1.78x); a bit less, StS2's points sit closer
    private static readonly Vector2 YesNoPad = new(1.15f, 1.5f);     // StS1: 240x110 vs 160x70; wider would overlap the other button
    private static readonly Vector2 PotionPad = new(1.0f, 1.35f);    // StS1: 64 vs 56; slots sit side by side, so only taller

    // Number sizes, StS1 mobile font size / PC font size.
    private const float HpLabelScale = 29f / 22f;
    private const float BlockLabelScale = 30f / 24f;
    private const float PowerAmountScale = 20f / 16f;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;

        // Creatures: the Hitbox exists after _Ready; targetable on/off is mirrored onto the pad.
        PatchHelper.Patch(harmony, typeof(NCreature), "_Ready",
            postfix: PatchHelper.Method(typeof(TouchTargetPatches), nameof(CreatureReadyPostfix)));
        PatchHelper.Patch(harmony, typeof(NCreature), "SetIsInteractableInternal",
            postfix: PatchHelper.Method(typeof(TouchTargetPatches), nameof(CreatureInteractablePostfix)));

        // Map points, Yes/No popup buttons and potion slots all set themselves up in
        // NClickableControl.ConnectSignals (called from each _Ready; overrides call the base).
        PatchHelper.Patch(harmony, typeof(NClickableControl), "ConnectSignals",
            postfix: PatchHelper.Method(typeof(TouchTargetPatches), nameof(ClickableConnectPostfix)));

        // Combat numbers.
        PatchHelper.Patch(harmony, typeof(NHealthBar), "_Ready",
            postfix: PatchHelper.Method(typeof(TouchTargetPatches), nameof(HealthBarReadyPostfix)));
        PatchHelper.Patch(harmony, typeof(NPower), "_Ready",
            postfix: PatchHelper.Method(typeof(TouchTargetPatches), nameof(PowerReadyPostfix)));
    }

    private static void CreatureReadyPostfix(NCreature __instance)
    {
        try
        {
            if (__instance.Hitbox != null)
                AddPad(__instance.Hitbox, CreaturePad);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Touch] Creature pad skipped: " + e.GetType().Name);
        }
    }

    // The game turns the Hitbox off (Ignore) when a creature can't be targeted. A Pass pad would
    // still swallow touches there (e.g. over a neighbour), so it follows the Hitbox.
    private static void CreatureInteractablePostfix(NCreature __instance, bool on)
    {
        try
        {
            if (__instance.Hitbox?.GetNodeOrNull<Control>(PadName) is { } pad)
                pad.MouseFilter = on ? Control.MouseFilterEnum.Pass : Control.MouseFilterEnum.Ignore;
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Touch] Creature pad toggle skipped: " + e.GetType().Name);
        }
    }

    private static void ClickableConnectPostfix(NClickableControl __instance)
    {
        try
        {
            switch (__instance)
            {
                case NMapPoint:
                    AddPad(__instance, MapPointPad);
                    break;
                case NPopupYesNoButton:
                    AddPad(__instance, YesNoPad);
                    break;
                case NPotionHolder:
                    AddPad(__instance, PotionPad);
                    break;
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Touch] Button pad skipped: " + e.GetType().Name);
        }
    }

    private static void HealthBarReadyPostfix(NHealthBar __instance)
    {
        try
        {
            ScaleAroundCentre(Traverse.Create(__instance).Field("_hpLabel").GetValue<Control>(), HpLabelScale);
            ScaleAroundCentre(Traverse.Create(__instance).Field("_blockLabel").GetValue<Control>(), BlockLabelScale);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Touch] Health bar numbers skipped: " + e.GetType().Name);
        }
    }

    private static void PowerReadyPostfix(NPower __instance)
    {
        try
        {
            ScaleAroundCentre(Traverse.Create(__instance).Field("_amountLabel").GetValue<Control>(), PowerAmountScale);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Touch] Power amount skipped: " + e.GetType().Name);
        }
    }

    // Adds the invisible bigger hit area (once) and keeps it centred when the control resizes.
    internal static void AddPad(Control owner, Vector2 factor)
    {
        if (owner == null || owner.GetNodeOrNull(PadName) != null)
            return;
        var pad = new Control
        {
            Name = PadName,
            MouseFilter = Control.MouseFilterEnum.Pass,
            FocusMode = Control.FocusModeEnum.None,
        };
        owner.AddChild(pad);
        owner.MoveChild(pad, 0); // under the owner's own children
        void Fit()
        {
            if (!GodotObject.IsInstanceValid(pad) || !GodotObject.IsInstanceValid(owner))
                return;
            var size = owner.Size * factor;
            pad.Size = size;
            pad.Position = (owner.Size - size) * 0.5f;
        }
        Fit();
        owner.Resized += Fit;
    }

    // Scales a label around its middle so it grows evenly in place; the pivot follows resizes.
    private static void ScaleAroundCentre(Control label, float scale)
    {
        if (label == null)
            return;
        label.PivotOffset = label.Size * 0.5f;
        label.Scale = Vector2.One * scale;
        label.Resized += () =>
        {
            if (GodotObject.IsInstanceValid(label))
                label.PivotOffset = label.Size * 0.5f;
        };
    }
}
