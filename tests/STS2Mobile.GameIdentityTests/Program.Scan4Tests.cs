using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using STS2Mobile.Launcher;
using STS2Mobile.Launcher.Reporting;
using STS2Mobile.Patches;
using STS2Mobile.Steam;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.GameIdentityTests;

// Regression tests for the fourth repo scan's fixes (Steam, launcher, patches).
internal static partial class Program
{
    // Older builds logged "Authentication successful for 'name'"; the scrubber only knew the
    // "as 'name'" form, so such a line kept the account name after Sign out.
    private static void ReportRedactionHidesSuccessfulSignInName()
    {
        var text = LauncherReportRedaction.Redact("[Auth] Authentication successful for 'carol_plays'\nok", null, null);
        True(!text.Contains("carol_plays"), "account name removed");
        True(text.Contains("Authentication successful"), "the event itself kept");
    }

    // A relay.cfg line without "=" must not be quoted back: it may be a password.
    private static void RelaySettingsErrorsNeverQuoteTheLine()
    {
        try
        {
            RelaySettings.Parse("server=relay.example.com:3478\npassword hunter2\n");
        }
        catch (FormatException e)
        {
            True(!e.Message.Contains("hunter2"), "password not in the error");
            True(e.Message.Contains("line 2"), "error names the line");
            return;
        }
        throw new Exception("a line without '=' was accepted");
    }

    // LAN beacon names: no control characters (forged log lines), cut at a whole character.
    private static void LanHostnamesAreCleaned()
    {
        Equal("host  fake log line", LanMultiplayerPatcher.CleanHostname("host\n\rfake log line"), "control characters become spaces");
        var emoji = "\U0001F600"; // two UTF-16 units
        var name = new string('a', 63) + emoji;
        var cleaned = LanMultiplayerPatcher.CleanHostname(name);
        True(cleaned.Length == 63, "a split emoji is dropped whole, not halved");
        True(!char.IsHighSurrogate(cleaned[^1]), "no lone surrogate at the end");
        Equal("short", LanMultiplayerPatcher.CleanHostname("short"), "plain name unchanged");
    }

    // A Workshop file entry named "." resolved to the item folder itself.
    private static void WorkshopFileEntriesMustBeInsideTheItemFolder()
    {
        var resolve = typeof(DepotDownloader).GetMethod("ResolveWorkshopDepotPath", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("ResolveWorkshopDepotPath not found");
        var root = Path.Combine(Path.GetTempPath(), "sts2-workshop-" + Guid.NewGuid().ToString("N"));
        foreach (var bad in new[] { ".", "./", "../x", "a/../../x" })
        {
            try
            {
                resolve.Invoke(null, new object[] { root, bad });
                throw new Exception($"'{bad}' was accepted");
            }
            catch (TargetInvocationException e) when (e.InnerException is IOException)
            {
                // rejected, as it should be
            }
        }
        var good = (string)resolve.Invoke(null, new object[] { root, "mod/file.pck" });
        True(good.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal), "a normal entry resolves inside");
    }

    // Mod toggles from two threads at once each kept only their own change before the lock.
    private static void ConcurrentModTogglesAreAllKept()
    {
        var previous = Environment.GetEnvironmentVariable(AppPaths.LauncherPreviewDataDirEnvironmentVariable);
        var dataDir = Path.Combine(Path.GetTempPath(), "sts2-modsel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Environment.SetEnvironmentVariable(AppPaths.LauncherPreviewDataDirEnvironmentVariable, dataDir);
        try
        {
            var keys = Enumerable.Range(1, 24).Select(i => "workshop:" + i).ToArray();
            Parallel.ForEach(keys, new ParallelOptions { MaxDegreeOfParallelism = 8 },
                key => LauncherModSelectionState.SetModEnabled(key, true));
            var document = LauncherModSelectionState.Load();
            foreach (var key in keys)
                True(document.EnabledMods.TryGetValue(key, out var on) && on, $"{key} kept");
            var folder = Path.GetDirectoryName(AppPaths.AppPrivateModSelectionPath)!;
            True(!Directory.EnumerateFiles(folder, "*.tmp").Any(), "no temp files left behind");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.LauncherPreviewDataDirEnvironmentVariable, previous);
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }
    }

    // The all-or-nothing text writer: replaces the file, leaves no temp files, both modes.
    private static void AtomicTextWritesReplaceWholeFiles()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sts2-atomic-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "setting.txt");
        try
        {
            AtomicFileWriter.WriteAllText(path, "first value that is long");
            AtomicFileWriter.WriteAllText(path, "2", durable: false);
            Equal("2", File.ReadAllText(path), "contents replaced, nothing of the longer old text left");
            AtomicFileWriter.WriteAllText(path, "3");
            Equal("3", File.ReadAllText(path), "durable write replaced it too");
            True(Directory.GetFiles(folder).Length == 1, "no temp files left behind");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }
}
