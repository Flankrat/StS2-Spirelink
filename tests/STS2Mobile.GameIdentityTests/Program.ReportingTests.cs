using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using STS2Mobile.Launcher.Reporting;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // Private details must not survive into a report.
    private static void ReportRedactionRemovesPrivateDetails()
    {
        var raw = "Build: 429\nAccountName: alice\nPassword=hide-me\n{\"refresh_token\":\"secret-token\"}\n"
            + "Authorization: Bearer private-token\nSteamGuard=12345\nalice@example.com 76561198012345678\n"
            + "C:\\Users\\alice\\game\\error.log\n/data/user/0/launcher/files/log.txt\nFailure: A&B";
        var clean = LauncherReportRedaction.Redact(raw, "alice", "/data/user/0/launcher/files");
        foreach (var privateValue in new[] { "alice", "hide-me", "secret-token", "private-token", "12345", "76561198012345678", "/data/user/0/launcher/files" })
            if (clean.Contains(privateValue, StringComparison.Ordinal))
                throw new InvalidOperationException("Private data survived redaction: " + privateValue);
        if (!clean.Contains("Failure: A&B", StringComparison.Ordinal))
            throw new InvalidOperationException("Redaction removed an ordinary log line.");
        if (!LauncherReportRedaction.Redact("Account: a\nFatal crash", "a", "").Contains("Fatal crash", StringComparison.Ordinal))
            throw new InvalidOperationException("Short account names corrupted unrelated log messages.");
    }

    // The envelope Sentry receives: header, event, then the log attachment, each with a correct length.
    private static void SentryEnvelopeIsWellFormed()
    {
        var report = new SentryReport
        {
            Kind = SentryReportKind.Crash,
            CrashSource = "managed",
            ExceptionText = "System.InvalidOperationException: Broken thing\n"
                + "   at STS2Mobile.Launcher.Foo.Bar() in /src/Foo.cs:line 12\n"
                + "   at MegaCrit.Sts2.Core.Game.Run()\n",
            Log = "line one\nline two\n",
            Context = SentryReportContext.FromDeviceDiagnostics(
                "model=CPH2653\nmanufacturer=OnePlus\nrelease=15\nsdk=35\nsupportedAbis=arm64-v8a",
                "0.1.0-dev26-localtest", "100029", "public"),
        };
        var eventId = new string('a', 32);
        var envelope = SpirelinkSentry.BuildEnvelope(report, eventId, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        // Walk the items the way Sentry does: a header line, then exactly "length" bytes.
        var position = Array.IndexOf(envelope, (byte)'\n');
        using (var header = JsonDocument.Parse(Encoding.UTF8.GetString(envelope, 0, position)))
            Equal(eventId, header.RootElement.GetProperty("event_id").GetString(), "Envelope header event id");
        position++;
        var itemTypes = new System.Collections.Generic.List<string>();
        JsonElement eventRoot = default;
        while (position < envelope.Length)
        {
            var lineEnd = Array.IndexOf(envelope, (byte)'\n', position);
            using var itemHeader = JsonDocument.Parse(Encoding.UTF8.GetString(envelope, position, lineEnd - position));
            var type = itemHeader.RootElement.GetProperty("type").GetString();
            var length = itemHeader.RootElement.GetProperty("length").GetInt32();
            itemTypes.Add(type);
            var payload = Encoding.UTF8.GetString(envelope, lineEnd + 1, length);
            if (type == "event")
                eventRoot = JsonDocument.Parse(payload).RootElement.Clone();
            if (type == "attachment")
                Equal("line one\nline two\n", payload, "Log attachment bytes");
            position = lineEnd + 1 + length + 1;
        }
        Equal("event,attachment", string.Join(",", itemTypes), "Envelope items");
        Equal("fatal", eventRoot.GetProperty("level").GetString(), "Crash level");
        Equal("sts2-spirelink@0.1.0-dev26-localtest", eventRoot.GetProperty("release").GetString(), "Release");
        Equal("development", eventRoot.GetProperty("environment").GetString(), "Dev builds go to the development environment");
        Equal("launcher", eventRoot.GetProperty("tags").GetProperty("area").GetString(), "Area from the newest frame");
        var exception = eventRoot.GetProperty("exception").GetProperty("values")[0];
        Equal("System.InvalidOperationException", exception.GetProperty("type").GetString(), "Exception type");
        Equal("Broken thing", exception.GetProperty("value").GetString(), "Exception message");
        var frames = exception.GetProperty("stacktrace").GetProperty("frames");
        // Oldest first: the game frame, then ours (newest last).
        Equal("MegaCrit.Sts2.Core.Game.Run()", frames[0].GetProperty("function").GetString(), "Oldest frame first");
        Equal(12, frames[1].GetProperty("lineno").GetInt32(), "Line number kept");
        Equal("Foo.cs", frames[1].GetProperty("filename").GetString(), "Only the file name, never the full path");
    }

    private static void SentryCrashAreasAndJavaFrames()
    {
        Equal("game", SpirelinkSentry.ClassifyArea("X: y\n   at System.Linq.Enumerable.First()\n   at MegaCrit.Sts2.Core.Cards.Play()"), "Runtime frames are skipped");
        Equal("engine", SpirelinkSentry.ClassifyArea("X: y\n   at Godot.Node.AddChild()"), "Godot frames");
        Equal("patching", SpirelinkSentry.ClassifyArea("X: y\n   at HarmonyLib.Harmony.Patch()"), "Harmony frames");
        Equal("other", SpirelinkSentry.ClassifyArea("no stack at all"), "No frames");
        var java = "java.lang.IllegalStateException: bad\n\tat com.game.sts2launcher.GodotApp.onCreate(GodotApp.java:120)\n\tat android.app.Activity.performCreate(Activity.java:9000)";
        var frames = SpirelinkSentry.ParseFrames(java);
        Equal(2, frames.Count, "Java frames parsed");
        Equal("com.game.sts2launcher.GodotApp.onCreate", frames[0].Function, "Java function");
        Equal(120, frames[0].Line, "Java line");
        Equal("launcher", SpirelinkSentry.ClassifyArea(java), "Java launcher crash");
        Equal("java.lang.IllegalStateException", SpirelinkSentry.ParseExceptionHeader(java).Type, "Java exception type");
    }

    // A player report must not end up merged with someone else's into one Sentry issue.
    private static void SentryUserReportsStaySeparate()
    {
        var report = new SentryReport { Kind = SentryReportKind.UserReport, Description = "Crashed on map" };
        using var doc = JsonDocument.Parse(SpirelinkSentry.BuildEventJson(report, "b0b0", DateTimeOffset.UtcNow));
        Equal("Player report: Crashed on map", doc.RootElement.GetProperty("message").GetProperty("formatted").GetString(), "Message");
        Equal("b0b0", doc.RootElement.GetProperty("fingerprint")[1].GetString(), "Fingerprint per report");
        Equal("info", doc.RootElement.GetProperty("level").GetString(), "User report level");
    }

    // Crashes are offered once, and only for the build that wrote them.
    private static void CrashReportsOnlyForThisBuild()
    {
        var root = Path.Combine(Path.GetTempPath(), "spirelink-crash-test-" + Guid.NewGuid().ToString("N"));
        var internalDir = Path.Combine(root, "files");
        Directory.CreateDirectory(internalDir);
        try
        {
            CrashReportStore.RecordManaged(root, "System.Exception: now");
            var folder = Path.Combine(root, CrashReportStore.FolderName);
            File.WriteAllText(Path.Combine(folder, "pending-old.json"),
                "{\"buildId\":\"0000\",\"source\":\"managed\",\"text\":\"System.Exception: old\"}");
            File.WriteAllText(Path.Combine(internalDir, CrashReportStore.AndroidExceptionFileName),
                "UTC millis: 1\nThread: main\nVersion: 1.0-dev (7)\n\njava.lang.RuntimeException: java crash\n\tat a.b.C.d(C.java:1)");

            var pending = CrashReportStore.CollectPending(root, internalDir, "1.0-dev", "7");
            Equal(2, pending.Count, "This build's C# crash and the matching Java crash");
            if (File.Exists(Path.Combine(folder, "pending-old.json")))
                throw new InvalidOperationException("A crash from another build was kept.");
            var android = pending.Single(p => p.Source == "android");
            if (!android.Text.StartsWith("java.lang.RuntimeException", StringComparison.Ordinal))
                throw new InvalidOperationException("Java crash header lines were not stripped: " + android.Text);

            // Asked once: the Java crash is not offered again, the C# one until it is discarded.
            var again = CrashReportStore.CollectPending(root, internalDir, "1.0-dev", "7");
            Equal(1, again.Count, "Second start offers only the undecided C# crash");
            CrashReportStore.Discard(again[0]);
            Equal(0, CrashReportStore.CollectPending(root, internalDir, "1.0-dev", "7").Count, "Nothing after the player decided");

            // A Java crash written by another version is never offered.
            File.WriteAllText(Path.Combine(internalDir, CrashReportStore.AndroidExceptionFileName),
                "Version: 0.9 (6)\n\njava.lang.RuntimeException: old");
            Equal(0, CrashReportStore.CollectPending(root, internalDir, "1.0-dev", "7").Count, "Older-version Java crash dropped");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
