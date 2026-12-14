using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace STS2Mobile.Launcher;
internal sealed partial class ShaderWarmupScreen
{
    private static string MarkerPath => Path.Combine(OS.GetUserDataDir(), LauncherStorageNames.ShaderWarmupVersion);
    private static string StatusMarkerPath => Path.Combine(OS.GetUserDataDir(), LauncherStorageNames.ShaderWarmupStatus);

    // A warm-up cut short (Skip) is followed by a restart into the game (see LauncherStartupFlow):
    // that one start goes straight to the game, and the warm-up carries on at the start after.
    private static string SkipOncePath => Path.Combine(OS.GetUserDataDir(), "shader_warmup_skip_once");

    internal static void SkipNextCheck()
    {
        try
        {
            File.WriteAllText(SkipOncePath, "1");
        }
        catch (Exception ex)
        {
            PatchHelper.Log(Message.MarkerWriteFailed(ex));
        }
    }

    internal static bool NeedsWarmup()
    {
        try
        {
            if (File.Exists(SkipOncePath))
            {
                File.Delete(SkipOncePath);
                PatchHelper.Log("[ShaderWarmup] NeedsWarmup=false (skipped once after a cut-short warm-up; it carries on next start)");
                return false;
            }

            if (PreviousWarmupStatusSuggestsRenderCrash())
            {
                PatchHelper.Log("[ShaderWarmup] NeedsWarmup=true (previous status marker stopped during rendering)");
                return true;
            }

            if (File.Exists(MarkerPath))
            {
                var content = File.ReadAllText(MarkerPath).Trim();
                if (content == WarmupFingerprint() || UpgradesOldMarker(content))
                {
                    PatchHelper.Log(Message.MarkerMatches(content));
                    return false;
                }

                PatchHelper.Log(Message.MarkerMismatch(content, WarmupFingerprint()));
            }
            else
            {
                PatchHelper.Log(Message.MarkerMissing());
            }

            return true;
        }
        catch (Exception ex)
        {
            PatchHelper.Log(Message.MarkerCheckFailed(ex));
            return true;
        }
    }

    // What the warm-up's result depends on: the warm-up itself, the game build (its shaders), the
    // Android version and the GPU driver (a new driver drops the saved pipelines). Once only the
    // warm-up version was stored, so it never ran again after a game or Android update, and the
    // shaders the game then compiled mid-play were the stutters.
    private static string WarmupFingerprint()
    {
        // The game's data pack (the shaders live there): its size and time. Not the game
        // assembly's version id, which changes with every launcher update (the patched assembly
        // is rebuilt), and made the warm-up run again after each one.
        var pck = new FileInfo(LauncherGameFiles.PckPath(OS.GetUserDataDir()));
        var game = pck.Exists ? $"{pck.Length}@{pck.LastWriteTimeUtc.Ticks}" : "no-pck";
        return string.Join("|", WarmupVersion, game, OS.GetVersion(),
            RenderingServer.GetVideoAdapterName(), RenderingServer.GetVideoAdapterApiVersion());
    }

    // A marker from dev92/dev93 named the game by its assembly's version id (a GUID) instead of the
    // data pack. Everything else matching, that warm-up is still good: rewrite it in the new form
    // instead of warming up again.
    private static bool UpgradesOldMarker(string content)
    {
        var old = content.Split('|');
        var now = WarmupFingerprint().Split('|');
        if (old.Length != now.Length || old.Length < 2 || !Guid.TryParse(old[1], out _))
            return false;
        for (var i = 0; i < old.Length; i++)
            if (i != 1 && old[i] != now[i])
                return false;
        WriteWarmupVersion();
        return true;
    }

    private static void WriteWarmupVersion()
    {
        try
        {
            File.WriteAllText(MarkerPath, WarmupFingerprint());
        }
        catch (Exception ex)
        {
            PatchHelper.Log(Message.MarkerWriteFailed(ex));
        }
    }

    internal static bool PreviousWarmupStatusSuggestsRenderCrash()
    {
        try
        {
            if (!File.Exists(StatusMarkerPath))
                return false;
            var status = File.ReadAllText(StatusMarkerPath);
            // Only a warmup that stopped inside the render pass counts. The old 45 s watchdog
            // status is gone: it fired during slow scans too, so closing the app mid-scan was
            // read as a render crash and the next run warmed 64 shaders instead of all 1780.
            return ContainsStatus(status, "Status: rendering") || ContainsStatus(status, "Status: rendering-batch");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[ShaderWarmup] Failed to read previous warmup status marker: {ex.Message}");
            return false;
        }
    }

    private static void WriteWarmupStatus(string status, string detail, params string[] evidence)
    {
        try
        {
            var lines = new List<string>
            {
                "StS2 Spirelink shader warmup status",
                $"UTC: {DateTime.UtcNow:O}",
                $"Status: {SanitizeStatus(status)}",
                $"Detail: {SanitizeStatus(detail)}",
                $"Warmup version: {WarmupVersion}",
                $"Warmup time budget seconds: {WarmupTimeBudgetSeconds}",
            };
            AppendDeviceDiagnostics(lines);
            foreach (var item in evidence)
                lines.Add(SanitizeStatus(item));
            File.WriteAllText(StatusMarkerPath, lines.ToArray().JoinLines());
        }
        catch (Exception ex)
        {
            PatchHelper.Log(Message.StatusMarkerWriteFailed(ex));
        }
    }

    private static string[] MergeEvidence(params string[][] groups)
    {
        var lines = new List<string>();
        foreach (var group in groups)
            lines.AddRange(group);
        return lines.ToArray();
    }

    private static string SanitizeStatus(string value) => string.IsNullOrWhiteSpace(value) ? "<none>" : value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static bool ContainsStatus(string status, string value) => status?.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
    private static void AppendDeviceDiagnostics(List<string> lines)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        try
        {
            var diagnostics = AndroidGodotAppBridge.GetDeviceDiagnostics();
            if (string.IsNullOrWhiteSpace(diagnostics))
                return;
            foreach (var line in diagnostics.Split('\n'))
            {
                var clean = SanitizeStatus(line);
                if (clean != "<none>")
                    lines.Add(clean);
            }
        }
        catch (Exception ex)
        {
            lines.Add($"Device diagnostics: <unavailable:{ex.GetType().Name}>");
        }
    }

    private static partial class Message
    {
        internal static string MarkerCheckFailed(Exception ex) => $"[ShaderWarmup] NeedsWarmup check failed: {ex.Message}";
        internal static string MarkerMissing() => "[ShaderWarmup] NeedsWarmup=true (no marker file)";
        internal static string MarkerMatches(string content) => $"[ShaderWarmup] NeedsWarmup=false (marker {content} matches)";
        internal static string MarkerMismatch(string content, string expected) => $"[ShaderWarmup] NeedsWarmup=true (marker {content} != {expected}: the warm-up, game, Android version or GPU driver changed)";
        internal static string MarkerWriteFailed(Exception ex) => $"[ShaderWarmup] Failed to write version marker: {ex.Message}";
    }
}
