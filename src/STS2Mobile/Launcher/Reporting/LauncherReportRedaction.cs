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
        text = Regex.Replace(text, @"(?i)\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[email]");
        text = Regex.Replace(text, @"\b7656119\d{10}\b", "[Steam ID]");
        text = Regex.Replace(text, @"(?i)([A-Z]:[\\/]Users[\\/]|/home/|/Users/)[^\\/\s]+", "$1[user]");
        if (!string.IsNullOrWhiteSpace(accountName))
            text = Regex.Replace(text, @"(?<![\w])" + Regex.Escape(accountName) + @"(?![\w])", "[account]", RegexOptions.IgnoreCase);
        return text;
    }
}
