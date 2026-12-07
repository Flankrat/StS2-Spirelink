using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Reaction;

namespace STS2Mobile.Patches;

// Touch helpers the PC game assumes a mouse or keyboard for, plus the effects setting:
//
// - Right-click button: tap it, then tap the game; that one tap arrives as a right click (the
//   button lights up while armed). Ideas from ModinMobileSTS/Sts2MobileLauncher's floating mouse
//   button; this is Spirelink's own, simpler version.
// - Reaction button: only in multiplayer runs. The PC opens the reaction wheel by holding a key;
//   here a tap shows the game's eight reactions in a row and a tap on one sends it, through the
//   game's own NReactionContainer.DoLocalReaction (so other players see it as usual).
// - Effects: scales how many particles every emitter spawns (100% = the game's own amount).
// - Text size: see FontScale.
//
// Settings are in user://spirelink_controls.cfg and in Settings > Graphics (GraphicsSettingsPatches).
internal sealed partial class PhoneControls : CanvasLayer
{
    private const string SettingsFile = "spirelink_controls.cfg";
    private const string OriginalRatioMeta = "spirelink_amount_ratio";

    private static PhoneControls _current;
    private static bool _loaded;
    private static bool _rightClickButton = true;
    private static bool _reactionButton = true;
    private static int _effectsPercent = 100;
    private static int _fontPercent = 100;

    private Button _rightClick;
    private Button _reaction;
    private HBoxContainer _reactionRow;
    private bool _armed;
    private bool _convertingPress;
    private double _sincePoll;
    private List<Texture2D> _reactions;

    internal static bool RightClickButton { get { Load(); return _rightClickButton; } }
    internal static bool ReactionButton { get { Load(); return _reactionButton; } }
    internal static int EffectsPercent { get { Load(); return _effectsPercent; } }
    internal static int FontPercent { get { Load(); return _fontPercent; } }

    private static string SettingsPath => ProjectSettings.GlobalizePath("user://" + SettingsFile);

    private static void Load()
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            if (!File.Exists(SettingsPath))
                return;
            foreach (var line in File.ReadAllLines(SettingsPath))
            {
                var parts = line.Split('=', 2);
                if (parts.Length != 2)
                    continue;
                var key = parts[0].Trim();
                var value = parts[1].Trim();
                if (key == "right_click_button")
                    _rightClickButton = value == "1";
                else if (key == "reaction_button")
                    _reactionButton = value == "1";
                else if (key == "effects_percent" && int.TryParse(value, out var percent))
                    _effectsPercent = Math.Clamp(percent, 0, 100);
                else if (key == "font_percent" && int.TryParse(value, out var font))
                    _fontPercent = FontScale.Clamp(font);
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Controls] Settings unreadable: " + e.GetType().Name);
        }
    }

    private static void Save()
    {
        try
        {
            File.WriteAllText(SettingsPath,
                $"right_click_button={(_rightClickButton ? 1 : 0)}\nreaction_button={(_reactionButton ? 1 : 0)}\neffects_percent={_effectsPercent}\nfont_percent={_fontPercent}\n");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Controls] Settings not saved: " + e.GetType().Name);
        }
    }

    internal static void SetRightClickButton(bool on)
    {
        Load();
        _rightClickButton = on;
        Save();
        if (GodotObject.IsInstanceValid(_current))
            _current.Refresh();
    }

    internal static void SetReactionButton(bool on)
    {
        Load();
        _reactionButton = on;
        Save();
        if (GodotObject.IsInstanceValid(_current))
            _current.Refresh();
    }

    internal static void SetEffectsPercent(int percent)
    {
        Load();
        _effectsPercent = Math.Clamp(percent, 0, 100);
        Save();
        if (GodotObject.IsInstanceValid(_current))
            _current.ApplyEffectsToTree();
    }

    internal static void SetFontPercent(int percent)
    {
        Load();
        _fontPercent = FontScale.Clamp(percent);
        Save();
        if (GodotObject.IsInstanceValid(_current))
            FontScale.ApplyToTree(_current.GetTree());
    }

    internal static void Attach(Window root)
    {
        if (GodotObject.IsInstanceValid(_current) || root == null)
            return;
        // Below the performance overlay (128), above the game's own layers.
        _current = new PhoneControls { Name = "SpirelinkPhoneControls", Layer = 120, ProcessMode = ProcessModeEnum.Always };
        root.CallDeferred(Node.MethodName.AddChild, _current);
    }

    public override void _Ready()
    {
        Load();
        _rightClick = RoundButton("R", "Right-click: the next tap is a right click");
        _rightClick.Pressed += () =>
        {
            _armed = !_armed;
            UpdateArmedLook();
        };
        _reaction = RoundButton(":)", "Reactions");
        _reaction.Pressed += ToggleReactionRow;
        _reactionRow = new HBoxContainer { Visible = false };
        _reactionRow.AddThemeConstantOverride("separation", 8);
        AddChild(_rightClick);
        AddChild(_reaction);
        AddChild(_reactionRow);
        GetTree().NodeAdded += OnNodeAdded;
        GetViewport().SizeChanged += Layout;
        Layout();
        Refresh();
        ApplyEffectsToTree();
        FontScale.Attach(GetTree());
    }

    public override void _ExitTree()
    {
        if (GetTree() != null)
            GetTree().NodeAdded -= OnNodeAdded;
        if (ReferenceEquals(_current, this))
            _current = null;
    }

    private Button RoundButton(string text, string description)
    {
        var button = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(72, 72),
            FocusMode = Control.FocusModeEnum.None, // never steals controller/keyboard focus
            AccessibilityName = description,
        };
        button.AddThemeFontSizeOverride("font_size", 30);
        var style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0.45f) };
        style.SetCornerRadiusAll(36);
        button.AddThemeStyleboxOverride("normal", style);
        button.AddThemeStyleboxOverride("hover", style);
        button.AddThemeStyleboxOverride("pressed", style);
        return button;
    }

    // Left edge, low: where a thumb rests in landscape and the game has the least UI.
    private void Layout()
    {
        var size = GetViewport().GetVisibleRect().Size;
        _rightClick.Position = new Vector2(16, size.Y * 0.62f);
        _reaction.Position = new Vector2(16, size.Y * 0.62f - 88);
        _reactionRow.Position = new Vector2(100, size.Y * 0.62f - 88);
    }

    private void Refresh()
    {
        _rightClick.Visible = _rightClickButton;
        if (!_rightClickButton)
            _armed = false;
        UpdateArmedLook();
        UpdateReactionVisibility();
    }

    private void UpdateArmedLook()
        => _rightClick.SelfModulate = _armed ? new Color(1f, 0.75f, 0.2f) : new Color(1, 1, 1, 0.8f);

    public override void _Process(double delta)
    {
        // The reaction button follows whether a multiplayer run is active.
        _sincePoll += delta;
        if (_sincePoll < 0.5)
            return;
        _sincePoll = 0;
        UpdateReactionVisibility();
    }

    private void UpdateReactionVisibility()
    {
        var show = _reactionButton && InMultiplayer();
        _reaction.Visible = show;
        if (!show)
            _reactionRow.Visible = false;
    }

    private static bool InMultiplayer()
    {
        try
        {
            return NGame.Instance?.ReactionContainer?.InMultiplayer == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Turns the armed tap into a right click: the left press/release Godot made from the touch is
    // swallowed and sent again as the right button at the same place.
    public override void _Input(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } mouse)
            return;
        if (!_armed && !_convertingPress)
            return;
        // Taps on our own buttons stay normal taps.
        if (mouse.Pressed && (_rightClick.GetGlobalRect().HasPoint(mouse.Position)
            || (_reaction.Visible && _reaction.GetGlobalRect().HasPoint(mouse.Position))))
            return;
        GetViewport().SetInputAsHandled();
        var right = (InputEventMouseButton)mouse.Duplicate();
        right.ButtonIndex = MouseButton.Right;
        right.ButtonMask = mouse.Pressed ? MouseButtonMask.Right : 0;
        Input.ParseInputEvent(right);
        if (mouse.Pressed)
        {
            _convertingPress = true;
        }
        else
        {
            _convertingPress = false;
            _armed = false; // one tap per arming
            UpdateArmedLook();
        }
    }

    private void ToggleReactionRow()
    {
        if (_reactionRow.Visible)
        {
            _reactionRow.Visible = false;
            return;
        }
        _reactions ??= FindReactionTextures();
        if (_reactions.Count == 0)
        {
            PatchHelper.Log("[Controls] Reaction textures not found");
            return;
        }
        foreach (var child in _reactionRow.GetChildren())
            child.QueueFree();
        foreach (var texture in _reactions)
        {
            var button = new TextureButton
            {
                TextureNormal = texture,
                IgnoreTextureSize = true,
                StretchMode = TextureButton.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(72, 72),
                FocusMode = Control.FocusModeEnum.None,
            };
            var chosen = texture;
            button.Pressed += () => SendReaction(chosen);
            _reactionRow.AddChild(button);
        }
        _reactionRow.Visible = true;
    }

    // The wheel's eight wedges carry the reaction textures (NReactionWheelWedge.Reaction).
    private List<Texture2D> FindReactionTextures()
    {
        var found = new List<Texture2D>();
        var stack = new Stack<Node>();
        stack.Push(GetTree().Root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is NReactionWheelWedge wedge && wedge.Reaction != null)
                found.Add(wedge.Reaction);
            for (var i = node.GetChildCount() - 1; i >= 0; i--)
                stack.Push(node.GetChild(i));
        }
        return found;
    }

    // Shown where the PC game would show it: at the pointer position, here the screen's upper
    // middle, in the same viewport coordinates the reaction wheel uses.
    private void SendReaction(Texture2D texture)
    {
        _reactionRow.Visible = false;
        try
        {
            var size = GetViewport().GetVisibleRect().Size;
            NGame.Instance?.ReactionContainer?.DoLocalReaction(texture, new Vector2(size.X * 0.5f, size.Y * 0.35f));
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Controls] Reaction failed: " + e.Message);
        }
    }

    // Effects: every particle emitter's amount, as the game made it times the setting.
    private void OnNodeAdded(Node node)
    {
        if (node is GpuParticles2D or CpuParticles2D)
            ApplyEffects(node);
    }

    private void ApplyEffectsToTree()
    {
        var stack = new Stack<Node>();
        stack.Push(GetTree().Root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is GpuParticles2D or CpuParticles2D)
                ApplyEffects(node);
            for (var i = node.GetChildCount() - 1; i >= 0; i--)
                stack.Push(node.GetChild(i));
        }
    }

    private static void ApplyEffects(Node node)
    {
        // The game's own ratio is remembered the first time, so going back to 100% restores it.
        if (!node.HasMeta(OriginalRatioMeta))
            node.SetMeta(OriginalRatioMeta, node.Get("amount_ratio"));
        var original = (float)node.GetMeta(OriginalRatioMeta).AsDouble();
        node.Set("amount_ratio", original * (_effectsPercent / 100f));
    }
}
