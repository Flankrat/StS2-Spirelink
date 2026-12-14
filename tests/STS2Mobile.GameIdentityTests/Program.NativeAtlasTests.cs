using System;
using System.IO;
using Godot;
using STS2Mobile.Native;

namespace STS2Mobile.GameIdentityTests;

// The .ctex reader behind the atlas conversion (NativeAtlases). A wrong offset would silently
// skip every atlas (or feed the encoder garbage), so the header layout is pinned here.
internal static partial class Program
{
    // A Godot 4 .ctex as the export writes it: 36-byte header, 16-byte image header, raw data.
    private static byte[] Ctex(uint dataFormat, ushort width, ushort height, uint mipmaps, uint format, byte[] data)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new[] { (byte)'G', (byte)'S', (byte)'T', (byte)'2' });
        writer.Write(1u);              // version
        writer.Write((uint)width);
        writer.Write((uint)height);
        writer.Write(0u);              // flags
        writer.Write(0u);              // mipmap limit
        writer.Write(0u); writer.Write(0u); writer.Write(0u); // reserved
        writer.Write(dataFormat);
        writer.Write(width);
        writer.Write(height);
        writer.Write(mipmaps);
        writer.Write(format);
        writer.Write(data);
        writer.Flush();
        return stream.ToArray();
    }

    private static void NativeAtlasCtexReaderReadsARawImage()
    {
        var data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        var bytes = Ctex(0, 4, 4, 0, (uint)Image.Format.BptcRgba, data);
        True(NativeAtlases.TryReadCtexImage(bytes, out var w, out var h, out var mips, out var format, out var read), "raw image read");
        Equal(4, w, "width");
        Equal(4, h, "height");
        True(!mips, "no mipmaps");
        Equal(Image.Format.BptcRgba, format, "format");
        Equal(Convert.ToBase64String(data), Convert.ToBase64String(read), "data after the 52 header bytes");
    }

    private static void NativeAtlasCtexReaderSkipsWhatItCantConvert()
    {
        var data = new byte[16];
        True(!NativeAtlases.TryReadCtexImage(Ctex(1, 4, 4, 0, 0, data), out _, out _, out _, out _, out _), "PNG inside: left alone");
        var bad = Ctex(0, 4, 4, 0, (uint)Image.Format.BptcRgba, data);
        bad[0] = (byte)'X';
        True(!NativeAtlases.TryReadCtexImage(bad, out _, out _, out _, out _, out _), "bad header rejected");
        True(!NativeAtlases.TryReadCtexImage(new byte[10], out _, out _, out _, out _, out _), "too short rejected");
        True(NativeAtlases.TryReadCtexImage(Ctex(0, 8, 8, 3, (uint)Image.Format.Dxt5, data), out _, out _, out var mips, out _, out _) && mips,
            "mipmap count > 0 means mipmaps");
    }

    // The converted texture (NativeTextures) must be a .ctex Godot reads like the game's own:
    // the original 36-byte header (size, flags) kept, then the ASTC image as a raw image.
    private static void NativeTextureCtexWriterRoundTrips()
    {
        var original = Ctex(0, 8, 8, 3, (uint)Image.Format.BptcRgba, new byte[16]);
        original[20] = 0x5A; // a flag bit, to see the header is copied as it is
        var astc = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 8 };
        using var stream = new MemoryStream();
        NativeTextures.WriteCtex(stream, original, 8, 8, 3, Image.Format.Astc4X4, astc);
        var written = stream.ToArray();
        Equal(Convert.ToBase64String(original.AsSpan(0, 36).ToArray()), Convert.ToBase64String(written.AsSpan(0, 36).ToArray()), "header kept");
        True(NativeAtlases.TryReadCtexImage(written, out var w, out var h, out var mips, out var format, out var data), "reads back");
        Equal(8, w, "width");
        Equal(8, h, "height");
        True(mips, "mipmaps kept");
        Equal(Image.Format.Astc4X4, format, "format");
        Equal(Convert.ToBase64String(astc), Convert.ToBase64String(data), "data");
    }
}
