using System;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

namespace STS2Mobile.Steam;

internal sealed partial class SteamAuth
{
    private const int AuthReconnectPollDelayMs = 250;
    private const string AuthCodeReconnectRetryMessage =
        "Steam auth reconnect did not complete yet; will retry while waiting for code";
    private const string AuthPollingReconnectRetryMessage =
        "Steam auth reconnect did not complete yet; will retry while polling auth result";

    private readonly struct AuthCodePrompt
    {
        private AuthCodePrompt(
            bool previousCodeWasIncorrect,
            string retryMessage,
            string initialMessage
        )
        {
            PreviousCodeWasIncorrect = previousCodeWasIncorrect;
            RetryMessage = retryMessage;
            InitialMessage = initialMessage;
        }

        private bool PreviousCodeWasIncorrect { get; }
        private string RetryMessage { get; }
        private string InitialMessage { get; }

        internal string LogMessage
            => PreviousCodeWasIncorrect ? RetryMessage : InitialMessage;

        internal Task<string> RequestCodeAsync(Func<bool, Task<string>> codeProvider)
            => codeProvider(PreviousCodeWasIncorrect);

        internal static AuthCodePrompt DeviceCode(bool previousCodeWasIncorrect)
            => new(
                previousCodeWasIncorrect,
                "Previous 2FA code was incorrect, requesting new code",
                "Steam Guard 2FA code required"
            );

        internal static AuthCodePrompt EmailCode(
            string email,
            bool previousCodeWasIncorrect
        )
            => new(
                previousCodeWasIncorrect,
                "Previous email code was incorrect, requesting new code",
                $"Steam Guard email code sent to {email}"
            );
    }

    private readonly struct AuthConnectionWatch<T>
    {
        internal AuthConnectionWatch(
            Task<T> pendingTask,
            Func<bool> shouldReconnect,
            string reconnectRetryMessage
        )
        {
            PendingTask = pendingTask;
            ShouldReconnect = shouldReconnect;
            ReconnectRetryMessage = reconnectRetryMessage;
        }

        private Task<T> PendingTask { get; }
        private Func<bool> ShouldReconnect { get; }
        private string ReconnectRetryMessage { get; }

        internal async Task<T> WaitAsync(SteamAuth owner)
        {
            while (true)
            {
                if (PendingTask.IsCompleted)
                    return await PendingTask;

                if (ShouldReconnect())
                    await MaintainConnectionAsync(owner);

                await Task.WhenAny(
                    PendingTask,
                    Task.Delay(AuthReconnectPollDelayMs)
                );
            }
        }

        private async Task MaintainConnectionAsync(SteamAuth owner)
        {
            if (!await owner.TryReconnectForAuthAsync())
                owner.Log(ReconnectRetryMessage);
        }
    }

    Task<string> IAuthenticator.GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        => RequestCodeAsync(AuthCodePrompt.DeviceCode(previousCodeWasIncorrect));

    Task<string> IAuthenticator.GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        => RequestCodeAsync(AuthCodePrompt.EmailCode(email, previousCodeWasIncorrect));

    // The credential sign-in currently in progress, so a typed code can be sent to it while
    // SteamKit is waiting for approval in the Steam app.
    // Written by the sign-in flow, read by the code-entry loop on other threads: volatile.
    private volatile CredentialsAuthSession _activeCredentialSession;

    // Steam asks this when the account can approve sign-ins in the Steam mobile app.
    // Answering true makes SteamKit wait (poll) for that approval. The code box is still
    // offered alongside it, so the player can use whichever is easier: approving in the
    // app or typing the code both complete the same sign-in.
    Task<bool> IAuthenticator.AcceptDeviceConfirmationAsync()
    {
        Log("Steam mobile app confirmation requested; waiting for approval in the Steam app, code entry stays available");
        var session = _activeCredentialSession;
        if (session != null)
            _ = OfferCodeEntryDuringAppApprovalAsync(session);
        return Task.FromResult(true);
    }

    // Shows the code prompt while app approval is pending and sends any typed code to the
    // same sign-in. Ends when a code is accepted, or when the prompt is cancelled because
    // the sign-in finished (approved in the app), failed or was abandoned. The loop re-reads
    // _activeCredentialSession (volatile) after every wait, so a sign-in that ended elsewhere
    // stops it.
    private async Task OfferCodeEntryDuringAppApprovalAsync(CredentialsAuthSession session)
    {
        var previousCodeWasIncorrect = false;
        try
        {
            while (ReferenceEquals(_activeCredentialSession, session))
            {
                var code = await _codeProvider(previousCodeWasIncorrect);
                if (!ReferenceEquals(_activeCredentialSession, session))
                    return;
                if (string.IsNullOrWhiteSpace(code))
                    continue;

                await ReconnectBeforeCodeSubmitAsync();
                try
                {
                    await session.SendSteamGuardCodeAsync(code.Trim(), EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode);
                    Log("Steam Guard code submitted while waiting for Steam app approval");
                    return;
                }
                catch (AuthenticationException ex) when (ex.Result == EResult.TwoFactorCodeMismatch)
                {
                    Log("Previous 2FA code was incorrect, requesting new code");
                    previousCodeWasIncorrect = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The prompt was closed because the sign-in ended another way. Nothing to do.
        }
        catch (Exception ex)
        {
            Log($"Steam Guard code entry during app approval stopped: {ex.Message}");
        }
    }

    private async Task<string> RequestCodeAsync(AuthCodePrompt prompt)
    {
        Log(prompt.LogMessage);

        return await RunWhileWaitingForAuthCodeAsync(async () =>
        {
            var code = await new AuthConnectionWatch<string>(
                prompt.RequestCodeAsync(_codeProvider),
                () => NeedsAuthReconnect,
                AuthCodeReconnectRetryMessage
            ).WaitAsync(this);
            await ReconnectBeforeCodeSubmitAsync();
            return code;
        });
    }

    private async Task<string> RunWhileWaitingForAuthCodeAsync(
        Func<Task<string>> waitForCodeAsync
    )
    {
        _waitingForAuthCode = true;
        try
        {
            return await waitForCodeAsync();
        }
        finally
        {
            _waitingForAuthCode = false;
        }
    }

    private async Task ReconnectBeforeCodeSubmitAsync()
    {
        if (!NeedsAuthReconnect)
            return;

        await ReconnectForAuthAsync();
    }

    private void ContinueWebApiAuthWithoutPersistentConnection(string message)
    {
        LogAndroidAuthConnectionLossOnce();
        Log(message);
    }

    private bool NeedsAuthReconnect
        => _needsReconnectForAuth || !_connectedGate.IsSet;

    private void LogAndroidAuthConnectionLossOnce()
    {
        if (_androidAuthConnectionLossLogged)
            return;

        _androidAuthConnectionLossLogged = true;
        Log("Steam CM connection unavailable during Android WebAPI auth; reconnect required before guarded auth continues");
    }
}
