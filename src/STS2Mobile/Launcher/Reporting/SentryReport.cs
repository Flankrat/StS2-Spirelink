using System;

namespace STS2Mobile.Launcher.Reporting;

// What one report to Sentry contains. Every text field must already be redacted
// (LauncherReportRedaction) before it is put here; SpirelinkSentry sends it as it is.
internal sealed class SentryReport
{
    internal SentryReportKind Kind { get; init; }
    // Optional words from the player ("what went wrong?"), user reports only.
    internal string Description { get; init; } = "";
    // Full exception text (type, message, stack trace) for crash reports; empty otherwise.
    internal string ExceptionText { get; init; } = "";
    // Where a crash came from: "managed" (C#), "android" (Java) or "native" (C/C++).
    internal string CrashSource { get; init; } = "";
    // A native (C/C++) crash from Android's tombstone; set instead of ExceptionText.
    internal NativeCrashInfo Native { get; init; }
    // The redacted launcher log, sent as a text attachment.
    internal string Log { get; init; } = "";
    // For native crashes: the redacted log lines Android kept from just before the crash.
    internal string CrashLogcat { get; init; } = "";
    internal SentryReportContext Context { get; init; } = new();
}

internal enum SentryReportKind
{
    UserReport,
    Crash,
}

// Technical details only. Never the Steam account, tokens, saves or file paths.
internal sealed class SentryReportContext
{
    internal string AppVersionName { get; init; } = "unknown";
    internal string AppVersionCode { get; init; } = "unknown";
    internal string AndroidRelease { get; init; } = "";
    internal string AndroidSdk { get; init; } = "";
    internal string DeviceManufacturer { get; init; } = "";
    internal string DeviceModel { get; init; } = "";
    internal string Abis { get; init; } = "";
    internal string GameBranch { get; init; } = "";

    // Reads the key=value lines of GodotApp.getDeviceDiagnostics.
    internal static SentryReportContext FromDeviceDiagnostics(
        string deviceDiagnostics,
        string versionName,
        string versionCode,
        string gameBranch
    )
    {
        string Value(string key)
        {
            foreach (var line in (deviceDiagnostics ?? "").Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key + "=", StringComparison.Ordinal))
                    return trimmed[(key.Length + 1)..];
            }
            return "";
        }

        return new SentryReportContext
        {
            AppVersionName = string.IsNullOrWhiteSpace(versionName) ? "unknown" : versionName,
            AppVersionCode = string.IsNullOrWhiteSpace(versionCode) ? "unknown" : versionCode,
            AndroidRelease = Value("release"),
            AndroidSdk = Value("sdk"),
            DeviceManufacturer = Value("manufacturer"),
            DeviceModel = Value("model"),
            Abis = Value("supportedAbis"),
            GameBranch = gameBranch ?? "",
        };
    }
}
