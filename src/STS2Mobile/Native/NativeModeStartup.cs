using System;
using System.IO;
using System.Linq;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Native (AOT) mode around Spirelink's startup patching, in the game process (file layout: see
// NativeModeFiles). One of three things happens:
//  - the baked assembly was loaded (native run): skip detours for patches compiled into it;
//  - a capture was requested (JIT run): bake every patch into a copy of sts2.dll, then compile
//    that copy in the background for the next start;
//  - a finished capture is waiting for its native image (e.g. the app was closed mid-build):
//    build it in the background.
internal static class NativeModeStartup
{
    private const string GameAssemblyName = "sts2";
    private static bool _capturing;

    // Runs before any Harmony patch is applied.
    internal static void BeforePatches(string dataDir)
    {
        try
        {
            var files = new NativeModeFiles(dataDir);
            var loadedGame = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == GameAssemblyName);
            NativeLog.Write($"[Native] startup check: enabled={files.Enabled} image={File.Exists(files.ImageManifest)} "
                + $"captureRequest={File.Exists(files.CaptureRequest)} gameLoaded={(loadedGame is null ? "no" : loadedGame.ManifestModule.ModuleVersionId.ToString("N"))} dir={dataDir}");
            if (File.Exists(files.ImageManifest))
            {
                // Load the game assembly now, by name (the engine's load hook picks the native
                // copy when there is one); it may not be loaded yet this early.
                var game = System.Reflection.Assembly.Load(new System.Reflection.AssemblyName(GameAssemblyName));
                var manifest = NativeImageManifest.Read(files.ImageManifest);
                NativeLog.Write($"[Native] native image present; loaded {GameAssemblyName} mvid={game.ManifestModule.ModuleVersionId:N}, image mvid={manifest.PatchedMvid}");
                if (string.Equals(manifest.PatchedMvid, game.ManifestModule.ModuleVersionId.ToString("N"), StringComparison.OrdinalIgnoreCase))
                {
                    NativeImagePatches.EnableBakedSkip(manifest, game.ManifestModule.ModuleVersionId, NativeLog.Write,
                        () => TryWrite(files.ImageStale, "1"));
                    NativeLog.Write($"[Native] running on the native image ({manifest.Baked.Count} patched methods compiled in).");
                    return;
                }
            }

            if (File.Exists(files.CaptureRequest))
            {
                var source = GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir);
                NativeImagePatches.StartCapture(source, NativeLog.Write);
                _capturing = true;
                NativeLog.Write($"[Native] capturing patches into a copy of {source}");
            }
        }
        catch (Exception ex)
        {
            NativeImagePatches.Reset();
            _capturing = false;
            NativeLog.Write($"[Native] setup failed, continuing without native mode: {ex}");
        }
    }

    // Runs when the game's home screen is ready. Not right after the startup patch
    // orchestration: some patches are only applied once the game itself starts (settings,
    // multiplayer screens), and a capture without them would leave those callers unpatched.
    internal static void AtHomeScreen(string dataDir)
    {
        var files = new NativeModeFiles(dataDir);
        if (_capturing)
            WriteCapture(files);
        // One summary line, a little later: during startup the phone's log quota drops lines.
        if (files.Enabled)
        {
            var nativeRun = NativeImagePatches.NativeRun;
            System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ =>
                NativeLog.Write(nativeRun
                    ? $"[Native] summary: ran on the native image; {NativeImagePatches.SkippedDetours} detours skipped (compiled in), {NativeImagePatches.StaleDetours} patches missing from the image."
                    : "[Native] summary: this start ran without the native image (JIT)."));
        }
        try
        {
            if (files.Enabled && File.Exists(files.CaptureDone) && !files.ImageComplete && !files.BuildFailedForCurrentCapture)
                NativeImageBuilder.StartInBackground(dataDir, NativeLog.Write);
        }
        catch (Exception ex)
        {
            NativeLog.Write($"[Native] could not start the native image build: {ex.Message}");
        }
    }

    private static void TryWrite(string path, string text)
    {
        try
        {
            File.WriteAllText(path, text);
        }
        catch
        {
            // best effort: the STALE log line still says what happened
        }
    }

    private static void WriteCapture(NativeModeFiles files)
    {
        try
        {
            File.Delete(files.CaptureDone);
            var manifest = NativeImagePatches.WriteCapture(files.CaptureAssembly, files.CaptureManifest);
            // capture.done last: a capture interrupted before this line is never used.
            File.WriteAllText(files.CaptureDone, manifest.PatchedMvid);
            File.Delete(files.CaptureRequest);
            NativeLog.Write($"[Native] baked {manifest.Baked.Count} patched methods ({manifest.Skipped.Count} not bakeable) into {files.CaptureDirectory}");
            foreach (var skipped in manifest.Skipped.Take(20))
                NativeLog.Write($"[Native]   not baked: {skipped}");
        }
        catch (Exception ex)
        {
            NativeLog.Write($"[Native] writing the capture failed: {ex}");
        }
        finally
        {
            // Capturing stops here: later patches would be missing from the image anyway, and
            // the native run reports any such method as stale.
            NativeImagePatches.Reset();
            _capturing = false;
        }
    }
}
