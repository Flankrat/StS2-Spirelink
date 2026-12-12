using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using STS2Mobile.Graphics;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.Patches;

// Phone settings inside the game's own Settings > Graphics panel:
// - render resolution (RenderScale) and effects amount (PhoneControls), live sliders;
// - right-click and reaction buttons (PhoneControls);
// - staying connected to a friend's game in the background (MultiplayerKeepAliveSetting);
// - performance overlay and frame-time log (PerformanceMonitor);
// - FPS limit: the game's own list gets 40 and 45, the phone-friendly values between 30 and 60,
//   and every change also picks a matching screen refresh rate (RefreshRateController in Java).
internal static class GraphicsSettingsPatches
{
    private const string SettingsScreenType = "MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen";
    private const string FpsPaginatorType = "MegaCrit.Sts2.Core.Nodes.Screens.Settings.NFpsPaginator";
    private const string RowsName = "SpirelinkPerformanceSettings";

    // The font of the game's own settings labels, so our rows look like the rest of the menu
    // (null: Godot's default font).
    private static Font _gameFont;
    private static Color _gameTextColor = new(1, 1, 1);
    // The game's tickbox picture (an NTickbox's TickboxVisuals node, with Ticked/NotTicked
    // children), copied onto our toggle rows so they look like the game's own (null: Godot's
    // default switch).
    private static Control _tickboxVisuals;

    internal static void Apply(Harmony harmony)
    {
        var assembly = typeof(NGame).Assembly;
        var screen = assembly.GetType(SettingsScreenType);
        if (screen != null)
            PatchHelper.Patch(harmony, screen, "_Ready", postfix: PatchHelper.Method(typeof(GraphicsSettingsPatches), nameof(AddRows)));
        var fps = assembly.GetType(FpsPaginatorType);
        if (fps != null)
        {
            PatchHelper.Patch(harmony, fps, "_Ready", postfix: PatchHelper.Method(typeof(GraphicsSettingsPatches), nameof(FpsReadyPostfix)));
            PatchHelper.Patch(harmony, fps, "OnIndexChanged", postfix: PatchHelper.Method(typeof(GraphicsSettingsPatches), nameof(FpsChanged)));
        }
        PatchHelper.Patch(harmony, typeof(SaveManager), "InitSettingsData", postfix: PatchHelper.Method(typeof(GraphicsSettingsPatches), nameof(SettingsLoaded)));
    }

    // Once the game is running: the render scale node and the performance monitor.
    internal static void AttachRuntime(Node gameNode)
    {
        try
        {
            var root = gameNode?.GetTree()?.Root;
            RenderScale.Attach(root);
            PerformanceMonitor.Attach(root);
            PhoneControls.Attach(root);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Performance features unavailable: " + e.Message);
        }
    }

    // The FPS list, with 40 and 45 added in order. Pure, unit-tested.
    internal static List<string> WithPhoneFpsOptions(IEnumerable<string> options)
    {
        var list = new List<string>(options);
        foreach (var extra in new[] { "40", "45" })
        {
            if (list.Contains(extra))
                continue;
            var value = int.Parse(extra);
            var at = list.FindIndex(o => int.TryParse(o, out var n) && n > value);
            list.Insert(at < 0 ? list.Count : at, extra);
        }
        return list;
    }

    // _Ready fills the list and then reads the saved limit, so a saved 40 or 45 was not found
    // there yet: add the options, then read the setting again.
    private static void FpsReadyPostfix(object __instance)
    {
        try
        {
            var field = AccessTools.Field(__instance.GetType(), "_options");
            if (field?.GetValue(__instance) is not List<string> options)
                return;
            var extended = WithPhoneFpsOptions(options);
            options.Clear();
            options.AddRange(extended);
            AccessTools.Method(__instance.GetType(), "SetFromSettings")?.Invoke(__instance, null);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] FPS options not extended: " + e.Message);
        }
    }

    private static void FpsChanged() => RequestRefreshRate("changed in settings");

    private static void SettingsLoaded() => RequestRefreshRate("settings loaded");

    private static void RequestRefreshRate(string why)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        try
        {
            var fps = SaveManager.Instance?.SettingsSave?.FpsLimit ?? 0;
            if (fps <= 0)
                return;
            PatchHelper.Log($"[Graphics] FPS limit {fps} ({why}); asking for a matching refresh rate");
            AndroidGodotAppBridge.SetTargetFrameRate(fps);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Refresh rate request failed: " + e.Message);
        }
    }

    // Adds the rows to the Graphics panel, above its Reset button.
    private static void AddRows(Node __instance)
    {
        try
        {
            var panel = __instance.GetNodeOrNull("%GraphicsSettings");
            var content = panel == null ? null : AccessTools.Property(panel.GetType(), "Content")?.GetValue(panel) as Node;
            if (content == null || content.GetNodeOrNull(RowsName) != null)
                return;
            _gameFont = GameLabelFont(content);
            _tickboxVisuals = content.FindChild("TickboxVisuals", true, false) as Control;
            if (_tickboxVisuals == null)
                PatchHelper.Log("[Graphics] Game tickbox not found; using default switches");
            var rows = BuildRows();
            content.AddChild(rows);
            var reset = content.GetNodeOrNull("ResetGraphics");
            if (reset != null)
                content.MoveChild(rows, reset.GetIndex());
            panel.CallDeferred("RefreshSize");
            panel.CallDeferred("UpdateNavigation");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Performance settings not added: " + e.Message);
        }
    }

    // The font of the first game label in the panel (e.g. "VSync").
    private static Font GameLabelFont(Node content)
    {
        foreach (var node in content.FindChildren("*", "Label", true, false))
        {
            if (node is Label label)
            {
                _gameTextColor = label.GetThemeColor("font_color");
                return label.GetThemeFont("font");
            }
        }
        return null;
    }

    // Our text in the game's font at a given size.
    private static void Style(Control control, int size)
    {
        if (_gameFont != null)
            control.AddThemeFontOverride("font", _gameFont);
        control.AddThemeFontSizeOverride("font_size", size);
    }

    private static VBoxContainer BuildRows()
    {
        var rows = new VBoxContainer { Name = RowsName };
        rows.AddThemeConstantOverride("separation", 12);

        AddSlider(rows, "Render resolution", RenderScale.Percent, RenderScale.MinPercent, RenderScale.MaxPercent, 5,
            "Lower is faster and cooler, but softer. 100% is the original image.",
            RenderScale.SetPercent);

        AddSlider(rows, "Effects", PhoneControls.EffectsPercent, 0, 100, 25,
            "How many particles effects spawn. Lower helps busy fights; 100% is the original.",
            PhoneControls.SetEffectsPercent);

        AddSlider(rows, "Text size", PhoneControls.FontPercent, FontScale.MinPercent, FontScale.MaxPercent, 10,
            "Makes the game's text bigger without changing the layout. Text still fits its box.",
            PhoneControls.SetFontPercent);

        // StS1-style touch controls and layout (TouchMode); off gives the plain PC game.
        rows.AddChild(Toggle("Touch mode (tap to inspect, confirm to buy, bigger targets; layout after restart)",
            TouchMode.Setting, TouchMode.Set));
        rows.AddChild(Toggle("Right-click button", PhoneControls.RightClickButton, PhoneControls.SetRightClickButton));
        rows.AddChild(Toggle("Reaction button (multiplayer)", PhoneControls.ReactionButton, PhoneControls.SetReactionButton));
        // Off saves battery, but leaving the app then drops you from a friend's game after ~20 s.
        rows.AddChild(Toggle("Stay connected in the background (multiplayer)", MultiplayerKeepAliveSetting.Enabled, MultiplayerKeepAliveSetting.Set));
        // Native mode: compile the game for this phone (AOT), see STS2Mobile.Native.
        var nativeFiles = new Native.NativeModeFiles(OS.GetDataDir());
        rows.AddChild(Toggle("Native mode (experimental, builds in the background)",
            nativeFiles.Enabled, nativeFiles.SetEnabled));
        // A second home-screen icon that starts straight into the game (UnofficialGameActivity).
        if (OperatingSystem.IsAndroid())
            rows.AddChild(Toggle("\"Slay the Spire 2 (Unofficial)\" icon (opens straight into the game)",
                AndroidGodotAppBridge.IsUnofficialGameIconEnabled(), AndroidGodotAppBridge.SetUnofficialGameIconEnabled));
        rows.AddChild(Toggle("Performance overlay", PerformanceMonitor.OverlayEnabled, PerformanceMonitor.SetOverlay));
        rows.AddChild(Toggle("Log frame times", PerformanceMonitor.FrameLogEnabled, PerformanceMonitor.SetFrameLog));
        return rows;
    }

    // Title with the value on the right, a slider, a hint; `apply` runs once the slider has been
    // still for 0.3 s.
    private static void AddSlider(VBoxContainer rows, string text, int current, int min, int max, int step, string help, Action<int> apply)
    {
        var header = new HBoxContainer();
        var title = new Label { Text = text, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        Style(title, 28);
        var value = new Label { Text = current + "%" };
        Style(value, 28);
        header.AddChild(title);
        header.AddChild(value);
        rows.AddChild(header);
        var slider = new HSlider
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            Value = current,
            CustomMinimumSize = new Vector2(0, 48),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        rows.AddChild(slider);
        // One line, no wrapping: a wrapping label reports a very tall minimum size while the panel
        // is first laid out (width still ~0), and the game's settings panel sizes its scroll range
        // from that once (NSettingsPanel.RefreshSize), which left a long empty area below the
        // settings. Overlong text ends in "..." instead.
        var hint = new Label
        {
            Text = help,
            AutowrapMode = TextServer.AutowrapMode.Off,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            ClipText = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        Style(hint, 20);
        rows.AddChild(hint);
        var revision = 0;
        slider.ValueChanged += selected =>
        {
            value.Text = (int)selected + "%";
            var mine = ++revision;
            slider.GetTree().CreateTimer(0.3).Timeout += () =>
            {
                if (mine == revision && GodotObject.IsInstanceValid(slider))
                    apply((int)slider.Value);
            };
        };
    }

    // A whole-row button with the text on the left and a copy of the game's tickbox on the right,
    // like the game's own rows (e.g. "Window Resizing"). The copy is only the picture: this row
    // switches its Ticked/NotTicked children itself, so none of the game's tickbox code runs.
    private static Control Toggle(string text, bool on, Action<bool> changed)
    {
        if (_tickboxVisuals == null || !GodotObject.IsInstanceValid(_tickboxVisuals))
        {
            var fallback = new CheckButton { Text = text, ButtonPressed = on, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            Style(fallback, 28);
            fallback.Toggled += changed.Invoke;
            return fallback;
        }

        var visuals = (Control)_tickboxVisuals.Duplicate();
        IgnoreMouse(visuals);
        var size = _tickboxVisuals.Size;
        var row = new Button
        {
            Text = text,
            Flat = true,
            ToggleMode = true,
            ButtonPressed = on,
            Alignment = HorizontalAlignment.Left,
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, Math.Max(64, size.Y + 8)),
        };
        Style(row, 28);
        // Same text colour in every button state (a flat button would otherwise tint it).
        foreach (var state in new[] { "font_color", "font_pressed_color", "font_hover_color", "font_hover_pressed_color", "font_focus_color" })
            row.AddThemeColorOverride(state, _gameTextColor);
        // Right edge, vertically centred, at the game's size.
        visuals.SetAnchorsPreset(Control.LayoutPreset.CenterRight);
        visuals.GrowHorizontal = Control.GrowDirection.Begin;
        visuals.GrowVertical = Control.GrowDirection.Both;
        visuals.Size = size;
        visuals.Position = Vector2.Zero;
        row.AddChild(visuals);
        visuals.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterRight, Control.LayoutPresetMode.KeepSize);
        ShowTicked(visuals, on);
        row.Toggled += pressed =>
        {
            ShowTicked(visuals, pressed);
            changed(pressed);
        };
        return row;
    }

    private static void ShowTicked(Control visuals, bool on)
    {
        if (visuals.GetNodeOrNull("Ticked") is CanvasItem ticked)
            ticked.Visible = on;
        if (visuals.GetNodeOrNull("NotTicked") is CanvasItem notTicked)
            notTicked.Visible = !on;
    }

    // The copied picture must not take the row's taps.
    private static void IgnoreMouse(Node node)
    {
        if (node is Control control)
            control.MouseFilter = Control.MouseFilterEnum.Ignore;
        foreach (var child in node.GetChildren())
            IgnoreMouse(child);
    }
}
