using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Platform.Steam;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// The game's Steam host, over Spirelink's P2P transport instead of the desktop Steam API.
// Ported from JesseChagas/StS2-Mobile (MobileSteamNetHost, MIT).
//
// Like SteamNetClient, only the transport is replaced: the game's NetHostGameService, its
// handshake with each friend (version, data hash, mods) and its lobby screens run unchanged.
// This class does what the desktop SteamHost does: report friends connecting and leaving, pass
// their packets on, and send the game's packets to them.
internal sealed class SteamNetHost : NetHost
{
    private const int MaxMessageBytes = 524288;
    private readonly HashSet<ulong> _peers = new();
    private SteamHostSession _session;
    private bool _claimed;
    private bool _connected;
    private bool _stopped;

    public override IEnumerable<ulong> ConnectedPeerIds => _peers.ToArray();
    public override bool IsConnected => _connected && !_stopped;
    public override ulong NetId => _session?.Self ?? 0;
    public override string GetRawLobbyIdentifier() => _session?.LobbyId is > 0 ? _session.LobbyId.ToString() : null;

    public SteamNetHost(INetHostHandler handler) : base(handler) { }

    // maxPlayers includes this phone, as in the desktop StartHost.
    internal async Task<NetErrorInfo?> StartAsync(int maxPlayers)
    {
        if (!SteamTransportOwnership.TryClaim())
        {
            MultiplayerReport.Fail(new MultiplayerException("start", "Another connection is still closing. Try again in a moment."));
            return new NetErrorInfo(NetError.TryAgainLater, false);
        }
        _claimed = true;
        MultiplayerReport.BeginHosting();
        try
        {
            if (!SteamMultiplayerCredentials.TryGet(out var account, out var token))
                throw new MultiplayerException("sign-in", "Sign in to Steam in the launcher first.");
            await SteamMultiplayerSession.WaitForCleanupAsync(CancellationToken.None);
            await SteamHostSession.WaitForCleanupAsync(CancellationToken.None);
            await GameThread.Switch();
            MultiplayerReport.Step("library", "Loading the networking library...");
            SteamMultiplayerLibrary.Prepare();
            _session = new SteamHostSession(account, token);
            await _session.OpenAsync(maxPlayers, MultiplayerKeepAliveSetting.Enabled, CancellationToken.None);
            await GameThread.Switch();
            _connected = true;
            PatchHelper.Log($"[SteamHost] Hosting lobby {_session.LobbyId}; waiting for friends");
            return null;
        }
        catch (Exception e)
        {
            await GameThread.Switch();
            MultiplayerReport.Fail(e);
            Release();
            return new NetErrorInfo(NetError.UnknownNetworkError, false);
        }
    }

    // Called by the game every frame.
    public override void Update()
    {
        if (!IsConnected)
            return;
        // End game was tapped on the notification: end as the game's own quit, back to the menu.
        if (_session.LeftFromNotification)
        {
            PatchHelper.Log("[SteamHost] Ending the game: End game was tapped on the notification");
            Stop(new NetErrorInfo(NetError.Quit, true));
            return;
        }
        try
        {
            _session.Pump();
            // Next* read what arrived while the game was away first, then the transport.
            while (_session.NextEvent() is { } e)
            {
                if (e.State == NativeGns.StateConnected && _peers.Add(e.Peer))
                {
                    PatchHelper.Log($"[SteamHost] Friend {e.Peer} connected");
                    _session.MarkAccepted(e.Peer, true);
                    _handler.OnPeerConnected(e.Peer);
                }
                else if (e.State is NativeGns.StateClosedByPeer or NativeGns.StateProblemDetectedLocally)
                {
                    PatchHelper.Log($"[SteamHost] Friend {e.Peer} left: {e.Reason}; {e.Detail}");
                    _session.Native.HostClosePeer(e.Peer, e.Reason == 0 ? 1000 : e.Reason, e.Detail, false);
                    _session.MarkAccepted(e.Peer, false);
                    if (_peers.Remove(e.Peer))
                        _handler.OnPeerDisconnected(e.Peer, new NetErrorInfo((SteamDisconnectionReason)e.Reason, e.Detail, false));
                }
            }
            // A bounded batch keeps the frame short; each datagram is passed on whole.
            for (var i = 0; i < 256 && IsConnected && _session.NextPacket() is { } packet; i++)
            {
                if (!_peers.Contains(packet.Peer))
                    continue;
                var mode = (packet.Flags & NativeGns.SendReliable) != 0 ? NetTransferMode.Reliable : NetTransferMode.Unreliable;
                _handler.OnPacketReceived(packet.Peer, packet.Bytes, mode, packet.Channel);
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Hosting stopped: " + e.Message);
            Stop(new NetErrorInfo(NetError.UnknownNetworkError, false));
        }
    }

    public override void SetHostIsClosed(bool isClosed)
    {
        if (IsConnected)
            _ = SetClosedAsync(isClosed);
    }

    private async Task SetClosedAsync(bool closed)
    {
        try
        {
            await _session.SetClosedAsync(closed);
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamHost] Changing lobby visibility failed: " + e.Message);
        }
    }

    public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (!IsConnected || !_peers.Contains(peerId))
            return;
        if (bytes == null || length <= 0 || length > bytes.Length || length > MaxMessageBytes)
            throw new ArgumentOutOfRangeException(nameof(length));
        // Only the bytes the writer filled; flags as the desktop SteamHost sends them.
        var flags = mode == NetTransferMode.Reliable ? NativeGns.SendReliable : NativeGns.SendUnreliable;
        if (!_session.Native.HostSend(peerId, bytes.AsSpan(0, length).ToArray(), flags))
            PatchHelper.Log($"[SteamHost] Sending {length} bytes to {peerId} failed");
    }

    public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        foreach (var peer in _peers.ToArray())
            SendMessageToClient(peer, bytes, length, mode, channel);
    }

    public override void DisconnectClient(ulong peerId, NetError reason, bool now = false, string debugReason = null)
    {
        if (_session?.Native == null)
            return;
        _session.Native.HostClosePeer(peerId, (int)reason.ToSteam(), debugReason, !now);
        _session.MarkAccepted(peerId, false);
        if (_peers.Remove(peerId))
            _handler.OnPeerDisconnected(peerId, new NetErrorInfo(reason, true));
    }

    public override void StopHost(NetError reason, bool now = false) => Stop(new NetErrorInfo(reason, true));

    private void Stop(NetErrorInfo info)
    {
        if (_stopped)
            return;
        var notify = _connected;
        Release();
        if (notify)
            _handler.OnDisconnected(info);
    }

    private void Release()
    {
        _stopped = true;
        _connected = false;
        _peers.Clear();
        try
        {
            _session?.Dispose();
        }
        finally
        {
            if (_claimed)
            {
                _claimed = false;
                SteamTransportOwnership.Release();
            }
        }
    }
}
