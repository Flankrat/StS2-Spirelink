using System;
using System.Collections.Generic;
using System.Threading;
using Godot;

namespace STS2Mobile.Patches;

// One budget of background loads for everything that loads assets ahead on Android: the game's own
// load sessions (AndroidAssetPreloadPatches, AndroidVfxPreloadPatches) and Spirelink's startup
// prefetch (AndroidCommonPrefetch).
//
// Godot marks a threaded load "in progress" as soon as it is requested, before a loader thread
// starts it. Any load that needs one of those (a shared font, material or sub-scene) then waits
// until a thread gets to it in the queue. So more requests than loader threads only make loads
// wait on each other (measured: ~340 s of waiting across threads in one startup with 64 queued,
// and the character set took 4.8 s instead of ~1 s while the prefetch and the game both had 6
// requests out). Here the game's sessions come first and get the whole budget; the prefetch only
// uses the slots the game leaves free, so together they stay at the loader thread count.
internal static class AndroidLoadGate
{
    // Godot's loader threads for background loads (6 of 8 on a phone, android-loader-threads.patch).
    internal static readonly int LoaderThreads = Math.Clamp(System.Environment.ProcessorCount - 2, 2, 6);

    // Not-yet-loaded requests each game session has out (main thread only).
    private static readonly Dictionary<object, int> GameSessions = new();
    private static int _gameInFlight; // their sum, read by the prefetch thread

    // Main thread: a game session now has this many not-yet-loaded requests out (0 = none).
    internal static void SetGameInFlight(object session, int count)
    {
        if (count > 0)
            GameSessions[session] = count;
        else
            GameSessions.Remove(session);
        var sum = 0;
        foreach (var n in GameSessions.Values)
            sum += n;
        Volatile.Write(ref _gameInFlight, sum);
    }

    // Main thread: how many more not-yet-loaded requests a game session may make now. Counts the
    // other game sessions (normally none run at once), not the prefetch: the game goes first, and
    // the prefetch's few remaining loads finish within one asset each.
    internal static int GameBudget(object session, int ownRunning)
    {
        var others = Volatile.Read(ref _gameInFlight) - (GameSessions.TryGetValue(session, out var own) ? own : 0);
        // While the prefetch is loading the same lists, the game's sessions keep only a couple of
        // slots: a game session moves on once per frame (request, then check, then collect, each
        // a frame apart), so with 1,100 assets it is paced by the frame rate (Common took 13.8 s),
        // while the prefetch thread checks every 2 ms. The session then mostly picks up what the
        // prefetch already loaded, which costs it nothing (cached paths don't count).
        var limit = Volatile.Read(ref _prefetching) > 0 ? GameSlotsWhilePrefetching : LoaderThreads;
        return Math.Max(limit - others - ownRunning, 0);
    }

    private const int GameSlotsWhilePrefetching = 2;
    private static int _prefetching; // prefetch passes running

    internal static void PrefetchStarted() => Interlocked.Increment(ref _prefetching);
    internal static void PrefetchEnded() => Interlocked.Decrement(ref _prefetching);

    // Prefetch thread: how many requests the prefetch may have out right now.
    internal static int PrefetchBudget => Math.Max(LoaderThreads - Volatile.Read(ref _gameInFlight), 0);

    // Counts the not-yet-loaded paths of a set of requests (already cached ones return at once).
    internal static int Running(IEnumerable<string> requested)
    {
        var running = 0;
        foreach (var path in requested)
            if (!ResourceLoader.HasCached(path))
                running++;
        return running;
    }
}
