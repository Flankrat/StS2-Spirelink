using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using STS2Mobile.Launcher;
using STS2Mobile.Steam;

namespace STS2Mobile.Patches;

// What a start from the "Slay the Spire 2 (Unofficial)" home-screen icon adds in the game, once
// the main menu is up (DirectGameLaunch tells which starts those are):
//  1. An "unofficial" notice in the game's own popup style, after any popup the game itself
//     shows (the game keeps one popup at a time). "Don't show again" hides it for good.
//  2. If the launcher couldn't sign in to Steam and started the game offline: an offer to sign
//     in from the game, with the same Android sign-in panel and Steam session code the launcher
//     uses, and a Steam Guard code box when Steam asks for one.
internal static class UnofficialGameOverlay
{
    private const string NoticeHiddenFile = "unofficial-notice.hidden";
    // How long to wait for another popup to close before giving up (seconds).
    private const int MaxPopupWaitSeconds = 600;

    private const string NoticeTitle = "Slay the Spire 2 (Unofficial)";
    private const string NoticeBody =
        "You're playing your own Steam copy of Slay the Spire 2 through StS2 Spirelink, an unofficial "
        + "community launcher. It is not made, endorsed or supported by Mega Crit, Valve or Steam, and "
        + "Android support is experimental, so expect bugs. Please report problems to Spirelink, not to Mega Crit.";

    // Call when the main menu is ready.
    internal static void ShowIfDirectLaunch()
    {
        var session = DirectGameLaunch.TakeGameSession();
        if (session == null)
            return;
        _ = RunAsync(offerSignIn: session == "sign-in");
    }

    private static async Task RunAsync(bool offerSignIn)
    {
        try
        {
            var hiddenMarker = Path.Combine(OS.GetDataDir(), NoticeHiddenFile);
            if (!File.Exists(hiddenMarker))
            {
                var ok = await ShowPopupAsync(NoticeTitle, NoticeBody, "OK", "Don't show again");
                if (!ok)
                    File.WriteAllText(hiddenMarker, "1");
            }

            if (offerSignIn)
                await OfferSignInAsync();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Unofficial] in-game notice/sign-in failed: {ex.Message}");
        }
    }

    private static async Task OfferSignInAsync()
    {
        var signIn = await ShowPopupAsync(
            "Steam sign-in",
            "This start is offline: the launcher couldn't sign in to Steam. The game works, but cloud saves "
            + "won't sync and multiplayer stays off until you sign in. Sign in now?",
            "Sign in", "Later");
        if (!signIn)
            return;

        var credentials = await AskCredentialsAsync();
        if (credentials == null)
            return;

        // The launcher's own Steam session code: signs in, checks the game is owned and saves the
        // sign-in exactly as the launcher does.
        var dataDir = OS.GetDataDir();
        var session = new LauncherSteamSession(dataDir, new SteamCredentialStore(dataDir));
        var failure = await session.LoginAndVerifyAsync(
            credentials.Value.Username,
            credentials.Value.Password,
            message => PatchHelper.Log($"[Unofficial] {message}"),
            wasIncorrect => Callable.From(() => _ = AskCodeAsync(session, wasIncorrect)).CallDeferred(),
            () => { });

        if (failure == null)
            await ShowPopupAsync("Signed in", "You're signed in to Steam. Cloud saves sync from now on; "
                + "restart the game to turn on multiplayer.", "OK", null);
        else
            await ShowPopupAsync("Sign-in failed", failure + " You can try again here next time, or from the launcher.", "OK", null);
    }

    // The Android sign-in panel the launcher uses (typed into natively, so the keyboard and
    // password managers work). Null when the player closes it.
    private static async Task<(string Username, string Password)?> AskCredentialsAsync()
    {
        AndroidGodotAppBridge.ShowSteamLoginCredentialPanel();
        for (var i = 0; i < 4 * 180; i++)
        {
            await Wait(0.25);
            if (AndroidGodotAppBridge.TryConsumeSteamLoginCredentialResult(out var username, out var password))
            {
                AndroidGodotAppBridge.HideSteamLoginCredentialPanel();
                return (username, password);
            }

            if (!AndroidGodotAppBridge.IsSteamLoginCredentialPanelVisible())
                return null;
        }

        AndroidGodotAppBridge.HideSteamLoginCredentialPanel();
        return null;
    }

    // Steam asked for a Steam Guard code (email or authenticator): a small code box over the game.
    private static async Task AskCodeAsync(LauncherSteamSession session, bool wasIncorrect)
    {
        var code = await SteamGuardCodeBox.AskAsync(wasIncorrect);
        session.SubmitCode(code ?? string.Empty);
    }

    // A popup in the game's own style (its NGenericPopup) with our text; true for the first
    // button. Waits until no other popup is open, since the game shows one at a time.
    private static async Task<bool> ShowPopupAsync(string title, string body, string yes, string no)
    {
        for (var waited = 0; NModalContainer.Instance == null || NModalContainer.Instance.OpenModal != null; waited++)
        {
            if (waited >= MaxPopupWaitSeconds)
                throw new TimeoutException("another popup stayed open");
            await Wait(1);
        }

        var popup = NGenericPopup.Create() ?? throw new InvalidOperationException("the game's popup is unavailable");
        NModalContainer.Instance.Add(popup);
        // The game's popup is built from its own translated texts, so it is opened with stock
        // ones and then given ours.
        var answer = popup.WaitForConfirmation(
            new LocString("settings_ui", "RESET_GAMEPLAY_CONFIRMATION.body"),
            new LocString("settings_ui", "RESET_CONFIRMATION.header"),
            no == null ? null : new LocString("main_menu_ui", "GENERIC_POPUP.cancel"),
            new LocString("main_menu_ui", "GENERIC_POPUP.confirm"));
        var vertical = popup.GetNode<NVerticalPopup>("VerticalPopup");
        vertical.SetText(title, body);
        vertical.YesButton.SetText(yes);
        if (no != null)
            vertical.NoButton.SetText(no);
        return await answer;
    }

    private static async Task Wait(double seconds)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        await tree.ToSignal(tree.CreateTimer(seconds), SceneTreeTimer.SignalName.Timeout);
    }
}
