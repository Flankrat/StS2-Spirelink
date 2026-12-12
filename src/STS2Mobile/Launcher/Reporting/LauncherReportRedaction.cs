using System;
using System.Text.RegularExpressions;

namespace STS2Mobile.Launcher.Reporting;

// Removes private details from text before it leaves the phone in a report or a shared log:
// the app data path, credential lines, email addresses, Steam IDs, user names in paths and
// the signed-in account name.
internal static class LauncherReportRedaction
{
    internal static string Redact(string log, string accountName, string dataDirectory)
    {
        var text = string.IsNullOrWhiteSpace(log) ? "No launcher log is available yet." : log;
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            text = text.Replace(dataDirectory, "[app data]", StringComparison.OrdinalIgnoreCase);
            text = text.Replace(dataDirectory.Replace('\\', '/'), "[app data]", StringComparison.OrdinalIgnoreCase);
        }
        // Drop complete credential-bearing lines, including JSON and query-string values.
        text = Regex.Replace(text,
            @"(?im)^.*(?:password|passwd|access[_ -]?token|refresh[_ -]?token|session[_ -]?(?:token|id|key)|authorization|bearer|cookie|steam[_ -]?guard(?:[_ -]?code)?|auth[_ -]?code|api[_ -]?key|secret|account[_ -]?name|username)\s*[""']?\s*[:=].*$",
            "[private authentication detail removed]");
        // Secrets written without ":" or "=" ("token abc…", "Bearer abc…"), and bare JWTs such as
        // Steam's refresh and access tokens wherever they appear.
        text = Regex.Replace(text, @"(?i)\b(token|bearer)\s+[A-Za-z0-9._~+/-]{16,}=*", "$1 [removed]");
        text = Regex.Replace(text, @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", "[token]");
        // Shared-storage paths ("/storage/emulated/0/...", "/sdcard/...") can name the user's own
        // folders and files; keep only the app's own part after Android/data.
        text = Regex.Replace(text, @"(/storage/emulated/\d+|/sdcard)(/[^\s""']*)?", m =>
        {
            var rest = m.Groups[2].Value;
            var app = rest.IndexOf("/Android/data/", StringComparison.Ordinal);
            return "[storage]" + (app >= 0 ? rest[app..] : "");
        });
        // Older builds logged the typed name ("Authenticating as 'name'"); such logs may still be
        // shared, and the name isn't the saved one when that sign-in failed.
        text = Regex.Replace(text, @"(?i)\b(authenticating|signing in|logging in|logged in) as\s+'[^'\r\n]*'", "$1 as '[account]'");
        // Older builds also logged "Authentication successful for 'name'".
        text = Regex.Replace(text, @"(?i)\b(authentication successful) for\s+'[^'\r\n]*'", "$1 for '[account]'");
        text = Regex.Replace(text, @"(?i)\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[email]");
        text = Regex.Replace(text, @"\b7656119\d{10}\b", "[Steam ID]");
        text = Regex.Replace(text, @"(?i)([A-Z]:[\\/]Users[\\/]|/home/|/Users/)[^\\/\s]+", "$1[user]");
        if (!string.IsNullOrWhiteSpace(accountName))
            text = Regex.Replace(text, @"(?<![\w])" + Regex.Escape(accountName) + @"(?![\w])", "[account]", RegexOptions.IgnoreCase);
        return text;
    }
}
