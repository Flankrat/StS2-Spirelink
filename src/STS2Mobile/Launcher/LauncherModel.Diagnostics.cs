namespace STS2Mobile.Launcher;

internal partial class LauncherModel
{
    private enum DiagnosticsReadinessScope
    {
        FullRuntime,
        DownloadedState,
    }

    internal string WriteDiagnosticsReport()
        => CreateDiagnosticsSnapshot(DiagnosticsReadinessScope.FullRuntime).WriteDiagnosticsReport();

    internal string BuildDiagnosticsSummaryForDisplay()
        => CreateDiagnosticsSnapshot(DiagnosticsReadinessScope.DownloadedState).BuildDiagnosticsSummary();

    internal string BuildRawErrorLogForClipboard()
        => CreateDiagnosticsSnapshot(DiagnosticsReadinessScope.DownloadedState).BuildRawErrorLog();

    // Writes the launcher log to a file and returns its path, for the Export launcher log button.
    internal string WriteRawErrorLogFile()
        => CreateDiagnosticsSnapshot(DiagnosticsReadinessScope.DownloadedState).WriteRawErrorLog();

    // The launcher log with private details removed, for a bug report.
    internal string BuildRedactedIssueLog()
        => Redact(BuildRawErrorLogForClipboard());

    // Same redaction for any other text that goes into a report (player description, crash text).
    internal string Redact(string text)
        => Reporting.LauncherReportRedaction.Redact(text, _credentialStore.AccountNameOrEmpty(), _dataDir);

    internal string DataDirectory => _dataDir;

    private LauncherDiagnostics.Snapshot CreateDiagnosticsSnapshot(DiagnosticsReadinessScope readinessScope)
    {
        var branch = LauncherPreferences.ReadGameBranch();
        var readiness = readinessScope switch
        {
            DiagnosticsReadinessScope.FullRuntime => LauncherLaunchReadiness.Evaluate(
                _dataDir,
                branch,
                "diagnostics snapshot readiness"
            ),
            _ => LauncherLaunchReadiness.EvaluateDownloadedState(
                _dataDir,
                branch,
                "diagnostics display downloaded-state readiness"
            ),
        };
        return new LauncherDiagnostics.Snapshot(
            _dataDir,
            _credentialStore.AccountNameOrEmpty(),
            _credentialStore.HasUsableCredentials(),
            readiness,
            _sessionState.ToString(),
            _failReason
        );
    }
}
