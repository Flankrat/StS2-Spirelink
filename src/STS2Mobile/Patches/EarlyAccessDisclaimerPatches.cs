using System;
using Godot;
using HarmonyLib;

namespace STS2Mobile.Patches;

// Fixes the early access disclaimer layout on non-16:9 screens. The original
// VBoxContainer uses fixed pixel offsets from the screen edges, designed for
// 1680x1080, that misalign on wider or narrower viewports. Centres it instead.
internal static class EarlyAccessDisclaimerPatches
{
    // Half the width of the text column, in the game's design units (the game's own value).
    private const float TextHalfWidth = 265f;
    private const string ImageNode = "Image";
    private const string ReadyMethod = "_Ready";
    private const string TypeName =
        "MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NEarlyAccessDisclaimer";
    private const string VBoxContainerNode = "VBoxContainer";

    internal static void Apply(Harmony harmony)
    {
        var sts2Asm = typeof(MegaCrit.Sts2.Core.Nodes.NGame).Assembly;
        var disclaimerType = sts2Asm.GetType(TypeName);
        if (disclaimerType == null)
            return;

        PatchHelper.Patch(
            harmony,
            disclaimerType,
            ReadyMethod,
            postfix: PatchHelper.Method(
                typeof(EarlyAccessDisclaimerPatches),
                nameof(ReadyPostfix)
            )
        );
    }

    private static void ReadyPostfix(object __instance)
    {
        try
        {
            var disclaimer = (Control)__instance;
            ApplyLayout(disclaimer);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[EADisclaimer] ReadyPostfix failed: {ex.Message}");
        }
    }

    private static void ApplyLayout(Control disclaimer)
    {
        var image = disclaimer.GetNode<Control>(ImageNode);
        var vbox = image.GetNode<Control>(VBoxContainerNode);

        // The banner art is drawn at a fixed size in the middle of its node, while the node
        // itself grows with the screen width. Tying the text to the node's width (as the game
        // and the earlier version of this patch did) made the text about twice as wide as the
        // banner on wide phone screens. Pin the text to the centre with a fixed width instead,
        // so it stays inside the banner at any aspect ratio.
        vbox.AnchorLeft = 0.5f;
        vbox.AnchorRight = 0.5f;
        vbox.OffsetLeft = -TextHalfWidth;
        vbox.OffsetRight = TextHalfWidth;

        PatchHelper.Log(
            $"[EADisclaimer] Centred text box: width={TextHalfWidth * 2f:F0} parentWidth={image.Size.X:F0}"
        );
    }
}
