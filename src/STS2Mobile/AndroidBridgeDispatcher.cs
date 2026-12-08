using System;
using System.Collections.Concurrent;
using System.Threading;

namespace STS2Mobile;

internal static class AndroidBridgeDispatcher
{
    private const int BridgeTimeoutMs = 180_000;
    private static readonly ConcurrentQueue<BridgeRequest> Requests = new();
    private static readonly object StateLock = new();
    private static int _mainThreadId;
    private static bool _registered;

    internal static void RegisterCurrentThread()
    {
        if (!OperatingSystem.IsAndroid())
            return;

        lock (StateLock)
        {
            _mainThreadId = Environment.CurrentManagedThreadId;
            _registered = true;
            EnsureFallbackThread();
        }
    }

    internal static void UnregisterCurrentThread()
    {
        if (!OperatingSystem.IsAndroid())
            return;

        lock (StateLock)
        {
            if (_mainThreadId != Environment.CurrentManagedThreadId)
                return;

            _registered = false;
            _mainThreadId = 0;
        }
    }

    internal static void Pump()
    {
        if (!CanPumpOnCurrentThread())
            return;

        Volatile.Write(ref _lastMainPumpTick, Environment.TickCount64);
        ExecutePending();
    }

    // Runs everything waiting in the queue. The lock makes sure the main thread and the
    // background fallback below never run bridge calls at the same time.
    private static void ExecutePending()
    {
        lock (ExecuteLock)
        {
            while (Requests.TryDequeue(out var request))
                request.Execute();
        }
    }

    // ---- Background fallback ---------------------------------------------------------------
    // Bridge calls normally run on the Godot main thread, once per rendered frame. When the app
    // is not on screen Android stops the engine's frames, so nothing would run the queue: every
    // network and crypto call made by a download would wait until the player came back, and the
    // download would stand still. This thread takes over while the main thread is not pumping.
    private const int FallbackIdleMs = 1000; // main thread silent this long = app is not rendering
    private const int FallbackPollMs = 50;
    private static readonly object ExecuteLock = new();
    private static long _lastMainPumpTick;
    private static Thread _fallbackThread;
    private static bool _fallbackLogged;

    // True on the fallback thread while it is running requests, so a bridge call made from
    // inside another bridge call runs directly instead of queueing behind itself.
    [ThreadStatic]
    private static bool _executingOnFallback;

    private static void EnsureFallbackThread()
    {
        if (_fallbackThread != null)
            return;

        _fallbackThread = new Thread(FallbackLoop)
        {
            IsBackground = true,
            Name = "AndroidBridgeFallbackPump",
        };
        _fallbackThread.Start();
    }

    private static void FallbackLoop()
    {
        while (true)
        {
            Thread.Sleep(FallbackPollMs);
            if (Requests.IsEmpty)
                continue;
            if (Environment.TickCount64 - Volatile.Read(ref _lastMainPumpTick) < FallbackIdleMs)
                continue;

            _executingOnFallback = true;
            try
            {
                ExecutePending();
                // Logged after the flag is set, in case logging itself goes through the bridge.
                if (!_fallbackLogged)
                {
                    _fallbackLogged = true;
                    PatchHelper.Log("Android bridge background pump active: main thread is not rendering frames");
                }
            }
            catch (Exception ex)
            {
                // Never let this thread die: a download in the background depends on it.
                Console.Error.WriteLine($"Android bridge background pump error: {ex}");
            }
            finally
            {
                _executingOnFallback = false;
            }
        }
    }

    internal static T Run<T>(Func<T> action)
    {
        if (_executingOnFallback || !OperatingSystem.IsAndroid())
            return action();
        if (!ShouldDispatch())
        {
            // On the main thread the call runs directly, but the fallback thread may be running
            // queued calls right now (it takes over after the main thread went 1 s without
            // pumping). Share its lock so the two never call into Java at the same time, as the
            // comment on ExecutePending promises. Monitor is re-entrant, so nested calls are fine.
            lock (ExecuteLock)
                return action();
        }

        var request = new BridgeRequest<T>(action);
        Requests.Enqueue(request);
        return request.Wait(BridgeTimeoutMs);
    }

    private static bool ShouldDispatch()
    {
        if (!OperatingSystem.IsAndroid())
            return false;

        lock (StateLock)
        {
            return _registered && _mainThreadId != Environment.CurrentManagedThreadId;
        }
    }

    private static bool CanPumpOnCurrentThread()
    {
        if (!OperatingSystem.IsAndroid())
            return true;

        lock (StateLock)
        {
            return _registered && _mainThreadId == Environment.CurrentManagedThreadId;
        }
    }

    private abstract class BridgeRequest
    {
        internal abstract void Execute();
    }

    private sealed class BridgeRequest<T> : BridgeRequest
    {
        // 0 queued, 1 running, 2 abandoned. A caller that gives up (timeout) marks a request that
        // has not started as abandoned, so it never runs later behind the caller's back (a late
        // launch restart, or a second one after the caller retried).
        private const int Queued = 0, Running = 1, Abandoned = 2;
        private readonly Func<T> _action;
        private readonly ManualResetEventSlim _completed = new();
        private Exception _exception;
        private T _result;
        private int _state;

        internal BridgeRequest(Func<T> action)
        {
            _action = action;
        }

        internal override void Execute()
        {
            if (Interlocked.CompareExchange(ref _state, Running, Queued) != Queued)
                return; // abandoned by its caller
            try
            {
                _result = _action();
            }
            catch (Exception ex)
            {
                _exception = ex;
            }
            finally
            {
                _completed.Set();
            }
        }

        internal T Wait(int timeoutMs)
        {
            if (!_completed.Wait(timeoutMs))
            {
                // Not started yet: cancel it for good. Already running: it can't be stopped, so
                // wait for it rather than report a timeout for a call that is still happening.
                if (Interlocked.CompareExchange(ref _state, Abandoned, Queued) == Queued)
                    throw new TimeoutException("Android bridge call timed out waiting for the Godot main thread.");
                _completed.Wait();
            }

            if (_exception != null)
                throw _exception;

            return _result;
        }
    }
}
