using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Launcher.Reporting;
using STS2Mobile.Patches;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

// Bug and crash reports, sent to Spirelink's Sentry project. The rule for both: the player is
// asked first, every time, and is told what a report contains. Nothing is sent otherwise.
internal sealed partial class LauncherDiagnosticsCoordinator
{
    private static string ReportContentsText(string lead = "It includes")
        => lead + " the launcher log with account names, Steam IDs, email addresses and file paths removed, "
            + "plus technical details: app version, game version branch, Android version and phone model. "
            + "It never includes your password, login tokens or saves.";

    private int _reportSending;
    private bool _pendingCrashesOffered;

    // Help > Send a bug report.
    internal void ReportBugPressed() => RunDiagnosticsAction("Bug report could not be prepared", () =>
    {
        _view.ShowReportDialog(
            "Send a bug report to the Spirelink developer?\n\n" + ReportContentsText(),
            "What went wrong? (optional)",
            description => SendReport(new SentryReport
            {
                Kind = SentryReportKind.UserReport,
                Description = string.IsNullOrWhiteSpace(description) ? "" : _model.Redact(description).Trim(),
                Log = _model.BuildRedactedIssueLog(),
                Context = BuildReportContext(),
            }, crash: null));
    });

    // Called once after the launcher is up: offers crashes from this build that the player has
    // not decided on. Older-build crashes are dropped without asking (CrashReportStore).
    internal void OfferPendingCrashReports()
    {
        if (_pendingCrashesOffered || !OperatingSystem.IsAndroid())
            return;
        _pendingCrashesOffered = true;
        try
        {
            var pending = CrashReportStore.CollectPending(
                _model.DataDirectory,
                AndroidGodotAppBridge.GetInternalFilesDirPath(),
                AndroidGodotAppBridge.GetVersionName(),
                AndroidGodotAppBridge.GetVersionCode().ToString()
            );
            if (pending.Count == 0)
                return;
            PatchHelper.Log($"[Report] {pending.Count} crash report(s) from this build are waiting for the player's choice.");
            OfferWhenVisible(pending);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Report] Pending crash check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // The Steam sign-in panel is an Android view drawn on top of the launcher, so a question shown
    // under it could not be seen or answered (found on the emulator). Wait until it is closed.
    private void OfferWhenVisible(System.Collections.Generic.List<CrashReportStore.PendingCrash> pending)
    {
        var panelOpen = false;
        try
        {
            panelOpen = AndroidGodotAppBridge.IsSteamLoginCredentialPanelVisible();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Report] Sign-in panel state unknown: {ex.GetType().Name}");
        }
        if (!panelOpen || Engine.GetMainLoop() is not SceneTree tree)
        {
            OfferCrash(pending, 0);
            return;
        }
        tree.CreateTimer(2.0).Timeout += () => OfferWhenVisible(pending);
    }

    // One question per crash, one after another.
    private void OfferCrash(System.Collections.Generic.List<CrashReportStore.PendingCrash> pending, int index)
    {
        if (index >= pending.Count)
            return;
        var crash = pending[index];
        var what = crash.Source switch
        {
            "android" => "the app",
            "native" => "the game engine",
            _ => "Spirelink",
        };
        _view.ShowConfirmation(
            $"Last time, {what} closed because of an error. Send a crash report to the Spirelink developer?\n\n"
                + (crash.Native != null
                    ? "The report has the error details and the app's log lines from just before the crash. "
                    : "The report has the error details. ")
                + ReportContentsText("It also includes"),
            onConfirmed: () =>
            {
                SendReport(new SentryReport
                {
                    Kind = SentryReportKind.Crash,
                    ExceptionText = crash.Native == null ? _model.Redact(crash.Text) : "",
                    CrashSource = crash.Source,
                    Native = RedactNative(crash.Native),
                    CrashLogcat = crash.Native == null || crash.Native.Logcat.Count == 0
                        ? ""
                        : _model.Redact(string.Join("\n", crash.Native.Logcat)),
                    Log = _model.BuildRedactedIssueLog(),
                    Context = BuildReportContext(),
                }, crash);
                OfferCrash(pending, index + 1);
            },
            onCancelled: () =>
            {
                CrashReportStore.Discard(crash);
                PatchHelper.Log("[Report] Player declined a crash report; it was discarded.");
                OfferCrash(pending, index + 1);
            },
            confirmText: "Send report",
            cancelText: "Don't send"
        );
    }

    // The abort message is free text (it can hold a path or a name); frames are only addresses,
    // library file names and function names.
    private NativeCrashInfo RedactNative(NativeCrashInfo native)
    {
        if (native == null)
            return null;
        return new NativeCrashInfo
        {
            Signal = native.Signal,
            SignalNumber = native.SignalNumber,
            SignalCode = native.SignalCode,
            FaultAddress = native.FaultAddress,
            AbortMessage = string.IsNullOrEmpty(native.AbortMessage) ? "" : _model.Redact(native.AbortMessage),
            ThreadName = native.ThreadName,
            Description = native.Description,
            Frames = native.Frames,
        };
    }

    private SentryReportContext BuildReportContext()
    {
        string deviceDiagnostics = "", versionName = "", versionCode = "";
        if (OperatingSystem.IsAndroid())
        {
            try
            {
                deviceDiagnostics = AndroidGodotAppBridge.GetDeviceDiagnostics();
                versionName = AndroidGodotAppBridge.GetVersionName();
                versionCode = AndroidGodotAppBridge.GetVersionCode().ToString();
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"[Report] Device details unavailable: {ex.GetType().Name}");
            }
        }
        return SentryReportContext.FromDeviceDiagnostics(
            deviceDiagnostics,
            versionName,
            versionCode,
            LauncherPreferences.ReadGameBranch()
        );
    }

    // Sends in the background; the result is shown on the main thread.
    private void SendReport(SentryReport report, CrashReportStore.PendingCrash crash)
    {
        if (Interlocked.Exchange(ref _reportSending, 1) == 1)
        {
            _view.SetStatus("A report is already being sent. Please wait.", LauncherStatusSeverity.Information);
            return;
        }
        _view.SetStatus("Sending report...", LauncherStatusSeverity.Information);
        _ = Task.Run(async () =>
        {
            SpirelinkSentry.SendResult result;
            try
            {
                using var http = AndroidJavaHttpMessageHandler.CreateClient(SteamKit2.HttpClientPurpose.WebAPI);
                result = await SpirelinkSentry.SendAsync(report, http, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new SpirelinkSentry.SendResult(false, "", ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _reportSending, 0);
            }
            Callable.From(() => ShowReportResult(result, crash)).CallDeferred();
        });
    }

    private void ShowReportResult(SpirelinkSentry.SendResult result, CrashReportStore.PendingCrash crash)
    {
        if (result.Sent)
        {
            CrashReportStore.Discard(crash);
            var shortId = result.EventId.Length >= 8 ? result.EventId[..8] : result.EventId;
            PatchHelper.Log($"[Report] Report sent to Sentry, event {result.EventId}");
            UpdateViewIfAlive(() =>
            {
                _view.SetStatus($"Report sent. Thank you! Report ID: {shortId}", LauncherStatusSeverity.Information);
                _view.AppendLog($"Report sent. Report ID: {result.EventId}");
            });
            return;
        }
        // A C# crash that could not be sent keeps its file, so it is offered again next start.
        PatchHelper.Log($"[Report] Report could not be sent: {result.Problem}");
        UpdateViewIfAlive(() => _view.SetStatus("The report could not be sent. Check your connection and try again, or use Export launcher log.", LauncherStatusSeverity.Warning));
    }

    // The send can finish after Play launched the game, when the launcher's nodes are gone; the
    // result is already logged (and the crash file handled), so a freed view is simply skipped.
    private static void UpdateViewIfAlive(Action update)
    {
        try
        {
            update();
        }
        catch (ObjectDisposedException)
        {
            PatchHelper.Log("[Report] Launcher screen was closed before the report result arrived");
        }
    }
}
