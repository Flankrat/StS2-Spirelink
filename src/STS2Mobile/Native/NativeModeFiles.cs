using System;
using System.IO;
using Mono.Cecil;

namespace STS2Mobile.Native;

// Where native mode keeps its files, all under the app's user data folder:
//   native/enabled                the player turned native mode on (Settings > Graphics)
//   native/capture.request        the next game start should bake its patches (a JIT start)
//   native/capture/sts2.dll       the baked game assembly (input to the AOT compiler)
//   native/capture/manifest.json  what was baked
//   native/capture.done           written last: the capture is complete
//   native/build/                 the compiler's work folder (.s and .o, deleted as it goes)
//   native/build.log              output of the last build
//   aot/sts2.dll + sts2.dll.so    the active pair: baked assembly and its native code. The engine
//   aot/manifest.json             loads this pair instead of the normal sts2.dll when both exist.
internal sealed class NativeModeFiles
{
    internal NativeModeFiles(string dataDir)
    {
        Root = Path.Combine(dataDir, "native");
        Image = Path.Combine(dataDir, "aot");
    }

    internal string Root { get; }
    internal string EnabledFlag => Path.Combine(Root, "enabled");
    internal string CaptureRequest => Path.Combine(Root, "capture.request");
    internal string CaptureDirectory => Path.Combine(Root, "capture");
    internal string CaptureAssembly => Path.Combine(CaptureDirectory, "sts2.dll");
    internal string CaptureManifest => Path.Combine(CaptureDirectory, "manifest.json");
    internal string CaptureDone => Path.Combine(Root, "capture.done");
    internal string BuildDirectory => Path.Combine(Root, "build");
    internal string BuildLog => Path.Combine(Root, "build.log");
    // A native run met a patch that isn't compiled in: the image and its capture are replaced.
    internal string ImageStale => Path.Combine(Root, "image.stale");
    // Holds capture.done's text when building that capture failed: not retried every start.
    internal string BuildFailed => Path.Combine(Root, "build.failed");

    internal bool BuildFailedForCurrentCapture =>
        File.Exists(BuildFailed) && File.Exists(CaptureDone) && File.ReadAllText(BuildFailed) == File.ReadAllText(CaptureDone);

    internal string Image { get; }
    internal string ImageStaging => Image + ".new";
    internal string ImageAssembly => Path.Combine(Image, "sts2.dll");
    internal string ImageCode => Path.Combine(Image, "sts2.dll.so");
    internal string ImageManifest => Path.Combine(Image, "manifest.json");

    internal bool Enabled => File.Exists(EnabledFlag);

    internal void SetEnabled(bool on)
    {
        Directory.CreateDirectory(Root);
        if (on)
            File.WriteAllText(EnabledFlag, "1");
        else
            File.Delete(EnabledFlag);
    }

    internal bool ImageComplete => File.Exists(ImageAssembly) && File.Exists(ImageCode) && File.Exists(ImageManifest);

    // A finished capture that still matches the installed game and this Spirelink build.
    internal bool CaptureMatches(string sourceMvid) =>
        File.Exists(CaptureDone) && File.Exists(CaptureAssembly) && File.Exists(CaptureManifest)
        && NativeImageManifest.Read(CaptureManifest).MatchesCurrentBuild(sourceMvid);

    internal void RemoveImage()
    {
        if (Directory.Exists(Image))
            Directory.Delete(Image, recursive: true);
    }

    internal void RemoveCapture()
    {
        File.Delete(CaptureDone);
        File.Delete(CaptureRequest);
        File.Delete(BuildFailed);
        if (Directory.Exists(CaptureDirectory))
            Directory.Delete(CaptureDirectory, recursive: true);
    }

    // An assembly's MVID, read without loading it.
    internal static string ReadMvid(string assemblyPath)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
        return module.Mvid.ToString("N");
    }
}
