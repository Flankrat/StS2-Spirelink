using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace STS2Mobile.Launcher.Reporting;

// A native (C/C++) crash as NativeCrashCollector.java wrote it from Android's tombstone.
internal sealed class NativeCrashInfo
{
    internal string Signal { get; init; } = "";
    internal int SignalNumber { get; init; }
    internal string SignalCode { get; init; } = "";
    internal string FaultAddress { get; init; } = "";
    internal string AbortMessage { get; init; } = "";
    internal string ThreadName { get; init; } = "";
    internal string Description { get; init; } = "";
    // Newest first, as in the tombstone.
    internal List<NativeFrame> Frames { get; init; } = new();
    internal List<string> Logcat { get; init; } = new();

    internal sealed record NativeFrame(ulong Pc, ulong RelPc, string Function, long FunctionOffset, string File, string BuildId);

    internal static NativeCrashInfo FromJson(JsonElement root)
    {
        string S(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var frames = new List<NativeFrame>();
        if (root.TryGetProperty("frames", out var frameArray) && frameArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in frameArray.EnumerateArray())
            {
                string FS(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var offset = f.TryGetProperty("functionOffset", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt64() : 0;
                frames.Add(new NativeFrame(ParseHex(FS("pc")), ParseHex(FS("relPc")), FS("function"), offset, FS("file"), FS("buildId")));
            }
        }
        var logcat = new List<string>();
        if (root.TryGetProperty("logcat", out var logArray) && logArray.ValueKind == JsonValueKind.Array)
            foreach (var line in logArray.EnumerateArray())
                if (line.ValueKind == JsonValueKind.String)
                    logcat.Add(line.GetString() ?? "");
        return new NativeCrashInfo
        {
            Signal = S("signal"),
            SignalNumber = root.TryGetProperty("signalNumber", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0,
            SignalCode = S("signalCode"),
            FaultAddress = S("faultAddress"),
            AbortMessage = S("abortMessage"),
            ThreadName = S("threadName"),
            Description = S("description"),
            Frames = frames,
            Logcat = logcat,
        };
    }

    internal static ulong ParseHex(string text)
    {
        var t = (text ?? "").Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            t = t[2..];
        return ulong.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    // One readable line for the crash prompt's log and for tests.
    internal string Summary()
    {
        var head = string.IsNullOrEmpty(Signal) ? "Native crash" : Signal;
        if (!string.IsNullOrEmpty(SignalCode))
            head += " (" + SignalCode + ")";
        if (!string.IsNullOrEmpty(FaultAddress))
            head += " at " + FaultAddress;
        if (!string.IsNullOrEmpty(AbortMessage))
            head += ": " + AbortMessage;
        return head;
    }

    // Sentry's debug id for an ELF file: the first 16 bytes of the GNU build id, with the first
    // three fields byte-swapped (little-endian GUID layout). Lets Sentry match uploaded symbols.
    internal static string DebugIdFromBuildId(string buildIdHex)
    {
        var hex = (buildIdHex ?? "").Trim();
        if (hex.Length < 2 || hex.Length % 2 != 0)
            return "";
        var bytes = new byte[16];
        for (var i = 0; i < 16 && i * 2 + 1 < hex.Length; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return "";
        }
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        var h = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }

    // Which part of the program crashed, by the newest frame outside Android's own libraries.
    internal string ClassifyArea()
    {
        foreach (var frame in Frames)
        {
            var file = (frame.File ?? "").ToLowerInvariant();
            if (IsSystemLibrary(file))
                continue;
            if (file.Contains("adreno") || file.Contains("mali") || file.Contains("libgles") || file.Contains("libegl")
                || file.StartsWith("vulkan.", StringComparison.Ordinal) || file.Contains("libvulkan"))
                return "gpu-driver";
            if (file.StartsWith("libgodot", StringComparison.Ordinal))
                return "engine";
            if (file.StartsWith("libmonosgen", StringComparison.Ordinal) || file.StartsWith("libsystem.", StringComparison.Ordinal))
                return "dotnet-runtime";
            if (file.StartsWith("libfmod", StringComparison.Ordinal))
                return "audio";
            return "other";
        }
        return "other";
    }

    private static readonly HashSet<string> SystemLibraries = new(StringComparer.Ordinal)
    {
        "libc.so", "libm.so", "libdl.so", "linker64", "linker", "libc++.so", "libc++_shared.so",
        "libart.so", "libbase.so", "libutils.so", "libcutils.so", "libandroid_runtime.so",
        "libbinder.so", "liblog.so", "libunwindstack.so",
    };

    private static bool IsSystemLibrary(string file) => file.Length == 0 || SystemLibraries.Contains(file);
}
