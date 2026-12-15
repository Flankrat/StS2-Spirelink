using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// Keeps the hosted game alive while Spirelink is off screen, like SteamMultiplayerSession does
// for joining. Off screen Godot draws no frames, so the game stops calling Pump
// (SteamNetHost.Update): Steam signaling would stop moving, so friends could not finish
// connecting or reconnect, and Android freezes the app a few seconds later, after which every
// friend times out (20 s). Two parts:
//  - A timer pumps whenever the game has not pumped for a moment, and reads what arrives into
//    away queues (friends joining or leaving, and reliable game messages). The game reads those
//    queues first when it runs again, so nothing is lost or reordered. Unreliable messages (the
//    5-per-second heartbeats) are dropped while away, as they would be stale by then.
//  - On Android, the same foreground service as joining (MultiplayerKeepAliveService), in its
//    hosting form: a notification with an End game button, plus wake and Wi-Fi locks.
internal sealed partial class SteamHostSession
{
    private const int BackgroundPumpIntervalMs = 50;
    private const int GameStoppedPumpingMs = 250;
    private const int LeavePollIntervalMs = 1000;
    private const int AwayLeaveIdleMs = 1000;
    private const int MaxAwayPackets = 50_000;
    private const long MaxAwayBytes = 64L * 1024 * 1024;

    // Serialises Pump between the game thread and the timer.
    private readonly object _pumpLock = new();
    private long _lastPumpTicks;
    private Timer _backgroundPump;
    private bool _backgroundPumpFailureLogged;
    private readonly ConcurrentQueue<(ulong Peer, int State, int Reason, string Detail)> _awayEvents = new();
    private readonly ConcurrentQueue<(ulong Peer, byte[] Bytes, int Flags, int Channel)> _awayPackets = new();
    private long _awayBytes;
    private volatile bool _away;
    private int _awayPacketCount;
    private bool _awayActivityNotified;
    private bool _awayLostNotified;
    // Foreground service and notification (MultiplayerKeepAliveSetting).
    private readonly object _keepAliveLock = new();
    private bool _keepAliveStopped;
    private bool _keepAliveService = true;
    private volatile bool _serviceOn;
    private Timer _leavePoll;
    private int _leavePollBusy;
    private volatile bool _leftFromNotification;

    // True after the player tapped End game on the notification; SteamNetHost then ends hosting.
    internal bool LeftFromNotification => _leftFromNotification;

    private void StartBackgroundKeepAlive(bool keepAliveService)
    {
        Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
        lock (_keepAliveLock)
        {
            if (_keepAliveStopped)
                return; // closed while opening
            _keepAliveService = keepAliveService;
            _backgroundPump = new Timer(_ => BackgroundPump(), null, BackgroundPumpIntervalMs, BackgroundPumpIntervalMs);
        }
        PatchHelper.Log("[SteamHost] Background pump on");
        SetKeepAliveService(keepAliveService);
    }

    // Also called when the setting changes while hosting.
    internal void SetKeepAliveService(bool on)
    {
        lock (_keepAliveLock)
        {
            _keepAliveService = on;
            if (!OperatingSystem.IsAndroid() || _keepAliveStopped || _disposed || on == _serviceOn || _backgroundPump == null)
                return;
            _serviceOn = on;
            if (on)
            {
                AndroidGodotAppBridge.SetMultiplayerHostKeepAlive(true);
                _leavePoll = new Timer(_ => PollLeaveRequest(), null, LeavePollIntervalMs, LeavePollIntervalMs);
                PatchHelper.Log("[SteamHost] Background keep-alive on (foreground service, Wi-Fi lock, wake lock while the screen is off)");
            }
            else
            {
                Interlocked.Exchange(ref _leavePoll, null)?.Dispose();
                AndroidGodotAppBridge.SetMultiplayerHostKeepAlive(false);
                PatchHelper.Log("[SteamHost] Background keep-alive off");
            }
        }
    }

    private void BackgroundPump()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastPumpTicks) < GameStoppedPumpingMs)
            return; // the game is running and pumping every frame
        var notice = AwayNotice.None;
        string lostReason = null;
        try
        {
            lock (_pumpLock)
            {
                // Checked again under the lock: from here on only one side may read messages.
                if (_disposed || _leftFromNotification
                    || Environment.TickCount64 - Volatile.Read(ref _lastPumpTicks) < GameStoppedPumpingMs)
                    return;
                if (!Alive)
                {
                    if (!_awayLostNotified)
                    {
                        _awayLostNotified = true;
                        notice = AwayNotice.Lost;
                        lostReason = _lostReason ?? "The connection to Steam dropped.";
                    }
                }
                else
                {
                    PumpCore();
                    notice = CollectWhileAway();
                }
            }
        }
        catch (Exception e)
        {
            if (!_backgroundPumpFailureLogged)
            {
                _backgroundPumpFailureLogged = true;
                PatchHelper.Log("[SteamHost] Background pump failed: " + e.Message);
            }
        }
        if (notice != AwayNotice.None)
            Notify(notice, lostReason);
    }

    private enum AwayNotice { None, Activity, Lost }

    // Caller holds _pumpLock. A friend joining or leaving counts as activity worth an alert.
    private AwayNotice CollectWhileAway()
    {
        var notice = AwayNotice.None;
        if (!_away)
        {
            _away = true;
            PatchHelper.Log("[SteamHost] Game is away; the background pump is holding the lobby");
        }
        while (Native.HostPollEvent() is { } e)
        {
            _awayEvents.Enqueue(e);
            if (e.State is NativeGns.StateConnected or NativeGns.StateClosedByPeer or NativeGns.StateProblemDetectedLocally)
                notice = MarkActivity(notice);
        }
        try
        {
            for (var i = 0; i < 256 && Native.HostReceive() is { } packet; i++)
            {
                if ((packet.Flags & NativeGns.SendReliable) == 0)
                    continue;
                var size = packet.Bytes?.Length ?? 0;
                if (_awayPackets.Count >= MaxAwayPackets || Interlocked.Read(ref _awayBytes) + size > MaxAwayBytes)
                {
                    Lose("Too much happened in the game while you were away.");
                    return AwayNotice.None; // reported as Lost on the next pass
                }
                Interlocked.Add(ref _awayBytes, size);
                _awayPackets.Enqueue(packet);
                _awayPacketCount++;
                notice = MarkActivity(notice);
            }
        }
        catch (IOException)
        {
            // Closing; nothing more to read.
        }
        return notice;
    }

    private AwayNotice MarkActivity(AwayNotice notice)
    {
        if (_awayActivityNotified)
            return notice;
        _awayActivityNotified = true;
        return AwayNotice.Activity;
    }

    // Made outside _pumpLock: bridge calls wait for a thread that can run them.
    private void Notify(AwayNotice notice, string lostReason)
    {
        if (!_serviceOn || !OperatingSystem.IsAndroid())
            return;
        PatchHelper.Log(notice == AwayNotice.Lost
            ? "[SteamHost] Hosting lost while away: " + lostReason
            : "[SteamHost] Friends were active while away; alerting the player");
        Task.Run(() =>
        {
            try
            {
                if (notice == AwayNotice.Lost)
                {
                    lock (_keepAliveLock)
                    {
                        if (!_serviceOn)
                            return;
                        _serviceOn = false; // notifyLost stops the service itself
                        AndroidGodotAppBridge.NotifyMultiplayerLost(lostReason);
                    }
                }
                else
                {
                    AndroidGodotAppBridge.NotifyMultiplayerFriendActivity();
                }
            }
            catch (Exception e)
            {
                PatchHelper.Log("[SteamHost] Away alert failed: " + e.Message);
            }
        });
    }

    // The game reads the away queues before the transport, under _pumpLock, so order is kept
    // (see SteamMultiplayerSession.NextEvent for why both steps need the lock).
    internal (ulong Peer, int State, int Reason, string Detail)? NextEvent()
    {
        lock (_pumpLock)
        {
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            return _awayEvents.TryDequeue(out var e) ? e : Native.HostPollEvent();
        }
    }

    internal (ulong Peer, byte[] Bytes, int Flags, int Channel)? NextPacket()
    {
        lock (_pumpLock)
        {
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            if (!_awayPackets.TryDequeue(out var packet))
                return Native.HostReceive();
            Interlocked.Add(ref _awayBytes, -(packet.Bytes?.Length ?? 0));
            return packet;
        }
    }

    // Game thread, first pump after being away.
    private void ReturnFromAway()
    {
        _away = false;
        int count;
        lock (_pumpLock)
        {
            count = _awayPacketCount;
            _awayPacketCount = 0;
            _awayActivityNotified = false;
        }
        PatchHelper.Log($"[SteamHost] Game is back; {count} game messages arrived while away");
        if (_serviceOn && OperatingSystem.IsAndroid())
        {
            try
            {
                AndroidGodotAppBridge.ClearMultiplayerAlert();
            }
            catch (Exception e)
            {
                PatchHelper.Log("[SteamHost] Clearing the away alert failed: " + e.Message);
            }
        }
    }

    // Once a second: did the player tap End game on the notification?
    private void PollLeaveRequest()
    {
        if (!_serviceOn || _disposed || Interlocked.Exchange(ref _leavePollBusy, 1) == 1)
            return;
        try
        {
            if (AndroidGodotAppBridge.ConsumeMultiplayerLeaveRequest())
                LeaveFromNotification();
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] End-game check failed: " + e.Message);
        }
        finally
        {
            Volatile.Write(ref _leavePollBusy, 0);
        }
    }

    // While away, closes right here so friends see the game end at once; while the game runs,
    // SteamNetHost.Update sees LeftFromNotification and ends hosting through the game's quit path.
    private void LeaveFromNotification()
    {
        bool away;
        lock (_pumpLock)
        {
            _leftFromNotification = true;
            away = Environment.TickCount64 - Volatile.Read(ref _lastPumpTicks) >= AwayLeaveIdleMs;
            if (away)
                Lose("You ended the game from the notification.");
        }
        PatchHelper.Log(away
            ? "[SteamHost] Ended from the notification while away; closing now"
            : "[SteamHost] Ended from the notification; the game will close the lobby");
        if (away)
            Dispose();
    }

    private void StopBackgroundKeepAlive()
    {
        lock (_keepAliveLock)
        {
            _keepAliveStopped = true;
            Interlocked.Exchange(ref _leavePoll, null)?.Dispose();
            var timer = Interlocked.Exchange(ref _backgroundPump, null);
            if (timer == null)
                return;
            timer.Dispose();
            if (_serviceOn && OperatingSystem.IsAndroid())
            {
                _serviceOn = false;
                AndroidGodotAppBridge.SetMultiplayerHostKeepAlive(false);
            }
            PatchHelper.Log("[SteamHost] Background keep-alive off");
        }
    }
}
