using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace STS2Mobile.Native;

// Where native mode keeps its files, all under the app's user data folder. <name> is each of
// Assemblies (the game's sts2 and Godot's GodotSharp):
//   native/enabled                    the player turned native mode on (Settings > Graphics)
//   native/capture.request            the next game start should bake its patches (a JIT start)
//   native/capture/<name>.dll         a baked assembly (input to the AOT compiler)
//   native/capture/<name>.json        what was baked into it (NativeImageManifest)
//   native/capture.done               written last: the capture is complete
//   native/build/                     the compiler's work folder (.s and .o, deleted as it goes)
//   native/build.log                  output of the last build
//   aot/<name>.dll + <name>.dll.so    an active pair: baked assembly and its native code. The
//   aot/<name>.json                   engine loads this pair instead of the normal <name>.dll.
//   aot/app.stamp, aot/branch.stamp   the app install and the Steam branch the image is for
//   native/branch-images/<branch>/    the other branches' images, swapped in by Java on switching
internal sealed class NativeModeFiles
{
    // The assemblies compiled to native code. Both are loaded from the app's assembly folder.
    internal static readonly IReadOnlyList<string> Assemblies = new[] { "sts2", "GodotSharp" };
    // aot/app.stamp: the app's native library folder when the image was built (see NativeImageGuard.java).
    internal const string AppStampFile = "app.stamp";
    // aot/branch.stamp: the Steam branch whose game the image was built from. Java keeps one
    // image per branch and swaps them when the player switches (NativeImageGuard.switchBranch).
    internal const string BranchStampFile = "branch.stamp";

    // The selected Steam branch, as the launcher stores it (Java: LauncherArtifactLayout).
    internal static string ReadBranch(string dataDir)
    {
        try
        {
            var branch = File.ReadAllText(Path.Combine(dataDir, "game_branch")).Trim();
            return branch.Length == 0 ? "public" : branch;
        }
        catch (Exception)
        {
            return "public";
        }
    }

    // The branch the active image was built for; null when there is no image or no stamp.
    internal string ImageBranch
    {
        get
        {
            try
            {
                var path = Path.Combine(Image, BranchStampFile);
                var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
                return text.Length == 0 ? null : text;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    internal NativeModeFiles(string dataDir)
    {
        Root = Path.Combine(dataDir, "native");
        Image = Path.Combine(dataDir, "aot");
    }

    internal string Root { get; }
    internal string EnabledFlag => Path.Combine(Root, "enabled");
    internal string CaptureRequest => Path.Combine(Root, "capture.request");
    internal string CaptureDirectory => Path.Combine(Root, "capture");
    internal string CaptureAssembly(string name) => Path.Combine(CaptureDirectory, name + ".dll");
    internal string CaptureManifest(string name) => Path.Combine(CaptureDirectory, name + ".json");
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
    internal string ImageAssembly(string name) => Path.Combine(Image, name + ".dll");
    internal string ImageCode(string name) => Path.Combine(Image, name + ".dll.so");
    internal string ImageManifest(string name) => Path.Combine(Image, name + ".json");

    internal bool Enabled => File.Exists(EnabledFlag);

    internal void SetEnabled(bool on)
    {
        Directory.CreateDirectory(Root);
        if (on)
            File.WriteAllText(EnabledFlag, "1");
        else
            File.Delete(EnabledFlag);
    }

    // Every assembly in the image or the capture: the baked Assemblies plus the plain ones
    // (compiled unchanged, see NativePlainAssemblies), one manifest each.
    internal IReadOnlyList<string> ImageAssemblyNames => ManifestNames(Image);
    internal IReadOnlyList<string> CaptureAssemblyNames => ManifestNames(CaptureDirectory);

    private static IReadOnlyList<string> ManifestNames(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n, StringComparer.Ordinal).ToList()
            : Array.Empty<string>();

    internal bool ImageComplete => Assemblies.All(name => File.Exists(ImageManifest(name)))
        && ImageAssemblyNames.All(name => File.Exists(ImageAssembly(name)) && File.Exists(ImageCode(name)));

    // The image was made from the assemblies now in publishDir by this Spirelink build.
    internal bool ImageMatches(string publishDir) =>
        ImageComplete && ImageAssemblyNames.All(name => SourceMatches(publishDir, name, ImageManifest(name)));

    // A finished capture that still matches the assemblies in publishDir and this build.
    internal bool CaptureMatches(string publishDir) =>
        File.Exists(CaptureDone)
        && Assemblies.All(name => File.Exists(CaptureManifest(name)))
        && CaptureAssemblyNames.All(name => File.Exists(CaptureAssembly(name)) && SourceMatches(publishDir, name, CaptureManifest(name)));

    private static bool SourceMatches(string publishDir, string name, string manifest)
    {
        var source = Path.Combine(publishDir, name + ".dll");
        return File.Exists(source) && NativeImageManifest.Read(manifest).MatchesCurrentBuild(ReadMvid(source));
    }

    // Plain assemblies left out of the image: one had a Harmony patch (precompiled callers could
    // inline the patched method and skip the patch) or failed to compile. The first line names
    // the Spirelink build; a new build (whose patches may differ) starts the list over.
    internal string PlainExcludedFile => Path.Combine(Root, "plain.excluded");
    private static string PlainExcludedHeader => "#" + NativeImageManifest.CurrentSpirelinkMvid;

    internal HashSet<string> ReadPlainExcluded()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var lines = File.Exists(PlainExcludedFile) ? File.ReadAllLines(PlainExcludedFile) : Array.Empty<string>();
            if (lines.Length > 0 && lines[0] == PlainExcludedHeader)
                names.UnionWith(lines.Skip(1).Where(l => l.Length > 0));
        }
        catch (Exception)
        {
            // unreadable: nothing excluded, and a patched library is found again
        }
        return names;
    }

    internal void AddPlainExcluded(string name)
    {
        lock (typeof(NativeModeFiles))
        {
            var names = ReadPlainExcluded();
            if (!names.Add(name))
                return;
            Directory.CreateDirectory(Root);
            File.WriteAllLines(PlainExcludedFile, new[] { PlainExcludedHeader }.Concat(names.OrderBy(n => n, StringComparer.Ordinal)));
        }
    }

    internal void RemoveImage()
    {
        if (Directory.Exists(Image))
            Directory.Delete(Image, recursive: true);
    }

    // native/branch-images: the other branches' images, kept by Java (NativeImageGuard.SHELF_DIRECTORY).
    internal string SavedBranchImages => Path.Combine(Root, "branch-images");

    internal void RemoveSavedBranchImages()
    {
        if (Directory.Exists(SavedBranchImages))
            Directory.Delete(SavedBranchImages, recursive: true);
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
