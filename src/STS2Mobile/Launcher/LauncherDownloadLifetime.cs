using System;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Launcher;

// Keeps replacement work and shared-resource cleanup behind the active worker's drain.
internal sealed class LauncherDownloadLifetime
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _cleanup = new(1, 1);
    private Operation _active;
    private int _pendingCleanup;
    private bool _closed;

    internal bool IsRunning { get { lock (_sync) return _active != null || _pendingCleanup != 0; } }
    internal bool CanPause { get { lock (_sync) return _active?.Pausable == true && _pendingCleanup == 0; } }

    internal Task TryRunAsync(Func<CancellationToken, Task> work, bool pausable)
    {
        Operation operation;
        lock (_sync)
        {
            if (_closed || _active != null || _pendingCleanup != 0)
                return null;
            operation = new Operation(pausable);
            _active = operation;
        }

        return RunAsync(operation, work);
    }

    private async Task RunAsync(Operation operation, Func<CancellationToken, Task> work)
    {
        var stoppedByCancel = false;
        try
        {
            await work(operation.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
            stoppedByCancel = true;
            throw;
        }
        finally
        {
            lock (_sync)
            {
                operation.Cancellation.Dispose();
                _active = null;
            }
            // true: the work stopped because it was cancelled (a pause), not by finishing or failing.
            operation.Drained.TrySetResult(stoppedByCancel);
        }
    }

    // True only if the download really stopped because of this pause. False when there was
    // nothing pausable any more (it had just finished, or moved on to the local repair step), or
    // when it finished or failed anyway; the caller must not show "Paused" then.
    internal async Task<bool> PauseAsync()
    {
        Operation operation;
        lock (_sync)
        {
            operation = _active;
            if (operation?.Pausable != true)
                return false;
            operation.Cancellation.Cancel();
        }
        return await operation.Drained.Task.ConfigureAwait(false);
    }

    internal void EnterLocalRepair()
    {
        lock (_sync)
        {
            _active.Cancellation.Token.ThrowIfCancellationRequested();
            _active.Pausable = false;
        }
    }

    internal async Task DrainThenAsync(Func<Task> afterDrain, bool close = false)
    {
        Task drained;
        lock (_sync)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(LauncherDownloadLifetime));
            _closed = close;
            _pendingCleanup++;
            var operation = _active;
            drained = operation?.Drained.Task ?? Task.CompletedTask;
            if (operation?.Pausable == true)
                operation.Cancellation.Cancel();
        }

        await _cleanup.WaitAsync().ConfigureAwait(false);
        try
        {
            await drained.ConfigureAwait(false);
            await afterDrain().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync) _pendingCleanup--;
            _cleanup.Release();
        }
    }

    private sealed class Operation
    {
        internal Operation(bool pausable) => Pausable = pausable;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly TaskCompletionSource<bool> Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Pausable;
    }
}
