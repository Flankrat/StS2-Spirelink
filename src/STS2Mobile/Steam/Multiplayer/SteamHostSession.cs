using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// Hosting a Steam game from the phone, from sign-in to an open lobby that friends can join.
// Ported from JesseChagas/StS2-Mobile (MobileSteamHostSession, MIT), adapted to Spirelink's
// SteamConnection and the shared setup in SteamP2PSetup.
//
// Same order as the desktop game's SteamHost: the lobby is created private, this session gets
// its network certificate, the P2P listener opens, and only then is the lobby made
// friends-only so friends can see and join it. Friends then connect to this phone the way they
// connect to any Steam host; their offers and candidates arrive as Steam messages
// (SteamHostSignaling), and only lobby members get through to the native listener.
internal sealed partial class SteamHostSession : IDisposable
{
    private static readonly TimeSpan LobbyTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PendingSignalLifetime = TimeSpan.FromSeconds(5);
    private static Task _lastCleanup = Task.CompletedTask;

    internal static SteamHostSession Current { get; private set; }

    private readonly SteamConnection _connection;
    private readonly SteamFriendDirectory _directory;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly SemaphoreSlim _availability = new(1, 1); // one lobby-type change at a time
    // Signals from people not (yet) seen in the lobby wait here briefly: a friend's join and
    // their first offer can arrive in either order.
    private readonly List<(ulong Peer, byte[] Bytes, DateTimeOffset Expires)> _pending = new();
    private readonly HashSet<ulong> _accepted = new();
    private IDisposable _hold;
    private SteamHostSignaling _signaling;
    private Task _memberRefresh = Task.CompletedTask;
    private DateTimeOffset _nextRefresh;
    private int _capacity;
    private bool _gameContextSet;
    private volatile bool _disposed;
    private int _disposeStarted;
    private volatile string _lostReason;

    internal NativeGns Native { get; private set; }
    internal ulong Self { get; private set; }
    internal ulong LobbyId { get; private set; }
    private SteamClient Client => _connection.Client;
    private SteamMatchmaking Matchmaking => Client.GetHandler<SteamMatchmaking>();
    internal bool Alive => !_disposed && _lostReason == null && _connection.IsLoggedOn;

    internal static Task WaitForCleanupAsync(CancellationToken cancellationToken) => _lastCleanup.WaitAsync(cancellationToken);

    internal SteamHostSession(string accountName, string refreshToken)
    {
        // Own login id, like joining: Steam allows one session per login id.
        var loginId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _connection = new SteamConnection(accountName, refreshToken, idleTimeoutMs: 120_000, loginId: loginId);
        _directory = new SteamFriendDirectory(_connection.Client);
    }

    // players: total players including this phone (the game asks for 4).
    // keepAliveService: MultiplayerKeepAliveSetting.Enabled, read by the caller on the game thread.
    internal async Task OpenAsync(int players, bool keepAliveService, CancellationToken cancellationToken)
    {
        _capacity = Math.Clamp(players, 2, 4);
        MultiplayerReport.Step("sign-in", "Signing in to Steam...");
        try
        {
            _hold = _connection.HoldOpen();
            await _connection.GetLoggedOnClientAsync(cancellationToken);
            Self = _connection.SelfSteamId;
            Client.GetHandler<SteamFriends>().SetPersonaState(EPersonaState.Online);
            await _connection.WaitForFriendsListAsync(cancellationToken);
        }
        catch (SteamLogonFailedException e)
        {
            throw new MultiplayerException("sign-in", "Steam did not accept the saved sign-in. Sign in again in the launcher, then try again.", e);
        }
        WatchConnection();
        if (Self == 0)
            throw new MultiplayerException("sign-in", "Steam did not report which account is signed in.");

        MultiplayerReport.Step("network", "Preparing the network connection...");
        var native = new NativeGns(Self, SteamFriendLobbies.AppId);
        if (_disposed)
        {
            native.Dispose();
            throw new OperationCanceledException("Hosting was cancelled.");
        }
        Native = native;
        var addresses = Native.LocalAddressCount();
        MultiplayerReport.Note($"host; transport-revision={NativeGns.TransportRevision}; local-addresses={addresses}");
        if (addresses <= 0)
            throw new MultiplayerException("network", "The phone has no usable network address. Check that Wi-Fi or mobile data is on.");
        ApplyRelaySettings();
        await SteamP2PSetup.LoadValveAuthoritiesAsync(Native, cancellationToken);
        SteamP2PSetup.SetGameContext(Client, true);
        _gameContextSet = true;

        MultiplayerReport.Step("lobby", "Creating the Steam lobby...");
        await CreateLobbyAsync(cancellationToken);

        MultiplayerReport.Step("certificate", "Getting a network certificate from Steam...");
        var certificate = await SteamP2PSetup.RequestCertificateAsync(Client, Native, () => Alive ? null : _lostReason ?? "The Steam session ended.", cancellationToken);
        Native.InstallCertificate(certificate.Certificate, certificate.CAKeyID, certificate.CASignature);
        if (!Alive)
            throw new MultiplayerException("sign-in", _lostReason ?? "The Steam session ended.");

        MultiplayerReport.Step("listen", "Opening the lobby to friends...");
        Native.Listen(_capacity - 1);
        _signaling = new SteamHostSignaling(Client, Self);
        await SetClosedAsync(false, cancellationToken);
        Current = this;
        MultiplayerReport.Note($"hosting; lobby={LobbyId}; owner={Self}; slots={_capacity}");
        _ = ReportPresenceAsync();
        StartBackgroundKeepAlive(keepAliveService);
    }

    // Private at first, so nobody can join before the listener is ready (SetClosedAsync opens it).
    private async Task CreateLobbyAsync(CancellationToken cancellationToken)
    {
        var job = Matchmaking.CreateLobby(SteamFriendLobbies.AppId, ELobbyType.Private, _capacity)
            ?? throw new MultiplayerException("lobby", "Steam has not loaded your account name yet. Try again in a moment.");
        job.Timeout = LobbyTimeout;
        var create = job.ToTask();
        SteamMatchmaking.CreateLobbyCallback reply;
        try
        {
            reply = await create.WaitAsync(LobbyTimeout, cancellationToken);
        }
        catch
        {
            // A lobby Steam creates after we gave up would otherwise stay open under this account.
            _ = LeaveLateLobbyAsync(create);
            throw;
        }
        if (reply.Result != EResult.OK || reply.AppID != SteamFriendLobbies.AppId)
            throw new MultiplayerException("lobby", "Steam did not create the lobby (" + reply.Result + ").");
        LobbyId = reply.LobbySteamID.ConvertToUInt64();
        // The create reply is not an entry: enter the lobby for real before anyone can join.
        var entered = await Matchmaking.JoinLobby(SteamFriendLobbies.AppId, reply.LobbySteamID)
            .ToTask().WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
        if (entered.AppID != SteamFriendLobbies.AppId || entered.ChatRoomEnterResponse != EChatRoomEnterResponse.Success
            || entered.Lobby?.SteamID.ConvertToUInt64() != LobbyId
            || !SteamFriendLobbies.SameAccount(entered.Lobby.OwnerSteamID?.ConvertToUInt64() ?? 0, Self))
            throw new MultiplayerException("lobby", "Steam did not confirm the new lobby. Try again.");
        MultiplayerReport.Note($"lobby-created={LobbyId}; members={entered.Lobby.NumMembers}");
    }

    private async Task LeaveLateLobbyAsync(Task<SteamMatchmaking.CreateLobbyCallback> create)
    {
        try
        {
            var result = await create;
            if (result.Result == EResult.OK && result.AppID == SteamFriendLobbies.AppId)
                await Matchmaking.LeaveLobby(SteamFriendLobbies.AppId, result.LobbySteamID).ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Leaving a late lobby: " + e.GetType().Name);
        }
    }

    // The game closes the lobby once a run starts and opens it again in the lobby screen, like
    // the desktop SteamHost: closed = private (hidden, no new joins), open = friends-only.
    internal async Task SetClosedAsync(bool closed, CancellationToken cancellationToken = default)
    {
        await _availability.WaitAsync(cancellationToken);
        try
        {
            if (LobbyId == 0 || _disposed)
                return;
            Native?.HostSetClosed(closed);
            var type = closed ? ELobbyType.Private : ELobbyType.FriendsOnly;
            var result = await Matchmaking.SetLobbyData(SteamFriendLobbies.AppId, new SteamID(LobbyId), type, _capacity)
                .ToTask().WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            if (result.Result != EResult.OK)
                throw new MultiplayerException("lobby", "Steam did not update the lobby (" + result.Result + ").");
            // Sent again now that the lobby exists, so friends' lists pick up the lobby.
            if (!_disposed)
                SteamP2PSetup.SetGameContext(Client, true);
            MultiplayerReport.Note($"lobby-type={type}");
        }
        finally
        {
            _availability.Release();
        }
    }

    // Whether Steam shows friends this account's lobby (the desktop game lists hosts by it).
    // Only logged: a friend can still join by friend code or invite if it doesn't.
    private async Task ReportPresenceAsync()
    {
        try
        {
            await Task.Delay(2500);
            if (!Alive)
                return;
            var friends = Client.GetHandler<SteamFriends>();
            friends.RequestFriendInfo(new SteamID(Self), SteamFriendDirectory.RequestedFlags);
            await Task.Delay(2000);
            if (_directory.TryGetRecentRoom(Self, TimeSpan.FromSeconds(30), out var room))
                PatchHelper.Log($"[SteamHost] Own presence: app={room.AppId}; lobby={room.LobbyId}; expected={LobbyId}; matches={room.LobbyId == LobbyId}");
            else
                PatchHelper.Log("[SteamHost] Own presence: Steam sent none; friends may not see the lobby in their list.");
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Presence check: " + e.GetType().Name);
        }
    }

    // Sends a Steam invite for this lobby; the friend accepts it from Steam's chat.
    internal void Invite(ulong friend)
    {
        if (Alive && LobbyId != 0)
            Matchmaking.InviteToLobby(SteamFriendLobbies.AppId, new SteamID(LobbyId), new SteamID(friend));
    }

    // Friends for the invite list: online ones first, then by name.
    internal (ulong Id, string Name, bool Online, bool InGame)[] Friends()
    {
        if (!Alive)
            return Array.Empty<(ulong, string, bool, bool)>();
        var friends = Client.GetHandler<SteamFriends>();
        return Enumerable.Range(0, friends.GetFriendCount())
            .Select(friends.GetFriendByIndex)
            .Where(id => friends.GetFriendRelationship(id) == EFriendRelationship.Friend)
            .Select(id => (
                Id: id.ConvertToUInt64(),
                Name: friends.GetFriendPersonaName(id) ?? id.ConvertToUInt64().ToString(),
                Online: friends.GetFriendPersonaState(id) != EPersonaState.Offline,
                InGame: friends.GetFriendGamePlayed(id).AppID == SteamFriendLobbies.AppId))
            .OrderByDescending(f => f.InGame)
            .ThenByDescending(f => f.Online)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    internal void MarkAccepted(ulong peer, bool accepted)
    {
        lock (_pumpLock) // the background pump reads _accepted too
        {
            if (accepted)
                _accepted.Add(peer);
            else
                _accepted.Remove(peer);
        }
    }

    internal string PlayerName(ulong steamId)
    {
        var friends = Client.GetHandler<SteamFriends>();
        return steamId == Self ? friends.GetPersonaName() : friends.GetFriendPersonaName(new SteamID(steamId));
    }

    // Moves signals both ways and lets the transport work. Called every frame by the game, and
    // by the background pump while the game is away (SteamHostSession.KeepAlive.cs).
    internal void Pump()
    {
        if (_away)
        {
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            ReturnFromAway();
        }
        lock (_pumpLock)
        {
            if (!Alive)
                throw new IOException(_lostReason ?? "The Steam session ended.");
            Volatile.Write(ref _lastPumpTicks, Environment.TickCount64);
            PumpCore();
        }
    }

    // Caller holds _pumpLock.
    private void PumpCore()
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 256 && _pending.Count < 256 && _signaling.TryReceive(out var incoming); i++)
            _pending.Add((incoming.Peer, incoming.Bytes, now + PendingSignalLifetime));
        if (_pending.Count > 0)
        {
            var members = Matchmaking.GetLobby(SteamFriendLobbies.AppId, new SteamID(LobbyId))?.Members
                .Select(m => m.SteamID.ConvertToUInt64()).ToArray() ?? Array.Empty<ulong>();
            var waiting = false;
            for (var i = 0; i < _pending.Count; i++)
            {
                var signal = _pending[i];
                if (_accepted.Contains(signal.Peer) || members.Any(m => SteamFriendLobbies.SameAccount(m, signal.Peer)))
                {
                    Native.HostAllow(signal.Peer, true);
                    if (!Native.HostInputSignal(signal.Peer, signal.Bytes))
                        PatchHelper.Log($"[SteamHost] Signal from {signal.Peer} refused by the transport");
                    _pending.RemoveAt(i--);
                }
                else if (signal.Expires < now)
                {
                    PatchHelper.Log($"[SteamHost] Dropped a signal from {signal.Peer}: not in the lobby");
                    _pending.RemoveAt(i--);
                }
                else
                    waiting = true;
            }
            // A friend who just joined may not be in the cached member list yet: ask Steam.
            if (waiting && _memberRefresh.IsCompleted && now > _nextRefresh)
            {
                _nextRefresh = now.AddSeconds(1);
                _memberRefresh = RefreshMembersAsync();
            }
        }
        Native.Pump();
        FlushSignals();
    }

    private async Task RefreshMembersAsync()
    {
        try
        {
            await Matchmaking.GetLobbyData(SteamFriendLobbies.AppId, new SteamID(LobbyId)).ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Lobby member refresh: " + e.GetType().Name);
        }
    }

    private void FlushSignals()
    {
        for (var i = 0; i < 256 && Native.PollSignal() is { } signal; i++)
            _signaling.Send(signal.Peer, signal.Bytes);
    }

    private void ApplyRelaySettings()
    {
        RelaySettings relay;
        try
        {
            relay = RelaySettings.Load();
        }
        catch (FormatException e)
        {
            throw new MultiplayerException("network", "The relay settings file is invalid: " + e.Message, e);
        }
        Native.SetRelay(relay);
        MultiplayerReport.Note(relay == null ? "relay=none" : "relay=" + relay.Describe());
    }

    private void WatchConnection()
    {
        _subscriptions.Add(_connection.Subscribe<SteamUser.LoggedOffCallback>(c =>
            Lose("Steam signed this session out (" + c.Result + ").")));
        _subscriptions.Add(_connection.Subscribe<SteamUser.PlayingSessionStateCallback>(c =>
        {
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
        PatchHelper.Log("[SteamHost] " + reason);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        // Under the pump lock: a background pump already running finishes first.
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
            // Close every friend's connection but keep forwarding signals briefly, so they get
            // the close instead of waiting for a timeout.
            if (Native != null && _signaling != null && Client.IsConnected)
            {
                try
                {
                    Native.BeginClose();
                    for (var pass = 0; pass < 8; pass++)
                    {
                        for (var i = 0; i < 256 && _signaling.TryReceive(out var incoming); i++)
                            Native.HostInputSignal(incoming.Peer, incoming.Bytes);
                        Native.Pump();
                        FlushSignals();
                        await Task.Delay(25);
                    }
                }
                catch (Exception e)
                {
                    PatchHelper.Log("[SteamHost] Closing connections: " + e.GetType().Name);
                }
            }
            Native?.Dispose();
            _signaling?.Unregister();
            if (Client.IsConnected)
            {
                await _availability.WaitAsync();
                try
                {
                    if (LobbyId != 0)
                        await Matchmaking.LeaveLobby(SteamFriendLobbies.AppId, new SteamID(LobbyId)).ToTask().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception e)
                {
                    PatchHelper.Log("[SteamHost] Leaving the lobby: " + e.GetType().Name);
                }
                finally
                {
                    _availability.Release();
                }
                if (_gameContextSet)
                    SteamP2PSetup.SetGameContext(Client, false);
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Session cleanup: " + e.Message);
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
