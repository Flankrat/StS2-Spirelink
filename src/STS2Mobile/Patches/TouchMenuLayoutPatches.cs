using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace STS2Mobile.Patches;

// StS1's mobile changes to menus, options and character select, applied to StS2's equivalents
// (mapping: claude-handoff\work\sts1\port-map-menus.md). StS1 made these menu controls easier to
// hit on a phone: main menu buttons got twice the tap height and wider hit boxes (MenuButton),
// the profile name area got bigger (MainMenuScreen.nameEditHb 550x180 vs 400x100), custom-mode
// character buttons 1.5x (CustomModeCharacterButton 120 vs 80), options sliders and toggles a
// "super large" size (Slider/ToggleButton.setSuperLarge, mobile-only).
//
// Like TouchTargetPatches, hit areas grow through invisible MouseFilter.Pass children ("pads"),
// so layouts and visuals stay as they are: a press on a Pass child is passed up to the game
// control's own _GuiInput, and hovering it counts as hovering the control. Where controls sit
// next to each other (main menu list) a pad only fills the gap up to its neighbour, so two pads
// never compete for the same spot.
//
// All of it is gated on TouchMode.Enabled when the screen is built.
internal static class TouchMenuLayoutPatches
{
    private const string PadName = "SpirelinkTouchPad";

    // Width x height growth (StS1 mobile / PC ratios where it had one).
    private static readonly Vector2 ArrowPad = new(1.6f, 1.6f);       // small isolated arrows
    private static readonly Vector2 ProfilePad = new(1.375f, 1.8f);   // StS1 name edit: 550x180 vs 400x100
    private static readonly Vector2 TickboxPad = new(1.4f, 1.4f);     // StS1 setSuperLarge toggles
    private static readonly Vector2 SliderPad = new(1.0f, 2.0f);      // StS1 setSuperLarge sliders: taller grab area
    private static readonly Vector2 CharacterPad = new(1.0f, 1.3f);   // portraits sit side by side: taller only
    private const float MenuButtonWidth = 1.25f;                      // StS1 MenuButton: text width * 1.25 + padding

    internal static void Apply(Harmony harmony)
    {
        var asm = typeof(NClickableControl).Assembly;

        // Small buttons, profile button and tickboxes all set up in NClickableControl.ConnectSignals.
        PatchHelper.Patch(harmony, typeof(NClickableControl), "ConnectSignals",
            postfix: PatchHelper.Method(typeof(TouchMenuLayoutPatches), nameof(ClickablePostfix)));

        // Main menu list: gap-filling pads once the container has laid the buttons out.
        if (FindType(asm, "NMainMenu") is { } menu)
            PatchHelper.Patch(harmony, menu, "_Ready",
                postfix: PatchHelper.Method(typeof(TouchMenuLayoutPatches), nameof(MainMenuPostfix)));

        // Settings sliders: the NSlider inside is a Range, not a clickable control.
        if (FindType(asm, "NSettingsSlider") is { } slider)
            PatchHelper.Patch(harmony, slider, "_Ready",
                postfix: PatchHelper.Method(typeof(TouchMenuLayoutPatches), nameof(SettingsSliderPostfix)));

        // Ascension arrows on character select / custom run: plain NButtons held by the panel.
        if (FindType(asm, "NAscensionPanel") is { } ascension)
            PatchHelper.Patch(harmony, ascension, "_Ready",
                postfix: PatchHelper.Method(typeof(TouchMenuLayoutPatches), nameof(AscensionPostfix)));
    }

    private static void ClickablePostfix(NClickableControl __instance)
    {
        try
        {
            if (!TouchMode.Enabled)
                return;
            switch (TypeChain(__instance))
            {
                case var t when t.Contains("NSettingsPaginatorArrow") || t.Contains("NPaginateArrow")
                                || t.Contains("NGoldArrowButton") || t.Contains("NLeaderboardDayArrow")
                                || t.Contains("NLeaderboardPageArrow"):
                    AddPad(__instance, ArrowPad);
                    break;
                case var t when t.Contains("NOpenProfileScreenButton"):
                    AddPad(__instance, ProfilePad);
                    break;
                case var t when t.Contains("NSettingsTickbox"):
                    AddPad(__instance, TickboxPad);
                    break;
                case var t when t.Contains("NCharacterSelectButton"):
                    AddPad(__instance, CharacterPad);
                    break;
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMenu] Button pad skipped: " + e.GetType().Name);
        }
    }

    private static void SettingsSliderPostfix(Control __instance)
    {
        try
        {
            if (TouchMode.Enabled && __instance.GetNodeOrNull<Control>("Slider") is { } slider)
                AddPad(slider, SliderPad);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMenu] Slider pad skipped: " + e.GetType().Name);
        }
    }

    private static void AscensionPostfix(Control __instance)
    {
        try
        {
            if (!TouchMode.Enabled)
                return;
            foreach (var name in new[] { "_leftArrow", "_rightArrow" })
                if (Traverse.Create(__instance).Field(name).GetValue() is Control arrow)
                    AddPad(arrow, ArrowPad);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMenu] Ascension arrows skipped: " + e.GetType().Name);
        }
    }

    // StS1 doubled the main menu buttons' tap height. Here each button's pad reaches halfway to
    // its neighbours (and as far past the first/last), and is 25% wider; redone after each layout.
    private static void MainMenuPostfix(Control __instance)
    {
        try
        {
            if (!TouchMode.Enabled || __instance.GetNodeOrNull<Control>("MainMenuTextButtons") is not { } list)
                return;
            void Fit() => FitListPads(list);
            if (list is Container container)
                container.SortChildren += Fit;
            list.Resized += Fit;
            Callable.From(Fit).CallDeferred();
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMenu] Main menu pads skipped: " + e.GetType().Name);
        }
    }

    private static void FitListPads(Control list)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(list))
                return;
            var buttons = list.GetChildren().OfType<Control>()
                .Where(c => c.Visible && TypeChain(c).Contains("NMainMenuTextButton"))
                .OrderBy(c => c.Position.Y).ToList();
            for (var i = 0; i < buttons.Count; i++)
            {
                var b = buttons[i];
                // Half the gap to the button above / below; the ends get the same as their one gap.
                var above = i > 0 ? (b.Position.Y - buttons[i - 1].GetRect().End.Y) / 2f : -1f;
                var below = i < buttons.Count - 1 ? (buttons[i + 1].Position.Y - b.GetRect().End.Y) / 2f : -1f;
                if (above < 0f) above = Math.Max(below, 0f);
                if (below < 0f) below = Math.Max(above, 0f);
                // At least StS1's doubling where there is room: pads never pass the halfway line.
                var pad = EnsurePad(b);
                var width = b.Size.X * MenuButtonWidth;
                pad.Position = new Vector2((b.Size.X - width) / 2f, -above);
                pad.Size = new Vector2(width, b.Size.Y + above + below);
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[TouchMenu] Main menu pad fit failed: " + e.GetType().Name);
        }
    }

    // Same pad as TouchTargetPatches.AddPad (centred, factor x the owner's size, follows resizes).
    private static void AddPad(Control owner, Vector2 factor)
    {
        if (owner == null || owner.GetNodeOrNull(PadName) != null)
            return;
        var pad = EnsurePad(owner);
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

    private static Control EnsurePad(Control owner)
    {
        if (owner.GetNodeOrNull<Control>(PadName) is { } existing)
            return existing;
        var pad = new Control
        {
            Name = PadName,
            MouseFilter = Control.MouseFilterEnum.Pass,
            FocusMode = Control.FocusModeEnum.None,
        };
        owner.AddChild(pad);
        owner.MoveChild(pad, 0); // under the owner's own children
        return pad;
    }

    // "NSettingsTickbox<NTickbox<NButton..." so subclasses match by any base type name.
    private static string TypeChain(object o)
    {
        var names = new List<string>();
        for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            names.Add(t.Name);
        return string.Join("<", names);
    }

    private static Type FindType(Assembly asm, string shortName)
    {
        Type type;
        try
        {
            type = asm.GetTypes().FirstOrDefault(t => t.Name == shortName);
        }
        catch (ReflectionTypeLoadException ex)
        {
            type = ex.Types.FirstOrDefault(t => t != null && t.Name == shortName);
        }
        if (type == null)
            PatchHelper.Log($"[TouchMenu] {shortName} not found, not patched");
        return type;
    }
}
