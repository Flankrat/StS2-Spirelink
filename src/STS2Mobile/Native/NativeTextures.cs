using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Godot;

namespace STS2Mobile.Native;

// The game's other GPU textures, converted on the phone to a format its GPU can use.
//
// Besides the atlases (NativeAtlases), the Steam game has ~1,570 textures in desktop GPU formats
// (BPTC and S3TC, ~990 MB). Phone GPUs can't use those, so Godot decodes each one on the CPU,
// every time it loads: the main cost of Common's 727 assets, and so of the black screen when a
// run starts soon after the menu (the run waits for Common).
//
// Here, as part of the native build, each one is decoded and re-encoded as ASTC 4x4 (same 8 bits
// per pixel as BPTC, used by the GPU as it is) and written as a normal Godot .ctex. They go into
// resource packs in aot/textures, under the same paths as the game's own files. At game start
// those packs are mounted over the game's pack (replace_files), so every load of one of these
// textures reads the ASTC copy instead; nothing else in the game changes. Like the atlases they
// are kept, moved per branch and removed with the native code, and never leave the phone.
internal static class NativeTextures
{
    internal const string FolderName = "textures";
    private const string ManifestFile = "textures.txt";
    private const string ImportedFolder = "res://.godot/imported/";
    // Desktop formats worth converting. Two-channel (RGTC, normal maps) and HDR BPTC stay as
    // they are: their ASTC versions need other shader handling.
    private static readonly Image.Format[] Convertible =
        { Image.Format.Dxt1, Image.Format.Dxt3, Image.Format.Dxt5, Image.Format.BptcRgba };
    // Source bytes per resource pack: the converted files wait on disk until their pack is written.
    private const long PackBytes = 128L * 1024 * 1024;

    private static int _state; // 0 not tried, 1 mounted, 2 not available

    // ---- Build (background thread, during the native build) ----

    // Converts every desktop-format texture except the atlas pages into <imageDirectory>/textures.
    // progress(done, total) is called as files finish. Returns how many were converted.
    internal static int Convert(string imageDirectory, Action<string> log, Action<int, int> progress)
    {
        var folder = Path.Combine(imageDirectory, FolderName);
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, "tmp");
        Directory.CreateDirectory(temp);
        var started = System.Diagnostics.Stopwatch.StartNew();

        // Desktop-format .ctex files of the game, without those the atlas pages already cover.
        var atlasPages = AtlasPageCtexPaths(imageDirectory);
        var jobs = DirAccess.GetFilesAt(ImportedFolder)
            .Where(name => name.EndsWith(".bptc.ctex", StringComparison.Ordinal) || name.EndsWith(".s3tc.ctex", StringComparison.Ordinal))
            .Select(name => ImportedFolder + name)
            .Where(path => !atlasPages.Contains(path))
            .Select(path => (Path: path, Length: SourceLength(path)))
            .Where(job => job.Length > 0)
            .OrderBy(job => job.Path, StringComparer.Ordinal)
            .ToList();
        var needed = jobs.Sum(job => job.Length) * 3 / 2 + 256L * 1024 * 1024;
        if (FreeBytes(imageDirectory) is long free && free < needed)
        {
            log($"[Textures] not enough free space ({free / 1048576} MB free, ~{needed / 1048576} MB needed); textures load the old way");
            return 0;
        }

        var manifest = new List<string>();
        int done = 0, fileNumber = 0, skipped = 0;
        // Several at a time: the encoder is single-threaded per image.
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(System.Environment.ProcessorCount - 2, 1, 6) };
        foreach (var chunk in Chunks(jobs))
        {
            var results = new ConcurrentBag<(string Path, long Length, string File)>();
            System.Threading.Tasks.Parallel.ForEach(chunk, options, job =>
            {
                var file = Path.Combine(temp, $"{Interlocked.Increment(ref fileNumber)}.ctex");
                if (ConvertOne(job.Path, file, log))
                    results.Add((job.Path, job.Length, file));
                else
                    Interlocked.Increment(ref skipped);
                progress(Interlocked.Increment(ref done), jobs.Count);
            });
            if (results.IsEmpty)
                continue;

            // One resource pack per chunk, so the loose files never take more than a chunk's space.
            var pack = $"textures-{manifest.Count(line => line.StartsWith("P|", StringComparison.Ordinal)):000}.pck";
            var packer = new PckPacker();
            if (packer.PckStart(Path.Combine(folder, pack)) != Error.Ok)
                throw new InvalidOperationException($"{pack}: could not start the resource pack");
            foreach (var result in results)
                if (packer.AddFile(result.Path, result.File) != Error.Ok)
                    throw new InvalidOperationException($"{pack}: could not add {result.Path}");
            if (packer.Flush() != Error.Ok)
                throw new InvalidOperationException($"{pack}: could not write the resource pack");
            foreach (var result in results)
                File.Delete(result.File);
            manifest.Add("P|" + pack);
            // texture path | its size in the game's pack (a game update changes it)
            manifest.AddRange(results.OrderBy(r => r.Path, StringComparer.Ordinal).Select(r => $"T|{r.Path}|{r.Length}"));
        }
        Directory.Delete(temp, recursive: true);
        // Written last: only a complete conversion is used.
        File.WriteAllLines(Path.Combine(folder, ManifestFile), manifest);
        var count = manifest.Count(line => line.StartsWith("T|", StringComparison.Ordinal));
        log($"[Textures] {count} textures converted to ASTC in {started.Elapsed.TotalSeconds:0.0} s ({skipped} left as they are)");
        return count;
    }

    // Reads one game texture and writes its ASTC version as a .ctex. False: left as it is.
    private static bool ConvertOne(string ctex, string output, Action<string> log)
    {
        try
        {
            var bytes = Godot.FileAccess.GetFileAsBytes(ctex);
            if (!NativeAtlases.TryReadCtexImage(bytes, out var width, out var height, out var mipmaps, out var format, out var data)
                || Array.IndexOf(Convertible, format) < 0)
                return false;
            var image = Image.CreateFromData(width, height, mipmaps, format, data);
            if (image.Decompress() != Error.Ok
                || image.Compress(Image.CompressMode.Astc, Image.CompressSource.Generic, Image.AstcFormat.Format4X4) != Error.Ok
                || image.GetFormat() != Image.Format.Astc4X4)
            {
                log($"[Textures] {ctex}: converting failed; left as it is");
                return false;
            }
            WriteCtex(output, bytes, image);
            return true;
        }
        catch (Exception ex)
        {
            log($"[Textures] {ctex}: {ex.Message}; left as it is");
            return false;
        }
    }

    // A .ctex with the game file's 36-byte header (size, flags, mipmap limit) and the ASTC image
    // as data format 0 (raw image), the layout NativeAtlases.TryReadCtexImage reads.
    private static void WriteCtex(string path, byte[] original, Image image)
    {
        using var stream = File.Create(path);
        WriteCtex(stream, original, image.GetWidth(), image.GetHeight(), image.GetMipmapCount(), image.GetFormat(), image.GetData());
    }

    // The same, without Godot's Image (so the layout can be tested).
    internal static void WriteCtex(Stream stream, byte[] original, int width, int height, int mipmapCount,
        Image.Format format, byte[] data)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(original, 0, 36);
        writer.Write(0u); // data format: image
        writer.Write((ushort)width);
        writer.Write((ushort)height);
        writer.Write((uint)mipmapCount);
        writer.Write((uint)format);
        writer.Write(data);
    }

    // Jobs in groups of about PackBytes of source data.
    private static IEnumerable<List<(string Path, long Length)>> Chunks(List<(string Path, long Length)> jobs)
    {
        var chunk = new List<(string Path, long Length)>();
        long bytes = 0;
        foreach (var job in jobs)
        {
            chunk.Add(job);
            bytes += job.Length;
            if (bytes >= PackBytes)
            {
                yield return chunk;
                chunk = new List<(string Path, long Length)>();
                bytes = 0;
            }
        }
        if (chunk.Count > 0)
            yield return chunk;
    }

    // The atlas pages' .ctex paths from the atlas list (third column), if the atlases converted.
    private static HashSet<string> AtlasPageCtexPaths(string imageDirectory)
    {
        var list = Path.Combine(imageDirectory, NativeAtlases.FolderName, "pages.txt");
        return File.Exists(list)
            ? new HashSet<string>(File.ReadAllLines(list).Select(line => line.Split('|')).Where(p => p.Length == 4).Select(p => p[2]), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    private static long SourceLength(string path)
    {
        using var file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
        return file == null ? 0 : (long)file.GetLength();
    }

    private static long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return null; // unknown: try anyway, a failure only means the old way
        }
    }

    // ---- Game start ----

    // Mounts the converted packs over the game's pack. Runs once. Anything missing or out of
    // date: nothing is mounted and the textures load the old way.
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
            var textures = 0;
            // Checked before mounting: afterwards these paths read the converted copies.
            foreach (var parts in File.ReadAllLines(list).Select(line => line.Split('|')))
            {
                if (parts.Length == 2 && parts[0] == "P")
                {
                    var pack = Path.Combine(folder, parts[1]);
                    if (!File.Exists(pack))
                    {
                        log($"[Textures] {parts[1]} is missing; textures load the old way.");
                        return false;
                    }
                    packs.Add(pack);
                }
                else if (parts.Length == 3 && parts[0] == "T")
                {
                    if (SourceLength(parts[1]).ToString() != parts[2])
                    {
                        log($"[Textures] {parts[1]} changed since it was converted; textures load the old way.");
                        return false;
                    }
                    textures++;
                }
            }
            foreach (var pack in packs)
                if (!ProjectSettings.LoadResourcePack(pack, replaceFiles: true))
                {
                    // Earlier packs stay mounted; their textures are complete files, so that's fine.
                    log($"[Textures] {Path.GetFileName(pack)} could not be mounted; part of the textures load the old way.");
                    return false;
                }
            _state = 1;
            log($"[Textures] {textures} converted (ASTC) textures in {packs.Count} packs mounted in {started.ElapsedMilliseconds} ms.");
            return true;
        }
        catch (Exception ex)
        {
            log($"[Textures] converted textures not used: {ex.Message}");
            return false;
        }
    }
}
