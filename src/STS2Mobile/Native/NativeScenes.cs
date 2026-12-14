using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Godot;

namespace STS2Mobile.Native;

// The game's scenes, converted on the phone to Godot's binary scene format.
//
// The Steam game ships its 1,061 scenes as text (.tscn); Godot's exported games normally carry
// them in binary (.scn), which loads several times faster. On a phone the text scenes are most of
// the game's loading time: 205 scenes of Common took ~14 s of loader-thread time, against 0.75 s
// for its 625 textures and other files.
//
// Here, as part of the native build (which runs at the game's home screen, after the game's own
// setup), each scene is loaded and saved again in binary, exactly what Godot's exporter does with
// "convert text resources to binary". The binary copies go into resource packs in aot/scenes, each
// with a "<scene>.tscn.remap" file pointing at its copy: Godot reads those remap files on every
// load (the mechanism exported games use), so the game loads the binary copy under the original
// path and nothing else in the game changes. A scene that fails to convert stays text. Like the
// converted textures the copies are kept with the native code and never leave the phone.
internal static class NativeScenes
{
    internal const string FolderName = "scenes";
    private const string ManifestFile = "scenes.txt";
    private const string CopyFolder = "res://.godot/spirelink-scenes/";
    private const int ScenesPerPack = 200;

    private static int _state; // 0 not tried, 1 mounted, 2 not available

    // ---- Build (background thread, during the native build) ----

    // Converts every text scene of the game into <imageDirectory>/scenes. progress(done, total) as
    // scenes finish. Returns how many were converted.
    internal static int Convert(string imageDirectory, Action<string> log, Action<int, int> progress)
    {
        var folder = Path.Combine(imageDirectory, FolderName);
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, "tmp");
        Directory.CreateDirectory(temp);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var scenes = new List<string>();
        ListScenes("res://", scenes);
        scenes.Sort(StringComparer.Ordinal);

        var manifest = new List<string>();
        int done = 0, failed = 0, number = 0;
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(System.Environment.ProcessorCount - 2, 1, 4) };
        foreach (var chunk in scenes.Chunk(ScenesPerPack))
        {
            var results = new ConcurrentBag<(string Scene, long Length, string Copy, string File)>();
            System.Threading.Tasks.Parallel.ForEach(chunk, options, scene =>
            {
                var id = Interlocked.Increment(ref number);
                var file = Path.Combine(temp, $"{id}.scn");
                if (ConvertOne(scene, file, log))
                    results.Add((scene, SourceLength(scene), $"{CopyFolder}{id}.scn", file));
                else
                    Interlocked.Increment(ref failed);
                progress(Interlocked.Increment(ref done), scenes.Count);
            });
            if (results.IsEmpty)
                continue;

            var pack = $"scenes-{manifest.Count(line => line.StartsWith("P|", StringComparison.Ordinal)):000}.pck";
            var packer = new PckPacker();
            if (packer.PckStart(Path.Combine(folder, pack)) != Error.Ok)
                throw new InvalidOperationException($"{pack}: could not start the resource pack");
            foreach (var result in results)
            {
                // The binary copy, and the remap file that sends loads of the scene to it.
                var remap = result.File + ".remap";
                File.WriteAllText(remap, $"[remap]\n\npath=\"{result.Copy}\"\n");
                if (packer.AddFile(result.Copy, result.File) != Error.Ok
                    || packer.AddFile(result.Scene + ".remap", remap) != Error.Ok)
                    throw new InvalidOperationException($"{pack}: could not add {result.Scene}");
            }
            if (packer.Flush() != Error.Ok)
                throw new InvalidOperationException($"{pack}: could not write the resource pack");
            foreach (var result in results)
            {
                File.Delete(result.File);
                File.Delete(result.File + ".remap");
            }
            manifest.Add("P|" + pack);
            // scene path | its size in the game's pack (a game update changes it)
            manifest.AddRange(results.OrderBy(r => r.Scene, StringComparer.Ordinal).Select(r => $"S|{r.Scene}|{r.Length}"));
        }
        Directory.Delete(temp, recursive: true);
        // Written last: only a complete conversion is used.
        File.WriteAllLines(Path.Combine(folder, ManifestFile), manifest);
        var count = manifest.Count(line => line.StartsWith("S|", StringComparison.Ordinal));
        log($"[Scenes] {count} scenes converted to binary in {started.Elapsed.TotalSeconds:0.0} s ({failed} left as text)");
        return count;
    }

    // Every .tscn under a folder of the game (the engine's own folders skipped).
    private static void ListScenes(string folder, List<string> scenes)
    {
        foreach (var file in DirAccess.GetFilesAt(folder))
            if (file.EndsWith(".tscn", StringComparison.Ordinal))
                scenes.Add(folder + file);
        foreach (var sub in DirAccess.GetDirectoriesAt(folder))
            if (!sub.StartsWith(".", StringComparison.Ordinal))
                ListScenes(folder + sub + "/", scenes);
    }

    // Loads one text scene (not cached, so the game's own load isn't affected) and saves it in
    // binary. External resources stay references by path. False: left as text.
    private static bool ConvertOne(string scene, string output, Action<string> log)
    {
        try
        {
            using var packed = ResourceLoader.Load<PackedScene>(scene, null, ResourceLoader.CacheMode.Ignore);
            if (packed == null)
            {
                log($"[Scenes] {scene}: did not load; left as text");
                return false;
            }
            // Saved under a .scn name so the binary format is used; the pack stores it elsewhere.
            var error = ResourceSaver.Save(packed, output);
            if (error != Error.Ok || !File.Exists(output))
            {
                log($"[Scenes] {scene}: saving failed ({error}); left as text");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            log($"[Scenes] {scene}: {ex.Message}; left as text");
            return false;
        }
    }

    private static long SourceLength(string path)
    {
        using var file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
        return file == null ? 0 : (long)file.GetLength();
    }

    // ---- Game start ----

    // Mounts the binary copies and their remap files. Runs once. Anything missing or out of date:
    // nothing is mounted and the scenes load as text, as before.
    internal static bool Install(Action<string> log)
    {
        if (!OperatingSystem.IsAndroid() || _state != 0)
            return _state == 1;
        _state = 2;
        try
        {
            var folder = Path.Combine(new NativeModeFiles(OS.GetDataDir()).Image, FolderName);
            var list = Path.Combine(folder, ManifestFile);
            if (!File.Exists(list))
                return false;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var packs = new List<string>();
            var scenes = 0;
            foreach (var parts in File.ReadAllLines(list).Select(line => line.Split('|')))
            {
                if (parts.Length == 2 && parts[0] == "P")
                {
                    var pack = Path.Combine(folder, parts[1]);
                    if (!File.Exists(pack))
                    {
                        log($"[Scenes] {parts[1]} is missing; scenes load as text.");
                        return false;
                    }
                    packs.Add(pack);
                }
                else if (parts.Length == 3 && parts[0] == "S")
                {
                    if (SourceLength(parts[1]).ToString() != parts[2])
                    {
                        log($"[Scenes] {parts[1]} changed since it was converted; scenes load as text.");
                        return false;
                    }
                    scenes++;
                }
            }
            foreach (var pack in packs)
                if (!ProjectSettings.LoadResourcePack(pack, replaceFiles: true))
                {
                    // Packs mounted so far are complete (copy + remap together), so that's fine.
                    log($"[Scenes] {Path.GetFileName(pack)} could not be mounted; part of the scenes load as text.");
                    return false;
                }
            _state = 1;
            log($"[Scenes] {scenes} binary scenes in {packs.Count} packs mounted in {started.ElapsedMilliseconds} ms.");
            return true;
        }
        catch (Exception ex)
        {
            log($"[Scenes] binary scenes not used: {ex.Message}");
            return false;
        }
    }
}
