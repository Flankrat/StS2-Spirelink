using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Assets;

namespace STS2Mobile.Native;

// The game's sprite atlases, converted on the phone to a format its GPU can use.
//
// The Steam game stores its 13 atlases (14 page textures, ~52 MB) in BPTC, a desktop GPU format.
// A phone GPU can't use it, so Godot expands each page to raw RGBA (4x the memory) when it loads.
// Loading them all at startup, as the desktop game does, cost hundreds of MB, so Spirelink
// skipped that and let each atlas load on demand (AndroidAtlasCompatibilityPatches). On demand
// means on whichever loader thread asks first, and the game's AtlasManager isn't safe for
// several threads at once: that is why asset loading has to stay capped (AndroidAssetPreloadPatches).
//
// Here, as part of the native build, each BPTC page is decoded and re-encoded as ASTC 4x4 (which
// phone GPUs use directly, at the same 8 bits per pixel as BPTC). Files go in aot/atlases with the
// native code, so they are kept, moved per branch and removed together with it, and never leave
// the phone. At startup they are put in Godot's resource cache under the original paths, so
// AtlasManager gets them from ResourceLoader.Load; then all atlases can load up front, like on
// desktop, and loads behind the black screen between rooms no longer need the cap.
internal static class NativeAtlases
{
    internal const string FolderName = "atlases";
    private const string PageListFile = "pages.txt";
    private const string AtlasFolder = "res://images/atlases/";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SLA1");

    // The game's list (AtlasManager._knownAtlases), with a copy in case it can't be read.
    private static readonly string[] FallbackAtlasNames =
    {
        "ui_atlas", "compressed_atlas", "epoch_atlas", "relic_atlas", "relic_outline_atlas", "power_atlas", "card_atlas",
        "potion_atlas", "potion_outline_atlas", "stats_screen_atlas", "intent_atlas", "era_atlas", "controller_atlas",
    };

    // Converted textures stay referenced here: Godot's resource cache only holds weak references.
    private static readonly List<Texture2D> Installed = new();
    private static int _state; // 0 not tried, 1 installed, 2 not available

    // True once every desktop-format page has its converted texture in the resource cache.
    internal static bool Ready => _state == 1;

    // ---- Build (background thread, during the native build) ----

    // Converts every BPTC/S3TC atlas page into <imageDirectory>/atlases. Returns how many.
    internal static int Convert(string imageDirectory, Action<string> log)
    {
        var folder = Path.Combine(imageDirectory, FolderName);
        Directory.CreateDirectory(folder);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var jobs = AtlasNames().SelectMany(PageImages).Distinct().ToList();
        var pages = new System.Collections.Concurrent.ConcurrentBag<string>();
        // A few pages at a time: the encoder is single-threaded per image, and each page in
        // flight holds its full RGBA copy (64 MB for a 4096x4096 page).
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(System.Environment.ProcessorCount / 2, 1, 4) };
        System.Threading.Tasks.Parallel.ForEach(jobs, options, page =>
        {
            var resPath = AtlasFolder + page;
            var ctex = CtexPath(resPath);
            if (ctex == null)
            {
                log($"[Atlases] {page}: no imported texture found; left as it is");
                return;
            }
            var bytes = Godot.FileAccess.GetFileAsBytes(ctex);
            if (!TryReadCtexImage(bytes, out var width, out var height, out var mipmaps, out var format, out var data))
            {
                log($"[Atlases] {page}: not a plain image texture; left as it is");
                return;
            }
            if (!IsDesktopFormat(format))
            {
                log($"[Atlases] {page}: already {format}; left as it is");
                return;
            }

            var image = Image.CreateFromData(width, height, mipmaps, format, data);
            if (image.Decompress() != Error.Ok
                || image.Compress(Image.CompressMode.Astc, Image.CompressSource.Generic, Image.AstcFormat.Format4X4) != Error.Ok
                || image.GetFormat() != Image.Format.Astc4X4)
                throw new InvalidOperationException($"{page}: converting to ASTC failed");

            var file = page + ".astc";
            WritePage(Path.Combine(folder, file), image);
            // resource path | file | source .ctex | its size (a game update changes it)
            pages.Add($"{resPath}|{file}|{ctex}|{bytes.Length}");
            log($"[Atlases] {page}: {width}x{height} {format} -> ASTC 4x4");
        });
        // Written last: only a complete conversion is used.
        File.WriteAllLines(Path.Combine(folder, PageListFile), pages.OrderBy(p => p, StringComparer.Ordinal));
        log($"[Atlases] {pages.Count} atlas pages converted to ASTC in {started.Elapsed.TotalSeconds:0.0} s");
        return pages.Count;
    }

    private static IEnumerable<string> AtlasNames()
    {
        try
        {
            var field = typeof(AtlasManager).GetField("_knownAtlases", BindingFlags.NonPublic | BindingFlags.Static);
            if (field?.GetValue(null) is string[] names && names.Length > 0)
                return names;
        }
        catch (Exception)
        {
            // the copy below
        }
        return FallbackAtlasNames;
    }

    // The page images an atlas's .tpsheet lists ("textures": [{ "image": "card_atlas_0.png" }]).
    private static IEnumerable<string> PageImages(string atlas)
    {
        var sheet = AtlasFolder + atlas + ".tpsheet";
        if (!Godot.FileAccess.FileExists(sheet))
            yield break;
        using var json = JsonDocument.Parse(Godot.FileAccess.GetFileAsString(sheet));
        foreach (var texture in Property(json.RootElement, "textures")?.EnumerateArray() ?? Enumerable.Empty<JsonElement>())
            if (Property(texture, "image")?.GetString() is { Length: > 0 } image)
                yield return image;
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    // The .ctex a texture was imported to, from its .import remap ("path.bptc=..." or "path=...").
    private static string CtexPath(string resPath)
    {
        var import = resPath + ".import";
        if (!Godot.FileAccess.FileExists(import))
            return null;
        foreach (var line in Godot.FileAccess.GetFileAsString(import).Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("path", StringComparison.Ordinal) || !trimmed.Contains('='))
                continue;
            var value = trimmed.Substring(trimmed.IndexOf('=') + 1).Trim().Trim('"');
            if (value.EndsWith(".ctex", StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    // A Godot 4 .ctex: "GST2", version, width, height, flags, mipmap limit, 3 reserved (36 bytes);
    // then data format, width (16 bit), height (16 bit), mipmap count, Image.Format (16 bytes);
    // then, for data format 0 (a raw image), the image data with all its mipmaps
    // (CompressedTexture2D::_load_data and load_image_from_file in Godot's compressed_texture.cpp).
    private const int CtexHeaderSize = 36;
    private const int CtexDataStart = CtexHeaderSize + 16;

    internal static bool TryReadCtexImage(byte[] bytes, out int width, out int height, out bool mipmaps,
        out Image.Format format, out byte[] data)
    {
        width = height = 0;
        mipmaps = false;
        format = default;
        data = null;
        if (bytes == null || bytes.Length < CtexDataStart || bytes[0] != 'G' || bytes[1] != 'S' || bytes[2] != 'T' || bytes[3] != '2')
            return false;
        var dataFormat = BitConverter.ToUInt32(bytes, CtexHeaderSize);
        if (dataFormat != 0)
            return false; // PNG, WebP or Basis inside: not a desktop GPU format anyway
        width = BitConverter.ToUInt16(bytes, CtexHeaderSize + 4);
        height = BitConverter.ToUInt16(bytes, CtexHeaderSize + 6);
        mipmaps = BitConverter.ToUInt32(bytes, CtexHeaderSize + 8) > 0;
        format = (Image.Format)BitConverter.ToUInt32(bytes, CtexHeaderSize + 12);
        data = new byte[bytes.Length - CtexDataStart];
        Buffer.BlockCopy(bytes, CtexDataStart, data, 0, data.Length);
        return width > 0 && height > 0;
    }

    private static bool IsDesktopFormat(Image.Format format) => format is Image.Format.Dxt1 or Image.Format.Dxt3
        or Image.Format.Dxt5 or Image.Format.RgtcR or Image.Format.RgtcRg or Image.Format.BptcRgba
        or Image.Format.BptcRgbf or Image.Format.BptcRgbfu;

    // Our page file: "SLA1", width, height, mipmaps (0/1), Image.Format, then the image data.
    private static void WritePage(string path, Image image)
    {
        var data = image.GetData();
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(image.GetWidth());
        writer.Write(image.GetHeight());
        writer.Write(image.HasMipmaps() ? 1 : 0);
        writer.Write((int)image.GetFormat());
        writer.Write(data);
    }

    private static Image ReadPage(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20 || !bytes.AsSpan(0, 4).SequenceEqual(Magic))
            return null;
        var width = BitConverter.ToInt32(bytes, 4);
        var height = BitConverter.ToInt32(bytes, 8);
        var mipmaps = BitConverter.ToInt32(bytes, 12) != 0;
        var format = (Image.Format)BitConverter.ToInt32(bytes, 16);
        var data = new byte[bytes.Length - 20];
        Buffer.BlockCopy(bytes, 20, data, 0, data.Length);
        return Image.CreateFromData(width, height, mipmaps, format, data);
    }

    // ---- Game start ----

    // Puts the converted pages in Godot's resource cache under the original paths. Runs once;
    // true when all of them are in. Anything missing or out of date: nothing is installed and the
    // atlases load the old way.
    internal static bool Install(Action<string> log)
    {
        if (_state != 0)
            return _state == 1;
        _state = 2;
        try
        {
            var folder = Path.Combine(new NativeModeFiles(OS.GetDataDir()).Image, FolderName);
            var list = Path.Combine(folder, PageListFile);
            if (!File.Exists(list))
                return false;
            var textures = new List<(string ResPath, Texture2D Texture)>();
            var started = System.Diagnostics.Stopwatch.StartNew();
            foreach (var line in File.ReadAllLines(list))
            {
                var parts = line.Split('|');
                if (parts.Length != 4)
                    continue;
                // The game's own texture changed (a game update): the conversion is out of date.
                using (var source = Godot.FileAccess.Open(parts[2], Godot.FileAccess.ModeFlags.Read))
                {
                    if (source == null || source.GetLength().ToString() != parts[3])
                    {
                        log($"[Atlases] {parts[0]} changed since it was converted; atlases load the old way.");
                        return false;
                    }
                }
                var image = ReadPage(Path.Combine(folder, parts[1]));
                if (image == null)
                {
                    log($"[Atlases] {parts[1]} is unreadable; atlases load the old way.");
                    return false;
                }
                textures.Add((parts[0], ImageTexture.CreateFromImage(image)));
            }
            if (textures.Count == 0)
                return false;
            foreach (var (resPath, texture) in textures)
            {
                texture.TakeOverPath(resPath);
                Installed.Add(texture);
            }
            _state = 1;
            log($"[Atlases] {textures.Count} converted (ASTC) atlas pages installed in {started.ElapsedMilliseconds} ms; all atlases load up front.");
            return true;
        }
        catch (Exception ex)
        {
            log($"[Atlases] converted atlases not used: {ex.Message}");
            return false;
        }
    }
}
