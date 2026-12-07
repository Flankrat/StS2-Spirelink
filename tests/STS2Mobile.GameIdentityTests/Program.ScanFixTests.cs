using System;
using System.Threading;
using System.Threading.Tasks;
using STS2Mobile.Launcher;
using STS2Mobile.Launcher.Reporting;
using STS2Mobile.Steam.Multiplayer;
using STS2Mobile.Steam.Workshop;

namespace STS2Mobile.GameIdentityTests;

// Tests for the fixes from the Dec 7 2026 bug scan.
internal static partial class Program
{
    // Workshop direct downloads have no hash, so only Steam hosts over HTTPS are allowed.
    private static void WorkshopUrlIsSecured()
    {
        True(SteamWorkshopDownloader.SecureWorkshopUrl("http://cloud-3.steamusercontent.com/ugc/1/2/")
                == "https://cloud-3.steamusercontent.com/ugc/1/2/",
            "http Steam UGC URL is upgraded to https");
        True(SteamWorkshopDownloader.SecureWorkshopUrl("https://steamusercontent-a.akamaihd.net/ugc/1/")
                .StartsWith("https://steamusercontent-a.akamaihd.net/", StringComparison.Ordinal),
            "Steam's Akamai UGC host is allowed");
        Throws(() => SteamWorkshopDownloader.SecureWorkshopUrl("https://evil.example.com/mod.zip"), "non-Steam host refused");
        Throws(() => SteamWorkshopDownloader.SecureWorkshopUrl("https://steamusercontent.com.evil.example/x"), "look-alike host refused");
        Throws(() => SteamWorkshopDownloader.SecureWorkshopUrl("https://other-akamaihd.net/x"), "other Akamai customers refused");
        Throws(() => SteamWorkshopDownloader.SecureWorkshopUrl("file:///data/x.zip"), "file: URL refused");
    }

    // Reports leave the phone redacted: tokens without a key, JWTs and shared-storage paths too.
    private static void ReportRedactionCoversTokensAndStorage()
    {
        var jwt = "eyJhbGciOiJFZERTQSJ9.eyJzdWIiOiI3NjU2MTE5MDAwMDAwMDAwMCJ9.c2lnbmF0dXJlc2lnbmF0dXJl";
        var text = LauncherReportRedaction.Redact(
            $"token abcdefghijklmnopqrstuvwxyz0123\nrefresh {jwt}\nopened /storage/emulated/0/Download/my-notes.txt\n"
            + "app file /storage/emulated/0/Android/data/com.flankrat.sts2spirelink/files/a.log\nhello PlayerOne",
            "PlayerOne",
            "/data/user/0/com.flankrat.sts2spirelink");
        True(!text.Contains("abcdefghijklmnopqrstuvwxyz0123", StringComparison.Ordinal), "token value removed");
        True(!text.Contains(jwt, StringComparison.Ordinal), "JWT removed");
        True(!text.Contains("my-notes", StringComparison.Ordinal), "user's shared-storage file name removed");
        True(text.Contains("[storage]/Android/data/com.flankrat.sts2spirelink/files/a.log", StringComparison.Ordinal), "app's own storage part kept");
        True(!text.Contains("PlayerOne", StringComparison.Ordinal), "account name removed");
    }

    // A logged relay settings object must not print its passwords.
    private static void RelaySettingsToStringHidesPasswords()
    {
        var relay = new RelaySettings("turn.example:3478", "user", "s3cret-pass", false);
        True(!relay.ToString().Contains("s3cret-pass", StringComparison.Ordinal), "ToString hides passwords");
        True(!$"{relay}".Contains("s3cret-pass", StringComparison.Ordinal), "interpolation hides passwords");
    }

    // Pause reports true only when the work really stopped because of it.
    private static void DownloadPauseReportsOnlyRealPauses()
    {
        var lifetime = new LauncherDownloadLifetime();
        var running = lifetime.TryRunAsync(token => Task.Delay(Timeout.Infinite, token), pausable: true);
        True(lifetime.PauseAsync().GetAwaiter().GetResult(), "pausing a running download reports paused");
        try { running.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }

        True(!lifetime.PauseAsync().GetAwaiter().GetResult(), "nothing running: not paused");

        var gate = new TaskCompletionSource<bool>();
        var repair = lifetime.TryRunAsync(_ => gate.Task, pausable: false);
        True(!lifetime.PauseAsync().GetAwaiter().GetResult(), "a repair can't be paused");
        gate.SetResult(true);
        repair.GetAwaiter().GetResult();
    }

    // Only this code's own artifact names count as a pack's staging/backup/rejected folders; a
    // branch whose folder name merely starts the same way is someone else's.
    private static void RuntimePackArtifactNamesAreExact()
    {
        var id = Guid.NewGuid().ToString("N");
        var id2 = Guid.NewGuid().ToString("N");
        True(RuntimePackPromoter.IsOwnedArtifactName("public.backup." + id, "public"), "real backup name");
        True(RuntimePackPromoter.IsOwnedArtifactName("public.rejected." + id, "public"), "real rejected name");
        True(RuntimePackPromoter.IsOwnedArtifactName("public.staging." + id + "." + id2, "public"), "real staging name");
        True(!RuntimePackPromoter.IsOwnedArtifactName("public.backup.x-1a2b3c4d", "public"), "branch 'public.backup.x' is not a backup");
        True(!RuntimePackPromoter.IsOwnedArtifactName("public.backup." + id + "-1a2b3c4d", "public"), "look-alike with a branch hash is not a backup");
        True(!RuntimePackPromoter.IsOwnedArtifactName("public.staging." + id, "public"), "staging needs both ids");
        True(!RuntimePackPromoter.IsOwnedArtifactName("publicx.backup." + id, "public"), "other pack name");
    }

    private static void Throws(Action action, string message)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            return;
        }
        True(false, message);
    }
}
