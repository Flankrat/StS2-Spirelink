using Godot;

namespace STS2Mobile.Launcher;

// Keep the bridge/frame pump alive while blocking touch, keyboard, and shortcuts.
internal sealed partial class LauncherPreparationOverlay : CanvasLayer
{
    private SceneTree _tree;
    private bool _quitOnGoBack;
    internal Label Message { get; set; }

    // Events, not _EnterTree/_ExitTree/_Input overrides: this assembly has no Godot source
    // generators, so Godot never calls overrides on its node classes (found on a phone, Dec 7
    // 2026). Touches are blocked by the full-screen shade (MouseFilter.Stop) and focus is released
    // when the overlay opens (LauncherView.LockPreparationInteraction), so no _Input is needed.
    internal LauncherPreparationOverlay()
    {
        TreeEntered += OnEnter;
        TreeExiting += OnExit;
    }

    // While preparing, the Back key must not quit the app halfway through.
    private void OnEnter()
    {
        _tree = GetTree();
        _quitOnGoBack = _tree.QuitOnGoBack;
        _tree.QuitOnGoBack = false;
    }

    private void OnExit()
    {
        if (GodotObject.IsInstanceValid(_tree))
            _tree.QuitOnGoBack = _quitOnGoBack;
    }

    internal void Release()
    {
        if (!GodotObject.IsInstanceValid(this)) return;
        SetProcessInput(false);
        Hide();
        QueueFree();
    }
}
