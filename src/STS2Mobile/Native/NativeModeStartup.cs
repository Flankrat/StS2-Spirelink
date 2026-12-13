using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Native (AOT) mode around Spirelink's startup patching, in the game process (file layout: see
// NativeModeFiles). One of three things happens:
//  - baked assemblies were loaded (native run): skip detours for patches compiled into them;
//  - a capture was requested (JIT run): bake every patch into copies of the native-mode
//    assemblies (sts2, GodotSharp), then compile them in the background for the next start;
//  - a finished capture is waiting for its native image (e.g. the app was closed mid-build):
//    build it in the background.
internal static class NativeModeStartup
{
    private static bool _capturing;

    // Runs before any Harmony patch is applied.
    internal static void BeforePatches(string dataDir)
    {
        try
        {
            var files = new NativeModeFiles(dataDir);
            NativeLog.Write($"[Native] startup check: enabled={files.Enabled} image={files.ImageComplete} "
                + $"captureRequest={File.Exists(files.CaptureRequest)}");
            var publish = Path.GetDirectoryName(GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir))!;

            // A start from the "Unofficial" icon reaches this point before the launcher's image
            // check (NativeImageActivation runs later, in the launch readiness check), so the
            // image is checked here, before sts2 is loaded. Old baked game code must never run
            // against a newer game: if the installed sts2 isn't the one the image was made
            // from, its native copy is removed now, while nothing has loaded it.
            if (files.ImageComplete && !files.ImageMatches(publish))
                DropImageOfChangedGame(files, publish);

            // The engine loads a native pair whenever both files exist, so GodotSharp is running
            // from the image exactly when its pair is still there.
            if (!files.ImageComplete
                && File.Exists(files.ImageAssembly("GodotSharp"))
                && File.Exists(files.ImageCode("GodotSharp")))
            {
                // Only GodotSharp's native copy is left; Godot loaded it while booting. Keep its
                // compiled-in patches from being applied a second time. sts2 runs on JIT, and the
                // launcher removes the rest of the image and asks the next start to capture
                // (this one can't: GodotSharp's patches are compiled in, not applied).
                var godotSharp = files.ImageManifest("GodotSharp");
                if (File.Exists(godotSharp))
                    NativeImagePatches.EnableBakedSkip(new[] { NativeImageManifest.Read(godotSharp) }, NativeLog.Write);
                NativeLog.Write("[Native] the game changed since the native image was built; this start runs the game on JIT, and the image is rebuilt over the next starts.");
                return;
            }

            if (files.ImageComplete)
            {
                // Load the assemblies now, by name (the engine's load hook picks the native copy
                // when there is one); the game assembly may not be loaded yet this early.
                foreach (var name in NativeModeFiles.Assemblies)
                    System.Reflection.Assembly.Load(new System.Reflection.AssemblyName(name));
                // Every manifest, the plain ones too: a patch on a method of a plain assembly
                // isn't compiled in either, so that assembly is left out of the next image.
                var manifests = files.ImageAssemblyNames.Select(name => NativeImageManifest.Read(files.ImageManifest(name))).ToList();
                var plain = new HashSet<string>(manifests.Where(m => m.Plain).Select(m => m.AssemblyName), StringComparer.Ordinal);
                NativeImagePatches.EnableBakedSkip(manifests, NativeLog.Write, assembly =>
                {
                    if (plain.Contains(assembly))
                        files.AddPlainExcluded(assembly);
                    TryWrite(files.ImageStale, "1");
                });
                if (NativeImagePatches.NativeRun)
                {
                    NativeLog.Write($"[Native] running on the native image ({manifests.Sum(m => m.Baked.Count)} patched methods compiled in).");
                    return;
                }
            }

            // Capture when asked to, and also whenever native mode is on with no image and no
            // finished capture for these assemblies: on an icon start the launcher's request
            // would only be written after this point, so waiting for it would waste a start.
            var captureWanted = File.Exists(files.CaptureRequest)
                || (files.Enabled && !files.ImageComplete && !files.CaptureMatches(publish));
            if (captureWanted)
            {
                NativeImagePatches.StartCapture(publish, NativeModeFiles.Assemblies, NativeLog.Write);
                _capturing = true;
                NativeLog.Write($"[Native] capturing patches into copies of {string.Join(", ", NativeModeFiles.Assemblies)} from {publish}");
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
    // True when it started the native build: the caller then holds the player on the waiting
    // screen (NativeBuildScreen) instead of letting them play on JIT while it compiles.
    internal static bool AtHomeScreen(string dataDir)
    {
        var files = new NativeModeFiles(dataDir);
        if (_capturing)
            WriteCapture(files, dataDir);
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
            {
                NativeImageBuilder.StartInBackground(dataDir, NativeLog.Write);
                return true;
            }
        }
        catch (Exception ex)
        {
            NativeLog.Write($"[Native] could not start the native image build: {ex.Message}");
        }
        return false;
    }

    // The image doesn't match this build or this game. If sts2 itself changed (a game update),
    // remove sts2's native copy so the engine loads the installed sts2 instead. A Spirelink-only
    // change keeps the image for this start: baked code calls the patch methods by name, so it
    // already runs their new code (and Java removes images from older app installs before boot).
    private static void DropImageOfChangedGame(NativeModeFiles files, string publish)
    {
        var manifest = NativeImageManifest.Read(files.ImageManifest("sts2"));
        var installed = NativeModeFiles.ReadMvid(Path.Combine(publish, "sts2.dll"));
        if (string.Equals(manifest.SourceMvid, installed, StringComparison.OrdinalIgnoreCase))
            return;
        File.Delete(files.ImageAssembly("sts2"));
        File.Delete(files.ImageCode("sts2"));
        File.Delete(files.ImageManifest("sts2"));
        NativeLog.Write("[Native] the installed game is newer than the native image; not loading the image's copy of sts2.");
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

    private static void WriteCapture(NativeModeFiles files, string dataDir)
    {
        try
        {
            File.Delete(files.CaptureDone);
            // A fresh folder: the image is built from every manifest in it, so nothing may be
            // left from an older capture.
            if (Directory.Exists(files.CaptureDirectory))
                Directory.Delete(files.CaptureDirectory, recursive: true);
            Directory.CreateDirectory(files.CaptureDirectory);
            var manifests = NativeImagePatches.WriteCapture(files).ToList();
            // Plus the libraries compiled unchanged (.NET's and Spirelink's own).
            try
            {
                var publish = Path.GetDirectoryName(GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir))!;
                manifests.AddRange(NativePlainAssemblies.Capture(files, publish, dataDir, NativeLog.Write));
            }
            catch (Exception ex)
            {
                NativeLog.Write($"[Native] plain assemblies not captured (the game's own code is still compiled): {ex.Message}");
            }
            // capture.done last: a capture interrupted before this line is never used.
            File.WriteAllText(files.CaptureDone, string.Join(",", manifests.Select(m => m.PatchedMvid)));
            File.Delete(files.CaptureRequest);
            foreach (var manifest in manifests.Where(m => !m.Plain))
            {
                NativeLog.Write($"[Native] {manifest.AssemblyName}: baked {manifest.Baked.Count} patched methods ({manifest.Skipped.Count} not bakeable) into {files.CaptureDirectory}");
                foreach (var skipped in manifest.Skipped.Take(20))
                    NativeLog.Write($"[Native]   not baked: {skipped}");
            }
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
