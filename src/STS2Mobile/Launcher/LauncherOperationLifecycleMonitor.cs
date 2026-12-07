using System;
using Godot;

namespace STS2Mobile.Launcher;

internal sealed partial class LauncherOperationLifecycleMonitor : Node
{
    private readonly LauncherOperationLifecycle _lifecycle;
    private readonly LauncherMonotonicDeadline _deadline;
    private readonly Action _stateNotification;
    private Window _root;

    internal LauncherOperationLifecycleMonitor(
        LauncherOperationLifecycle lifecycle,
        LauncherMonotonicDeadline deadline = null,
        Action stateNotification = null
    )
    {
        _lifecycle = lifecycle;
        _deadline = deadline;
        _stateNotification = stateNotification;
        ProcessMode = ProcessModeEnum.Always;
        TreeEntered += OnEnter;
        TreeExiting += OnExit;
    }

    // Signals, not _Notification/_EnterTree/_ExitTree overrides: this assembly has no Godot source
    // generators, so Godot never calls overrides on its node classes (found on a phone, Dec 7
    // 2026; before, the app going to the background was never seen here). On Android the engine
    // sends the root window FOCUS_OUT when the activity pauses and FOCUS_IN when it resumes
    // (OS_Android::main_loop_focusout/focusin, from the render view's onActivityPaused/Resumed),
    // so the root window's focus signals arrive at exactly those moments. The callback then reads
    // the activity's real state from Java (paused/resumed), which decides whether the timeout runs.
    private void OnEnter()
    {
        _root = GetTree().Root;
        _root.FocusExited += OnFocusChanged;
        _root.FocusEntered += OnFocusChanged;
    }

    private void OnExit()
    {
        if (GodotObject.IsInstanceValid(_root))
        {
            _root.FocusExited -= OnFocusChanged;
            _root.FocusEntered -= OnFocusChanged;
        }
        _lifecycle.Destroy();
    }

    private void OnFocusChanged()
    {
        STS2Mobile.PatchHelper.Log("[Launcher] App focus changed during a launch wait; rechecking foreground state");
        if (_stateNotification != null)
        {
            _stateNotification();
            return;
        }
        // No owner callback (startup stages): pause or resume from the activity's own state.
        try
        {
            ObserveApplicationActive(!LauncherHandoffVisibility.Capture().SuspendsHandoffTimeout);
        }
        catch (Exception e)
        {
            STS2Mobile.PatchHelper.Log("[Launcher] Lifecycle state unreadable: " + e.Message);
        }
    }

    internal void ObserveApplicationActive(bool active)
    {
        if (active)
        {
            _deadline?.Resume();
            _lifecycle.Resume();
            return;
        }

        _deadline?.Pause();
        _lifecycle.Pause();
    }
}
