using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;

namespace STS2Mobile.Patches;

// Touch clean-up, the way StS1's touch mode does it (InputHelper.moveCursorToNeutralPosition).
// Godot drives the game's mouse from the finger, and when the finger lifts the "mouse" stays where it
// was. So after a card is played or put back, whatever sits under that spot stays hovered: a hand
// card stays lifted, a creature stays highlighted, its tip box stays open. StS1 parks its cursor
// away after every card play or cancel; this does the same by moving the mouse off the screen,
// which makes Godot send "mouse left" to the hovered control so the game's own unhover code runs.
//
// It only does this after a card play ends (and after End Turn), not after every tap: a tap on a
// relic, power or intent should keep showing its tip until the next tap, because that tap is how a
// phone reads tips. It never moves the mouse while a card is selected (the card follows the mouse)
// or while a finger is down (a drag or a scroll).
//
// Also hides the End Turn button's hover tip on touch: it only names the keyboard key for End Turn,
// and StS1 hides the same tip on touch screens.
internal static class TouchHoverCleanup
{
    // Off-screen spot: outside the viewport, so nothing can be hovered there.
    private static readonly Vector2 Neutral = new(-1000f, -1000f);

    // A clean-up is waiting for the finger to lift and the frame to settle.
    private static bool _pending;
    // Frames in a row with no finger down and no selected card (waits 2, so a tap that selects
    // a new card on release is seen first).
    private static int _quietFrames;
    private static bool _hooked;

    internal static void Apply(Harmony harmony)
    {
        // NCardPlay.Cleanup runs once when any card play ends: played (true) or put back (false)
        PatchHelper.Patch(harmony, typeof(NCardPlay), "Cleanup",
            postfix: PatchHelper.Method(typeof(TouchHoverCleanup), nameof(CardPlayEndedPostfix)));
        PatchHelper.Patch(harmony, typeof(NEndTurnButton), "OnRelease",
            postfix: PatchHelper.Method(typeof(TouchHoverCleanup), nameof(EndTurnReleasedPostfix)));
        PatchHelper.Patch(harmony, typeof(NEndTurnButton), "OnFocus",
            postfix: PatchHelper.Method(typeof(TouchHoverCleanup), nameof(EndTurnFocusPostfix)));
    }

    private static void CardPlayEndedPostfix(NCardPlay __instance)
    {
        // only the mouse (touch) card play; a controller play doesn't use the mouse
        if (__instance is NMouseCardPlay)
            Request();
    }

    private static void EndTurnReleasedPostfix() => Request();

    // The End Turn tip is a mouse hover tip that names the keyboard hotkey; remove it on touch.
    private static void EndTurnFocusPostfix(NEndTurnButton __instance)
    {
        try
        {
            if (OperatingSystem.IsAndroid() && !UsingController())
                NHoverTipSet.Remove(__instance);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch hover clean-up (end turn tip): {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Asks for the mouse to be parked once the finger is up and no card is selected.
    private static void Request()
    {
        try
        {
            if (!OperatingSystem.IsAndroid())
                return;
            _pending = true;
            _quietFrames = 0;
            if (_hooked || Engine.GetMainLoop() is not SceneTree tree)
                return;
            // runs every frame on the game thread (our own _Process overrides never run here)
            tree.ProcessFrame += OnFrame;
            _hooked = true;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Touch hover clean-up (request): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void OnFrame()
    {
        if (!_pending)
            return;
        try
        {
            // a new card was selected (e.g. the tap that put one card back picked another): that
            // play's own end will ask again
            if (TouchInputPatches.Current != null)
            {
                _pending = false;
                return;
            }
            // finger still down (drag, scroll, or holding after a drag-cancel): wait for the lift
            if (Input.IsMouseButtonPressed(MouseButton.Left) || UsingController())
            {
                _quietFrames = 0;
                return;
            }
            if (++_quietFrames < 2)
                return;
            _pending = false;
            Park();
        }
        catch (Exception ex)
        {
            _pending = false;
            PatchHelper.Log($"Touch hover clean-up: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Moves the game's mouse off the screen. Godot then sends "mouse exited" to whatever was hovered.
    private static void Park()
    {
        var motion = new InputEventMouseMotion
        {
            Position = Neutral,
            GlobalPosition = Neutral,
            ButtonMask = 0,
        };
        Input.ParseInputEvent(motion);
    }

    // With a gamepad the game navigates by focus; a mouse event would switch it back to mouse mode.
    private static bool UsingController()
        => NControllerManager.Instance?.IsUsingDirectionalNavigation == true;
}
