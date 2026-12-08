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
