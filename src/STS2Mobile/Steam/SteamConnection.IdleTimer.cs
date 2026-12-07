using System.Threading;

namespace STS2Mobile.Steam;

internal sealed partial class SteamConnection
{
    // Guards creating and stopping the idle timer: two threads resetting it at once could each
    // create one, and the one no longer in _idleTimer could never be stopped.
    private readonly object _idleTimerLock = new();

    private void ResetIdleTimer()
    {
        lock (_idleTimerLock)
        {
            if (Volatile.Read(ref _idleSuspendCount) > 0)
                return;

            StopIdleTimerLocked();
            _idleTimer = new Timer(
                _ => OnIdleTimeout(),
                null,
                _defaultIdleTimeoutMs,
                Timeout.Infinite
            );
        }
    }

    // Disconnects only when nothing uses the connection: not after Dispose began, not while an
    // operation suspended the timeout, and not while a request holds the send lock (then the
    // timer is simply re-armed). Before, it could log the session off in the middle of a request.
    private void OnIdleTimeout()
    {
        if (_disposed || _disposing || Volatile.Read(ref _idleSuspendCount) != 0 || !IsConnected)
            return;
        bool free;
        try
        {
            free = _sendLock.Wait(0);
        }
        catch (System.ObjectDisposedException)
        {
            return; // disposed in between: nothing left to time out (and a timer must never throw)
        }
        if (!free)
        {
            ResetIdleTimer();
            return;
        }
        try
        {
            lock (_stateLock)
            {
                if (_disposed || _disposing || Volatile.Read(ref _idleSuspendCount) != 0 || !IsConnected)
                    return;
                PatchHelper.Log("[Connection] Idle timeout, disconnecting");
                DisconnectToIdle();
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void StopIdleTimer()
    {
        lock (_idleTimerLock)
            StopIdleTimerLocked();
    }

    private void StopIdleTimerLocked()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
    }
}
