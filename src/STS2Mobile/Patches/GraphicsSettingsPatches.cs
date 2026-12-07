using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using STS2Mobile.Graphics;

namespace STS2Mobile.Patches;

// Phone performance settings inside the game's own Settings > Graphics panel:
// - render resolution (RenderScale), adjusted live with a slider;
// - performance overlay and frame-time log (PerformanceMonitor);
// - FPS limit: the game's own list gets 40 and 45, the phone-friendly values between 30 and 60,
//   and every change also picks a matching screen refresh rate (RefreshRateController in Java).
internal static class GraphicsSettingsPatches
{
    private const string SettingsScreenType = "MegaCrit.Sts2.Core.Nodes.Screens.Settings.NSettingsScreen";
    private const string FpsPaginatorType = "MegaCrit.Sts2.Core.Nodes.Screens.Settings.NFpsPaginator";
    private const string RowsName = "SpirelinkPerformanceSettings";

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

    private static VBoxContainer BuildRows()
    {
        var rows = new VBoxContainer { Name = RowsName };
        rows.AddThemeConstantOverride("separation", 12);

        // Render resolution: slider with the value on the right; applied after the finger rests.
        var header = new HBoxContainer();
        var title = new Label { Text = "Render resolution", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        title.AddThemeFontSizeOverride("font_size", 28);
        var value = new Label { Text = RenderScale.Percent + "%" };
        value.AddThemeFontSizeOverride("font_size", 28);
        header.AddChild(title);
        header.AddChild(value);
        rows.AddChild(header);
        var slider = new HSlider
        {
            MinValue = RenderScale.MinPercent,
            MaxValue = RenderScale.MaxPercent,
            Step = 5,
            Value = RenderScale.Percent,
            CustomMinimumSize = new Vector2(0, 48),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        rows.AddChild(slider);
        var hint = new Label
        {
            Text = "Lower is faster and cooler, but softer. 100% is the original image.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        hint.AddThemeFontSizeOverride("font_size", 20);
        rows.AddChild(hint);
        var revision = 0;
        slider.ValueChanged += selected =>
        {
            value.Text = (int)selected + "%";
            var mine = ++revision;
            // Resizing every slider step would flicker; wait until it has been still for 0.3 s.
            slider.GetTree().CreateTimer(0.3).Timeout += () =>
            {
                if (mine == revision && GodotObject.IsInstanceValid(slider))
                    RenderScale.SetPercent((int)slider.Value);
            };
        };

        rows.AddChild(Toggle("Performance overlay", PerformanceMonitor.OverlayEnabled, PerformanceMonitor.SetOverlay));
        rows.AddChild(Toggle("Log frame times", PerformanceMonitor.FrameLogEnabled, PerformanceMonitor.SetFrameLog));
        return rows;
    }

    private static CheckButton Toggle(string text, bool on, Action<bool> changed)
    {
        var toggle = new CheckButton { Text = text, ButtonPressed = on, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        toggle.AddThemeFontSizeOverride("font_size", 28);
        toggle.Toggled += changed.Invoke;
        return toggle;
    }
}
