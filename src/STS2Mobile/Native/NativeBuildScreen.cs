using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace STS2Mobile.Native;

// Shown over the main menu while the native build runs (the first start after an app or game
// update). Playing during the build would run on JIT with the compiler eating the CPU, which is
// exactly the stutter native mode exists to remove, so the player waits here instead, then the
// game restarts straight into native mode. The build itself keeps its foreground service and
// notification (NativeImageBuilder), so it carries on if the player switches apps; the restart
// only happens once they're back, since the screen's loop only runs while the game is shown.
// "Play now" hides the screen and lets the build finish in the background, as before.
internal static class NativeBuildScreen
{
    private const int Layer = 127; // above the game's UI and Spirelink's other boxes (125, 126)
    private const double PollSeconds = 0.25;

    // Latest progress and result from the build's threads, read on the main thread.
    private static string _progressText = "Starting...";
    private static int _done;
    private static int _total = 1;
    private static int _finished; // 0 running, 1 ok, 2 failed
    private static string _failure = "";
    private static int _shown;

    internal static void Show()
    {
        if (Interlocked.Exchange(ref _shown, 1) == 1)
            return;
        NativeImageBuilder.ProgressChanged += (text, done, total) =>
        {
            Volatile.Write(ref _progressText, text);
            Volatile.Write(ref _total, Math.Max(1, total));
            Volatile.Write(ref _done, done);
        };
        NativeImageBuilder.Finished += (ok, message) =>
        {
            Volatile.Write(ref _failure, message ?? "");
            Volatile.Write(ref _finished, ok ? 1 : 2);
        };
        NativeLog.Write("[Native] waiting screen shown while the native build runs.");
        _ = RunAsync();
    }

    private static async Task RunAsync()
    {
        var ui = Build();
        try
        {
            var playNow = false;
            ui.PlayNow.Pressed += () => playNow = true;
            while (!playNow)
            {
                var state = Volatile.Read(ref _finished);
                // The build ended before the events were hooked up: its files tell the result.
                if (state == 0 && !NativeImageBuilder.Running)
                    state = new NativeModeFiles(OS.GetDataDir()).ImageComplete ? 1 : 2;

                if (state == 1)
                {
                    ui.Status.Text = "Done. Restarting the game...";
                    ui.Bar.Value = ui.Bar.MaxValue;
                    NativeLog.Write("[Native] build done; restarting into native mode.");
                    await Wait(0.5);
                    AndroidGodotAppBridge.RestartIntoGame();
                    return;
                }

                if (state == 2)
                {
                    await ShowFailureAsync(ui);
                    break;
                }

                var total = Volatile.Read(ref _total);
                ui.Bar.MaxValue = total;
                ui.Bar.Value = Volatile.Read(ref _done);
                ui.Status.Text = Volatile.Read(ref _progressText);
                await Wait(PollSeconds);
            }

            if (playNow)
                NativeLog.Write("[Native] player chose to play during the build (JIT this start).");
        }
        catch (Exception ex)
        {
            NativeLog.Write($"[Native] waiting screen failed: {ex.Message}");
        }

        ui.Layer.QueueFree();
        // The icon's notice was held back for the restart; there's no restart now, so show it.
        Patches.UnofficialGameOverlay.ShowIfDirectLaunch();
    }

    // Build failed: say so, and let the player go on (the game runs normally on JIT).
    private static async Task ShowFailureAsync(Ui ui)
    {
        ui.Title.Text = "Couldn't optimize the game";
        ui.Status.Text = "The game still runs normally, just without native mode. "
            + "Spirelink tries again after the next update. " + Volatile.Read(ref _failure);
        ui.PlayNow.Text = "Continue";
        var pressed = false;
        ui.PlayNow.Pressed += () => pressed = true;
        while (!pressed)
            await Wait(PollSeconds);
    }

    private sealed class Ui
    {
        internal CanvasLayer Layer;
        internal Label Title;
        internal Label Status;
        internal ProgressBar Bar;
        internal Button PlayNow;
    }

    // Plain Godot controls on their own top layer, sized for the screen (as SteamGuardCodeBox).
    private static Ui Build()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        var scale = Mathf.Max(1f, tree.Root.GetVisibleRect().Size.Y / 720f);
        var ui = new Ui { Layer = new CanvasLayer { Layer = Layer } };

        // Covers the menu and takes every touch, so nothing behind it reacts.
        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.85f), MouseFilter = Control.MouseFilterEnum.Stop };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        ui.Layer.AddChild(dim);

        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dim.AddChild(center);

        var panel = new PanelContainer();
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.10f, 0.12f, 0.16f),
            BorderColor = new Color(0.85f, 0.65f, 0.25f),
        };
        style.SetBorderWidthAll((int)(2 * scale));
        style.SetCornerRadiusAll((int)(8 * scale));
        style.SetContentMarginAll(24 * scale);
        panel.AddThemeStyleboxOverride("panel", style);
        center.AddChild(panel);

        var rows = new VBoxContainer { CustomMinimumSize = new Vector2(520 * scale, 0) };
        rows.AddThemeConstantOverride("separation", (int)(14 * scale));
        panel.AddChild(rows);

        ui.Title = new Label
        {
            Text = "Optimizing the game for your phone",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        ui.Title.AddThemeFontSizeOverride("font_size", (int)(24 * scale));
        rows.AddChild(ui.Title);

        var body = new Label
        {
            Text = "Native mode compiles the game for your phone once after each update. It takes "
                + "about 2 minutes, then the game restarts by itself without the stutters. "
                + "You can switch apps meanwhile; the notification keeps it going.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Modulate = new Color(1, 1, 1, 0.8f),
        };
        body.AddThemeFontSizeOverride("font_size", (int)(17 * scale));
        rows.AddChild(body);

        ui.Bar = new ProgressBar { MinValue = 0, MaxValue = 1, Value = 0, ShowPercentage = false, CustomMinimumSize = new Vector2(0, 18 * scale) };
        rows.AddChild(ui.Bar);

        ui.Status = new Label { Text = "Starting...", AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.7f) };
        ui.Status.AddThemeFontSizeOverride("font_size", (int)(16 * scale));
        rows.AddChild(ui.Status);

        // The way out: play now on JIT (with stutters); the build finishes in the background.
        ui.PlayNow = new Button { Text = "Play now (with stutters)", CustomMinimumSize = new Vector2(0, 56 * scale) };
        ui.PlayNow.AddThemeFontSizeOverride("font_size", (int)(18 * scale));
        rows.AddChild(ui.PlayNow);

        tree.Root.AddChild(ui.Layer);
        return ui;
    }

    private static async Task Wait(double seconds)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        await tree.ToSignal(tree.CreateTimer(seconds), SceneTreeTimer.SignalName.Timeout);
    }
}
