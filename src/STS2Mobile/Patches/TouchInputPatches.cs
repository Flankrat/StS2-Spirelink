using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace STS2Mobile.Patches;

// Touch handling for playing cards, modelled on StS1's touch mode (its AbstractPlayer
// Settings.isTouchScreen branches). NMouseCardPlay is the game's mouse card play, which a touch
// drives through Godot's emulated mouse.
//
// - Tap a card: it is "inspected": shown upright and larger, above the hand, so it can be read.
//   Tap another card in the hand to inspect that one instead. Drag the inspected card up (or
//   tap the play area for a card without a target) to play it.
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
    // Inspected card: centre height (part of the screen) and size compared with a dragged card.
    private const float InspectCenterYFraction = 0.55f;
    private const float InspectScale = 1.25f;
    // A touch that moves less than this (part of the screen height) is a tap, not a drag.
    private const float TapSlopFraction = 0.03f;

    private static readonly MethodInfo OnHolderPressed =
        AccessTools.Method(typeof(NPlayerHand), "OnHolderPressed");
    private static readonly MethodInfo IsCardInPlayZone =
        AccessTools.Method(typeof(NMouseCardPlay), "IsCardInPlayZone");

    // All of these are read and written on the game thread only.
    private static NMouseCardPlay _current;
    private static bool _inspecting;     // the selected card is being inspected (not dragged)
    private static bool _pressOnCard;    // the touch now down started on the selected card
    private static Vector2 _pressPos;    // where that touch started
    private static bool _scaledUp;       // the inspected card has been made larger
    private static Vector2 _dragScale;   // its size while dragged, to go back to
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
        if (!OperatingSystem.IsAndroid())
            return;
        _current = __instance;
        _inspecting = false;
        _scaledUp = false;
        _pressOnCard = true;
        _pressPos = __instance.GetViewport()?.GetMousePosition() ?? Vector2.Zero;
    }

    // Touches while a card is selected. Runs before the game's own handling, so it can use up a
    // touch (return false) that should only cancel or switch cards.
    private static bool InputPrefix(NMouseCardPlay __instance, InputEvent inputEvent)
    {
        try
        {
            if (!OperatingSystem.IsAndroid()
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
            if (!OperatingSystem.IsAndroid()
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

    private static void LerpPrefix() => _followingFinger = OperatingSystem.IsAndroid();

    private static void LerpPostfix() => _followingFinger = false;

    // Where the selected card is drawn while the game moves it to the finger each frame:
    // a quarter screen above the finger while dragging, or the inspect spot (larger) while the
    // finger is up. The game checks its zones with the finger's position, not the card's.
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
            if (inspect)
                position = new Vector2(Mathf.Clamp(position.X, size.X * 0.2f, size.X * 0.8f),
                    size.Y * InspectCenterYFraction);
            else
                position.Y -= size.Y * CardAboveFingerFraction;
            if (inspect != _scaledUp)
            {
                // Grow when inspecting, back to the dragged size when the finger goes down.
                if (inspect)
                    _dragScale = __instance.Scale;
                __instance.SetTargetScale(inspect ? _dragScale * InspectScale : _dragScale);
                _scaledUp = inspect;
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card position: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
