using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;

namespace STS2Mobile.Patches;

// Text size, separate from the UI scale: on a phone held at arm's length the game's text is
// small even when the layout fits. 80-150%, in Settings > Graphics.
//
// The game sizes text two ways, and each needs its own handling:
// - MegaLabel / MegaRichTextLabel with auto-size (most game text) pick the largest font size
//   between MinFontSize and MaxFontSize that fits their box, and set it themselves. Scaling their
//   font override would be undone on the next layout, so their Min/Max bounds are scaled instead
//   and the label re-fits: text grows where its box has room and still never overflows.
// - Every other Label/RichTextLabel/Button (and Mega labels with auto-size off) draws at its
//   theme font size, so that size is overridden with the scaled value.
// The game's own values are kept in node metadata, so changing the setting, or a node entering
// the tree again, never compounds the scaling.
internal static class FontScale
{
    internal const int MinPercent = 80;
    internal const int MaxPercent = 150;
    private const string BaseMeta = "spirelink_font_base";

    private static readonly string[] LabelSizes = { "font_size" };
    private static readonly string[] RichSizes = { "normal_font_size", "bold_font_size", "italics_font_size", "bold_italics_font_size", "mono_font_size" };

    private static bool _hooked;

    internal static int Percent => PhoneControls.FontPercent;

    // Clamped to the range in 10% steps. Pure, unit-tested.
    internal static int Clamp(int value) => Math.Clamp((int)Math.Round(value / 10.0) * 10, MinPercent, MaxPercent);

    // A font size times the scale, never below 1. Pure, unit-tested.
    internal static int Scaled(int size, int percent) => Math.Max(1, (int)Math.Round(size * percent / 100.0));

    // Once the game runs: scale what is already there and everything added later.
    internal static void Attach(SceneTree tree)
    {
        if (_hooked || tree == null)
            return;
        _hooked = true;
        tree.NodeAdded += node =>
        {
            // Deferred: the node's own _Ready (and a Mega label's first fit) runs first.
            if (node is Label or RichTextLabel or Button)
                Callable.From(() => Apply(node)).CallDeferred();
        };
        ApplyToTree(tree);
    }

    internal static void ApplyToTree(SceneTree tree)
    {
        if (tree?.Root == null)
            return;
        var stack = new Stack<Node>();
        stack.Push(tree.Root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is Label or RichTextLabel or Button)
                Apply(node);
            for (var i = node.GetChildCount() - 1; i >= 0; i--)
                stack.Push(node.GetChild(i));
        }
    }

    private static void Apply(Node node)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(node) || !node.IsInsideTree() || node is not Control control)
                return;
            // Never the launcher's own controls: they have their own scaling.
            if (control.Name.ToString().StartsWith("Launcher", StringComparison.Ordinal))
                return;
            var percent = Percent;
            if (IsAutoSizedMega(node))
                ApplyToMega(node, percent);
            else
                ApplyToTheme(control, node is RichTextLabel ? RichSizes : LabelSizes, percent);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Controls] Font scale skipped a node: " + e.GetType().Name);
        }
    }

    private static bool IsAutoSizedMega(Node node)
    {
        var type = node.GetType();
        if (type.Name is not ("MegaLabel" or "MegaRichTextLabel"))
            return false;
        return AccessTools.Property(type, "AutoSizeEnabled")?.GetValue(node) is true;
    }

    // Min/Max bounds scaled from the game's own values, then a re-fit.
    private static void ApplyToMega(Node node, int percent)
    {
        var type = node.GetType();
        var min = AccessTools.Property(type, "MinFontSize");
        var max = AccessTools.Property(type, "MaxFontSize");
        if (min == null || max == null)
            return;
        if (!node.HasMeta(BaseMeta))
            node.SetMeta(BaseMeta, new Vector2I((int)min.GetValue(node), (int)max.GetValue(node)));
        var original = node.GetMeta(BaseMeta).AsVector2I();
        var newMin = Scaled(original.X, percent);
        var newMax = Scaled(original.Y, percent);
        if ((int)max.GetValue(node) == newMax && (int)min.GetValue(node) == newMin)
            return;
        min.SetValue(node, newMin);
        max.SetValue(node, newMax);
        // The setters only re-fit in the editor; ask for it directly.
        AccessTools.Method(type, "AdjustFontSize")?.Invoke(node, null);
    }

    private static void ApplyToTheme(Control control, string[] names, int percent)
    {
        // The original sizes, read once (before any override of ours).
        Godot.Collections.Dictionary original;
        if (control.HasMeta(BaseMeta))
        {
            original = control.GetMeta(BaseMeta).AsGodotDictionary();
        }
        else
        {
            if (percent == 100)
                return; // nothing to do and nothing to remember yet
            original = new Godot.Collections.Dictionary();
            foreach (var name in names)
                original[name] = control.GetThemeFontSize(name);
            control.SetMeta(BaseMeta, original);
        }
        foreach (var name in names)
        {
            if (!original.ContainsKey(name))
                continue;
            control.AddThemeFontSizeOverride(name, Scaled(original[name].AsInt32(), percent));
        }
    }
}
