using Godot;
using STS2Mobile;

namespace STS2Mobile.Launcher;

internal sealed partial class LauncherStartupRecoveryControlPanel
{
    private readonly struct StartupRecoveryDiagnosticsReport
    {
        private StartupRecoveryDiagnosticsReport(string dataDir)
        {
            DataDir = dataDir;
        }

        private string DataDir { get; }

        private static StartupRecoveryDiagnosticsReport Current()
            => new(OS.GetDataDir());

        private string Export()
        {
            var path = LauncherDiagnostics.WriteStartupRecoveryDiagnosticsReport(
                DataDir
            );
            PatchHelper.Log($"Startup recovery diagnostics written: {path}");
            return DiagnosticsExportResult.MessageFor(
                LauncherSharedTextFile.Share(path)
            );
        }

        // Saves the launcher log as a file and opens the share sheet (was a clipboard copy).
        private string CopyRawErrorLog()
        {
            var path = LauncherDiagnostics.WriteStartupRecoveryLauncherLog(DataDir);
            PatchHelper.Log($"Startup recovery launcher log written: {path}");
            return LauncherLogExportResult.MessageFor(
                LauncherSharedTextFile.Share(path)
            );
        }

        internal static string ExportCurrent()
            => Current().Export();

        internal static string CopyCurrentRawErrorLog()
            => Current().CopyRawErrorLog();
    }

    private readonly struct DiagnosticsExportResult
    {
        private DiagnosticsExportResult(LauncherSharedTextFile file)
        {
            File = file;
        }

        private LauncherSharedTextFile File { get; }

        private string Message()
            => File.Shared
                ? "Support report ready. The share sheet is open. Review the report before sending it."
                : "Support report ready, but the share sheet did not open. Return to the launcher and use Create support report.";

        internal static string MessageFor(LauncherSharedTextFile file)
            => new DiagnosticsExportResult(file).Message();
    }

    // Text shown on the recovery screen after the launcher log file was written.
    private static class LauncherLogExportResult
    {
        internal static string MessageFor(LauncherSharedTextFile file)
            => file.Shared
                ? "Launcher log exported. The share sheet is open. Review the log before sending it."
                : $"Launcher log saved, but the share sheet did not open.\n\nFile: {file.Path}";
    }

    private static string ExportDiagnosticsReport()
        => StartupRecoveryDiagnosticsReport.ExportCurrent();

    private static string CopyRawErrorLogReport()
        => StartupRecoveryDiagnosticsReport.CopyCurrentRawErrorLog();
}
