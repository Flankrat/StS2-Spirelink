using STS2Mobile.Steam;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Launcher;

internal sealed partial class LauncherSteamSession : IDisposable
{
    private readonly string _dataDir;
    private readonly SteamCredentialStore _credentialStore;
    private TaskCompletionSource<string> _codeTcs;
    private SteamConnection _connection;
    private SteamAuth _auth;
    // One "make sure we're connected" at a time: two depot operations starting together (e.g.
    // Verify during an update check) each used to create and adopt their own connection.
    private readonly System.Threading.SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _awaitingCode;

    internal LauncherSteamSession(string dataDir, SteamCredentialStore credentialStore)
    {
        _dataDir = dataDir;
        _credentialStore = credentialStore;
    }

    internal bool IsAwaitingCode()
        => _awaitingCode;

    internal bool TryGetConnection(out SteamConnection connection)
    {
        connection = _connection;
        return connection != null;
    }

    internal void Retry(bool downloadActive)
    {
        if (!downloadActive)
        {
            _connection?.Dispose();
            _connection = null;
        }

        ResetAuth();
    }

    // Help > Sign out: forget the saved login on this phone and close the launcher's Steam
    // connection. A running sign-in is ended too.
    internal void SignOut()
    {
        ResetAuth();
        var connection = Interlocked.Exchange(ref _connection, null);
        connection?.Dispose();
        _credentialStore.Clear();
    }

    internal void Dispose()
    {
        ResetAuth();
        _connection?.Dispose();
        _connection = null;
    }

    void IDisposable.Dispose() => Dispose();

    private void ResetAuth()
    {
        ClearPendingCodeRequest();
        _auth?.Dispose();
        _auth = null;
    }

    // Cleanup at the end of one login attempt. If a newer attempt has started meanwhile (a manual
    // login overlapping the credential-file handoff), _auth and the Steam Guard prompt are that
    // newer attempt's: leave them alone and only dispose this attempt's own auth.
    private void ResetAuthIfCurrent(SteamAuth auth)
    {
        if (ReferenceEquals(_auth, auth))
        {
            ResetAuth();
            return;
        }
        auth?.Dispose();
    }
}
