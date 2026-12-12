using System;
using System.IO;
using System.Linq;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Native (AOT) mode around Spirelink's startup patching. Files under <user data>/native:
//   capture.request        the launcher asks this launch to bake the patches (a JIT launch)
//   capture/sts2.dll       the baked game assembly this launch wrote (input to the AOT compiler)
//   capture/manifest.json  what was baked (NativeImageManifest)
//   capture.done           written last, so the launcher knows the capture is complete
//   active/manifest.json   present when the launcher installed a baked assembly + native image
internal static class NativeModeStartup
{
    private const string GameAssemblyName = "sts2";
    private static bool _capturing;

    internal static string RootPath(string dataDir) => Path.Combine(dataDir, "native");

    // Runs before any Harmony patch is applied.
    internal static void BeforePatches(string dataDir)
    {
        try
        {
            var root = RootPath(dataDir);
            var activeManifest = Path.Combine(root, "active", "manifest.json");
            var game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == GameAssemblyName);
            if (File.Exists(activeManifest) && game is not null)
            {
                // Native run: the loaded game assembly should be the baked one.
                NativeImagePatches.EnableBakedSkip(NativeImageManifest.Read(activeManifest), game.ManifestModule.ModuleVersionId, PatchHelper.Log);
                PatchHelper.Log("[Native] native image active; compiled-in patches skip their runtime detours.");
                return;
            }

            if (File.Exists(Path.Combine(root, "capture.request")))
            {
                var source = GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir);
                NativeImagePatches.StartCapture(source, PatchHelper.Log);
                _capturing = true;
                PatchHelper.Log($"[Native] capturing patches into a copy of {source}");
            }
        }
        catch (Exception ex)
        {
            NativeImagePatches.Reset();
            _capturing = false;
            PatchHelper.Log($"[Native] setup failed, continuing without native mode: {ex}");
        }
    }

    // Runs once Spirelink's startup patches are applied: writes the capture, if one is running.
    internal static void AfterPatches(string dataDir)
    {
        if (!_capturing)
            return;
        try
        {
            var root = RootPath(dataDir);
            var output = Path.Combine(root, "capture");
            File.Delete(Path.Combine(root, "capture.done"));
            var manifest = NativeImagePatches.WriteCapture(Path.Combine(output, "sts2.dll"), Path.Combine(output, "manifest.json"));
            File.WriteAllText(Path.Combine(root, "capture.done"), manifest.PatchedMvid);
            File.Delete(Path.Combine(root, "capture.request"));
            PatchHelper.Log($"[Native] baked {manifest.Baked.Count} patched methods ({manifest.Skipped.Count} not bakeable) into {output}");
            foreach (var skipped in manifest.Skipped.Take(20))
                PatchHelper.Log($"[Native]   not baked: {skipped}");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Native] writing the capture failed: {ex}");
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
