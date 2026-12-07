using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Launcher.Reporting;

// Sends reports to Spirelink's own Sentry project (sts2-spirelink).
//
// No Sentry SDK on purpose: the game ships its own Sentry.dll, and a second copy of that
// assembly in the same process would clash with it (and the APK must not carry game-folder
// files). Sentry's ingestion endpoint takes a plain "envelope" over HTTPS, which is all a
// report needs. Nothing here runs unless the player pressed Send.
internal static class SpirelinkSentry
{
    // A DSN's key is public by design (it can only submit events, not read them).
    internal const string Dsn = "https://6d71abb3c25c5893fa01904603d28bc3@o4512537928597504.ingest.us.sentry.io/4512559679995904";
    private const string PublicKey = "6d71abb3c25c5893fa01904603d28bc3";
    internal const string EnvelopeUrl = "https://o4512537928597504.ingest.us.sentry.io/api/4512559679995904/envelope/";
    private const string ClientName = "sts2-spirelink-launcher/1.0";
    // Keep the newest part of the log; Sentry accepts far more, but phones upload slowly.
    internal const int MaxLogBytes = 512 * 1024;
    private const int MaxDescriptionChars = 2000;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    internal static string NewEventId() => Guid.NewGuid().ToString("N");

    // Builds the envelope: header line, the event, then the log as a text attachment.
    internal static byte[] BuildEnvelope(SentryReport report, string eventId, DateTimeOffset now)
    {
        var eventJson = BuildEventJson(report, eventId, now);
        var logBytes = TailUtf8(report.Log ?? "", MaxLogBytes);

        using var stream = new MemoryStream();
        void WriteLine(byte[] bytes)
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.WriteByte((byte)'\n');
        }

        WriteLine(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["event_id"] = eventId,
            ["dsn"] = Dsn,
            ["sent_at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        })));
        WriteLine(Encoding.UTF8.GetBytes($"{{\"type\":\"event\",\"length\":{eventJson.Length}}}"));
        WriteLine(eventJson);
        void WriteAttachment(string fileName, byte[] bytes)
        {
            if (bytes.Length == 0)
                return;
            WriteLine(Encoding.UTF8.GetBytes(
                $"{{\"type\":\"attachment\",\"length\":{bytes.Length},\"filename\":\"{fileName}\",\"content_type\":\"text/plain\"}}"));
            WriteLine(bytes);
        }
        WriteAttachment("launcher-log.txt", logBytes);
        // Native crashes: the lines Android logged just before the crash, from the tombstone.
        WriteAttachment("crash-logcat.txt", TailUtf8(report.CrashLogcat ?? "", MaxLogBytes));
        return stream.ToArray();
    }

    internal static byte[] BuildEventJson(SentryReport report, string eventId, DateTimeOffset now)
    {
        var context = report.Context ?? new SentryReportContext();
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("event_id", eventId);
            json.WriteNumber("timestamp", now.ToUnixTimeMilliseconds() / 1000.0);
            // "native" lets Sentry treat the frames as machine code it can symbolicate.
            json.WriteString("platform", report.Native != null ? "native" : "csharp");
            json.WriteString("logger", "spirelink.launcher");
            json.WriteString("level", report.Kind == SentryReportKind.Crash ? "fatal" : "info");
            json.WriteString("release", "sts2-spirelink@" + context.AppVersionName);
            json.WriteString("dist", context.AppVersionCode);
            json.WriteString("environment", EnvironmentFor(context.AppVersionName));
            // Stop Sentry from guessing the player's IP address (and city from it): the first
            // test report showed a city derived from the connection. "infer_ip: never" is the
            // SDK setting for that; the empty user object keeps any address out explicitly.
            json.WriteStartObject("sdk");
            json.WriteString("name", "sentry.spirelink.launcher");
            json.WriteString("version", "1.0.0");
            json.WriteStartObject("settings");
            json.WriteString("infer_ip", "never");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteStartObject("user");
            json.WriteNull("ip_address");
            json.WriteEndObject();

            var area = report.Kind != SentryReportKind.Crash
                ? "user-report"
                : report.Native != null ? report.Native.ClassifyArea() : ClassifyArea(report.ExceptionText);
            json.WriteStartObject("tags");
            json.WriteString("kind", report.Kind == SentryReportKind.Crash ? "crash" : "user-report");
            // launcher / engine / game / patching / other: so game bugs aren't mistaken for ours.
            json.WriteString("area", area);
            if (report.Kind == SentryReportKind.Crash)
                json.WriteString("crash_source", string.IsNullOrEmpty(report.CrashSource) ? "unknown" : report.CrashSource);
            json.WriteString("game_branch", string.IsNullOrEmpty(context.GameBranch) ? "none" : context.GameBranch);
            json.WriteString("android", context.AndroidRelease);
            json.WriteString("device", (context.DeviceManufacturer + " " + context.DeviceModel).Trim());
            json.WriteEndObject();

            json.WriteStartObject("contexts");
            json.WriteStartObject("os");
            json.WriteString("name", "Android");
            json.WriteString("version", context.AndroidRelease);
            json.WriteString("build", "SDK " + context.AndroidSdk);
            json.WriteEndObject();
            json.WriteStartObject("device");
            json.WriteString("manufacturer", context.DeviceManufacturer);
            json.WriteString("model", context.DeviceModel);
            json.WriteString("arch", context.Abis);
            json.WriteEndObject();
            json.WriteStartObject("app");
            json.WriteString("app_name", "StS2 Spirelink");
            json.WriteString("app_version", context.AppVersionName);
            json.WriteString("app_build", context.AppVersionCode);
            json.WriteEndObject();
            json.WriteEndObject();

            var description = Truncate(report.Description?.Trim() ?? "", MaxDescriptionChars);
            if (report.Kind == SentryReportKind.UserReport)
            {
                json.WriteStartObject("message");
                json.WriteString("formatted", description.Length > 0 ? "Player report: " + description : "Player report (no description)");
                json.WriteEndObject();
                // One issue per report, so separate players' reports are not merged together.
                json.WriteStartArray("fingerprint");
                json.WriteStringValue("user-report");
                json.WriteStringValue(eventId);
                json.WriteEndArray();
            }
            else if (report.Native != null)
            {
                WriteNativeException(json, report.Native);
            }
            else
            {
                WriteException(json, report.ExceptionText);
            }
            json.WriteEndObject();
        }
        return stream.ToArray();
    }

    // Sentry wants the exception's type and message plus frames oldest first.
    private static void WriteException(Utf8JsonWriter json, string exceptionText)
    {
        var (type, value) = ParseExceptionHeader(exceptionText);
        json.WriteStartObject("exception");
        json.WriteStartArray("values");
        json.WriteStartObject();
        json.WriteString("type", type);
        json.WriteString("value", value);
        var frames = ParseFrames(exceptionText);
        if (frames.Count > 0)
        {
            json.WriteStartObject("stacktrace");
            json.WriteStartArray("frames");
            for (var i = frames.Count - 1; i >= 0; i--)
            {
                var frame = frames[i];
                json.WriteStartObject();
                json.WriteString("function", frame.Function);
                if (!string.IsNullOrEmpty(frame.File))
                    json.WriteString("filename", frame.File);
                if (frame.Line > 0)
                    json.WriteNumber("lineno", frame.Line);
                json.WriteBoolean("in_app", IsOurCode(frame.Function));
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.WriteEndArray();
        json.WriteEndObject();
    }

    // A native crash: the signal as the exception, the crashing thread's frames as addresses, and
    // the loaded libraries (debug_meta) so Sentry can turn addresses into function names once
    // symbol files are uploaded for that build.
    private static void WriteNativeException(Utf8JsonWriter json, NativeCrashInfo native)
    {
        json.WriteStartObject("exception");
        json.WriteStartArray("values");
        json.WriteStartObject();
        json.WriteString("type", string.IsNullOrEmpty(native.Signal) ? "NativeCrash" : native.Signal);
        var value = native.Summary();
        if (!string.IsNullOrEmpty(native.ThreadName))
            value += " [thread " + native.ThreadName + "]";
        json.WriteString("value", value);
        json.WriteStartObject("mechanism");
        json.WriteString("type", "signalhandler");
        json.WriteBoolean("handled", false);
        json.WriteBoolean("synthetic", true);
        json.WriteStartObject("meta");
        json.WriteStartObject("signal");
        json.WriteNumber("number", native.SignalNumber);
        json.WriteString("name", native.Signal);
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        if (native.Frames.Count > 0)
        {
            json.WriteStartObject("stacktrace");
            json.WriteStartArray("frames");
            for (var i = native.Frames.Count - 1; i >= 0; i--)
            {
                var frame = native.Frames[i];
                json.WriteStartObject();
                json.WriteString("instruction_addr", "0x" + frame.Pc.ToString("x"));
                if (!string.IsNullOrEmpty(frame.Function))
                    json.WriteString("function", frame.Function);
                if (!string.IsNullOrEmpty(frame.File))
                    json.WriteString("package", frame.File);
                json.WriteBoolean("in_app", frame.File?.StartsWith("libgodot", StringComparison.Ordinal) == true);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.WriteEndArray();
        json.WriteEndObject();

        // One image per library, placed where the frames say it was loaded (pc - rel_pc).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        json.WriteStartObject("debug_meta");
        json.WriteStartArray("images");
        foreach (var frame in native.Frames)
        {
            if (string.IsNullOrEmpty(frame.File) || string.IsNullOrEmpty(frame.BuildId) || !seen.Add(frame.File))
                continue;
            json.WriteStartObject();
            json.WriteString("type", "elf");
            json.WriteString("code_file", frame.File);
            json.WriteString("code_id", frame.BuildId);
            var debugId = NativeCrashInfo.DebugIdFromBuildId(frame.BuildId);
            if (debugId.Length > 0)
                json.WriteString("debug_id", debugId);
            json.WriteString("image_addr", "0x" + (frame.Pc - frame.RelPc).ToString("x"));
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    internal readonly record struct StackFrame(string Function, string File, int Line);

    // .NET: "   at Ns.Type.Method(args) in /path/File.cs:line 12"
    private static readonly Regex DotNetFrame = new(@"^\s*at\s+(?<fn>.+?)(?:\s+in\s+(?<file>.+?):line\s+(?<line>\d+))?\s*$", RegexOptions.Compiled);
    // Java: "	at com.example.Type.method(File.java:12)"
    // The brackets must hold a Java/Kotlin file name (or Unknown Source / Native Method), so a
    // .NET frame like "at Ns.Type.Method()" is not mistaken for a Java one.
    private static readonly Regex JavaFrame = new(@"^\s*at\s+(?<fn>[\w$.<>]+)\((?<file>[\w$\-]+\.(?:java|kt)|Unknown Source|Native Method)(?::(?<line>\d+))?\)\s*$", RegexOptions.Compiled);

    // Frames of the first (outermost) exception only, newest first as written in the text.
    internal static List<StackFrame> ParseFrames(string exceptionText)
    {
        var frames = new List<StackFrame>();
        foreach (var raw in (exceptionText ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith("---", StringComparison.Ordinal) && frames.Count > 0)
                break; // "--- End of inner exception stack trace ---" and similar
            if (line.TrimStart().StartsWith("Caused by:", StringComparison.Ordinal) && frames.Count > 0)
                break;
            var match = JavaFrame.Match(line);
            if (!match.Success)
                match = DotNetFrame.Match(line);
            if (!match.Success)
                continue;
            int.TryParse(match.Groups["line"].Value, out var lineNumber);
            var file = match.Groups["file"].Value;
            frames.Add(new StackFrame(match.Groups["fn"].Value.Trim(), Path.GetFileName(file), lineNumber));
        }
        return frames;
    }

    internal static (string Type, string Value) ParseExceptionHeader(string exceptionText)
    {
        foreach (var raw in (exceptionText ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("at ", StringComparison.Ordinal))
                continue;
            // "System.InvalidOperationException: message" / "java.lang.IllegalStateException: message"
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && !line[..colon].Contains(' '))
                return (line[..colon], line[(colon + 2)..]);
            // A bare type name with no message.
            if (!line.Contains(' ') && !line.EndsWith(':'))
                return (line, "");
        }
        return ("UnknownError", Truncate((exceptionText ?? "").Trim(), 200));
    }

    // Which part of the program the crash came from, by its newest frame.
    internal static string ClassifyArea(string exceptionText)
    {
        var frames = ParseFrames(exceptionText);
        if (frames.Count == 0)
            return "other";
        foreach (var frame in frames)
        {
            var fn = frame.Function;
            if (fn.StartsWith("System.", StringComparison.Ordinal) || fn.StartsWith("java.", StringComparison.Ordinal)
                || fn.StartsWith("android.", StringComparison.Ordinal) || fn.StartsWith("Microsoft.", StringComparison.Ordinal))
                continue; // runtime library frames say nothing about whose code failed
            if (fn.StartsWith("STS2Mobile.", StringComparison.Ordinal) || fn.StartsWith("GodotPlugins.Game.", StringComparison.Ordinal)
                || fn.StartsWith("com.game.sts2launcher.", StringComparison.Ordinal))
                return "launcher";
            if (fn.StartsWith("MegaCrit.", StringComparison.Ordinal))
                return "game";
            if (fn.StartsWith("Godot.", StringComparison.Ordinal) || fn.StartsWith("org.godotengine.", StringComparison.Ordinal))
                return "engine";
            if (fn.StartsWith("HarmonyLib.", StringComparison.Ordinal) || fn.StartsWith("MonoMod.", StringComparison.Ordinal)
                || fn.StartsWith("DMD<", StringComparison.Ordinal))
                return "patching";
            return "other";
        }
        return "other";
    }

    private static bool IsOurCode(string function)
        => function.StartsWith("STS2Mobile.", StringComparison.Ordinal)
            || function.StartsWith("com.game.sts2launcher.", StringComparison.Ordinal);

    private static string EnvironmentFor(string versionName)
        => versionName != null && (versionName.Contains("localtest", StringComparison.OrdinalIgnoreCase)
            || versionName.Contains("-dev", StringComparison.OrdinalIgnoreCase))
            ? "development"
            : "production";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "...";

    // The newest bytes of the log, cut on a line start so no character is split.
    internal static byte[] TailUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
            return bytes;
        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && bytes[start - 1] != (byte)'\n')
            start++;
        var prefix = Encoding.UTF8.GetBytes("[... older log lines omitted ...]\n");
        var result = new byte[prefix.Length + bytes.Length - start];
        Buffer.BlockCopy(prefix, 0, result, 0, prefix.Length);
        Buffer.BlockCopy(bytes, start, result, prefix.Length, bytes.Length - start);
        return result;
    }

    internal readonly record struct SendResult(bool Sent, string EventId, string Problem);

    internal static async Task<SendResult> SendAsync(SentryReport report, HttpClient http, CancellationToken cancellationToken)
    {
        var eventId = NewEventId();
        try
        {
            var envelope = BuildEnvelope(report, eventId, DateTimeOffset.UtcNow);
            using var request = new HttpRequestMessage(HttpMethod.Post, EnvelopeUrl);
            request.Headers.TryAddWithoutValidation("X-Sentry-Auth",
                $"Sentry sentry_version=7, sentry_key={PublicKey}, sentry_client={ClientName}");
            request.Content = new ByteArrayContent(envelope);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-sentry-envelope");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SendTimeout);
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? new SendResult(true, eventId, "")
                : new SendResult(false, eventId, $"Sentry answered HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            return new SendResult(false, eventId, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
