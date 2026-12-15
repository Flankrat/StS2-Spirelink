using System;
using System.Collections.Generic;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// A failure at a known step, with a message meant for the player.
internal sealed class MultiplayerException(string step, string message, Exception inner = null)
    : Exception(message, inner)
{
    internal string Step { get; } = step;
}

// What a Steam join attempt is doing, in plain words, and what went wrong (plan item G).
// The steps, in order: sign-in, friend, lobby, library, network, certificate, connect,
// compatibility. The trace is bounded and never holds tokens or passwords.
internal static class MultiplayerReport
{
    private const int MaxTrace = 80;
    private static readonly object Gate = new();
    private static readonly Queue<string> Trace = new();
    private static string _step = "idle";
    private static string _status = "";
    private static bool _failed;
    private static ulong _host;
    private static bool _hosting; // true while the phone is the host (SteamNetHost)

    // Raised on any thread; listeners must hop to the game thread themselves.
    internal static event Action Changed;

    internal static (string Step, string Status, bool Failed) Snapshot
    {
        get { lock (Gate) return (_step, _status, _failed); }
    }

    internal static void Begin(ulong host)
    {
        lock (Gate)
        {
            Trace.Clear();
            _host = host;
            _hosting = false;
            _failed = false;
        }
        Step("start", "Getting ready to join...");
    }

    // Same report, for hosting from the phone.
    internal static void BeginHosting()
    {
        lock (Gate)
        {
            Trace.Clear();
            _host = 0;
            _hosting = true;
            _failed = false;
        }
        Step("start", "Getting ready to host...");
    }

    internal static bool Hosting
    {
        get { lock (Gate) return _hosting; }
    }

    internal static void Step(string step, string status)
    {
        lock (Gate)
        {
            _step = step;
            _status = status;
            Add(step + ": " + status);
        }
        PatchHelper.Log("[SteamMP] step=" + step);
        Changed?.Invoke();
    }

    internal static void Note(string detail)
    {
        lock (Gate)
            Add(detail);
        PatchHelper.Log("[SteamMP] " + detail);
    }

    internal static void Fail(Exception exception)
    {
        var root = exception is MultiplayerException ? exception : exception.GetBaseException();
        lock (Gate)
        {
            if (exception is MultiplayerException known)
                _step = known.Step;
            _failed = true;
            _status = PlayerMessage(root);
            Add("FAILED at " + _step + ": " + root.GetType().Name + ": " + root.Message);
        }
        PatchHelper.Log("[SteamMP] " + (_hosting ? "Hosting" : "Join") + " failed at " + _step + ": " + root);
        Changed?.Invoke();
    }

    internal static void Cancelled()
    {
        lock (Gate)
            _failed = false;
        Step("cancelled", "Join cancelled.");
    }

    internal static void Connected()
    {
        lock (Gate)
            _failed = false;
        Step("connected", "Connected to the host.");
    }

    // The player-facing failure message, once; the next call returns false.
    internal static bool TryTakeFailure(out string message)
    {
        lock (Gate)
        {
            message = _failed ? _status : null;
            var had = _failed;
            _failed = false;
            return had;
        }
    }

    internal static ulong Host
    {
        get { lock (Gate) return _host; }
    }

    // Everything for a bug report: steps, notes and the failure, newest last.
    internal static string Details
    {
        get
        {
            lock (Gate)
                return $"Steam {(_hosting ? "host" : "join")} report\nHost: {_host}\nStep: {_step}\n" + string.Join("\n", Trace);
        }
    }

    // MultiplayerException messages are written for players; anything else gets a step-based
    // explanation instead of a raw exception text.
    private static string PlayerMessage(Exception exception)
    {
        if (exception is MultiplayerException known)
            return known.Message;
        if (exception is TimeoutException)
            return "Steam took too long to answer at step '" + _step + "'. Check your connection and try again.";
        return "Joining failed at step '" + _step + "': " + exception.Message;
    }

    private static void Add(string line)
    {
        Trace.Enqueue(DateTimeOffset.UtcNow.ToString("HH:mm:ss") + " " + line);
        while (Trace.Count > MaxTrace)
            Trace.Dequeue();
    }
}
