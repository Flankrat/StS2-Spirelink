#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Launcher;

// Runs an async job on its own dedicated thread, with every "await" in it resuming on that same
// thread.
//
// Why: Godot runs C# continuations on the engine's main thread, once per drawn frame. Android
// stops the engine drawing while the app is off screen, so any async work written that way
// freezes the moment the player switches away. Work started here keeps going.
//
// Why one thread and not the thread pool: code written for the main thread assumes its pieces
// never run at the same time (for example several awaited loads adding to one dictionary).
// Resuming every continuation on one thread keeps that true without adding locks.
//
// What may run here: Godot calls that are safe off the main thread (loading resources, reading
// scenes, creating materials). Nothing that touches nodes in the scene tree.
internal static class BackgroundWorkThread
{
    // True when called from inside a job started by Run, on its thread.
    internal static bool IsCurrent => SynchronizationContext.Current is QueueContext;

    internal static Task<T> Run<T>(string name, Func<Task<T>> work)
    {
        // RunContinuationsAsynchronously: whoever awaits the result continues on their own
        // thread (the engine's), not on this worker thread.
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunOnThisThread(work, result))
        {
            IsBackground = true, // never keeps the app alive on exit
            Name = name,
        };
        thread.Start();
        return result.Task;
    }

    private static void RunOnThisThread<T>(Func<Task<T>> work, TaskCompletionSource<T> result)
    {
        var context = new QueueContext();
        SynchronizationContext.SetSynchronizationContext(context);
        Task<T> task;
        try
        {
            task = work();
        }
        catch (Exception ex)
        {
            result.TrySetException(ex);
            return;
        }

        // When the job finishes, stop the loop below; then hand the outcome to the caller.
        task.ContinueWith(_ => context.Complete(), TaskScheduler.Default);
        context.RunUntilComplete();

        if (task.IsFaulted)
            result.TrySetException(task.Exception!.InnerExceptions);
        else if (task.IsCanceled)
            result.TrySetCanceled();
        else
            result.TrySetResult(task.Result);
    }

    // A synchronization context that queues every continuation for one thread to run in order.
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // The job already finished; something late still wants to run. Let it.
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
            => throw new NotSupportedException("Synchronous Send is not supported on the background work thread.");

        internal void Complete() => _queue.CompleteAdding();

        internal void RunUntilComplete()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                // An exception escaping a thread ends the whole app on Android. Awaited work
                // keeps its exceptions in its Task, but anything else posted here (an async void,
                // a plain callback) would throw right through; log it and keep the queue going.
                try
                {
                    callback(state);
                }
                catch (Exception ex)
                {
                    STS2Mobile.PatchHelper.Log($"[Launcher] Background work callback failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }
}
