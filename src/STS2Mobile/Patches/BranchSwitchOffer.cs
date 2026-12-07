using System;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using STS2Mobile.Launcher;

namespace STS2Mobile.Patches;

// One-tap fix for "your friend is on another branch" (plan item H). The game's handshake tells
// us the host's Steam branch (PeerVersionInfo.branch); when it differs from this phone's, a small
// panel offers to switch: the branch choice is saved and the app restarts into the launcher,
// which then shows that branch and downloads it if needed. Shown next to the game's own error
// popup, which explains the mismatch (HandshakeDiagnostics).
internal sealed partial class BranchSwitchOffer : CanvasLayer
{
    private string _branch;

    // The Steam branch to offer, or null: only for a version mismatch where the branches differ
    // and the host's branch is one the launcher can download (no password branches).
    internal static string BranchToOffer(NetErrorInfo info)
    {
        if (info.GetReason() != NetError.VersionMismatch || info.ConnectionExtraInfo is not { } extra)
            return null;
        var remote = extra.remoteInfo.branch;
        if (remote == extra.localInfo.branch)
            return null;
        return remote is PlatformBranch.Production or PlatformBranch.PublicBeta ? remote.ToName() : null;
    }

    internal static void ShowFor(NetErrorInfo info)
    {
        try
        {
            var branch = BranchToOffer(info);
            if (branch == null || Engine.GetMainLoop() is not SceneTree tree)
                return;
            var offer = new BranchSwitchOffer { _branch = branch, Layer = 130, Name = "SpirelinkBranchSwitchOffer" };
            // Ready event, not a _Ready override: Godot calls no overrides on this assembly's
            // classes (no Godot source generators), see PerformanceMonitor.Attach.
            offer.Ready += offer.OnReady;
            tree.Root.CallDeferred(Node.MethodName.AddChild, offer);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Branch switch offer failed: " + e.Message);
        }
    }

    private void OnReady()
    {
        var size = GetViewport().GetVisibleRect().Size;
        var panel = new PanelContainer { Position = new Vector2(size.X * 0.2f, size.Y * 0.78f), CustomMinimumSize = new Vector2(size.X * 0.6f, 0) };
        var style = new StyleBoxFlat { BgColor = new Color(0.05f, 0.08f, 0.1f, 0.95f) };
        style.SetCornerRadiusAll(16);
        style.SetContentMarginAll(16);
        panel.AddThemeStyleboxOverride("panel", style);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 16);
        var text = new Label
        {
            Text = $"Your friend plays on the {_branch} branch. Switch this phone to it? The launcher opens and downloads it if needed.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        text.AddThemeFontSizeOverride("font_size", 24);
        var switchButton = new Button { Text = "Switch", CustomMinimumSize = new Vector2(160, 64), FocusMode = Control.FocusModeEnum.None };
        switchButton.AddThemeFontSizeOverride("font_size", 26);
        switchButton.Pressed += Switch;
        var later = new Button { Text = "Not now", CustomMinimumSize = new Vector2(160, 64), FocusMode = Control.FocusModeEnum.None };
        later.AddThemeFontSizeOverride("font_size", 26);
        later.Pressed += QueueFree;
        row.AddChild(text);
        row.AddChild(later);
        row.AddChild(switchButton);
        panel.AddChild(row);
        AddChild(panel);
    }

    private void Switch()
    {
        PatchHelper.Log("[SteamMP] Switching to the host's branch: " + _branch);
        LauncherPreferences.SaveGameBranch(_branch);
        AndroidGodotAppBridge.RestartApp();
    }
}
