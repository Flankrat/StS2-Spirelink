using System;
using System.Threading.Tasks;

namespace STS2Mobile.Launcher;

internal sealed partial class LauncherSessionCoordinator
{
    internal void LoginPressed(string username, string password)
    {
        if (_manualLoginInProgress)
        {
            _view.SetStatus(
                "Steam sign-in is already running. Wait for the result or retry after it fails.",
                LauncherStatusSeverity.Working
            );
            return;
        }

        LauncherLaunchMarkers.RecordPhase("steam login requested", "Manual login button pressed");
        _manualLoginInProgress = true;
        StartObservedLauncherTask(
            "Manual Steam login",
            () => LoginAsync(username, password),
            ex =>
            {
                _manualLoginInProgress = false;
                LoginFormFailure.LoginHandler().Show(_view, ex);
            }
        );
    }

    // Help > Sign in: show the sign-in form. The saved sign-in stays until a new one succeeds.
    internal void SignInPressed()
    {
        if (_manualLoginInProgress)
        {
            _view.SetStatus("Steam sign-in is already running.", LauncherStatusSeverity.Working);
            return;
        }
        ShowLogin();
    }

    // Help > Sign out: forget the saved sign-in, then show the sign-in form.
    internal void SignOutPressed()
    {
        _manualLoginInProgress = false;
        _model.SignOut();
        ShowLoginForm("Signed out. Sign in with your Steam account.");
    }

    internal void CodeSubmitPressed(string code)
    {
        _view.SetStatus("Verifying code...", LauncherStatusSeverity.Working);
        _model.SubmitCode(code);
    }

    private async Task LoginAsync(string username, string password)
    {
        try
        {
            LauncherLaunchMarkers.RecordPhase("steam login running", "Manual Steam authentication started");
            _view.ClearLoginPasswordAndDisable();
            await _model.LoginAsync(username, password);
            LauncherLaunchMarkers.RecordPhase("steam login completed");
        }
        catch (Exception ex)
        {
            LauncherLaunchMarkers.RecordPhase("steam login failed", ex.GetBaseException().Message);
            LoginFormFailure.LoginHandler().Show(_view, ex);
        }
        finally
        {
            _manualLoginInProgress = false;
        }
    }

    internal void ShowCodePrompt(bool wasIncorrect)
    {
        SetLoginFormVisible(false, disabled: true);
        _view.ShowCodePrompt(wasIncorrect);
    }

    private void ShowLogin()
        => ShowLoginForm("Enter your Steam credentials");

    private void ShowLoginForm(string status)
    {
        _view.SetStatus(status, LauncherStatusSeverity.Warning);
        SetLoginFormVisible(true, disabled: false);
        StartDirectLaunchWithoutSignIn();
    }

    // Opened from the "Slay the Spire 2 (Unofficial)" icon but Steam wants a sign-in: if the
    // game may start offline (downloaded, valid ownership marker), start it anyway and let it
    // offer the sign-in in-game; otherwise the player signs in here first.
    private void StartDirectLaunchWithoutSignIn()
    {
        if (!DirectGameLaunch.Requested)
            return;
        if (EvaluateOfflineLaunchReadiness()?.Ready == true && DirectGameLaunch.TryTake(signInWanted: true))
            DirectGameLaunch.PressPlaySoon(_launch.LaunchPressed);
        else
            DirectGameLaunch.Cancel();
    }

    private void SetLoginFormVisible(bool visible, bool disabled)
        => _view.SetLoginFormVisible(visible, disabled);
}
