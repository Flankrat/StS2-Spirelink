using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// The rest of the managed code the game runs, compiled to native code unchanged ("plain"),
// next to the patched sts2 and GodotSharp: the .NET libraries (System.Private.CoreLib, System.*)
// and Spirelink's own (Harmony, Cecil, the mod itself). Without them all of that is still
// JIT-compiled the first time it runs, which shows up as hitches.
//
// Which assemblies, chosen at capture time (the game's home screen, so the startup code has run):
//  - loaded in the game, from the game's assembly folder (where the engine's load hook, which
//    also picks up <user data>/aot/<name>, finds them);
//  - not the game's own libraries (a byte-for-byte copy of a file in the game's download, like
//    Steamworks): a game update can change those while the image stays, and the engine would
//    keep loading the old copy from the image. Spirelink's files only change with an app update,
//    which removes the whole image anyway;
//  - no Harmony patch on any of their methods: a precompiled caller can inline a method and skip
//    a patch put on it later. A patch that shows up anyway (some are applied only once a screen
//    opens) puts that assembly on the excluded list and the image is rebuilt without it;
//  - not on the excluded list (also: failed to compile once).
internal static class NativePlainAssemblies
{
    internal static List<NativeImageManifest> Capture(NativeModeFiles files, string publish, string dataDir, Action<string> log)
    {
        var excluded = files.ReadPlainExcluded();
        // Patched methods by assembly (a few named in the log, to show why one stays on JIT).
        var patched = HarmonyLib.Harmony.GetAllPatchedMethods()
            .GroupBy(m => m.Module.Assembly.GetName().Name ?? "", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => string.Join(", ", g.Take(3).Select(m => $"{m.DeclaringType?.Name}.{m.Name}")), StringComparer.Ordinal);
        var gameFolder = GameAssemblyFolder(dataDir);
        var manifests = new List<NativeImageManifest>();
        var skipped = new List<string>();

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var assemblyName = assembly.GetName();
            var name = assemblyName.Name;
            if (assembly.IsDynamic || string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(assemblyName.CultureName)
                || NativeModeFiles.Assemblies.Contains(name))
                continue;
            var source = Path.Combine(publish, name + ".dll");
            if (!File.Exists(source))
                continue;
            if (excluded.Contains(name))
            {
                skipped.Add(name + " (excluded earlier)");
                continue;
            }
            if (patched.TryGetValue(name, out var methods))
            {
                skipped.Add($"{name} (patched: {methods})");
                continue;
            }
            if (IsGameLibrary(gameFolder, name, source))
            {
                skipped.Add(name + " (the game's own)");
                continue;
            }

            try
            {
                File.Copy(source, files.CaptureAssembly(name), overwrite: true);
                var mvid = NativeModeFiles.ReadMvid(source);
                var manifest = new NativeImageManifest
                {
                    AssemblyName = name,
                    SourceMvid = mvid,
                    PatchedMvid = mvid,
                    SpirelinkMvid = NativeImageManifest.CurrentSpirelinkMvid,
                    HarmonyMvid = NativeImageManifest.CurrentHarmonyMvid,
                    Plain = true,
                };
                File.WriteAllText(files.CaptureManifest(name), System.Text.Json.JsonSerializer.Serialize(manifest));
                manifests.Add(manifest);
            }
            catch (Exception ex)
            {
                log($"[Native] plain assembly {name} not captured: {ex.Message}");
            }
        }

        log($"[Native] plain assemblies to compile unchanged: {manifests.Count} ({string.Join(", ", manifests.Select(m => m.AssemblyName))}); left on JIT: {string.Join(", ", skipped)}");
        return manifests;
    }

    // The game's own copy of this library, unchanged in the assembly folder.
    private static bool IsGameLibrary(string gameFolder, string name, string source)
    {
        if (gameFolder == null)
            return true; // can't tell: leave it out, to be safe
        var original = Path.Combine(gameFolder, name + ".dll");
        try
        {
            return File.Exists(original) && NativeModeFiles.ReadMvid(original) == NativeModeFiles.ReadMvid(source);
        }
        catch (Exception)
        {
            return true;
        }
    }

    // The folder of the downloaded game's assemblies (data_sts2_windows_x86_64), or null.
    private static string GameAssemblyFolder(string dataDir)
    {
        try
        {
            var branch = Steam.SteamGameBranch.Normalize(NativeModeFiles.ReadBranch(dataDir));
            var gameDirectory = Steam.SteamGameInstallPaths.GameDirectory(dataDir, branch);
            var folder = Path.GetDirectoryName(GameRuntimeSlot.FindSourceAssemblyPath(gameDirectory));
            return Directory.Exists(folder) ? folder : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
