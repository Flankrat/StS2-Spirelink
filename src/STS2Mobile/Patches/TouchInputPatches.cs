using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.HoverTips;

namespace STS2Mobile.Patches;

// Touch handling for playing cards, modelled on StS1's touch mode (its AbstractPlayer
// Settings.isTouchScreen branches). NMouseCardPlay is the game's mouse card play, which a touch
// drives through Godot's emulated mouse.
//
// - Tap a card: it is "inspected": shown upright on the bottom of the screen with its keyword
//   tips, so it can be read (StS1's placement). Tap another card in the hand to inspect that one
//   instead. Drag the inspected card up (or tap the play area for a card without a target) to
//   play it. The play line is StS1 touch's: a fixed line a bit higher than the PC game's.
// - A card that needs a target is aimed from the middle-bottom at StS1 touch's larger size.
// - Tap the inspected card again, or an empty part of the hand: it goes back.
// - Dragging: the card is drawn a quarter of the screen above the finger (StS1: 270 of 1080
//   units) so the finger doesn't cover it. Let go below the play area and it is inspected;
//   let go at the very bottom (the game's own 5% cancel zone, as in StS1) and it goes back.
// - Android Back and PhoneControls' Cancel button also put it back (see Current).
internal static class TouchInputPatches
{
    // Bottom part of the screen that counts as "the hand".
    internal const float HandZoneFraction = 0.80f;
    // Bottom part where letting go of a dragged card cancels it (the game's own cancel zone).
    private const float CancelZoneFraction = 0.95f;
    // How far above the finger a dragged card is drawn, as a part of the screen height.
    private const float CardAboveFingerFraction = 0.25f;
    // Inspected card, as StS1 touch places it: upright, at its dragged size, low on the screen
    // (StS1: centre at IMG_HEIGHT/2 for a card drawn at 0.7, i.e. its bottom edge 0.214 of its
    // own height above the screen bottom). Keeping it low keeps a press on it below the play
    // zone, so touching it starts a drag instead of a play. InspectScale stays a knob (1 = StS1).
    private const float InspectBottomFactor = 0.714f; // centre = bottom - this * card height
    private const float InspectScale = 1.0f;
    // StS1 touch's play line: 350/1080 from the bottom instead of the PC's 300 (it ignores the
    // PC "drag at least this far from where you clicked" line). Same ratio on StS2's bottom 25%.
    private const float TouchPlayZoneFraction = 1f - 0.25f * 350f / 300f; // ~0.708 of the height
    // Targeting (StS1 touch: card centred at 260/1080 at full size, vs 0.7 while dragged).
    // StS2 centres its targeting card at 0.75; same 1/0.7 ratio, bottom edge 0.119 card heights up.
    private const float TargetingScale = 0.75f / 0.7f;
    private const float TargetingBottomFactor = 0.619f;
    // A touch that moves less than this (part of the screen height) is a tap, not a drag.
    private const float TapSlopFraction = 0.03f;

    private static readonly MethodInfo OnHolderPressed =
        AccessTools.Method(typeof(NPlayerHand), "OnHolderPressed");
    private static readonly MethodInfo IsCardInPlayZone =
        AccessTools.Method(typeof(NMouseCardPlay), "IsCardInPlayZone");
    // NCardHolder.CreateHoverTips: the card's keyword tip boxes, the way a hovered hand card shows them.
    private static readonly MethodInfo CreateHoverTips =
        AccessTools.Method(typeof(NCardHolder), "CreateHoverTips");
    private static readonly AccessTools.FieldRef<NMouseCardPlay, bool> SkipStartCardDrag =
        AccessTools.FieldRefAccess<NMouseCardPlay, bool>("_skipStartCardDrag");

    // All of these are read and written on the game thread only.
    private static NMouseCardPlay _current;
    private static bool _inspecting;     // the selected card is being inspected (not dragged)
    private static bool _pressOnCard;    // the touch now down started on the selected card
    private static Vector2 _pressPos;    // where that touch started
    private static bool _scaledUp;       // the inspected card has been made larger
    private static Vector2 _dragScale;   // its size while dragged, to go back to
    private static bool _tipsShown;      // the inspected card's keyword tips are up
    [ThreadStatic]
    private static bool _followingFinger; // set while NMouseCardPlay.LerpToMouse moves the card

    // The selected card's play, or null when no card is selected.
    // (A finished or cancelled play frees itself at the end of the frame; until then it is
    // "queued for deletion", and cancelling it a second time would return the card twice.)
    internal static NMouseCardPlay Current
        => IsLive(_current) ? _current : null;

    private static bool IsLive(NMouseCardPlay play)
        => play != null && GodotObject.IsInstanceValid(play) && play.IsInsideTree() && !play.IsQueuedForDeletion();

    internal static void Apply(Harmony harmony)
    {
        var type = typeof(NMouseCardPlay);
        PatchHelper.Patch(harmony, type, "_Input",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(InputPrefix)),
            postfix: PatchHelper.Method(typeof(TouchInputPatches), nameof(InputPostfix)));
        PatchHelper.Patch(harmony, type, "Start",
            postfix: PatchHelper.Method(typeof(TouchInputPatches), nameof(StartPostfix)));
        PatchHelper.Patch(harmony, type, "LerpToMouse",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(LerpPrefix)),
            postfix: PatchHelper.Method(typeof(TouchInputPatches), nameof(LerpPostfix)));
        PatchHelper.Patch(harmony, typeof(NHandCardHolder), "SetTargetPosition",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(SetTargetPositionPrefix)));
        PatchHelper.Patch(harmony, type, "get_PlayZoneThreshold",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(PlayZonePrefix)));
        PatchHelper.Patch(harmony, typeof(NCardPlay), "CenterCard",
            postfix: PatchHelper.Method(typeof(TouchInputPatches), nameof(CenterCardPostfix)));
        PatchHelper.Patch(harmony, typeof(NCardPlay), "Cleanup",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(CleanupPrefix)));
    }

    // StS1 touch's fixed play line (see TouchPlayZoneFraction). The game's own line also moves
    // with where the drag started; StS1 touch doesn't, so a card needs a clear upward drag.
    // Shortcut (keyboard) plays keep the game's line.
    private static bool PlayZonePrefix(NMouseCardPlay __instance, ref float __result)
    {
        try
        {
            if (!TouchMode.Enabled || SkipStartCardDrag(__instance))
                return true;
            var viewport = __instance.GetViewport();
            if (viewport == null)
                return true;
            __result = viewport.GetVisibleRect().Size.Y * TouchPlayZoneFraction;
            return false;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch play zone: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    // A card that needs a target goes to the middle of the screen while the arrow is aimed.
    // StS1 touch shows it there at full size, fully on screen; scale StS2's spot the same way.
    private static void CenterCardPostfix(NCardPlay __instance)
    {
        try
        {
            if (!TouchMode.Enabled || __instance is not NMouseCardPlay || __instance.Holder == null)
                return;
            var viewport = __instance.GetViewport();
            if (viewport == null)
                return;
            var size = viewport.GetVisibleRect().Size;
            var height = __instance.Holder.Hitbox.Size.Y * TargetingScale;
            __instance.Holder.SetTargetPosition(new Vector2(size.X * 0.5f, size.Y - height * TargetingBottomFactor));
            __instance.Holder.SetTargetScale(Vector2.One * TargetingScale);
            HideTips(__instance.Holder); // StS1 hides card tips once the card is being aimed
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch targeting card: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // The play ended (played or put back): take down the inspected card's tips.
    private static void CleanupPrefix(NCardPlay __instance)
    {
        try
        {
            if (__instance.Holder != null && GodotObject.IsInstanceValid(__instance.Holder))
                HideTips(__instance.Holder);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card tips: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void HideTips(Control holder)
    {
        if (!_tipsShown)
            return;
        _tipsShown = false;
        NHoverTipSet.Remove(holder);
    }

    // Puts the selected card back in the hand (the Cancel button and Android Back).
    internal static void CancelCurrent(string why)
    {
        var play = Current;
        if (play == null)
            return;
        play.CancelPlayCard();
        PatchHelper.Log("Card play cancelled: " + why);
    }

    // A card was picked up: the touch that did it started on the card.
    private static void StartPostfix(NMouseCardPlay __instance)
    {
        if (!TouchMode.Enabled)
            return;
        _current = __instance;
        _inspecting = false;
        _scaledUp = false;
        _tipsShown = false;
        _pressOnCard = true;
        _pressPos = __instance.GetViewport()?.GetMousePosition() ?? Vector2.Zero;
    }

    // Touches while a card is selected. Runs before the game's own handling, so it can use up a
    // touch (return false) that should only cancel or switch cards.
    private static bool InputPrefix(NMouseCardPlay __instance, InputEvent inputEvent)
    {
        try
        {
            if (!TouchMode.Enabled
                || inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } button
                || !IsLive(__instance))
                return true;
            var viewport = __instance.GetViewport();
            if (viewport == null)
                return true;
            var height = viewport.GetVisibleRect().Size.Y;
            return button.IsPressed()
                ? OnPress(__instance, viewport, button.Position, height)
                : OnRelease(__instance, viewport, button.Position, height);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card input: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    private static bool OnPress(NMouseCardPlay play, Viewport viewport, Vector2 pos, float height)
    {
        _pressPos = pos;
        _pressOnCard = _inspecting && play.Holder != null && play.Holder.Hitbox.GetGlobalRect().HasPoint(pos);
        if (_pressOnCard || pos.Y < height * HandZoneFraction || PhoneControls.IsOverCancelButton(pos))
            return true; // on the card (may become a drag), the play area (game decides), or Cancel
        // The hand: another card switches to it, anywhere else puts this one back.
        var other = HolderAt(play, pos);
        play.CancelPlayCard();
        viewport.SetInputAsHandled();
        if (other != null && play.GetParent() is NPlayerHand hand)
        {
            SelectNextFrame(hand, other);
            PatchHelper.Log("Card play switched: tapped another card");
        }
        else
        {
            PatchHelper.Log("Card play cancelled: tapped the hand");
        }
        return false;
    }

    private static bool OnRelease(NMouseCardPlay play, Viewport viewport, Vector2 pos, float height)
    {
        var tap = pos.DistanceTo(_pressPos) < height * TapSlopFraction;
        if (!(tap && _pressOnCard))
            return true; // a drag, or a tap in the play area: InputPostfix and the game decide
        if (_inspecting)
        {
            // Tapped the inspected card again: put it back.
            play.CancelPlayCard();
            viewport.SetInputAsHandled();
            PatchHelper.Log("Card play cancelled: tapped the card again");
            return false;
        }
        _inspecting = true; // first tap on a card: inspect it (InputPostfix leaves it selected)
        return true;
    }

    // After the game has seen a release: a drag that ended below the play area keeps the card
    // selected for inspecting, unless it ended in the bottom cancel zone.
    private static void InputPostfix(NMouseCardPlay __instance, InputEvent inputEvent)
    {
        try
        {
            if (!TouchMode.Enabled
                || inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } release
                || !release.IsReleased()
                || !IsLive(__instance)
                || _inspecting && _pressOnCard && release.Position.DistanceTo(_pressPos) < 1f
                || IsCardInPlayZone == null
                || (bool)IsCardInPlayZone.Invoke(__instance, null))
                return;
            var height = __instance.GetViewport()?.GetVisibleRect().Size.Y ?? 0f;
            if (release.Position.Y > height * CancelZoneFraction)
            {
                __instance.CancelPlayCard();
                PatchHelper.Log("Card play cancelled: let go in the cancel zone");
            }
            else
            {
                _inspecting = true;
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card release: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // The hand card under a touch, other than the selected one (the top-most if they overlap).
    private static NHandCardHolder HolderAt(NMouseCardPlay play, Vector2 pos)
    {
        if (play.GetParent() is not NPlayerHand hand)
            return null;
        NHandCardHolder found = null;
        foreach (var holder in hand.ActiveHolders)
        {
            if (holder != play.Holder && GodotObject.IsInstanceValid(holder)
                && holder.Hitbox.GetGlobalRect().HasPoint(pos))
                found = holder; // later holders are drawn on top
        }
        return found;
    }

    // The hand ignores presses until the cancelled play has gone (end of this frame), so the
    // other card is picked up on the next frame, the same way a press on it would.
    private static void SelectNextFrame(NPlayerHand hand, NHandCardHolder holder)
    {
        var tree = hand.GetTree();
        if (tree == null || OnHolderPressed == null)
            return;
        Action once = null;
        once = () =>
        {
            tree.ProcessFrame -= once;
            try
            {
                if (GodotObject.IsInstanceValid(hand) && GodotObject.IsInstanceValid(holder) && !hand.InCardPlay)
                    OnHolderPressed.Invoke(hand, new object[] { holder });
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"Touch card switch: {ex.GetType().Name}: {ex.Message}");
            }
        };
        tree.ProcessFrame += once;
    }

    private static void LerpPrefix() => _followingFinger = TouchMode.Enabled;

    private static void LerpPostfix() => _followingFinger = false;

    // Where the selected card is drawn while the game moves it to the finger each frame:
    // a quarter screen above the finger while dragging, or the inspect spot (low on the screen,
    // upright, with its keyword tips, like StS1) while the finger is up. The game checks its
    // zones with the finger's position, not the card's.
    private static void SetTargetPositionPrefix(NHandCardHolder __instance, ref Vector2 position)
    {
        if (!_followingFinger)
            return;
        try
        {
            var viewport = __instance.GetViewport();
            if (viewport == null)
                return;
            var size = viewport.GetVisibleRect().Size;
            var inspect = _inspecting && !Input.IsMouseButtonPressed(MouseButton.Left);
            if (inspect != _scaledUp)
            {
                // Inspect size (InspectScale x the dragged size), back when the finger goes down.
                if (inspect)
                    _dragScale = __instance.Scale;
                __instance.SetTargetScale(inspect ? _dragScale * InspectScale : _dragScale);
                _scaledUp = inspect;
            }
            if (inspect)
            {
                // Sit on the bottom of the screen at the tapped x, kept fully on screen.
                var cardSize = __instance.Hitbox.Size * _dragScale * InspectScale;
                var half = Mathf.Min(cardSize.X * 0.5f, size.X * 0.5f);
                position = new Vector2(Mathf.Clamp(position.X, half, size.X - half),
                    size.Y - cardSize.Y * InspectBottomFactor);
                // StS1 keeps the card's tips up while it is held below the play area; show them
                // once the card has settled, so they line up with it.
                if (!_tipsShown && __instance.Position.DistanceTo(position) < 24f && CreateHoverTips != null)
                {
                    CreateHoverTips.Invoke(__instance, null);
                    _tipsShown = true;
                }
            }
            else
            {
                position.Y -= size.Y * CardAboveFingerFraction;
                // Tips are placed once beside the card and don't follow a drag; take them down.
                HideTips(__instance);
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card position: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
