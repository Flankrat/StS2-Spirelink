using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace STS2Mobile.Patches;

// Select-then-confirm for things that spend gold or can't be undone, like StS1's touch mode
// (ShopScreen/StoreRelic/StorePotion, CardRewardScreen, boss relics, CampfireUI there).
// In touch mode the first tap on one of these only SELECTS it: the game keeps it enlarged (the
// emulated mouse stays on it, so its own hover look and tooltip stay up) and the game's own
// Confirm button slides in at the bottom right, as StS1's ConfirmButton does. Only Confirm does
// the action; tapping the item again keeps it selected; letting go anywhere else deselects.
// Can't-afford / sold-out taps get the game's feedback at once (StS1: cant-buy speech + sound).
// Covered:
// - Merchant: cards, relics, potions, card removal (NMerchantSlot.OnMouseReleased).
// - Card reward picks (NCardRewardSelectionScreen.SelectCard) and "choose a card" screens
//   (NChooseACardSelectionScreen.SelectHolder).
// - Relic choice screens, e.g. boss relics (NChooseARelicSelection.SelectHolder).
// - Rest site options (NRestSiteButton.SelectOption).
// Not covered on purpose: the combat rewards list (gold/potion/relic pickups are free and the
// game's own list already works like StS1's), and anything a controller drives.
internal static class TouchConfirmPatches
{
    private const string Ns = "MegaCrit.Sts2.Core.Nodes.";

    // What is selected now: the game node that owns the action, the control whose area counts
    // as "the item" for taps, and what Confirm does.
    private static Node _owner;
    private static Control _area;
    private static Action _confirm;
    // Set while Confirm runs the game's own method, so our prefix lets that call through.
    [ThreadStatic]
    private static bool _bypass;

    private static CanvasLayer _layer;
    private static Button _button;
    private static bool _frameHooked;
    private static bool _wasDown;

    private static MethodInfo _merchantOnSelected;
    private static FieldInfo _merchantHitbox;
    private static FieldInfo _merchantIsHovered;
    private static FieldInfo _merchantIgnoreRelease;
    private static PropertyInfo _merchantEntry;

    internal static void Apply(Harmony harmony)
    {
        var asm = typeof(MegaCrit.Sts2.Core.Nodes.NGame).Assembly;

        // Merchant slots: gate the mouse/touch release that buys; Confirm calls OnSelected.
        var slot = FindType(asm, Ns + "Screens.Shops.NMerchantSlot", "NMerchantSlot");
        if (slot != null)
        {
            _merchantOnSelected = AccessTools.Method(slot, "OnSelected");
            _merchantHitbox = AccessTools.Field(slot, "_hitbox");
            _merchantIsHovered = AccessTools.Field(slot, "_isHovered");
            _merchantIgnoreRelease = AccessTools.Field(slot, "_ignoreMouseRelease");
            _merchantEntry = AccessTools.Property(slot, "Entry");
            PatchHelper.Patch(harmony, slot, "OnMouseReleased",
                prefix: PatchHelper.Method(typeof(TouchConfirmPatches), nameof(MerchantReleasePrefix)));
        }

        var reward = FindType(asm, Ns + "Screens.CardSelection.NCardRewardSelectionScreen", "NCardRewardSelectionScreen");
        if (reward != null)
            PatchHelper.Patch(harmony, reward, "SelectCard",
                prefix: PatchHelper.Method(typeof(TouchConfirmPatches), nameof(CardRewardPrefix)));

        var chooseCard = FindType(asm, Ns + "Screens.CardSelection.NChooseACardSelectionScreen", "NChooseACardSelectionScreen");
        if (chooseCard != null)
            PatchHelper.Patch(harmony, chooseCard, "SelectHolder",
                prefix: PatchHelper.Method(typeof(TouchConfirmPatches), nameof(ChooseCardPrefix)));

        var chooseRelic = FindType(asm, Ns + "Screens.NChooseARelicSelection", "NChooseARelicSelection");
        if (chooseRelic != null)
            PatchHelper.Patch(harmony, chooseRelic, "SelectHolder",
                prefix: PatchHelper.Method(typeof(TouchConfirmPatches), nameof(ChooseRelicPrefix)));

        var rest = FindType(asm, Ns + "RestSite.NRestSiteButton", "NRestSiteButton");
        if (rest != null)
            PatchHelper.Patch(harmony, rest, "SelectOption",
                prefix: PatchHelper.Method(typeof(TouchConfirmPatches), nameof(RestSitePrefix)));
    }

    // ---- Game-method prefixes: return true = let the game act now, false = only selected ----

    private static bool MerchantReleasePrefix(object __instance, InputEvent inputEvent)
    {
        try
        {
            // Only the release that would buy (left button, still hovered) is gated.
            if (inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left }
                || !(bool)_merchantIsHovered.GetValue(__instance)
                || (bool)_merchantIgnoreRelease.GetValue(__instance))
                return true;
            // Sold out or too expensive: let the game's "can't buy" wiggle and sound happen now.
            var entry = _merchantEntry?.GetValue(__instance);
            if (entry == null || !BoolProp(entry, "IsStocked") || !BoolProp(entry, "EnoughGold"))
                return true;
            var node = (Node)__instance;
            var area = _merchantHitbox?.GetValue(__instance) as Control ?? node as Control;
            return Gate(node, area, "Buy", () => RunTask(_merchantOnSelected.Invoke(__instance, null)));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm merchant: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    private static bool CardRewardPrefix(object __instance, object cardHolder, MethodBase __originalMethod)
        => HolderGate(__instance, cardHolder, __originalMethod, "Take");

    private static bool ChooseCardPrefix(object __instance, object cardHolder, MethodBase __originalMethod)
        => HolderGate(__instance, cardHolder, __originalMethod, "Take");

    private static bool ChooseRelicPrefix(object __instance, object relicHolder, MethodBase __originalMethod)
        => HolderGate(__instance, relicHolder, __originalMethod, "Take");

    // Rest site: SelectOption is async; when only selecting, hand back a finished task.
    private static bool RestSitePrefix(object __instance, object option, MethodBase __originalMethod, ref Task __result)
    {
        try
        {
            var button = (Control)__instance;
            if (Gate(button, button, "Choose",
                    () => RunTask(__originalMethod.Invoke(__instance, new[] { option }))))
                return true;
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm rest site: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    // Card and relic choice screens: the holder is the item; Confirm calls the same method again.
    private static bool HolderGate(object screen, object holder, MethodBase original, string label)
    {
        try
        {
            if (holder is not Control control)
                return true;
            // Card holders have a separate hitbox control; relic holders are the hitbox themselves.
            var area = AccessTools.Property(holder.GetType(), "Hitbox")?.GetValue(holder) as Control ?? control;
            return Gate(control, area, label, () => original.Invoke(screen, new[] { holder }));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm {original?.DeclaringType?.Name}: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    // ---- Selection state ----

    // True when the action should run now: Confirm is running it, or touch mode is off. Otherwise
    // the tap only selects the item and shows the Confirm button. As in StS1, tapping the selected
    // item again keeps it selected (StS1 reselects it); only Confirm acts.
    private static bool Gate(Node owner, Control area, string label, Action confirm)
    {
        if (_bypass || !TouchMode.Enabled)
            return true;
        if (IsLive(_owner) && _owner == owner)
        {
            _confirm = confirm; // same item: refresh the action, stay selected
            ShowButton(label);
            return false;
        }
        _owner = owner;
        _area = area;
        _confirm = confirm;
        HookFrame(owner);
        ShowButton(label);
        PatchHelper.Log($"TouchConfirm: selected {owner.GetType().Name}; Confirm to {label.ToLowerInvariant()}");
        return false;
    }

    private static void Clear()
    {
        _owner = null;
        _area = null;
        _confirm = null;
        HideButton();
    }

    private static void OnConfirmPressed()
    {
        var act = _confirm;
        Clear();
        if (act == null)
            return;
        _bypass = true;
        try
        {
            act();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm confirm: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _bypass = false;
        }
    }

    // Every frame: drop the selection when the item went away, and when a touch is let go outside
    // the item and the Confirm button (StS1: InputHelper.justReleasedClickLeft && !confirm hovered
    // -> resetTouchscreenVars).
    private static void OnFrame()
    {
        try
        {
            var down = Input.IsMouseButtonPressed(MouseButton.Left);
            var releasedNow = !down && _wasDown;
            _wasDown = down;
            if (_owner == null)
                return;
            if (!IsLive(_owner) || !GodotObject.IsInstanceValid(_area) || !_area.IsVisibleInTree())
            {
                Clear();
                return;
            }
            PlaceButton();
            if (!releasedNow)
                return;
            var mouse = _area.GetViewport().GetMousePosition();
            var button = ActiveButton();
            var onButton = button != null && button.GetGlobalRect().Grow(8).HasPoint(mouse);
            if (!onButton && !ScreenRect(_area).Grow(12).HasPoint(mouse))
                Clear();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm frame: {ex.GetType().Name}: {ex.Message}");
            Clear();
        }
    }

    // ---- Confirm button (one, reused; drawn above the game UI) ----

    private static void HookFrame(Node any)
    {
        if (_frameHooked)
            return;
        _frameHooked = true;
        _wasDown = Input.IsMouseButtonPressed(MouseButton.Left);
        any.GetTree().ProcessFrame += OnFrame;
    }

    // StS1 shows each screen's own ConfirmButton, which slides in at the bottom right. StS2 has the
    // same kind of button (NConfirmButton, scenes/ui/confirm_button.tscn: slides in at the bottom
    // right, localized "Confirm"), so that one is used. The floating pill below is only a
    // fallback if the scene can't be loaded.
    private const string ConfirmScene = "res://scenes/ui/confirm_button.tscn";
    private static NClickableControl _gameButton;
    private static bool _gameButtonTried;

    private static void ShowButton(string label)
    {
        if (GameButton() is { } game)
        {
            // Before its _Ready (first use: the layer is added deferred) it can't animate yet;
            // OnGameButtonReady enables it then if something is still selected.
            if (game.IsNodeReady() && !game.IsEnabled)
                game.Enable(); // slides in
            return;
        }
        ShowPill(label);
    }

    private static void OnGameButtonReady()
    {
        if (_owner != null && GodotObject.IsInstanceValid(_gameButton) && !_gameButton.IsEnabled)
            _gameButton.Enable();
    }

    private static void HideButton()
    {
        // (Not before its _Ready: it starts disabled there anyway.)
        if (GodotObject.IsInstanceValid(_gameButton) && _gameButton.IsNodeReady() && _gameButton.IsEnabled)
            _gameButton.Disable(); // slides out
        if (GodotObject.IsInstanceValid(_button))
            _button.Visible = false;
    }

    // The first clickable control inside a scene (if the scene's root isn't the button itself).
    private static NClickableControl FindClickable(Node node)
    {
        if (node == null)
            return null;
        foreach (var child in node.GetChildren())
        {
            if (child is NClickableControl c)
                return c;
            if (FindClickable(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    // The button a touch can confirm with right now, or null.
    private static Control ActiveButton()
    {
        if (GodotObject.IsInstanceValid(_gameButton) && _gameButton.IsNodeReady() && _gameButton.IsEnabled)
            return _gameButton;
        if (GodotObject.IsInstanceValid(_button) && _button.Visible)
            return _button;
        return null;
    }

    // Loads the game's confirm button once, on its own layer above the game's screens.
    private static NClickableControl GameButton()
    {
        if (GodotObject.IsInstanceValid(_gameButton))
            return _gameButton;
        if (_gameButtonTried)
            return null;
        _gameButtonTried = true;
        try
        {
            var root = ResourceLoader.Load<PackedScene>(ConfirmScene)?.Instantiate();
            // The scene's root should be the NConfirmButton; accept one inside it too.
            var button = root as NClickableControl ?? FindClickable(root);
            if (button == null)
            {
                PatchHelper.Log("TouchConfirm: game confirm button not available, using the fallback button");
                root?.QueueFree();
                return null;
            }
            // No keyboard/controller hotkey: this button only exists for touch.
            AccessTools.Method(button.GetType(), "OverrideHotkeys")?.Invoke(button, new object[] { Array.Empty<string>() });
            button.Connect(NClickableControl.SignalName.Released,
                Callable.From<NClickableControl>(_ => OnConfirmPressed()));
            button.Ready += OnGameButtonReady;
            EnsureLayer();
            _layer.AddChild(root); // its _Ready places it at the bottom right, disabled
            _gameButton = button;
            return button;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"TouchConfirm: game confirm button failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void EnsureLayer()
    {
        if (GodotObject.IsInstanceValid(_layer))
            return;
        _layer = new CanvasLayer { Layer = 125 };
        // Added deferred: this runs inside the game's input handling.
        _owner.GetTree().Root.CallDeferred(Node.MethodName.AddChild, _layer);
    }

    // Fallback: a floating pill by the item.
    private static void ShowPill(string label)
    {
        if (!GodotObject.IsInstanceValid(_button))
        {
            EnsureLayer();
            _button = new Button
            {
                CustomMinimumSize = new Vector2(200, 76),
                FocusMode = Control.FocusModeEnum.None,
            };
            _button.AddThemeFontSizeOverride("font_size", 34);
            // Dark pill with a gold edge, so it reads as "confirm" next to the game's art.
            var style = new StyleBoxFlat { BgColor = new Color(0.08f, 0.07f, 0.06f, 0.9f) };
            style.SetCornerRadiusAll(38);
            style.SetBorderWidthAll(3);
            style.BorderColor = new Color(0.94f, 0.78f, 0.36f);
            foreach (var state in new[] { "normal", "hover", "pressed", "focus" })
                _button.AddThemeStyleboxOverride(state, style);
            _button.Pressed += OnConfirmPressed;
            _layer.AddChild(_button);
        }
        _button.Text = "✓  " + label;
        _button.Size = _button.CustomMinimumSize;
        PlaceButton();
        _button.Visible = true;
    }

    // Centred above the item, or below it when there's no room above.
    private static void PlaceButton()
    {
        if (!GodotObject.IsInstanceValid(_button) || !GodotObject.IsInstanceValid(_area))
            return;
        var rect = ScreenRect(_area);
        var size = _button.Size;
        var screen = _area.GetViewport().GetVisibleRect().Size;
        var y = rect.Position.Y - size.Y - 14;
        if (y < 8)
            y = rect.End.Y + 14;
        var x = Mathf.Clamp(rect.GetCenter().X - size.X / 2, 8, screen.X - size.X - 8);
        _button.Position = new Vector2(x, Mathf.Clamp(y, 8, screen.Y - size.Y - 8));
    }

    // ---- Helpers ----

    // The control's area in viewport coordinates (same space as the mouse and our CanvasLayer).
    private static Rect2 ScreenRect(Control c)
    {
        var xf = c.GetGlobalTransformWithCanvas();
        var a = xf * Vector2.Zero;
        var b = xf * new Vector2(c.Size.X, 0);
        var d = xf * new Vector2(0, c.Size.Y);
        var e = xf * c.Size;
        var min = new Vector2(Math.Min(Math.Min(a.X, b.X), Math.Min(d.X, e.X)), Math.Min(Math.Min(a.Y, b.Y), Math.Min(d.Y, e.Y)));
        var max = new Vector2(Math.Max(Math.Max(a.X, b.X), Math.Max(d.X, e.X)), Math.Max(Math.Max(a.Y, b.Y), Math.Max(d.Y, e.Y)));
        return new Rect2(min, max - min);
    }

    // A bool property read by name (MerchantEntry.IsStocked / EnoughGold); missing counts as true,
    // so an unknown entry type still gets the confirm step.
    private static bool BoolProp(object o, string name)
        => AccessTools.Property(o.GetType(), name)?.GetValue(o) is not bool b || b;

    private static bool IsLive(Node n)
        => n != null && GodotObject.IsInstanceValid(n) && n.IsInsideTree() && !n.IsQueuedForDeletion();

    // Game async methods called by reflection: log a failure instead of losing it.
    private static void RunTask(object result)
    {
        if (result is Task task)
            task.ContinueWith(t => PatchHelper.Log($"TouchConfirm action failed: {t.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private static Type FindType(Assembly asm, string fullName, string shortName)
    {
        var type = asm.GetType(fullName);
        if (type != null)
            return type;
        try
        {
            type = asm.GetTypes().FirstOrDefault(t => t.Name == shortName);
        }
        catch (ReflectionTypeLoadException ex)
        {
            type = ex.Types.FirstOrDefault(t => t != null && t.Name == shortName);
        }
        if (type == null)
            PatchHelper.Log($"TouchConfirm: {shortName} not found, not patched");
        return type;
    }
}
