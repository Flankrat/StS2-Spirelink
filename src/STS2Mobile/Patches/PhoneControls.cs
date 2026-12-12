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
//   button lights up while armed). While armed, a clear full-screen catcher takes the next tap
//   and sends it again as the right button at the same place. Ideas from ModinMobileSTS/Sts2MobileLauncher's floating mouse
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
    // Off by default since dev56: touch now cancels a card by itself (TouchInputPatches, the
    // Cancel button below, Android Back). Saved under a new key so the old "on" doesn't carry over.
    private static bool _rightClickButton = false;
    private static bool _reactionButton = true;
    private static int _effectsPercent = 100;
    private static int _fontPercent = 100;

    private Button _rightClick;
    // Shown only while a card is selected; puts it back in the hand.
    private Button _cancelCard;
    // What GodotApp was last told (Android Back cancels the card while this is true).
    private bool _cardSelectionSent;
    private Button _reaction;
    private HBoxContainer _reactionRow;
    private Control _catcher;
    private bool _armed;
    private ulong _lastPollUsec;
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
                if (key == "right_click_button_v2")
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
                $"right_click_button_v2={(_rightClickButton ? 1 : 0)}\nreaction_button={(_reactionButton ? 1 : 0)}\neffects_percent={_effectsPercent}\nfont_percent={_fontPercent}\n");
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
        // Events, not _Ready/_Process/_Input/_ExitTree overrides: Godot calls no overrides on this
        // assembly's classes (no Godot source generators), see PerformanceMonitor.Attach.
        _current.Ready += _current.OnReady;
        _current.TreeExiting += _current.OnExit;
        root.CallDeferred(Node.MethodName.AddChild, _current);
    }

    private void OnReady()
    {
        PatchHelper.Log("[Controls] Phone controls ready");
        Load();
        // Added first so the buttons (added after) sit above it and still get their taps.
        _catcher = new Control { MouseFilter = Control.MouseFilterEnum.Stop, Visible = false };
        _catcher.GuiInput += OnCatcherInput;
        AddChild(_catcher);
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
        _cancelCard = RoundButton("✕  Cancel", "Put the selected card back in your hand");
        _cancelCard.CustomMinimumSize = new Vector2(220, 72);
        _cancelCard.Visible = false;
        _cancelCard.Pressed += () => TouchInputPatches.CancelCurrent("Cancel button");
        AddChild(_rightClick);
        AddChild(_cancelCard);
        AddChild(_reaction);
        AddChild(_reactionRow);
        GetTree().NodeAdded += OnNodeAdded;
        GetViewport().SizeChanged += Layout;
        Layout();
        Refresh();
        ApplyEffectsToTree();
        FontScale.Attach(GetTree());
        _lastPollUsec = Time.GetTicksUsec();
        GetTree().ProcessFrame += OnFrame;
    }

    private void OnExit()
    {
        if (GetTree() != null)
        {
            GetTree().NodeAdded -= OnNodeAdded;
            GetTree().ProcessFrame -= OnFrame;
        }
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

    // Left edge, upper middle: clear of the game's Back button (left edge, ~70% down), the energy
    // orb and the draw pile (lower left) and the top bar.
    private void Layout()
    {
        var size = GetViewport().GetVisibleRect().Size;
        _catcher.Position = Vector2.Zero;
        _catcher.Size = size;
        _rightClick.Position = new Vector2(16, size.Y * 0.30f);
        _reaction.Position = new Vector2(16, size.Y * 0.30f + 88);
        _reactionRow.Position = new Vector2(100, size.Y * 0.30f + 88);
        // Centred over the hand, inside the area where a tap also cancels the card.
        _cancelCard.Position = new Vector2((size.X - _cancelCard.CustomMinimumSize.X) / 2, size.Y * 0.86f);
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
    {
        _rightClick.SelfModulate = _armed ? new Color(1f, 0.75f, 0.2f) : new Color(1, 1, 1, 0.8f);
        _catcher.Visible = _armed;
    }

    // The reaction button follows whether a multiplayer run is active (checked twice a second).
    private void OnFrame()
    {
        UpdateCardSelection();
        var now = Time.GetTicksUsec();
        if (now - _lastPollUsec < 500_000)
            return;
        _lastPollUsec = now;
        UpdateReactionVisibility();
    }

    // True when a touch at pos lands on the visible Cancel button (TouchInputPatches leaves that
    // touch to the button instead of treating it as a tap on the hand).
    internal static bool IsOverCancelButton(Vector2 pos)
    {
        var controls = _current;
        return controls != null && GodotObject.IsInstanceValid(controls)
            && controls._cancelCard != null && controls._cancelCard.Visible
            && controls._cancelCard.GetGlobalRect().HasPoint(pos);
    }

    // Every frame: the Cancel button follows whether a card is selected, GodotApp is told (so
    // Back cancels the card instead of offering to close the app), and a Back press is acted on.
    private void UpdateCardSelection()
    {
        try
        {
            var active = TouchInputPatches.Current != null;
            _cancelCard.Visible = active;
            if (!OperatingSystem.IsAndroid())
                return;
            if (active != _cardSelectionSent)
            {
                _cardSelectionSent = active;
                AndroidGodotAppBridge.SetCardSelectionActive(active);
            }
            if (active && AndroidGodotAppBridge.ConsumeBackCancelRequest())
                TouchInputPatches.CancelCurrent("Android Back");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Controls] Card selection update failed: " + e.GetType().Name);
        }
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

    // The armed tap: the catcher takes the left press and release the touch made (the game never
    // sees them) and, on release, sends a right press and release at the same place.
    private void OnCatcherInput(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } mouse)
            return;
        _catcher.AcceptEvent();
        if (mouse.Pressed)
            return;
        var position = _catcher.GetGlobalTransform() * mouse.Position;
        _armed = false; // one tap per arming
        UpdateArmedLook(); // hides the catcher, so the right click reaches the game
        PatchHelper.Log($"[Controls] Right click at {position.X:0},{position.Y:0}");
        SendRightButton(position, true);
        SendRightButton(position, false);
    }

    private static void SendRightButton(Vector2 position, bool pressed)
    {
        var right = new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Right,
            Pressed = pressed,
            ButtonMask = pressed ? MouseButtonMask.Right : 0,
            Position = position,
            GlobalPosition = position,
        };
        Input.ParseInputEvent(right);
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
        var scale = _effectsPercent / 100f;
        // The game's own value is remembered the first time, so going back to 100% restores it.
        if (node is GpuParticles2D gpu)
        {
            if (!gpu.HasMeta(OriginalRatioMeta))
                gpu.SetMeta(OriginalRatioMeta, gpu.AmountRatio);
            gpu.AmountRatio = (float)gpu.GetMeta(OriginalRatioMeta).AsDouble() * scale;
        }
        else if (node is CpuParticles2D cpu)
        {
            // CPUParticles2D has no amount_ratio (reading it gave null, and a null meta is not
            // stored, so the next GetMeta failed): scale the particle count instead. At least 1,
            // Godot's minimum; changed only when different, since setting it restarts the emitter.
            if (!cpu.HasMeta(OriginalRatioMeta))
                cpu.SetMeta(OriginalRatioMeta, cpu.Amount);
            var amount = Math.Max(1, (int)Math.Round((int)cpu.GetMeta(OriginalRatioMeta) * scale));
            if (cpu.Amount != amount)
                cpu.Amount = amount;
        }
    }
}
