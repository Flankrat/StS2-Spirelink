using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using STS2Mobile.Steam;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // Local save backups: content round-trips, identical content is not backed up twice, only
    // the newest are kept, and a backup cannot write outside the save folder.
    private static void SaveSnapshotsKeepRestorableBackups()
    {
        var dir = Path.Combine(Path.GetTempPath(), "spirelink-snapshots-" + Guid.NewGuid().ToString("N"));
        try
        {
            var snapshots = new SaveSnapshots(dir, keep: 3);
            var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
            var files = new Dictionary<string, byte[]>
            {
                ["profile1/saves/current_run.save"] = Encoding.UTF8.GetBytes("run"),
                ["profile1/saves/progress.save"] = Encoding.UTF8.GetBytes("progress"),
            };
            var first = snapshots.Create(files, "before-steam-saves", t0);
            Equal(true, first != null, "First backup taken");
            Equal(true, snapshots.Create(files, "before-steam-saves", t0.AddMinutes(1)) == null, "Same content: no second backup");

            var read = snapshots.Read(first);
            Equal("progress", Encoding.UTF8.GetString(read["profile1/saves/progress.save"]), "Content round-trips");
            Equal(2, snapshots.List()[0].FileCount, "File count");
            Equal("before-steam-saves", snapshots.List()[0].Reason, "Reason kept");

            for (var i = 0; i < 4; i++)
            {
                files["profile1/saves/progress.save"] = Encoding.UTF8.GetBytes("progress " + i);
                snapshots.Create(files, "before-restore", t0.AddHours(i + 1));
            }
            var list = snapshots.List();
            Equal(3, list.Count, "Only the newest three kept");
            Equal(t0.AddHours(4), list[0].TakenUtc, "Newest first");

            Throws<ArgumentException>(() => snapshots.Read("../outside.zip"), "Names cannot leave the backup folder");
            Equal(SaveSnapshots.ContentHash(files), SaveSnapshots.ContentHash(new Dictionary<string, byte[]>(files)), "Hash is stable");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
