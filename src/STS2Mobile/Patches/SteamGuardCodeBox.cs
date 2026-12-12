using System.Threading.Tasks;
using Godot;

namespace STS2Mobile.Patches;

// A small box over the game asking for a Steam Guard code (email or authenticator app), for the
// in-game Steam sign-in (UnofficialGameOverlay). Plain Godot controls on their own top layer, so
// it works whatever screen the game is on. Returns the code, or null when cancelled.
internal static class SteamGuardCodeBox
{
    private const int Layer = 126; // above the game's UI and Spirelink's confirm layer (125)

    internal static Task<string> AskAsync(bool wasIncorrect)
    {
        var result = new TaskCompletionSource<string>();
        var tree = (SceneTree)Engine.GetMainLoop();
        var scale = Mathf.Max(1f, tree.Root.GetVisibleRect().Size.Y / 720f);

        var layer = new CanvasLayer { Layer = Layer };
        // Dims the game and takes every touch, so nothing behind the box reacts.
        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.75f), MouseFilter = Control.MouseFilterEnum.Stop };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(dim);

        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dim.AddChild(center);

        var panel = new PanelContainer();
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.10f, 0.12f, 0.16f),
            BorderColor = new Color(0.85f, 0.65f, 0.25f),
        };
        style.SetBorderWidthAll((int)(2 * scale));
        style.SetCornerRadiusAll((int)(8 * scale));
        style.SetContentMarginAll(20 * scale);
        panel.AddThemeStyleboxOverride("panel", style);
        center.AddChild(panel);

        var rows = new VBoxContainer { CustomMinimumSize = new Vector2(420 * scale, 0) };
        rows.AddThemeConstantOverride("separation", (int)(14 * scale));
        panel.AddChild(rows);

        var title = new Label
        {
            Text = wasIncorrect ? "That code didn't work. Enter the new Steam Guard code:" : "Enter your Steam Guard code:",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        title.AddThemeFontSizeOverride("font_size", (int)(22 * scale));
        rows.AddChild(title);

        var hint = new Label
        {
            Text = "From the Steam app or the email Steam just sent.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Modulate = new Color(1, 1, 1, 0.7f),
        };
        hint.AddThemeFontSizeOverride("font_size", (int)(16 * scale));
        rows.AddChild(hint);

        var field = new LineEdit
        {
            PlaceholderText = "Code",
            MaxLength = 10,
            VirtualKeyboardType = LineEdit.VirtualKeyboardTypeEnum.Default,
            Alignment = HorizontalAlignment.Center,
        };
        field.AddThemeFontSizeOverride("font_size", (int)(26 * scale));
        rows.AddChild(field);

        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        buttons.AddThemeConstantOverride("separation", (int)(16 * scale));
        rows.AddChild(buttons);
        var cancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(150 * scale, 56 * scale) };
        var submit = new Button { Text = "Sign in", CustomMinimumSize = new Vector2(150 * scale, 56 * scale) };
        cancel.AddThemeFontSizeOverride("font_size", (int)(20 * scale));
        submit.AddThemeFontSizeOverride("font_size", (int)(20 * scale));
        buttons.AddChild(cancel);
        buttons.AddChild(submit);

        // Closes the box once, with the given answer.
        void Finish(string answer)
        {
            if (result.TrySetResult(answer))
                layer.QueueFree();
        }

        submit.Pressed += () => Finish(field.Text.Trim().ToUpperInvariant());
        field.TextSubmitted += text => Finish(text.Trim().ToUpperInvariant());
        cancel.Pressed += () => Finish(null);

        tree.Root.AddChild(layer);
        field.GrabFocus();
        return result.Task;
    }
}
