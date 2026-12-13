using System;
using System.IO;

namespace STS2Mobile.Native;

// Runs in the launcher right before the game starts (before sts2.dll is loaded), and decides
// whether the next start uses the native image:
//  - native mode off: the image and any capture are removed, the game runs normally;
//  - the image was made from the installed game by this Spirelink build: keep it (the engine
//    loads it);
//  - otherwise the image is stale (game or app updated) and removed, and unless a matching
//    capture is already waiting to be compiled, this start is asked to capture the patches.
// It never blocks a launch: any problem just means a normal (JIT) start.
internal static class NativeImageActivation
{
    internal static void Prepare(string dataDir, string activeAssemblyPath, Action<string> log)
    {
        var files = new NativeModeFiles(dataDir);
        try
        {
            if (!files.Enabled)
            {
                if (Directory.Exists(files.Image) || Directory.Exists(files.CaptureDirectory))
                    log("[Native] native mode is off; removing the native image.");
                files.RemoveImage();
                files.RemoveSavedBranchImages();
                files.RemoveCapture();
                return;
            }

            // The native-mode assemblies all sit in the active assembly folder.
            var publish = Path.GetDirectoryName(activeAssemblyPath)!;
            if (File.Exists(files.ImageStale))
            {
                // A patch was missing from the image: capture again from scratch.
                log("[Native] the native image is missing patches; capturing and rebuilding.");
                File.Delete(files.ImageStale);
                files.RemoveImage();
                files.RemoveCapture();
            }

            // An image of another Steam branch (the player just switched) is that branch's to keep:
            // Java sets it aside at the next app start (NativeImageGuard.switchBranch) instead of
            // it being deleted here as "out of date".
            if (files.ImageBranch is { } imageBranch && !string.Equals(imageBranch, NativeModeFiles.ReadBranch(dataDir), StringComparison.OrdinalIgnoreCase))
            {
                log($"[Native] the native image is for the {imageBranch} branch; keeping it for that branch.");
                return;
            }

            if (files.ImageComplete)
            {
                if (files.ImageMatches(publish))
                {
                    log("[Native] native image is current; this start uses it.");
                    return;
                }

                log("[Native] native image is out of date (game or Spirelink changed); removing it.");
            }

            files.RemoveImage();
            if (files.CaptureMatches(publish))
            {
                log("[Native] a capture is waiting to be compiled; it is built in the background during this start.");
                return;
            }

            files.RemoveCapture();
            Directory.CreateDirectory(files.Root);
            File.WriteAllText(files.CaptureRequest, "1");
            log("[Native] this start captures the patches; the native image is built in the background after it.");
        }
        catch (Exception ex)
        {
            log($"[Native] native image check failed, starting normally: {ex.Message}");
            try
            {
                files.RemoveImage();
            }
            catch
            {
                // a half-removed image can't be loaded: the engine needs both files
            }
        }
    }
}
