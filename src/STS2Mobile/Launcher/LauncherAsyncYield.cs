using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace STS2Mobile.Launcher;

internal static class LauncherAsyncYield
{
    internal static async Task<bool> ProcessFrameAsync(
        SceneTree tree,
        LauncherMonotonicDeadline deadline,
        LauncherOperationLifecycle lifecycle = null
    )
        => await CreateWaiter(tree, lifecycle).WaitForProcessFrameAsync(deadline)
            == LauncherAsyncWaitOutcome.Signaled;

    internal static async Task<bool> FramePostDrawAsync(
        LauncherMonotonicDeadline deadline,
        LauncherOperationLifecycle lifecycle = null
    )
        => await CreateWaiter(null, lifecycle).WaitForFramePostDrawAsync(deadline)
            == LauncherAsyncWaitOutcome.Signaled;

    internal static async Task<bool> DelayAsync(
        TimeSpan delay,
        LauncherMonotonicDeadline deadline,
        LauncherOperationLifecycle lifecycle = null
    )
    {
        var milliseconds = Math.Max(0, (int)Math.Ceiling(delay.TotalMilliseconds));
        return await CreateWaiter(null, lifecycle).WaitForDelayAsync(
            milliseconds,
            deadline
        ) == LauncherAsyncWaitOutcome.Signaled;
    }

    internal static LauncherAsyncSignalWaiter CreateWaiter(
        SceneTree tree,
        LauncherOperationLifecycle lifecycle = null
    )
        => new(new GodotLauncherAsyncSignalSource(tree), lifecycle);

    private sealed class GodotLauncherAsyncSignalSource : ILauncherAsyncSignalSource
    {
        // Stand-in "frame" length on the background work thread.
        private const int BackgroundFrameMilliseconds = 8;

        private readonly SceneTree _tree;

        internal GodotLauncherAsyncSignalSource(SceneTree tree)
        {
            _tree = tree;
        }

        public async Task WaitForProcessFrameAsync()
        {
            if (_tree == null)
            {
                // On the background work thread there are no frames to wait for. A short sleep
                // stands in for one, so polling a load does not spin the CPU that the loader
                // threads need.
                if (BackgroundWorkThread.IsCurrent)
                {
                    await Task.Delay(BackgroundFrameMilliseconds);
                    return;
                }

                await Task.Yield();
                return;
            }

            await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
        }

        public async Task WaitForFramePostDrawAsync()
            => await RenderingServer.Singleton.ToSignal(
                RenderingServer.Singleton,
                RenderingServer.SignalName.FramePostDraw
            );

        public Task WaitForDelayAsync(
            int milliseconds,
            CancellationToken cancellationToken
        )
            => Task.Delay(Math.Max(0, milliseconds), cancellationToken);
    }
}
