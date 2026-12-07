using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

// "Restore a backup" in the Saves drawer: pick one of the local backups SaveSnapshots took before
// saves were replaced, confirm, and put it back. Runs as a save operation, so it never overlaps a
// sync.
internal sealed partial class LauncherController
{
    private void SaveRestorePressed()
    {
        var snapshots = SaveSyncService.ListSnapshots();
        if (snapshots.Count == 0)
        {
            _view.ShowMessage(
                "No backups yet. A backup is taken automatically before saves from Steam replace the ones on this device.");
            return;
        }
        var labels = snapshots.Select(BackupLabel).ToList();
        _view.ShowChoiceDialog("Restore which backup? Times are this device's local time.", labels, index =>
        {
            var chosen = snapshots[index];
            _view.ShowConfirmation(
                $"Replace the saves on this device with the backup from {labels[index]}? The current saves are backed up first, and the next sync sends the restored saves to Steam Cloud.",
                () => StartRestore(chosen.Name),
                confirmText: "Restore",
                cancelText: "Cancel");
        });
    }

    // "Dec 7, 14:05 - before saves from Steam (12 files)"
    internal static string BackupLabel(SaveSnapshots.Snapshot snapshot)
    {
        var why = snapshot.Reason switch
        {
            "before-steam-saves" => "before saves from Steam",
            "before-restore" => "before a restore",
            _ => snapshot.Reason,
        };
        var local = snapshot.TakenUtc.ToLocalTime();
        return $"{local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture)} - {why} ({snapshot.FileCount} files)";
    }

    private void StartRestore(string name)
    {
        // Not while Play is waiting to launch (see StartSaveSync).
        if (Volatile.Read(ref _launchAfterSaveSyncPending) != 0)
            return;
        if (Interlocked.CompareExchange(ref _saveSyncRunning, 1, 0) != 0)
        {
            _view.SetStatus("A save sync is running. Try the restore again when it finishes.", LauncherStatusSeverity.Warning);
            return;
        }
        _view.SetSaveSyncControlsDisabled(true);
        _view.SetStatus("Restoring the backup...", LauncherStatusSeverity.Working);
        // Recorded as the running save operation, so Play waits for it (LaunchAfterSaveSync)
        // instead of starting the game on half-restored saves. No cancellation source on purpose:
        // a restore is a quick local copy, and stopping it halfway would leave mixed saves.
        Volatile.Write(ref _saveSyncCancellation, null);
        _saveSyncTask = Task.Run(async () =>
        {
            string error;
            try
            {
                error = await SaveSyncService.RestoreSnapshotAsync(name, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = "The backup could not be restored: " + ex.Message;
            }
            ReleaseSaveSyncOperation();
            QueueSaveSyncUiCompletion(() =>
            {
                _view.SetSaveSyncControlsDisabled(false);
                if (error == null)
                    _view.SetStatus("Backup restored. Sync to send it to Steam Cloud.", LauncherStatusSeverity.Ready);
                else
                    _view.SetStatus(error, LauncherStatusSeverity.Warning);
                ApplySaveSyncPresentation(LauncherSaveSyncPresentation.FromStatus(SaveSyncService.GetStatusSnapshot()));
            });
        });
    }
}
