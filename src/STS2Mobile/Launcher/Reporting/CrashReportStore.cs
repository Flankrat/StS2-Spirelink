using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace STS2Mobile.Launcher.Reporting;

// Crashes waiting for the player's yes or no. Nothing is ever sent from here: the launcher
// asks on its next start (LauncherDiagnosticsCoordinator.OfferPendingCrashReports).
//
// Three sources:
//  - C# crashes: ModEntry's unhandled-exception handler writes crash-reports/pending-*.json.
//  - Java crashes: GodotApp's handler already writes last_android_uncaught_exception.txt; it is
//    read from there, and its hash is remembered so the same crash is offered only once.
//  - Native (C/C++) crashes: NativeCrashCollector.java writes crash-reports/pending-native-*.json
//    from Android's record of the crash, on the next start.
// Reports written by another build of the app are dropped, not offered: after an update the
// bug may already be fixed (same rule as RecompArch).
internal static class CrashReportStore
{
    internal const string FolderName = "crash-reports";
    internal const string AndroidExceptionFileName = "last_android_uncaught_exception.txt";
    private const string AndroidSeenFileName = "android-exception-seen.txt";
    private const string PendingPrefix = "pending-";
    private const int MaxPending = 3;
    private const int MaxTextChars = 64 * 1024;

    internal sealed record PendingCrash(string Path, string Source, string Text, bool OwnedFile, NativeCrashInfo Native = null);

    // Changes with every build of STS2Mobile.dll, so a crash from an older build is recognised.
    internal static string CurrentBuildId
        => typeof(CrashReportStore).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    // Called from the unhandled-exception handler while the process is going down: never throws.
    internal static void RecordManaged(string dataDir, string exceptionText)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dataDir))
                return;
            var folder = Path.Combine(dataDir, FolderName);
            Directory.CreateDirectory(folder);
            var existing = Directory.GetFiles(folder, PendingPrefix + "2*.json"); // C# ones only (timestamped names)
            if (existing.Length >= MaxPending)
                return; // a crash loop should not fill the phone; the first ones tell the story
            var text = exceptionText ?? "";
            if (text.Length > MaxTextChars)
                text = text[..MaxTextChars];
            var json = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["buildId"] = CurrentBuildId,
                ["source"] = "managed",
                ["utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["text"] = text,
            });
            var name = $"{PendingPrefix}{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json";
            File.WriteAllText(Path.Combine(folder, name), json);
        }
        catch
        {
            // Reporting must never make a crash worse.
        }
    }

    // Everything from this build that the player has not decided on yet. Older-build files are
    // removed on the way.
    internal static List<PendingCrash> CollectPending(
        string dataDir,
        string internalFilesDir,
        string currentVersionName,
        string currentVersionCode
    )
    {
        var result = new List<PendingCrash>();
        var folder = Path.Combine(dataDir ?? "", FolderName);
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.GetFiles(folder, PendingPrefix + "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    var source = root.TryGetProperty("source", out var s) ? s.GetString() : "";
                    if (source == "native")
                    {
                        // Written by NativeCrashCollector.java, which knows the app version
                        // (not the C# build id) of the process that crashed.
                        var code = root.TryGetProperty("versionCode", out var c) ? c.GetString() : "";
                        var name = root.TryGetProperty("versionName", out var nm) ? nm.GetString() : "";
                        if (code != currentVersionCode || name != currentVersionName)
                        {
                            File.Delete(file);
                            continue;
                        }
                        var native = NativeCrashInfo.FromJson(root);
                        result.Add(new PendingCrash(file, "native", native.Summary(), OwnedFile: true, native));
                        continue;
                    }
                    var buildId = root.TryGetProperty("buildId", out var b) ? b.GetString() : "";
                    if (!string.Equals(buildId, CurrentBuildId, StringComparison.Ordinal))
                    {
                        File.Delete(file);
                        continue;
                    }
                    var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    result.Add(new PendingCrash(file, "managed", text, OwnedFile: true));
                }
                catch
                {
                    TryDelete(file); // unreadable: nothing worth offering
                }
            }
        }

        var android = ReadAndroidCrash(folder, internalFilesDir, currentVersionName, currentVersionCode);
        if (android != null)
            result.Add(android);
        return result;
    }

    private static PendingCrash ReadAndroidCrash(string folder, string internalFilesDir, string versionName, string versionCode)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(internalFilesDir))
                return null;
            var path = Path.Combine(internalFilesDir, AndroidExceptionFileName);
            if (!File.Exists(path))
                return null;
            var content = File.ReadAllText(path);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            Directory.CreateDirectory(folder);
            var seenPath = Path.Combine(folder, AndroidSeenFileName);
            if (File.Exists(seenPath) && File.ReadAllText(seenPath).Trim() == hash)
                return null;
            // Offered (or dropped) once only, whatever the player answers.
            File.WriteAllText(seenPath, hash);

            // GodotApp writes "Version: <name> (<code>)".
            var version = Regex.Match(content, @"(?m)^Version:\s*(?<name>.+?)\s*\((?<code>\d+)\)\s*$");
            if (!version.Success
                || version.Groups["name"].Value != versionName
                || version.Groups["code"].Value != versionCode)
                return null;
            return new PendingCrash(path, "android", AndroidStackPart(content), OwnedFile: false);
        }
        catch
        {
            return null;
        }
    }

    // The Java file starts with key: value lines (time, thread, package...), then a blank
    // line, then the stack trace; only the stack trace is the crash itself.
    internal static string AndroidStackPart(string content)
    {
        var text = (content ?? "").Replace("\r\n", "\n");
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        return split >= 0 ? text[(split + 2)..] : text;
    }

    // After the player sent or declined it. The Java file is left alone (diagnostics read it);
    // its hash already keeps it from being offered again.
    internal static void Discard(PendingCrash crash)
    {
        if (crash != null && crash.OwnedFile)
            TryDelete(crash.Path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}
