using System;
using System.Threading.Tasks;
using Godot;

namespace STS2Mobile.Steam.Multiplayer;

// The two small in-game dialogs for hosting from the phone: Steam or LAN when Host is tapped,
// and the friend list behind the game's Invite button. Built from plain Godot controls on their
// own canvas layer, so they draw over the game's menus.
internal static class SteamHostDialogs
{
    // True = Steam, false = LAN, null = back.
    internal static Task<bool?> ChooseHostKindAsync(Node anchor)
    {
        var result = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (layer, column, scale) = Open(anchor, "Host a multiplayer game");
        if (layer == null)
        {
            result.TrySetResult(null);
            return result.Task;
        }
        column.AddChild(Text("Steam: friends join from their Steam friends list, anywhere.\nLAN: players on the same Wi-Fi.", 22, scale));
        var steam = AddButton(column, "Host over Steam", 78, scale);
        var lan = AddButton(column, "Host on local network (LAN)", 66, scale);
        var back = AddButton(column, "Back", 56, scale);
        steam.Pressed += () => result.TrySetResult(true);
        lan.Pressed += () => result.TrySetResult(false);
        back.Pressed += () => result.TrySetResult(null);
        layer.TreeExiting += () => result.TrySetResult(null);
        _ = result.Task.ContinueWith(_ => Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(layer))
                layer.QueueFree();
        }).CallDeferred(), TaskScheduler.Default);
        return result.Task;
    }

    // Lists friends; tapping one sends a Steam invite to the lobby. Players in StS2 come first.
    internal static void ShowInvites(Node anchor, SteamHostSession session)
    {
        var (layer, column, scale) = Open(anchor, "Invite Steam friends");
        if (layer == null)
            return;
        column.AddChild(Text("Your friend gets an invite in Steam chat and joins from there.", 22, scale));
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(0, 420 * scale),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        column.AddChild(scroll);
        var list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation", (int)(8 * scale));
        scroll.AddChild(list);
        var friends = session.Friends();
        if (friends.Length == 0)
            list.AddChild(Text("No Steam friends found.", 24, scale));
        foreach (var friend in friends)
        {
            var label = friend.Name.Replace('\n', ' ') + (friend.InGame ? "  (in Slay the Spire 2)" : friend.Online ? "" : "  (offline)");
            var button = AddButton(list, label, 64, scale);
            var id = friend.Id;
            button.Pressed += () =>
            {
                session.Invite(id);
                button.Text = "Invited: " + friend.Name;
                button.Disabled = true;
            };
        }
        AddButton(column, "Done", 60, scale).Pressed += () => layer.QueueFree();
    }

    // A dimmed full-screen layer with a centred panel; returns the panel's column.
    private static (CanvasLayer Layer, VBoxContainer Column, float Scale) Open(Node anchor, string title)
    {
        var root = anchor?.GetTree()?.Root;
        if (root == null || root.GetNodeOrNull("SpirelinkHostDialog") != null)
            return (null, null, 1);
        var size = root.GetVisibleRect().Size;
        var scale = Mathf.Clamp(size.Y / 1080f, 0.7f, 2f);
        var layer = new CanvasLayer { Name = "SpirelinkHostDialog", Layer = 120 };
        root.AddChild(layer);
        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.85f), MouseFilter = Control.MouseFilterEnum.Stop };
        layer.AddChild(dim);
        dim.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var center = new CenterContainer();
        dim.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(Mathf.Min(size.X * 0.8f, 900 * scale), 0) };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.12f, 0.15f),
            CornerRadiusTopLeft = 12, CornerRadiusTopRight = 12, CornerRadiusBottomLeft = 12, CornerRadiusBottomRight = 12,
            ContentMarginLeft = 32 * scale, ContentMarginRight = 32 * scale, ContentMarginTop = 28 * scale, ContentMarginBottom = 28 * scale,
        });
        center.AddChild(panel);
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", (int)(16 * scale));
        panel.AddChild(column);
        column.AddChild(Text(title, 32, scale));
        return (layer, column, scale);
    }

    private static Label Text(string text, int size, float scale)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, HorizontalAlignment = HorizontalAlignment.Center };
        label.AddThemeFontSizeOverride("font_size", (int)(size * scale));
        return label;
    }

    private static Button AddButton(Node parent, string text, int height, float scale)
    {
        var button = new Button { Text = text, CustomMinimumSize = new Vector2(0, height * scale), ClipText = true };
        button.AddThemeFontSizeOverride("font_size", (int)(26 * scale));
        parent.AddChild(button);
        return button;
    }
}
