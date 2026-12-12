using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace STS2Mobile.Patches;

// Touch handling for playing cards (NMouseCardPlay is the game's mouse card play, which a touch
// drives through Godot's emulated mouse). The PC game cancels a selected card with a right click;
// these give a phone the same, the way StS1's official mobile port does it:
//
// - Released below the play zone: the card goes back (the touch drifted down during a swipe).
// - Tap the hand again (the bottom of the screen) while a card is selected: it goes back. Same as
//   StS1 mobile's "tap the card again", and the game's own "press the card's key again".
// - Dragging back down: the game's cancel zone is only the bottom 5% of the screen, which a
//   finger rarely reaches; on a phone it is the whole hand area.
// - Android Back cancels a selected card (GodotApp.setCardSelectionActive, polled by PhoneControls).
// - The selected card sits above the finger instead of under it, so it can be read.
// - PhoneControls shows a "Cancel" button while a card is selected (see Current).
internal static class TouchInputPatches
{
    // Bottom part of the screen that counts as "the hand" (the game's play zone starts at 75%).
    internal const float HandZoneFraction = 0.80f;
    // How far above the finger the selected card is drawn, as a part of the screen height.
    // Same as StS1's mobile port: it holds the dragged card 270 of its 1080 layout units
    // (a quarter of the screen) above the touch point.
    private const float CardAboveFingerFraction = 0.25f;

    private static readonly AccessTools.FieldRef<NMouseCardPlay, bool> HasLeftCancelZone =
        AccessTools.FieldRefAccess<NMouseCardPlay, bool>("_hasLeftCardCancelZoneOnce");

    // The card play running now. Read and written on the game thread only.
    private static NMouseCardPlay _current;
    // Set while NMouseCardPlay.LerpToMouse moves the card to the finger.
    [ThreadStatic]
    private static bool _followingFinger;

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
        PatchHelper.Patch(harmony, type, "IsCardInCancelZone",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(CancelZonePrefix)));
        PatchHelper.Patch(harmony, type, "LerpToMouse",
            prefix: PatchHelper.Method(typeof(TouchInputPatches), nameof(LerpPrefix)),
            postfix: PatchHelper.Method(typeof(TouchInputPatches), nameof(LerpPostfix)));
        var holderType = type.Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Cards.Holders.NHandCardHolder");
        if (holderType != null)
            PatchHelper.Patch(harmony, holderType, "SetTargetPosition",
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

    private static void StartPostfix(NMouseCardPlay __instance)
    {
        if (OperatingSystem.IsAndroid())
            _current = __instance;
    }

    // A new tap on the hand while a card is selected cancels it, and the tap is used up so it
    // doesn't also pick that card (or another) up again in the same touch.
    private static bool InputPrefix(NMouseCardPlay __instance, InputEvent inputEvent)
    {
        try
        {
            if (!OperatingSystem.IsAndroid()
                || inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } press
                || !press.IsPressed()
                || !IsLive(__instance))
                return true;
            var viewport = __instance.GetViewport();
            if (viewport == null || press.Position.Y < viewport.GetVisibleRect().Size.Y * HandZoneFraction)
                return true;
            __instance.CancelPlayCard();
            viewport.SetInputAsHandled();
            PatchHelper.Log("Card play cancelled: tapped the hand again");
            return false;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch card input: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    // Released below the play zone: the touch drifted down during a swipe, so don't play.
    private static void InputPostfix(object __instance, InputEvent inputEvent)
    {
        try
        {
            if (inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left } release
                || !release.IsReleased()
                || !IsLive((NMouseCardPlay)__instance))
                return;
            var isInPlayZone = __instance.GetType().GetMethod("IsCardInPlayZone",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (isInPlayZone == null || (bool)isInPlayZone.Invoke(__instance, null))
                return;
            ((NMouseCardPlay)__instance).CancelPlayCard();
            PatchHelper.Log("Card play cancelled: touch released below play zone");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"MouseCardPlayInputPostfix: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // The game's cancel zone (bottom 5%, once the card has left it), widened to the hand area on
    // a phone so that dragging a card back down to the hand cancels it.
    private static bool CancelZonePrefix(NMouseCardPlay __instance, ref bool __result)
    {
        try
        {
            if (!OperatingSystem.IsAndroid())
                return true;
            var viewport = __instance.GetViewport();
            if (viewport == null)
                return true;
            var threshold = viewport.GetVisibleRect().Size.Y * HandZoneFraction;
            var y = viewport.GetMousePosition().Y;
            ref var hasLeft = ref HasLeftCancelZone(__instance);
            hasLeft |= y <= threshold;
            __result = y > threshold && hasLeft;
            return false;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch cancel zone: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    private static void LerpPrefix() => _followingFinger = OperatingSystem.IsAndroid();

    private static void LerpPostfix() => _followingFinger = false;

    // While the card follows the finger, draw it above the finger so the finger doesn't cover it.
    // The game checks its zones with the finger's position, not the card's, so play and cancel
    // still go by where the finger is.
    private static void SetTargetPositionPrefix(Control __instance, ref Vector2 position)
    {
        if (!_followingFinger)
            return;
        var viewport = __instance.GetViewport();
        if (viewport != null)
            position.Y -= viewport.GetVisibleRect().Size.Y * CardAboveFingerFraction;
    }
}
