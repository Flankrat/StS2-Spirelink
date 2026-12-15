using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam.Multiplayer;

// The host's side of SteamP2PSignaling: carries connection offers and ICE candidates between
// this phone and every friend who joins, as Steam ClientP2PConnectionInfo messages. Accepts StS2
// signals addressed to this account from anyone; SteamHostSession then only passes on those from
// lobby members, and the native library checks each signal's sender against its contents.
internal sealed class SteamHostSignaling : ClientMsgHandler
{
    private const int MaxSignalBytes = 131072;
    private const int MaxQueued = 256;

    private readonly SteamClient _client;
    private readonly ulong _self;
    private readonly ConcurrentQueue<(ulong Peer, byte[] Bytes)> _incoming = new();
    private int _queued;
    private int _observed;
    private int _rejected;

    internal int Observed => Volatile.Read(ref _observed);
    internal int Rejected => Volatile.Read(ref _rejected);
    internal int Sent { get; private set; }

    internal SteamHostSignaling(SteamClient client, ulong self)
    {
        _client = client;
        _self = self;
        client.AddHandler(this);
    }

    internal void Send(ulong destination, byte[] bytes)
    {
        if (destination == 0 || destination == _self || bytes.Length is <= 0 or > MaxSignalBytes)
            throw new InvalidDataException("Host signal for a bad peer or of a bad size.");
        var msg = new ClientMsgProtobuf<CMsgClientP2PConnectionInfo>(EMsg.ClientP2PConnectionInfo);
        msg.ProtoHeader.routing_appid = SteamFriendLobbies.AppId;
        msg.Body.steam_id_dest = destination;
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
            || body.steam_id_src == 0
            || body.steam_id_src == _self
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
        _incoming.Enqueue((body.steam_id_src, (byte[])body.rendezvous.Clone()));
    }

    internal bool TryReceive(out (ulong Peer, byte[] Bytes) signal)
    {
        if (!_incoming.TryDequeue(out signal))
            return false;
        Interlocked.Decrement(ref _queued);
        return true;
    }

    internal void Unregister() => _client.RemoveHandler(this);
}
