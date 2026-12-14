using System;
using System.Threading.Tasks;
using STS2Mobile.Patches;

namespace STS2Mobile.Launcher;

internal static partial class LauncherStartupFlow
{
    private static async Task RunShaderWarmupIfNeededAsync(StartupContext startup)
    {
        if (startup.ShouldSkipShaderWarmup())
        {
            startup.ShowShaderWarmupSkipped();
            return;
        }

        if (!ShaderWarmupScreen.NeedsWarmup())
            return;

        await RunShaderWarmupWithStatusAsync(startup);
    }

    private static async Task RunShaderWarmupWithStatusAsync(StartupContext startup)
    {
        startup.SetPhase(PhaseShaderWarmup, "Warming shaders...");
        PatchHelper.Log("Shader warmup starting");

        await RunShaderWarmupAsync(startup);
        PatchHelper.Log("Shader warmup complete");

        // The warm-up loads every scene in the game before the game's own setup has run. A
        // scene with a C# script sets up its class, and some classes read the game's text tables
        // in their static setup (NDailyRunScreen reads LocManager.Instance), which don't exist
        // yet: that class then stays broken in this process and the game's startup fails with
        // it (TypeInitializationException in AssetSets). A fresh process starts the game clean;
        // the warm-up's work is kept (its marker and the GPU's saved pipelines).
        if (OperatingSystem.IsAndroid())
        {
            if (ShaderWarmupScreen.NeedsWarmup())
                ShaderWarmupScreen.SkipNextCheck(); // cut short: don't warm up again on the restart
            PatchHelper.Log("[ShaderWarmup] restarting into the game with a fresh process");
            startup.SetPhase(PhaseShaderWarmup, "Starting the game...");
            await Task.Delay(300);
            AndroidGodotAppBridge.RestartIntoGame();
            await Task.Delay(System.Threading.Timeout.Infinite); // the process ends here
        }
    }

    private static async Task RunShaderWarmupAsync(StartupContext startup)
    {
        var presentation = startup.ShowShaderWarmup();
        await ShaderWarmupPresentationRun.ExecuteAsync(
            presentation.RunAsync,
            presentation.QueueFree
        );
    }
}
