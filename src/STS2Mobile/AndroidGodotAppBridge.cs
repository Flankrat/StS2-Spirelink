using Godot;
using System;
using System.Text;

namespace STS2Mobile;

internal static class AndroidGodotAppBridge
{
    private const string GetInstanceMethod = "getInstance";
    private const string GodotAppClass = "com.game.sts2launcher.GodotApp";
    private const string HasStoragePermissionMethod = "hasStoragePermission";
    private const string JavaClassWrapper = "JavaClassWrapper";
    private const string RequestStoragePermissionMethod = "requestStoragePermission";
    private const string WrapMethod = "wrap";

    internal static void RestartApp() => CallVoid("restartApp");
    // Restart straight into the game (as the Unofficial icon starts it), e.g. after the native build.
    internal static void RestartIntoGame() => CallVoid("restartIntoGame");

    // Shows, updates or removes the Android download notification.
    // state: progress, paused, done, failed or clear (see DownloadNotifier.java);
    // shaders / shaders-clear drive the separate shader-compiling notification.
    internal static void UpdateDownloadNotification(string state, int percent, string text)
        => CallVoid("updateDownloadNotification", state ?? "clear", percent, text ?? "");

    // Native mode's image build: a foreground service with a progress notification (plus a
    // time-limited wake lock) keeps it going when the player leaves the app, and a short result
    // notification at the end (GodotApp.startNativeBuild, NativeBuildService.java).
    internal static void NativeBuildStarted(string text, int steps) => CallVoid("startNativeBuild", text ?? "", steps);

    internal static void NativeBuildProgress(string text, int done, int steps) => CallVoid("updateNativeBuild", text ?? "", done, steps);

    internal static void NativeBuildFinished(bool ok, string message) => CallVoid("finishNativeBuild", ok, message ?? "");

    // Foreground service + wake/Wi-Fi locks that keep a multiplayer connection alive in the
    // background (GodotApp.startMultiplayerKeepAlive, MultiplayerKeepAliveService.java).
    // friend: the host's name, shown in the notification.
    internal static void SetMultiplayerKeepAlive(bool on, string friend = "")
    {
        if (on)
            CallVoid("startMultiplayerKeepAlive", friend ?? "");
        else
            CallVoid("stopMultiplayerKeepAlive");
    }

    // The same service while the phone hosts a Steam game (hosting notification, End game button).
    internal static void SetMultiplayerHostKeepAlive(bool on)
    {
        if (on)
            CallVoid("startMultiplayerHostKeepAlive");
        else
            CallVoid("stopMultiplayerKeepAlive");
    }

    // True once after the player tapped Leave on the keep-alive notification.
    internal static bool ConsumeMultiplayerLeaveRequest()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call("consumeMultiplayerLeaveRequest") ?? false)
        );

    // Audible alerts while the player is away (friend made a move / connection lost), and their
    // removal once the player is back.
    internal static void NotifyMultiplayerFriendActivity() => CallVoid("notifyMultiplayerFriendActivity");

    // While a card is selected in combat, Android Back cancels it (GodotApp.setCardSelectionActive);
    // the press is collected with ConsumeBackCancelRequest.
    internal static void SetCardSelectionActive(bool active) => CallVoid("setCardSelectionActive", active);

    internal static bool ConsumeBackCancelRequest()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call("consumeBackCancelRequest") ?? false)
        );

    internal static void NotifyMultiplayerLost(string reason) => CallVoid("notifyMultiplayerLost", reason ?? "");

    internal static void ClearMultiplayerAlert() => CallVoid("clearMultiplayerAlert");

    // Turns the off-screen shader pump on (the RenderingServer's instance id) or off (0).
    // See GodotApp.setBackgroundEnginePump.
    internal static void SetBackgroundEnginePump(ulong renderingServerId)
        => CallVoid("setBackgroundEnginePump", (long)renderingServerId);

    internal static void NotifyLauncherFirstFrameReady()
        => CallVoid("notifyLauncherFirstFrameReady");

    internal static void NotifyLauncherUiActive(bool active)
        => CallVoid("notifyLauncherUiActive", active);

    internal static void NotifyLauncherTextEditingRequested(bool requested)
        => CallVoid("notifyLauncherTextEditingRequested", requested);

    internal static Launcher.LauncherRestartAcceptance RequestLaunchRestart(Launcher.LauncherRestartRequest request)
        => Launcher.LauncherRestartAcceptance.Parse(AndroidBridgeDispatcher.Run(
            () => (string)(GetInstanceOnCurrentThread()?.Call("requestLaunchRestart", request.Serialize()) ?? "")), request.AttemptId);

    internal static void FinishLaunchRestart(string attemptId)
    {
        var problem = AndroidBridgeDispatcher.Run(() => (string)(GetInstanceOnCurrentThread()?.Call(
            "finishLaunchRestart", attemptId) ?? "Android restart completion bridge is unavailable."));
        if (!string.IsNullOrWhiteSpace(problem))
            throw new InvalidOperationException(problem);
    }

    internal static string ConsumeLaunchRestartRequest()
        => AndroidBridgeDispatcher.Run(() => (string)(GetInstanceOnCurrentThread()?.Call("consumeLaunchRestartRequest") ?? ""));

    internal static bool RecordHandoffEvent(
        string eventName,
        string attemptId,
        string overlayVisible,
        string godotReadiness
    ) => AndroidBridgeDispatcher.Run(
        () => (bool)(GetInstanceOnCurrentThread()?.Call(
            "recordHandoffEvent",
            eventName ?? "unknown",
            attemptId ?? "unknown",
            overlayVisible ?? "unknown",
            godotReadiness ?? "unknown"
        ) ?? false)
    );

    internal static string GetHandoffVisibilityConfirmation()
        => AndroidBridgeDispatcher.Run(
            () =>
            {
                var instance = GetInstanceOnCurrentThread()
                    ?? throw new InvalidOperationException(
                        "Android handoff visibility bridge is unavailable."
                    );
                return (string)instance.Call(
                    "getHandoffVisibilityConfirmation"
                );
            }
        );


    internal static string PrepareRuntimePackForLaunch(
        string branch,
        string gameIdentityId,
        string runtimePackId
    ) => AndroidBridgeDispatcher.Run(
        () => (string)(GetInstanceOnCurrentThread()?.Call(
            "prepareRuntimePackForLaunch",
            branch,
            gameIdentityId,
            runtimePackId
        ) ?? "Android Godot bridge is unavailable for active assembly-cache preparation.")
    );

    internal static bool ShareTextFile(string path)
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call("shareTextFile", path) ?? false)
        );

    internal static string GetLogcatTail(int lineCount)
        => AndroidBridgeDispatcher.Run(
            () => (string)GetInstanceOnCurrentThread()?.Call("getLogcatTail", lineCount)
        );

    internal static string GetExternalFilesDirPath()
        => AndroidBridgeDispatcher.Run(
            () => (string)GetInstanceOnCurrentThread()?.Call("getExternalFilesDirPath")
        );

    internal static string GetInternalFilesDirPath()
        => AndroidBridgeDispatcher.Run(
            () => (string)GetInstanceOnCurrentThread()?.Call("getInternalFilesDirPath")
        );

    // Absolute path of a library packaged in the APK (the app's native library folder).
    internal static string GetNativeLibraryPath(string fileName)
        => AndroidBridgeDispatcher.Run(
            () => (string)GetInstanceOnCurrentThread()?.Call("getNativeLibraryPath", fileName)
        );

    internal static string GetVersionName()
        => AndroidBridgeDispatcher.Run(
            () => (string)GetInstanceOnCurrentThread()?.Call("getVersionName")
        );

    // Native mode's "Slay the Spire 2 (Unofficial)" home-screen icon (UnofficialGameActivity).
    internal static bool IsUnofficialGameIconEnabled()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call("isUnofficialGameIconEnabled") ?? false)
        );

    internal static void SetUnofficialGameIconEnabled(bool enabled) => CallVoid("setUnofficialGameIconEnabled", enabled);
    internal static void OfferUnofficialGameShortcutOnce() => CallVoid("offerUnofficialGameShortcutOnce");

    // The game icon file changed: a pinned "Unofficial" shortcut gets the new icon.
    internal static void RefreshUnofficialGameShortcut() => CallVoid("refreshUnofficialGameShortcut");

    internal static int GetVersionCode()
        => AndroidBridgeDispatcher.Run(
            () => (int)(GetInstanceOnCurrentThread()?.Call("getVersionCode") ?? 0)
        );

    // Asks Android for the refresh rate that best fits this FPS limit (RefreshRateController).
    internal static void SetTargetFrameRate(int fps)
        => CallVoid("setTargetFrameRate", fps);

    internal static void CheckLauncherAppUpdates(bool manual)
        => CallVoid("checkLauncherAppUpdates", manual);

    internal static bool IsDeferredPreloadExperimentEnabled()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call(
                "isDeferredPreloadExperimentEnabled"
            ) ?? false)
        );

    internal static string GetDeviceDiagnostics()
        => AndroidBridgeDispatcher.Run(
            () => (string)(GetInstanceOnCurrentThread()?.Call("getDeviceDiagnostics") ?? "")
        );

    internal static long GetUsableSpaceBytes(string path)
        => AndroidBridgeDispatcher.Run(
            () => (long)(GetInstanceOnCurrentThread()?.Call("getUsableSpaceBytes", path) ?? -1L)
        );

    internal static bool HasStoragePermission()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call(HasStoragePermissionMethod) ?? false)
        );

    internal static void RequestStoragePermission()
        => CallVoid(RequestStoragePermissionMethod);

    internal static void ShowSteamLoginCredentialPanel()
        => CallVoid("showSteamLoginCredentialPanel");

    internal static void HideSteamLoginCredentialPanel()
        => CallVoid("hideSteamLoginCredentialPanel");

    internal static bool IsSteamLoginCredentialPanelVisible()
        => AndroidBridgeDispatcher.Run(
            () => (bool)(GetInstanceOnCurrentThread()?.Call("isSteamLoginCredentialPanelVisible") ?? false)
        );

    internal static bool TryConsumeSteamLoginCredentialResult(out string username, out string password)
    {
        username = "";
        password = "";

        var result = AndroidBridgeDispatcher.Run(
            () => (string)(GetInstanceOnCurrentThread()?.Call("consumeSteamLoginCredentialResult") ?? "")
        );
        if (string.IsNullOrWhiteSpace(result))
            return false;

        var parts = result.Split('\n');
        if (parts.Length < 2)
            return false;

        username = DecodeBase64Utf8(parts[0]).Trim();
        password = DecodeBase64Utf8(parts[1]);
        return !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password);
    }

    internal static bool TryGetInstance(out GodotObject godotApp)
    {
        godotApp = AndroidBridgeDispatcher.Run(GetInstanceOnCurrentThread);
        return godotApp != null;
    }

    internal static bool TryGetInstance(
        out GodotObject godotApp,
        string unavailableLogMessage
    )
    {
        try
        {
            return TryGetInstance(out godotApp);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"{unavailableLogMessage}: {ex.Message}");
            godotApp = null;
            return false;
        }
    }

    private static void CallVoid(string method, params Variant[] arguments)
        => AndroidBridgeDispatcher.Run(
            () =>
            {
                GetInstanceOnCurrentThread()?.Call(method, arguments);
                return true;
            }
        );

    private static GodotObject GetInstanceOnCurrentThread()
    {
        try
        {
            return (GodotObject)GetGodotAppWrapper()
                .Call(GetInstanceMethod);
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeBase64Utf8(string value)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? ""));
        }
        catch
        {
            return "";
        }
    }

    private static GodotObject GetGodotAppWrapper()
    {
        var javaClassWrapper = Engine.GetSingleton(JavaClassWrapper);
        return (GodotObject)javaClassWrapper.Call(
            WrapMethod,
            GodotAppClass
        );
    }
}
