using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Internal;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// One Steam join, from sign-in to a live P2P link with the host. Ported from JesseChagas/StS2-Mobile
// (MobileSteamSession, MIT), adapted to Spirelink's SteamConnection.
//
// The session logs on with the account saved by the launcher, on its own connection with its own
// login id: Steam allows one session per login id, so sharing cloud sync's id would make the two
// log each other off. The connection is held open for as long as the game is connected.
//
// Order matters and is Steam's own: lobby first (the host learns who is coming), then this
// session's network identity, a certificate Steam signs for it, and finally the connection,
// whose offers and candidates travel as Steam messages (SteamP2PSignaling). The connection is
// direct when possible, or goes through a TURN relay when relay.cfg names one (RelaySettings).
internal sealed class SteamMultiplayerSession : IDisposable
{
    private static readonly string NetworkConfigUrl = "https://api.steampowered.com/ISteamApps/GetSDRConfig/v1/?appid=" + SteamFriendLobbies.AppId;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan CertificateJobTimeout = TimeSpan.FromSeconds(30);
    private static Task _lastCleanup = Task.CompletedTask;

    internal static SteamMultiplayerSession Current { get; private set; }

    private readonly SteamConnection _connection;
    private readonly SteamFriendDirectory _directory;
    private readonly List<IDisposable> _subscriptions = new();
    private IDisposable _hold;
    private SteamP2PSignaling _signaling;
    private ulong _joinedLobby;
    private bool _gameContextSet;
    private volatile bool _disposed;
    private int _disposeStarted; // Dispose's once-only gate (Interlocked)
    private volatile string _lostReason;
    private int _signalsAccepted;
    private int _signalsRefused;
    private RelaySettings _relay;
    // Background pump (see StartBackgroundKeepAlive): serialises Pump between the game thread and
    // the timer, and remembers when the game last pumped.
    private readonly object _pumpLock = new();
    private long _lastPumpTicks;
    private Timer _backgroundPump;
    private bool _backgroundPumpFailureLogged;
    private const int BackgroundPumpIntervalMs = 50;
    private const int GameStoppedPumpingMs = 250;
    // While the game is away the background pump also reads what arrives, so it can tell the
    // player about it. The game reads these queues first when it runs again (NextEvent/
    // NextPacket), so nothing is lost or reordered. Only reliable packets are kept: unreliable
    // ones (the game's 5-per-second heartbeats) are stale by then and may be dropped by design.
    private readonly ConcurrentQueue<(int State, int Reason, string Detail)> _awayEvents = new();
    private readonly ConcurrentQueue<(byte[] Bytes, int Flags, int Channel)> _awayPackets = new();
    private const int MaxAwayPackets = 50_000; // a reliable packet can't be dropped; past this, give up
    // Also a byte limit: a packet can be up to 1 MB, so the count alone allowed ~50 GB.
    private const long MaxAwayBytes = 64L * 1024 * 1024;
    private long _awayBytes; // bytes waiting in _awayPackets (Interlocked: pump thread adds, game thread takes)
    private volatile bool _away;
    private int _awayPacketCount;
    private bool _awayActivityNotified;
    private bool _awayLostNotified;
    // Foreground service and notification (setting: MultiplayerKeepAliveSetting).
    private bool _keepAliveService = true;
    private volatile bool _serviceOn;
    private string _hostName = "";
    // Leave button on the notification: polled once a second, acted on in the background only
    // once the game has been still this long (so the game thread is not mid-frame).
    private Timer _leavePoll;
    private int _leavePollBusy;
    private volatile bool _leftFromNotification;
    private const int LeavePollIntervalMs = 1000;
    private const int AwayLeaveIdleMs = 1000;

    // True after the player left through the notification; the game then ends the session as a quit.
    internal bool LeftFromNotification => _leftFromNotification;

    internal NativeGns Native { get; private set; }
    internal ulong Self { get; private set; }
    internal ulong Host { get; private set; }
    internal ulong LobbyId => _joinedLobby;
    private SteamClient Client => _connection.Client;
    internal bool Alive => !_disposed && _lostReason == null && _connection.IsLoggedOn;

    // Waits for the previous session's goodbye to the host, so a quick retry starts clean.
    internal static Task WaitForCleanupAsync(CancellationToken cancellationToken) => _lastCleanup.WaitAsync(cancellationToken);

    // keepAliveService: MultiplayerKeepAliveSetting.Enabled, read by the caller on the game thread.
    internal SteamMultiplayerSession(string accountName, string refreshToken, bool keepAliveService = true)
    {
        _keepAliveService = keepAliveService;
        var loginId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _connection = new SteamConnection(accountName, refreshToken, idleTimeoutMs: 120_000, loginId: loginId);
        // Before logon, so the presence Steam sends right after logon is kept.
        _directory = new SteamFriendDirectory(_connection.Client);
    }

    // Signs in only; enough for listing friends' lobbies.
    internal async Task<SteamClient> SignInAsync(CancellationToken cancellationToken)
    {
        _hold ??= _connection.HoldOpen();
        var client = await _connection.GetLoggedOnClientAsync(cancellationToken);
        Self = _connection.SelfSteamId;
        client.GetHandler<SteamFriends>().SetPersonaState(EPersonaState.Online);
        await _connection.WaitForFriendsListAsync(cancellationToken);
        return client;
    }

    internal Task<SteamHostRoom[]> ListFriendLobbiesAsync(CancellationToken cancellationToken)
        => SteamFriendLobbies.ListAsync(Client, _directory, cancellationToken);

    internal async Task OpenAsync(ulong friend, CancellationToken cancellationToken)
    {
        MultiplayerReport.Step("sign-in", "Signing in to Steam...");
        try
        {
            await SignInAsync(cancellationToken);
        }
        catch (SteamLogonFailedException e)
        {
            throw new MultiplayerException("sign-in", "Steam did not accept the saved sign-in. Sign in again in the launcher, then try again.", e);
        }
        WatchConnection();
        if (Self == 0)
            throw new MultiplayerException("sign-in", "Steam did not report which account is signed in.");
        if (Self == friend)
            throw new MultiplayerException("friend", "That is your own Steam ID. Pick the friend who is hosting.");
        Current = this;

        MultiplayerReport.Step("lobby", "Finding your friend's lobby...");
        var lobby = await SteamFriendLobbies.FindLobbyAsync(Client, _directory, friend, cancellationToken);
        MultiplayerReport.Step("lobby", "Joining the lobby...");
        try
        {
            _joinedLobby = lobby;
            Host = await SteamFriendLobbies.JoinAsync(Client, lobby, friend);
        }
        catch
        {
            await LeaveLobbyQuietlyAsync();
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        MultiplayerReport.Note($"lobby={lobby}; host={Host}");

        MultiplayerReport.Step("network", "Preparing the network connection...");
        var native = new NativeGns(Self, SteamFriendLobbies.AppId);
        bool closed;
        // Published under _pumpLock, which Dispose takes to set _disposed: either the close runs
        // after this and finds Native to dispose, or this sees the close and disposes it here.
        // Without it, a session closed during the lobby join never disposed this connection, and
        // its "one connection at a time" flag blocked every later join until the app restarted.
        lock (_pumpLock)
        {
            Native = native;
            closed = _disposed;
        }
        if (closed)
        {
            native.Dispose();
            throw new OperationCanceledException("The multiplayer session was closed while connecting.");
        }
        var addresses = Native.LocalAddressCount();
        MultiplayerReport.Note($"transport-revision={NativeGns.TransportRevision}; local-addresses={addresses}");
        if (addresses <= 0)
            throw new MultiplayerException("network", "The phone has no usable network address. Check that Wi-Fi or mobile data is on.");
        ApplyRelaySettings();

        MultiplayerReport.Step("certificate", "Getting a network certificate from Steam...");
        await LoadValveAuthoritiesAsync(cancellationToken);
        SetGameContext(true);
        var certificate = await RequestCertificateAsync(cancellationToken);
        Native.InstallCertificate(certificate.Certificate, certificate.CAKeyID, certificate.CASignature);
        if (!Alive)
            throw new MultiplayerException("sign-in", _lostReason ?? "The Steam session ended.");

        MultiplayerReport.Step("connect", _relay?.RelayOnly == true ? "Connecting to the host through the relay..." : "Connecting to the host...");
        _signaling = new SteamP2PSignaling(Client, Self, Host);
        Native.Connect(Host);
        await WaitForConnectionAsync(cancellationToken);
        StartBackgroundKeepAlive();
    }

    // Keeps the connection alive while the game is off screen (app in the background or phone
    // locked). Off screen Godot draws no frames, so the game stops calling Pump (SteamNetClient.
    // Update) and Steam signaling would stop moving. A timer pumps instead whenever the game has
    // not pumped for a moment. It also reads what arrives into the away queues (only to alert the
    // player; the game handles it all when it runs again). On Android a foreground service with a
    // wake lock and a Wi-Fi lock keeps the process from being frozen and the CPU/Wi-Fi from
    // sleeping (MultiplayerKeepAliveService).
    //
    // The game's own heartbeat (NetQualityTracker, 5 per second) is not answered while away, on
    // purpose: in the game it only shows a "waiting for host" overlay or a bad-connection icon,
    // and never disconnects anyone (checked in the decompiled game, Dec 7 2026). Faking it would
    // hide from the friend that this player is away.
    private void StartBackgroundKeepAlive()
    {
        Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
        try
        {
            _hostName = PlayerName(Host) ?? "";
        }
        catch (Exception)
        {
            _hostName = ""; // the notification then says "your friend"
        }
        lock (_keepAliveLock)
        {
            // Closed while connecting: no timer that nothing would ever stop.
            if (_keepAliveStopped)
                return;
            _backgroundPump = new Timer(_ => BackgroundPump(), null, BackgroundPumpIntervalMs, BackgroundPumpIntervalMs);
        }
        PatchHelper.Log("[SteamMP] Background pump on");
        SetKeepAliveService(_keepAliveService);
    }

    // The Android half: foreground service with notification (Leave button), wake/Wi-Fi locks,
    // away alerts. Also called when the setting changes during a session.
    // Turning the service on and off is serialised with StopBackgroundKeepAlive (Dispose): a
    // settings toggle racing a session close could otherwise start the service and a leave timer
    // for a session that was already closed, with nothing left to stop them. The bridge calls
    // stay inside the lock so they reach Android in the same order as the decisions.
    private readonly object _keepAliveLock = new();
    private bool _keepAliveStopped;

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
                AndroidGodotAppBridge.SetMultiplayerKeepAlive(true, _hostName);
                _leavePoll = new Timer(_ => PollLeaveRequest(), null, LeavePollIntervalMs, LeavePollIntervalMs);
                PatchHelper.Log("[SteamMP] Background keep-alive on (foreground service, Wi-Fi lock, wake lock while the screen is off)");
            }
            else
            {
                Interlocked.Exchange(ref _leavePoll, null)?.Dispose();
                AndroidGodotAppBridge.SetMultiplayerKeepAlive(false);
                PatchHelper.Log("[SteamMP] Background keep-alive off");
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
                // Checked again under the lock: the game may have pumped while this waited, and
                // from then on only the game may read packets (or they could arrive out of order).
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
                    notice = CollectWhileAway(out lostReason);
                }
            }
        }
        catch (Exception e)
        {
            if (!_backgroundPumpFailureLogged)
            {
                _backgroundPumpFailureLogged = true;
                PatchHelper.Log("[SteamMP] Background pump failed: " + e.Message);
            }
        }
        if (notice != AwayNotice.None)
            Notify(notice, lostReason);
    }

    private enum AwayNotice { None, Activity, Lost }

    // Runs under _pumpLock while the game is away. Reads events and reliable packets into the away
    // queues, and says whether the player should hear about them.
    private AwayNotice CollectWhileAway(out string lostReason)
    {
        lostReason = null;
        var notice = AwayNotice.None;
        if (!_away)
        {
            _away = true;
            PatchHelper.Log("[SteamMP] Game is away; the background pump is holding the connection");
        }
        while (Native.PollEvent() is { } state)
        {
            _awayEvents.Enqueue(state);
            if ((state.State is NativeGns.StateClosedByPeer or NativeGns.StateProblemDetectedLocally) && !_awayLostNotified)
            {
                _awayLostNotified = true;
                notice = AwayNotice.Lost;
                lostReason = state.State == NativeGns.StateClosedByPeer
                    ? "Your friend closed the connection."
                    : "The connection to your friend dropped.";
            }
        }
        if (notice == AwayNotice.Lost)
            return notice;
        try
        {
            for (var i = 0; i < 256 && Native.Receive() is { } packet; i++)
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
                if (!_awayActivityNotified)
                {
                    _awayActivityNotified = true;
                    notice = AwayNotice.Activity;
                }
            }
        }
        catch (IOException)
        {
            // The connection can no longer receive; its closing event follows and is queued above.
        }
        return notice;
    }

    // Bridge calls wait for a thread that can run them, so they are made outside _pumpLock and
    // never block this timer's next pass.
    private void Notify(AwayNotice notice, string lostReason)
    {
        if (!_serviceOn || !OperatingSystem.IsAndroid())
            return;
        PatchHelper.Log(notice == AwayNotice.Lost
            ? "[SteamMP] Connection lost while away: " + lostReason
            : "[SteamMP] Game messages arrived while away; alerting the player");
        Task.Run(() =>
        {
            try
            {
                if (notice == AwayNotice.Lost)
                {
                    lock (_keepAliveLock) // ordered with toggles and Stop (see SetKeepAliveService)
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
                PatchHelper.Log("[SteamMP] Away alert failed: " + e.Message);
            }
        });
    }

    // The game reads the away queues before the connection itself, so order is kept. Both steps
    // run under _pumpLock: otherwise, when handling one packet took the game longer than
    // GameStoppedPumpingMs (a scene load), the background timer could move the next packet into
    // the away queue between the game's "away queue empty" check and its read from the connection,
    // and the game would handle the packet after it first. Each read also counts as the game being
    // active, so a long read loop isn't mistaken for the game being away (no false alert).
    internal (int State, int Reason, string Detail)? NextEvent()
    {
        lock (_pumpLock)
        {
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            return _awayEvents.TryDequeue(out var state) ? state : Native.PollEvent();
        }
    }

    internal (byte[] Bytes, int Flags, int Channel)? NextPacket()
    {
        lock (_pumpLock)
        {
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            if (!_awayPackets.TryDequeue(out var packet))
                return Native.Receive();
            Interlocked.Add(ref _awayBytes, -(packet.Bytes?.Length ?? 0));
            return packet;
        }
    }

    // Game thread, first pump after being away: reset the alert state and remove the alert.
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
        PatchHelper.Log($"[SteamMP] Game is back; {count} game messages arrived while away");
        if (_serviceOn && OperatingSystem.IsAndroid())
        {
            try
            {
                AndroidGodotAppBridge.ClearMultiplayerAlert();
            }
            catch (Exception e)
            {
                PatchHelper.Log("[SteamMP] Clearing the away alert failed: " + e.Message);
            }
        }
    }

    // Once a second: did the player tap Leave on the notification?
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
            PatchHelper.Log("[SteamMP] Leave check failed: " + e.Message);
        }
        finally
        {
            Volatile.Write(ref _leavePollBusy, 0);
        }
    }

    // While the game is away, closes the connection right here, so the friend sees the player
    // leave at once instead of after a timeout. While the game runs, the game thread does it
    // (SteamNetClient.Update sees LeftFromNotification) through the game's normal quit path.
    private void LeaveFromNotification()
    {
        bool away;
        lock (_pumpLock)
        {
            _leftFromNotification = true;
            away = Environment.TickCount64 - Volatile.Read(ref _lastPumpTicks) >= AwayLeaveIdleMs;
            if (away)
                Lose("You left the game from the notification.");
        }
        PatchHelper.Log(away
            ? "[SteamMP] Left from the notification while away; closing the connection now"
            : "[SteamMP] Left from the notification; the game will close the connection");
        if (away)
            Dispose();
    }

    private void StopBackgroundKeepAlive()
    {
        lock (_keepAliveLock)
        {
            // For good: a later SetKeepAliveService (settings toggle) must not start it again.
            _keepAliveStopped = true;
            Interlocked.Exchange(ref _leavePoll, null)?.Dispose();
            var timer = Interlocked.Exchange(ref _backgroundPump, null);
            if (timer == null)
                return;
            timer.Dispose();
            if (_serviceOn && OperatingSystem.IsAndroid())
            {
                _serviceOn = false;
                AndroidGodotAppBridge.SetMultiplayerKeepAlive(false);
            }
            PatchHelper.Log("[SteamMP] Background keep-alive off");
        }
    }

    // Offers a relayed address next to the direct ones when relay.cfg names a TURN server.
    // Must run before Connect: Valve's library reads these settings when a connection starts.
    private void ApplyRelaySettings()
    {
        try
        {
            _relay = RelaySettings.Load();
        }
        catch (FormatException e)
        {
            throw new MultiplayerException("network", "The relay settings file is invalid: " + e.Message, e);
        }
        Native.SetRelay(_relay);
        MultiplayerReport.Note(_relay == null ? "relay=none" : "relay=" + _relay.Describe());
    }

    private void WatchConnection()
    {
        _subscriptions.Add(_connection.Subscribe<SteamUser.LoggedOffCallback>(c =>
            Lose("Steam signed this session out (" + c.Result + ").")));
        _subscriptions.Add(_connection.Subscribe<SteamUser.PlayingSessionStateCallback>(c =>
        {
            MultiplayerReport.Note($"playing-blocked={c.PlayingBlocked}; playing-app={c.PlayingAppID}");
            if (c.PlayingBlocked)
                Lose("Steam is blocking play on this account because a game is running with it on another device. Close it there and try again.");
        }));
        _subscriptions.Add(_connection.Subscribe<SteamClient.DisconnectedCallback>(c =>
        {
            if (!c.UserInitiated)
                Lose("The connection to Steam dropped.");
        }));
    }

    private void Lose(string reason)
    {
        if (_disposed || _lostReason != null)
            return;
        _lostReason = reason;
        PatchHelper.Log("[SteamMP] " + reason);
    }

    // Steam publishes which certificate authorities sign networking certificates; the native
    // library refuses certificates from anyone else.
    private async Task LoadValveAuthoritiesAsync(CancellationToken cancellationToken)
    {
        using var http = AndroidJavaHttpMessageHandler.CreateClient(HttpClientPurpose.WebAPI);
        var text = await http.GetStringAsync(NetworkConfigUrl, cancellationToken);
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean() || !root.TryGetProperty("certs", out var certs))
            throw new MultiplayerException("certificate", "Steam's network settings could not be loaded. Try again.");
        foreach (var cert in certs.EnumerateArray())
            Native.AddAuthority(cert.GetString());
        if (root.TryGetProperty("revoked_keys", out var revoked))
            foreach (var key in revoked.EnumerateArray())
                Native.RevokeAuthority(key.ValueKind == JsonValueKind.String ? ulong.Parse(key.GetString()) : key.GetUInt64());
    }

    // Steam's own job timer defaults to 10 s; waiting longer outside it changes nothing, so the
    // job itself gets 30 s, with one retry.
    private async Task<SteamNetworking.NetworkingCertificateCallback> RequestCertificateAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Alive)
                throw new MultiplayerException("certificate", _lostReason ?? "The Steam session ended.");
            try
            {
                var job = Client.GetHandler<SteamNetworking>().RequestNetworkingCertificate(SteamFriendLobbies.AppId, Native.PublicKey());
                job.Timeout = CertificateJobTimeout;
                var reply = await job.ToTask().WaitAsync(CertificateJobTimeout + TimeSpan.FromSeconds(5), cancellationToken);
                if (reply.Certificate is not { Length: > 0 } || reply.CASignature is not { Length: 64 } || reply.CAKeyID == 0)
                    throw new MultiplayerException("certificate", "Steam sent an empty or invalid network certificate.");
                return reply;
            }
            catch (Exception e) when ((e is TaskCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested && attempt < 2)
            {
                MultiplayerReport.Note("certificate request timed out; retrying");
                await Task.Delay(400, cancellationToken);
            }
            catch (Exception e) when ((e is TaskCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested)
            {
                throw new MultiplayerException("certificate", "Steam did not answer the network certificate request. Try again.", e);
            }
        }
    }

    private async Task WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + ConnectTimeout;
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Pump();
                while (Native.PollEvent() is { } state)
                {
                    MultiplayerReport.Note($"p2p-state={state.State}; reason={state.Reason}; {state.Detail}");
                    if (state.State == NativeGns.StateConnected)
                    {
                        var route = Native.Route();
                        MultiplayerReport.Note("route=" + (route == NativeGns.RouteRelay ? "relay" : route == NativeGns.RouteDirect ? "direct" : "unknown"));
                        return;
                    }
                    if (state.State is NativeGns.StateClosedByPeer or NativeGns.StateProblemDetectedLocally)
                    {
                        if (_signaling.Observed == 0)
                            throw new MultiplayerException("connect",
                                "The host never answered through Steam. They may have closed the lobby, or Steam is slow. Refresh and try again.");
                        throw new MultiplayerException("connect", "The host closed the connection: " + state.Detail);
                    }
                }
                await Task.Delay(15, cancellationToken);
            }
            throw new MultiplayerException("connect", _relay == null
                ? "No direct route to the host was found in time. Some networks (often mobile data or strict routers) block direct "
                  + "connections, and no relay is set up yet. Try Wi-Fi, or another network."
                : "No route to the host was found in time, even through the relay. The relay may be down or blocked on this network. "
                  + "Try again, or another network.");
        }
        finally
        {
            MultiplayerReport.Note($"signals sent={_signaling.Sent}; seen={_signaling.Observed}; filtered={_signaling.Rejected}; "
                + $"received={_signaling.Received}; accepted={_signalsAccepted}; refused={_signalsRefused}");
        }
    }

    // Moves signals both ways and lets the transport work. Called every frame once connected.
    internal void Pump()
    {
        if (_away)
        {
            // Mark the game as pumping first: otherwise the background timer, still seeing the
            // old pump time, could flag the game away again right after the alert state was
            // cleared and post a "new activity" alert during play.
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            ReturnFromAway();
        }
        lock (_pumpLock)
        {
            // Inside the lock: a Leave from the notification closes the session from the timer.
            if (!Alive)
                throw new IOException(_lostReason ?? "The Steam session ended.");
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            PumpCore();
        }
    }

    private void PumpCore()
    {
        for (var i = 0; i < 256 && _signaling.TryReceive(out var signal); i++)
        {
            if (Native.InputSignal(signal))
                _signalsAccepted++;
            else
                _signalsRefused++;
        }
        Native.Pump();
        for (var i = 0; i < 256 && Native.PollSignal() is { } outgoing; i++)
            _signaling.Send(outgoing.Peer, outgoing.Bytes);
    }

    internal string PlayerName(ulong steamId)
    {
        var friends = Client.GetHandler<SteamFriends>();
        return steamId == Self ? friends.GetPersonaName() : friends.GetFriendPersonaName(new SteamID(steamId));
    }

    // Tells Steam this account is "in" StS2, which the certificate request expects.
    private void SetGameContext(bool playing)
    {
        var message = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        if (playing)
            message.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = SteamFriendLobbies.AppId });
        Client.Send(message);
        _gameContextSet = playing;
    }

    private async Task LeaveLobbyQuietlyAsync()
    {
        var lobby = Interlocked.Exchange(ref _joinedLobby, 0);
        if (lobby == 0 || !Client.IsConnected)
            return;
        try
        {
            await SteamFriendLobbies.LeaveAsync(Client, lobby).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Leaving the lobby failed: " + e.Message);
        }
    }

    public void Dispose()
    {
        // Atomic: the Leave-notification timer and the game thread can both get here at once, and
        // the close must run only once (it uses the native buffers and replaces _lastCleanup).
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        // Under the pump lock: a background pump already running finishes first, and every later
        // one sees _disposed, so the close below never overlaps a pump in the native library.
        lock (_pumpLock)
            _disposed = true;
        StopBackgroundKeepAlive();
        if (ReferenceEquals(Current, this))
            Current = null;
        // Never block the game thread on Steam: the goodbye runs in the background.
        _lastCleanup = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            // Close the transport but keep forwarding signals briefly, so the host receives the
            // close instead of waiting for a timeout.
            if (Native != null && _signaling != null && Client.IsConnected)
            {
                try
                {
                    Native.BeginClose();
                    for (var pass = 0; pass < 8; pass++)
                    {
                        for (var i = 0; i < 256 && _signaling.TryReceive(out var incoming); i++)
                            Native.InputSignal(incoming);
                        Native.Pump();
                        for (var i = 0; i < 256 && Native.PollSignal() is { } outgoing; i++)
                            _signaling.Send(outgoing.Peer, outgoing.Bytes);
                        await Task.Delay(25);
                    }
                }
                catch (Exception e)
                {
                    PatchHelper.Log("[SteamMP] Closing the P2P link: " + e.GetType().Name);
                }
            }
            Native?.Dispose();
            _signaling?.Unregister();
            if (Client.IsConnected)
            {
                if (_gameContextSet)
                    SetGameContext(false);
                await LeaveLobbyQuietlyAsync();
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Session cleanup: " + e.Message);
        }
        finally
        {
            Client.RemoveHandler(_directory);
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
            _hold?.Dispose();
            _connection.Dispose();
        }
    }
}
