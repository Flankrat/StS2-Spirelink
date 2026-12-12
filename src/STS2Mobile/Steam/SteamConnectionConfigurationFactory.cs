using System;
using System.Text.RegularExpressions;
using System.Threading;
using SteamKit2;

namespace STS2Mobile.Steam;

internal static partial class SteamConnectionConfigurationFactory
{
    private const ProtocolTypes AndroidProtocolTypes = ProtocolTypes.Tcp;
    internal const bool SteamKitDebugLogsSanitized = true;
    internal static bool SteamKitDebugLogsOptInEnabled
        => OperatingSystem.IsAndroid()
            && string.Equals(
                Environment.GetEnvironmentVariable("STS2_STEAMKIT_DEBUG_LOGS"),
                "1",
                StringComparison.Ordinal
            );
    private static readonly Regex SensitiveJsonValueRegex = new Regex(
        // token, guard_data (Steam Guard's remembered-device secret) and cookies were missing.
        "\"(?<key>password|passwd|token|refresh[_-]?token|access[_-]?token|login[_-]?key|steamLoginSecure|sessionid|shared[_-]?secret|identity[_-]?secret|guard[_-]?code|guard[_-]?data|twofactorcode|authorization|cookie|set-cookie)\"\\s*:\\s*\"[^\"]*\"",
        RegexOptions.IgnoreCase
    );
    private static readonly Regex SensitiveKeyValueRegex = new Regex(
        "\\b(?<key>password|passwd|token|refresh[_-]?token|access[_-]?token|login[_-]?key|steamLoginSecure|sessionid|shared[_-]?secret|identity[_-]?secret|guard[_-]?code|guard[_-]?data|twofactorcode|authorization|cookie|set-cookie)\\b\\s*[:=]\\s*['\"]?[^'\"\\s,;&]+",
        RegexOptions.IgnoreCase
    );
    private static readonly Regex BearerTokenRegex = new Regex(
        "\\bBearer\\s+[A-Za-z0-9._~+/=-]+",
        RegexOptions.IgnoreCase
    );
    private static int _androidProtocolLogged;
    private static int _androidSteamKitDebugLogged;

    internal static SteamConfiguration Create()
    {
        AndroidJavaHttpMessageHandler.Prime();
        ConfigureAndroidSteamKitDebugLogOnce();
        LogAndroidProtocolConfigurationOnce();

        var config = SteamConfiguration.Create(builder =>
        {
            builder.WithProtocolTypes(
                OperatingSystem.IsAndroid() ? AndroidProtocolTypes : ProtocolTypes.WebSocket
            );

            if (!OperatingSystem.IsAndroid())
                return;

            builder.WithHttpClientFactory(AndroidJavaHttpMessageHandler.CreateClient);
            builder.WithMachineInfoProvider(AndroidMachineInfo);
            // Steam's connect directory now lists only websocket servers; get TCP ones from
            // the older list instead and don't let SteamKit replace them (see the provider).
            builder.WithServerListProvider(new AndroidTcpServerListProvider());
            builder.WithDirectoryFetch(false);
        });

        SeedAndroidMachineIdCache(config);
        return config;
    }

    private static void LogAndroidProtocolConfigurationOnce()
    {
        if (!OperatingSystem.IsAndroid())
            return;

        if (Interlocked.Exchange(ref _androidProtocolLogged, 1) == 0)
            PatchHelper.Log("[Auth] Android Steam CM protocol configured: TCP");
    }

    private static void ConfigureAndroidSteamKitDebugLogOnce()
    {
        if (!OperatingSystem.IsAndroid())
            return;

        if (Interlocked.Exchange(ref _androidSteamKitDebugLogged, 1) != 0)
            return;

        if (!SteamKitDebugLogsOptInEnabled)
        {
            DebugLog.Enabled = false;
            PatchHelper.Log("[Auth] Android SteamKit debug logging disabled by default; set sts2_steamkit_debug_logs=1 to enable sanitized diagnostics");
            return;
        }

        DebugLog.Enabled = true;
        PatchHelper.Log("[Auth] Android SteamKit debug logging enabled with credential/token sanitization");
        DebugLog.AddListener((category, message) =>
        {
            if (
                string.IsNullOrWhiteSpace(category)
                || string.IsNullOrWhiteSpace(message)
            )
                return;

            PatchHelper.Log(
                $"[Auth][SteamKit:{SanitizeSteamKitDebugMessage(category)}] {SanitizeSteamKitDebugMessage(message)}"
            );
        });
    }

    private static string SanitizeSteamKitDebugMessage(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sanitized = SensitiveJsonValueRegex.Replace(
            value,
            match => $"\"{match.Groups["key"].Value}\":\"<redacted>\""
        );
        sanitized = SensitiveKeyValueRegex.Replace(
            sanitized,
            match => $"{match.Groups["key"].Value}=<redacted>"
        );
        sanitized = BearerTokenRegex.Replace(sanitized, "Bearer <redacted>");
        // Steam's refresh/access tokens are JWTs; catch them even without a key in front.
        return JwtRegex.Replace(sanitized, "<redacted token>");
    }

    private static readonly Regex JwtRegex = new Regex(
        "\\beyJ[A-Za-z0-9_-]{8,}\\.[A-Za-z0-9_-]{8,}\\.[A-Za-z0-9_-]{8,}\\b"
    );
}
