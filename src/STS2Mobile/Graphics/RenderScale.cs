using System;
using System.IO;
using Godot;

namespace STS2Mobile.Graphics;

// Render resolution scale: the game draws into a smaller image that is stretched to the screen.
// Fewer pixels per frame is the biggest performance lever on phones, at the cost of a softer
// picture. Ported from JesseChagas/StS2-Mobile (MobileRenderScale, MIT).
//
// How: the window's own viewport keeps its logical size, so the UI layout and touch input are
// unchanged. Only its render target shrinks (with the canvas transform scaled to match), and a
// second, full-size viewport presents that texture to the screen with linear filtering.
internal sealed partial class RenderScale : Node
{
    internal const int MinPercent = PerformanceMath.MinRenderPercent;
    internal const int MaxPercent = PerformanceMath.MaxRenderPercent;
    private const string PreferenceFile = "spirelink_render_scale.txt";

    private static RenderScale _current;
    private static int _percent = MaxPercent;
    private static bool _loaded;

    internal static event Action Changed;

    private Window _window;
    private Rid _presenter, _canvas, _item;
    private Texture2D _texture;
    private Vector2I _lastOutput;
    private bool _active;

    internal static int Percent
    {
        get
        {
            Load();
            return _percent;
        }
    }

    // The size actually rendered, for the performance overlay.
    internal static Vector2I RenderSize { get; private set; }

    private static string PreferencePath => ProjectSettings.GlobalizePath("user://" + PreferenceFile);

    private static int Clamp(int value) => PerformanceMath.ClampRenderPercent(value);

    private static void Load()
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            if (File.Exists(PreferencePath) && int.TryParse(File.ReadAllText(PreferencePath).Trim(), out var saved))
                _percent = Clamp(saved);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Render scale preference unreadable: " + e.GetType().Name);
        }
    }

    // Called once the game is running; adds the node that resizes every frame.
    internal static void Attach(Window root)
    {
        if (GodotObject.IsInstanceValid(_current) || root == null)
            return;
        _current = new RenderScale { Name = "SpirelinkRenderScale", _window = root };
        _current.Ready += _current.OnReady;
        _current.TreeExiting += _current.OnExit;
        root.CallDeferred(Node.MethodName.AddChild, _current);
    }

    internal static void SetPercent(int value)
    {
        _percent = Clamp(value);
        _loaded = true;
        try
        {
            // All-or-nothing (no fsync: this can run on every slider step).
            STS2Mobile.Launcher.AtomicFileWriter.WriteAllText(PreferencePath, _percent.ToString(), durable: false);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[Graphics] Render scale preference not saved: " + e.GetType().Name);
        }
        // Back to full size: undo the extra viewport right away instead of on the next frame.
        if (GodotObject.IsInstanceValid(_current) && _percent >= MaxPercent)
            _current.Restore();
        Changed?.Invoke();
    }

    private void OnReady()
    {
        PatchHelper.Log("[Graphics] Render scale ready");
        Load();
        RenderSize = _window.Size;
        RenderingServer.FramePreDraw += BeforeFrame;
    }

    private void BeforeFrame()
    {
        if (_percent >= MaxPercent || !GodotObject.IsInstanceValid(_window) || _window.Size.X < 2 || _window.Size.Y < 2)
            return;
        var output = _window.Size;
        var scale = _percent / 100f;
        var size = new Vector2I(Math.Max(2, (int)Math.Round(output.X * scale)), Math.Max(2, (int)Math.Round(output.Y * scale)));

        // First scaled frame: create the full-size presenter viewport that draws the small image.
        if (!_active)
        {
            _texture = _window.GetTexture();
            _presenter = RenderingServer.ViewportCreate();
            _canvas = RenderingServer.CanvasCreate();
            _item = RenderingServer.CanvasItemCreate();
            RenderingServer.CanvasItemSetParent(_item, _canvas);
            RenderingServer.ViewportAttachCanvas(_presenter, _canvas);
            RenderingServer.CanvasItemSetDefaultTextureFilter(_item, RenderingServer.CanvasItemTextureFilter.Linear);
            RenderingServer.ViewportSetUpdateMode(_presenter, RenderingServer.ViewportUpdateMode.Always);
            RenderingServer.ViewportSetActive(_presenter, true);
            // The game's viewport renders first, then the presenter reads its texture.
            RenderingServer.ViewportSetParentViewport(_window.GetViewportRid(), _presenter);
            _active = true;
        }

        // The game's viewport: off screen, smaller, with its drawing scaled to fit.
        var root = _window.GetViewportRid();
        RenderingServer.ViewportSetRenderDirectToScreen(root, false);
        RenderingServer.ViewportAttachToScreen(root, new Rect2(), -1);
        RenderingServer.ViewportSetUpdateMode(root, RenderingServer.ViewportUpdateMode.Always);
        RenderingServer.ViewportSetSize(root, size.X, size.Y);
        RenderingServer.ViewportSetGlobalCanvasTransform(root, _window.GetFinalTransform().Scaled(new Vector2(scale, scale)));

        // The presenter: full screen, one rectangle showing the game's texture.
        if (_lastOutput != output)
        {
            RenderingServer.ViewportSetSize(_presenter, output.X, output.Y);
            RenderingServer.ViewportAttachToScreen(_presenter, new Rect2(Vector2.Zero, output), _window.GetWindowId());
            RenderingServer.CanvasItemClear(_item);
            RenderingServer.CanvasItemAddTextureRect(_item, new Rect2(Vector2.Zero, output), _texture.GetRid());
            _lastOutput = output;
        }
        if (RenderSize != size)
            PatchHelper.Log($"[Graphics] Render scale {_percent}%: {size.X}x{size.Y} on a {output.X}x{output.Y} screen");
        RenderSize = size;
    }

    // Puts the game's viewport back on screen at full size and frees the presenter.
    private void Restore()
    {
        if (!_active)
            return;
        var root = _window.GetViewportRid();
        RenderingServer.ViewportAttachToScreen(_presenter, new Rect2(), -1);
        RenderingServer.ViewportSetActive(_presenter, false);
        RenderingServer.ViewportSetParentViewport(root, new Rid());
        RenderingServer.ViewportSetSize(root, _window.Size.X, _window.Size.Y);
        RenderingServer.ViewportSetGlobalCanvasTransform(root, _window.GetFinalTransform());
        RenderingServer.ViewportAttachToScreen(root, new Rect2(Vector2.Zero, _window.Size), _window.GetWindowId());
        RenderingServer.FreeRid(_item);
        RenderingServer.FreeRid(_canvas);
        RenderingServer.FreeRid(_presenter);
        _active = false;
        _lastOutput = Vector2I.Zero;
        _texture = null;
        RenderSize = _window.Size;
        PatchHelper.Log("[Graphics] Render scale 100%: full resolution");
    }

    private void OnExit()
    {
        RenderingServer.FramePreDraw -= BeforeFrame;
        Restore();
        if (ReferenceEquals(_current, this))
            _current = null;
    }
}
