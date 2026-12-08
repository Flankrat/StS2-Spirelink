using System;
using System.Collections.Generic;
using System.Linq;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam.Multiplayer;

internal sealed record FriendRoom(ulong FriendId, uint AppId, ulong LobbyId);

internal sealed record FriendLobbyAnnouncement(ulong FriendId, ulong LobbyId, DateTimeOffset UpdatedAt);

// One friend's game and lobby, built up from Steam's persona-state messages.
//
// A persona message is a delta: a missing field only means "none" when its whole group was sent
// (the status flags say which groups); a name-only update erases nothing. Adapted from
// JesseChagas/StS2-Mobile (FriendPresenceCache).
internal sealed class FriendPresence(ulong friendId)
{
    private uint? _app;
    private ulong? _lobby;

    internal DateTimeOffset? UpdatedAt { get; private set; }

    // The game Steam last reported for this friend (null = not reported yet).
    internal uint? AppId => _app;

    internal bool Apply(bool gameGroupSent, bool lobbyGroupSent, uint? appId, ulong? gameId, ulong? lobbyId)
    {
        uint? nextApp = appId ?? (gameId.HasValue ? (uint)(gameId.Value & 0xFFFFFF) : gameGroupSent ? 0u : null);
        ulong? nextLobby = lobbyId ?? (lobbyGroupSent ? 0UL : null);
        if (!nextApp.HasValue && !nextLobby.HasValue)
            return false;
        if (nextApp.HasValue)
        {
            if (_app.HasValue && _app != nextApp)
                _lobby = null; // switched games: the old lobby means nothing
            _app = nextApp;
            if (_app == 0)
                _lobby = 0;
        }
        if (nextLobby.HasValue)
            _lobby = nextLobby;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    internal bool TryGetRoom(out FriendRoom room)
    {
        room = new FriendRoom(friendId, _app ?? 0, _lobby ?? 0);
        // A lobby reported before its game is only half the picture.
        return _app.HasValue && _lobby.HasValue && !(_app == 0 && _lobby != 0);
    }

    internal string Describe()
        => $"app={(_app.HasValue ? _app.Value.ToString() : "unknown")}; lobby={(_lobby.HasValue ? _lobby.Value.ToString() : "unknown")}";
}

// Every friend's presence for the life of a connection. Registered before logon, so the
// presence Steam sends right after logon is not missed. An advertised lobby is only a
// candidate: callers confirm it with Steam (lobby data) before trusting it.
internal sealed class SteamFriendDirectory : ClientMsgHandler
{
    internal const EClientPersonaStateFlag RequestedFlags =
        EClientPersonaStateFlag.Status
        | EClientPersonaStateFlag.PlayerName
        | EClientPersonaStateFlag.SourceID
        | EClientPersonaStateFlag.Presence
        | EClientPersonaStateFlag.GameExtraInfo
        | EClientPersonaStateFlag.GameDataBlob;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, FriendPresence> _current = new();
    private readonly Dictionary<ulong, FriendLobbyAnnouncement> _announced = new();

    // Raised (on the callback thread) whenever a friend's presence changed.
    internal event Action<ulong> PresenceChanged;

    internal SteamFriendDirectory(SteamClient client) => client.AddHandler(this);

    internal bool TryGetRecentRoom(ulong friendId, TimeSpan maxAge, out FriendRoom room)
    {
        lock (_gate)
        {
            room = new FriendRoom(friendId, 0, 0);
            return _current.TryGetValue(friendId, out var presence)
                && presence.UpdatedAt.HasValue
                && DateTimeOffset.UtcNow - presence.UpdatedAt.Value < maxAge
                && presence.TryGetRoom(out room);
        }
    }

    internal string Describe(ulong friendId)
    {
        lock (_gate)
            return _current.TryGetValue(friendId, out var presence) ? presence.Describe() : "no presence received";
    }

    // For the log: how many of these friends Steam has sent any presence for, and the state of
    // each one Steam reports as playing the given game (lobby or not), e.g. "7656...: app=...; lobby=0".
    internal (int Answered, string[] InGame) Summarize(IEnumerable<ulong> friendIds, uint appId)
    {
        lock (_gate)
        {
            var answered = 0;
            var inGame = new List<string>();
            foreach (var id in friendIds)
            {
                if (!_current.TryGetValue(id, out var presence))
                    continue;
                answered++;
                if (presence.AppId == appId)
                    inGame.Add(id + ": " + presence.Describe());
            }
            return (answered, inGame.ToArray());
        }
    }

    internal FriendLobbyAnnouncement[] Announcements(TimeSpan maxAge)
    {
        lock (_gate)
            return _announced.Values.Where(x => DateTimeOffset.UtcNow - x.UpdatedAt <= maxAge).ToArray();
    }

    public override void HandleMsg(IPacketMsg packet)
    {
        if (packet.MsgType != EMsg.ClientPersonaState)
            return;
        var body = new ClientMsgProtobuf<CMsgClientPersonaState>(packet).Body;
        var flags = (EClientPersonaStateFlag)body.status_flags;
        var changed = new List<ulong>();
        lock (_gate)
        {
            foreach (var person in body.friends)
            {
                if (!_current.TryGetValue(person.friendid, out var presence))
                    _current[person.friendid] = presence = new FriendPresence(person.friendid);
                if (!presence.Apply(
                        flags.HasFlag(EClientPersonaStateFlag.GameDataBlob),
                        flags.HasFlag(EClientPersonaStateFlag.GameExtraInfo),
                        person.ShouldSerializegame_played_app_id() ? person.game_played_app_id : null,
                        person.ShouldSerializegameid() ? person.gameid : null,
                        person.ShouldSerializegame_lobby_id() ? person.game_lobby_id : null))
                    continue;
                changed.Add(person.friendid);
                if (presence.TryGetRoom(out var room))
                {
                    if (room.AppId == SteamFriendLobbies.AppId && room.LobbyId != 0)
                        _announced[room.FriendId] = new FriendLobbyAnnouncement(room.FriendId, room.LobbyId, DateTimeOffset.UtcNow);
                    else if (room.AppId != 0 && room.AppId != SteamFriendLobbies.AppId)
                        _announced.Remove(person.friendid);
                }
            }
        }
        foreach (var id in changed)
            PresenceChanged?.Invoke(id);
    }
}
