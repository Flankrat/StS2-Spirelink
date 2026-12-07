using System;
using System.Threading;

namespace STS2Mobile.Steam;

internal sealed partial class SteamConnection
{
    internal void SuspendIdleTimeout()
    {
        Interlocked.Increment(ref _idleSuspendCount);
        StopIdleTimer();
    }

    internal void ResumeIdleTimeout()
    {
        var remaining = Interlocked.Decrement(ref _idleSuspendCount);
        // Only an underflow (an extra Resume) is corrected, and only if nothing changed since:
        // writing 0 unconditionally could erase another thread's Suspend made in between.
        if (remaining < 0)
        {
            Interlocked.CompareExchange(ref _idleSuspendCount, 0, remaining);
            remaining = 0;
        }
        if (remaining == 0 && IsConnected)
            ResetIdleTimer();
    }

    // Enters Draining state: waits for pending RPCs to complete, then disconnects.
    internal void Flush()
    {
        if (_disposed)
            return;

        lock (_stateLock)
        {
            if (!IsConnected)
                return;
            TransitionTo(ConnectionState.Draining);
            StopIdleTimer();
        }

        PatchHelper.Log("[Connection] Draining...");

        if (WaitForDrain())
        {
            DisconnectToIdle("[Connection] Drain complete, disconnected");
        }
        else
        {
            PatchHelper.Log("[Connection] Drain timed out, forcing disconnect");
            DisconnectToIdle();
        }
    }

    private bool WaitForDrain()
    {
        if (!_sendLock.Wait(5000))
            return false;

        _sendLock.Release();
        return true;
    }

    private void DisconnectToIdle(string completionMessage = null)
    {
        ResetConnectionTransport();
        TransitionTo(ConnectionState.Idle);

        if (completionMessage != null)
            PatchHelper.Log(completionMessage);
    }

    void IDisposable.Dispose()
        => Dispose();

    internal void Dispose()
    {
        if (_disposed)
            return;

        _disposing = true;
        Flush();
        var callbackPumpStopped = Teardown();
        _disposed = true;
        // A cloud request may still hold the send lock (it can run up to 45 s, the drain above
        // waits 5); disposing it then made that request's Release throw. Disposed only when free;
        // otherwise left to the GC (a SemaphoreSlim whose wait handle was never used holds nothing).
        if (_sendLock.Wait(0))
            _sendLock.Dispose();
        if (callbackPumpStopped)
            _connectedGate.Dispose();
        else
            PatchHelper.Log("[Connection] Leaving gate undisposed because callbacks may still be running");
    }
}
