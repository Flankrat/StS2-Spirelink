using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam.Multiplayer;

// Carries the P2P transport's signals (connection offers, ICE candidates) between this phone and
// the host through Steam's servers, as ClientP2PConnectionInfo messages: the same route the
// Steam client uses. Only messages for StS2, from the expected host, to this account are kept.
internal sealed class SteamP2PSignaling : ClientMsgHandler
{
    private const int MaxSignalBytes = 131072;
    private const int MaxQueued = 256;

    private readonly SteamClient _client;
    private readonly ulong _self;
    private readonly ulong _peer;
    private readonly ConcurrentQueue<byte[]> _incoming = new();
    private int _queued;
    private int _observed;
    private int _rejected;

    internal int Observed => Volatile.Read(ref _observed);
    internal int Rejected => Volatile.Read(ref _rejected);
    internal int Sent { get; private set; }
    internal int Received { get; private set; }

    internal SteamP2PSignaling(SteamClient client, ulong self, ulong peer)
    {
        _client = client;
        _self = self;
        _peer = peer;
        client.AddHandler(this);
    }

    internal void Send(ulong destination, byte[] bytes)
    {
        if (destination != _peer || bytes.Length is <= 0 or > MaxSignalBytes)
            throw new InvalidDataException("Signal for the wrong peer or of a bad size.");
        var msg = new ClientMsgProtobuf<CMsgClientP2PConnectionInfo>(EMsg.ClientP2PConnectionInfo);
        msg.ProtoHeader.routing_appid = SteamFriendLobbies.AppId;
        msg.Body.steam_id_dest = _peer;
        msg.Body.app_id = SteamFriendLobbies.AppId;
        msg.Body.rendezvous = bytes;
        _client.Send(msg);
        Sent++;
    }

    // Runs on the connection's callback thread; only queues.
    public override void HandleMsg(IPacketMsg packet)
    {
        if (packet.MsgType != EMsg.ClientP2PConnectionInfo)
            return;
        Interlocked.Increment(ref _observed);
        var body = new ClientMsgProtobuf<CMsgClientP2PConnectionInfo>(packet).Body;
        var appMatches = body.app_id == SteamFriendLobbies.AppId
            || (body.app_id == 0 && body.app_id_secondary == SteamFriendLobbies.AppId);
        if (!appMatches
            || body.steam_id_src != _peer
            || (body.steam_id_dest != 0 && body.steam_id_dest != _self)
            || body.rendezvous == null
            || body.rendezvous.Length is <= 0 or > MaxSignalBytes)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }
        if (Interlocked.Increment(ref _queued) > MaxQueued)
        {
            Interlocked.Decrement(ref _queued);
            return;
        }
        _incoming.Enqueue((byte[])body.rendezvous.Clone());
    }

    internal bool TryReceive(out byte[] signal)
    {
        if (_incoming.TryDequeue(out signal))
        {
            Interlocked.Decrement(ref _queued);
            Received++;
            return true;
        }
        return false;
    }

    internal void Unregister() => _client.RemoveHandler(this);
}
