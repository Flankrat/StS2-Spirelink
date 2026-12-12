using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using STS2Mobile.Launcher.Reporting;
using STS2Mobile.Patches;
using STS2Mobile.Steam;

namespace STS2Mobile.GameIdentityTests;

// Regression tests for the third repo scan's fixes.
internal static partial class Program
{
    // #2: a typed account name in an old-style log line never leaves the phone, even when the
    // sign-in failed and no name was saved (accountName null).
    private static void ReportRedactionHidesTypedAccountName()
    {
        var text = LauncherReportRedaction.Redact("[Auth] Authenticating as 'bob_the_tester'...\nok", null, null);
        True(!text.Contains("bob_the_tester"), "typed account name removed");
        True(text.Contains("ok"), "other lines kept");
    }

    // #20: names from other people can't add rich-text tags to the join list.
    private static void JoinListNamesAreEscaped()
    {
        Equal("[lb]img]x.png[lb]/img]", LanMultiplayerPatcher.EscapeBbcode("[img]x.png[/img]"), "tags escaped");
        Equal("Plain Name", LanMultiplayerPatcher.EscapeBbcode("Plain Name"), "plain name unchanged");
        Equal("", LanMultiplayerPatcher.EscapeBbcode(null), "null name");
    }

    // Steam's GetCMList answer becomes TCP server records (bad entries skipped, duplicates once).
    private static void TcpServerListParses()
    {
        var json = "{\"response\":{\"serverlist\":[\"162.254.199.181:27017\",\"162.254.199.181:27017\",\"bad\",\"1.2.3.4:27018\"],\"serverlist_websockets\":[\"x.steamserver.net:443\"],\"result\":1}}";
        var list = AndroidTcpServerListProvider.Parse(json);
        Equal(2, list.Count, "two TCP servers");
        Equal("162.254.199.181:27017", list[0].EndPoint.ToString(), "first server");
        Equal(0, AndroidTcpServerListProvider.Parse("{\"response\":{}}").Count, "no list, no servers");
    }

    // #14: with backups dated in the future (clock went back), a new backup still survives pruning.
    private static void NewBackupSurvivesFutureDatedOnes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "spirelink-snap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var snapshots = new SaveSnapshots(dir, keep: 3);
            var future = DateTimeOffset.UtcNow.AddYears(1);
            for (var i = 0; i < 3; i++)
                snapshots.Create(Files("future" + i), "test", future.AddMinutes(i));
            var name = snapshots.Create(Files("now"), "test", DateTimeOffset.UtcNow);
            True(name != null, "backup taken");
            True(snapshots.List().Any(s => s.Name == name), "the backup just taken is kept");
            Equal(3, snapshots.List().Count, "still at most 3 backups");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }

        static Dictionary<string, byte[]> Files(string content)
            => new() { ["profile1/saves/progress.save"] = Encoding.UTF8.GetBytes(content) };
    }
}
