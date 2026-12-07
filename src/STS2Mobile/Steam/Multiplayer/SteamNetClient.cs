using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Platform;
using STS2Mobile.Patches;

namespace STS2Mobile.Steam.Multiplayer;

// The game's network client, over Spirelink's Steam P2P transport instead of the desktop Steam
// API. Ported from JesseChagas/StS2-Mobile (MobileSteamNetClient, MIT).
//
// Only the transport is replaced. The game's own NetClientGameService, handshake (version, data
// hash and mod checks) and message bus run unchanged; nothing here invents packets or answers.
internal sealed class SteamNetClient : NetClient
{
    private const int MaxMessageBytes = 524288;
    private bool _claimed;
    private bool _connected;
    private bool _closed;
    private SteamMultiplayerSession _session;

    public override bool IsConnected => _connected && !_closed;
    public override ulong NetId => _session?.Self ?? 0;
    public override ulong HostNetId => _session?.Host ?? 0;
    public override string GetRawLobbyIdentifier() => _session?.LobbyId is > 0 ? _session.LobbyId.ToString() : null;

    public SteamNetClient(INetClientHandler handler) : base(handler) { }

    internal async Task<NetErrorInfo?> ConnectAsync(ulong host, CancellationToken cancellationToken)
    {
        if (!SteamTransportOwnership.TryClaim())
        {
            MultiplayerReport.Fail(new MultiplayerException("start", "Another connection is still closing. Try again in a moment."));
            return new NetErrorInfo(NetError.TryAgainLater, false);
        }
        _claimed = true;
        try
        {
            if (!SteamMultiplayerCredentials.TryGet(out var account, out var token))
                throw new MultiplayerException("sign-in", "Sign in to Steam in the launcher first.");
            await SteamMultiplayerSession.WaitForCleanupAsync(cancellationToken);
            await GameThread.Switch();
            MultiplayerReport.Step("library", "Loading the networking library...");
            SteamMultiplayerLibrary.Prepare();
            _session = new SteamMultiplayerSession(account, token, MultiplayerKeepAliveSetting.Enabled);
            await _session.OpenAsync(host, cancellationToken);
            await GameThread.Switch();
            cancellationToken.ThrowIfCancellationRequested();
            _connected = true;
            MultiplayerReport.Step("compatibility", "Checking that both games match...");
            // Must happen before the host's queued version packet is delivered.
            _handler.OnConnectedToHost();
            PatchHelper.Log("[SteamMP] Transport connected; the game's own handshake is running.");
            return null;
        }
        catch (Exception e)
        {
            await GameThread.Switch();
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                MultiplayerReport.Cancelled();
                Release();
                throw;
            }
            MultiplayerReport.Fail(e);
            Release();
            return new NetErrorInfo(e is TimeoutException ? NetError.Timeout : NetError.UnknownNetworkError, false);
        }
    }

    // Called by the game every frame.
    public override void Update()
    {
        if (!IsConnected)
            return;
        // The player tapped Leave on the notification: end it as the game's own quit, so it goes
        // back to the menu instead of showing a network error.
        if (_session.LeftFromNotification)
        {
            PatchHelper.Log("[SteamMP] Leaving the game: Leave was tapped on the notification");
            End(new NetErrorInfo(NetError.Quit, true));
            return;
        }
        try
        {
            _session.Pump();
            // Next* read what arrived while the game was away first, then the connection.
            while (_session.NextEvent() is { } state)
            {
                if (state.State is NativeGns.StateClosedByPeer or NativeGns.StateProblemDetectedLocally)
                {
                    PatchHelper.Log($"[SteamMP] Host disconnected: {state.Reason}; {state.Detail}");
                    End(new NetErrorInfo((MegaCrit.Sts2.Core.Platform.Steam.SteamDisconnectionReason)state.Reason, state.Detail, false));
                    return;
                }
            }
            // A bounded batch keeps the frame short; each datagram is passed on whole.
            for (var i = 0; i < 256 && IsConnected && _session.NextPacket() is { } packet; i++)
            {
                var mode = (packet.Flags & NativeGns.SendReliable) != 0 ? NetTransferMode.Reliable : NetTransferMode.Unreliable;
                _handler.OnPacketReceived(HostNetId, packet.Bytes, mode, packet.Channel);
            }
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Transport stopped: " + e.Message);
            End(new NetErrorInfo(NetError.UnknownNetworkError, false));
        }
    }

    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (!IsConnected)
            throw new IOException("Not connected to the host.");
        if (bytes == null || length <= 0 || length > bytes.Length || length > MaxMessageBytes)
            throw new ArgumentOutOfRangeException(nameof(length));
        // Only the bytes the writer filled, never its spare capacity. The game's Steam transport
        // uses send flags 8/0 and ignores the channel when sending.
        var payload = bytes.AsSpan(0, length).ToArray();
        _session.Native.Send(payload, mode switch
        {
            NetTransferMode.Reliable => NativeGns.SendReliable,
            NetTransferMode.Unreliable => NativeGns.SendUnreliable,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        });
    }

    public override void DisconnectFromHost(NetError reason, bool now = false) => End(new NetErrorInfo(reason, true));

    private void End(NetErrorInfo info)
    {
        if (_closed)
            return;
        var host = HostNetId;
        var notify = _connected;
        Release();
        if (notify)
            _handler.OnDisconnectedFromHost(host, info);
    }

    private void Release()
    {
        _connected = false;
        _closed = true;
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

// Hands the game our client when it joins a Steam host.
internal sealed class SteamConnectionInitializer(ulong host) : IClientConnectionInitializer
{
    public PlatformType Platform => PlatformType.Steam;

    public ulong? GetHostId() => host;

    public Task<NetErrorInfo?> Connect(INetClientGameService gameService, CancellationToken cancelToken = default)
    {
        if (gameService.IsConnected)
            throw new InvalidOperationException("Already connected to a game.");
        var transport = new SteamNetClient(gameService);
        gameService.Initialize(transport, PlatformType.Steam);
        return transport.ConnectAsync(host, cancelToken);
    }

    public override string ToString() => $"Spirelink Steam host={host}";
}

// One Steam transport at a time.
internal static class SteamTransportOwnership
{
    private static int _active;

    internal static bool TryClaim() => Interlocked.CompareExchange(ref _active, 1, 0) == 0;

    internal static void Release() => Interlocked.Exchange(ref _active, 0);
}
