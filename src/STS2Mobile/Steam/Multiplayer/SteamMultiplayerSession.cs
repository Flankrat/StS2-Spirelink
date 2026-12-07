using System;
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

    internal NativeGns Native { get; private set; }
    internal ulong Self { get; private set; }
    internal ulong Host { get; private set; }
    internal ulong LobbyId => _joinedLobby;
    private SteamClient Client => _connection.Client;
    internal bool Alive => !_disposed && _lostReason == null && _connection.IsLoggedOn;

    // Waits for the previous session's goodbye to the host, so a quick retry starts clean.
    internal static Task WaitForCleanupAsync(CancellationToken cancellationToken) => _lastCleanup.WaitAsync(cancellationToken);

    internal SteamMultiplayerSession(string accountName, string refreshToken)
    {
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
        Native = new NativeGns(Self, SteamFriendLobbies.AppId);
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
    // not pumped for a moment; game packets are not read here and wait in the connection until
    // the game runs again. On Android a foreground service with a wake lock and a Wi-Fi lock keeps
    // the process from being frozen and the CPU/Wi-Fi from sleeping (MultiplayerKeepAliveService).
    private void StartBackgroundKeepAlive()
    {
        Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
        _backgroundPump = new Timer(_ => BackgroundPump(), null, BackgroundPumpIntervalMs, BackgroundPumpIntervalMs);
        if (OperatingSystem.IsAndroid())
            AndroidGodotAppBridge.SetMultiplayerKeepAlive(true, "Stays connected while the app is in the background");
        PatchHelper.Log("[SteamMP] Background keep-alive on (foreground service, wake and Wi-Fi locks, background pump)");
    }

    private void BackgroundPump()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastPumpTicks) < GameStoppedPumpingMs)
            return; // the game is running and pumping every frame
        try
        {
            lock (_pumpLock)
            {
                if (_disposed || !Alive)
                    return;
                PumpCore();
            }
        }
        catch (Exception e)
        {
            if (_backgroundPumpFailureLogged)
                return;
            _backgroundPumpFailureLogged = true;
            PatchHelper.Log("[SteamMP] Background pump failed: " + e.Message);
        }
    }

    private void StopBackgroundKeepAlive()
    {
        var timer = Interlocked.Exchange(ref _backgroundPump, null);
        if (timer == null)
            return;
        timer.Dispose();
        if (OperatingSystem.IsAndroid())
            AndroidGodotAppBridge.SetMultiplayerKeepAlive(false);
        PatchHelper.Log("[SteamMP] Background keep-alive off");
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
        if (!Alive)
            throw new IOException(_lostReason ?? "The Steam session ended.");
        lock (_pumpLock)
        {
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
        if (_disposed)
            return;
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
