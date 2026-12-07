using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;

namespace STS2Mobile.Steam.Multiplayer;

internal sealed record SteamHostRoom(ulong HostId, ulong LobbyId, string Name);

// Finding, joining and leaving a friend's StS2 lobby. A Steam lobby is only the meeting point;
// the game itself then runs over the P2P transport (SteamMultiplayerSession).
//
// The rule throughout (learned by JesseChagas/StS2-Mobile on real devices): an empty or offline
// presence is not proof that a friend stopped hosting, and an advertised lobby is not proof that
// it is open. Both are checked against Steam's lobby data before use.
internal static class SteamFriendLobbies
{
    internal const uint AppId = SteamGameApp.AppId;
    private static readonly TimeSpan PresenceMaxAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AnnouncementMaxAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LobbyDataTimeout = TimeSpan.FromSeconds(6);

    // Friends hosting a joinable StS2 lobby, by name. Never joins anything.
    internal static async Task<SteamHostRoom[]> ListAsync(SteamClient client, SteamFriendDirectory directory, CancellationToken cancellationToken)
    {
        var friends = client.GetHandler<SteamFriends>();
        friends.SetPersonaState(EPersonaState.Online);
        var ids = Enumerable.Range(0, friends.GetFriendCount())
            .Select(friends.GetFriendByIndex)
            .Where(id => friends.GetFriendRelationship(id) == EFriendRelationship.Friend)
            .ToArray();
        if (ids.Length == 0)
            return Array.Empty<SteamHostRoom>();
        var friendSet = ids.Select(id => id.ConvertToUInt64()).ToHashSet();

        // Ask for game and lobby details, then give Steam a moment to answer; ask once more if
        // nothing came back yet.
        foreach (var batch in ids.Chunk(100))
            friends.RequestFriendInfo(batch, SteamFriendDirectory.RequestedFlags);
        await Task.Delay(1800, cancellationToken);
        if (!directory.Announcements(AnnouncementMaxAge).Any(x => friendSet.Contains(x.FriendId)))
        {
            foreach (var batch in ids.Chunk(100))
                friends.RequestFriendInfo(batch, SteamFriendDirectory.RequestedFlags);
            await Task.Delay(1200, cancellationToken);
        }

        var candidates = directory.Announcements(AnnouncementMaxAge)
            .Where(x => friendSet.Contains(x.FriendId))
            .GroupBy(x => x.LobbyId)
            .Select(g => g.First())
            .ToArray();
        var matchmaking = client.GetHandler<SteamMatchmaking>();
        using var throttle = new SemaphoreSlim(4);
        var rooms = await Task.WhenAll(candidates.Select(async candidate =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var reply = await matchmaking.GetLobbyData(AppId, new SteamID(candidate.LobbyId))
                    .ToTask().WaitAsync(LobbyDataTimeout, cancellationToken);
                var owner = reply.Lobby?.OwnerSteamID?.ConvertToUInt64() ?? 0;
                if (reply.AppID != AppId || reply.Lobby?.SteamID.ConvertToUInt64() != candidate.LobbyId || !friendSet.Contains(owner))
                    return null;
                if (reply.Lobby.MaxMembers > 0 && reply.Lobby.NumMembers >= reply.Lobby.MaxMembers)
                    return null; // full
                var name = friends.GetFriendPersonaName(new SteamID(owner))?.Replace('\n', ' ').Replace('\r', ' ');
                return new SteamHostRoom(owner, candidate.LobbyId, string.IsNullOrWhiteSpace(name) ? owner.ToString() : name);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null; // one unanswered lobby must not hide the others
            }
            finally
            {
                throttle.Release();
            }
        }));
        cancellationToken.ThrowIfCancellationRequested();
        return rooms.Where(x => x != null)
            .DistinctBy(x => x.HostId)
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    // The lobby a friend is hosting right now.
    internal static async Task<ulong> FindLobbyAsync(SteamClient client, SteamFriendDirectory directory, ulong friendId, CancellationToken cancellationToken)
    {
        var friends = client.GetHandler<SteamFriends>();
        var id = new SteamID(friendId);
        if (friends.GetFriendRelationship(id) != EFriendRelationship.Friend)
            throw new MultiplayerException("friend", "That Steam account is not on your friends list. You can only join friends.");

        static bool Joinable(FriendRoom room) => room.AppId == AppId && room.LobbyId != 0;

        // Presence may already be here; otherwise ask, and wait for the answer (twice).
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (directory.TryGetRecentRoom(friendId, PresenceMaxAge, out var known) && Joinable(known))
                return known.LobbyId;
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(ulong changed) { if (changed == friendId) answered.TrySetResult(); }
            directory.PresenceChanged += OnChanged;
            try
            {
                friends.RequestFriendInfo(id, SteamFriendDirectory.RequestedFlags);
                await Task.WhenAny(answered.Task, Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 4 : 8), cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                directory.PresenceChanged -= OnChanged;
            }
        }
        if (directory.TryGetRecentRoom(friendId, PresenceMaxAge, out var room) && Joinable(room))
            return room.LobbyId;

        // Presence can be hidden or late. A lobby this friend advertised a little earlier still
        // counts if Steam confirms it exists and that the friend owns it.
        var recent = directory.Announcements(AnnouncementMaxAge).FirstOrDefault(x => x.FriendId == friendId);
        if (recent != null && await IsOwnedBy(client, recent.LobbyId, friendId, cancellationToken))
            return recent.LobbyId;

        if (room.AppId != 0 && room.AppId != AppId)
            throw new MultiplayerException("lobby", "Steam says your friend is playing a different game.");
        throw new MultiplayerException("lobby",
            "Steam did not show an open lobby for this friend. They need to host a game in Slay the Spire 2 first "
            + "(Multiplayer, then Host). If they already are, refresh and try again. (" + directory.Describe(friendId) + ")");
    }

    private static async Task<bool> IsOwnedBy(SteamClient client, ulong lobbyId, ulong ownerId, CancellationToken cancellationToken)
    {
        try
        {
            var data = await client.GetHandler<SteamMatchmaking>().GetLobbyData(AppId, new SteamID(lobbyId))
                .ToTask().WaitAsync(LobbyDataTimeout, cancellationToken);
            return data.AppID == AppId
                && data.Lobby?.SteamID.ConvertToUInt64() == lobbyId
                && data.Lobby.OwnerSteamID?.ConvertToUInt64() == ownerId;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // Joins the lobby and checks that the friend we asked for really owns it. Returns the owner.
    // A join request that was already sent is always awaited: abandoning it could leave this
    // account in the lobby without knowing.
    internal static async Task<ulong> JoinAsync(SteamClient client, ulong lobbyId, ulong expectedOwner)
    {
        var matchmaking = client.GetHandler<SteamMatchmaking>();
        var job = matchmaking.JoinLobby(AppId, new SteamID(lobbyId))
            ?? throw new MultiplayerException("lobby", "Steam has not loaded your account name yet. Try again in a moment.");
        var reply = await job.ToTask();
        if (reply.ChatRoomEnterResponse != EChatRoomEnterResponse.Success)
            throw new MultiplayerException("lobby", "Steam refused to let you into the lobby (" + reply.ChatRoomEnterResponse + "). It may be full or closed.");
        var lobby = reply.Lobby;
        if (lobby != null && (lobby.OwnerSteamID?.ConvertToUInt64() ?? 0) == 0)
        {
            var data = await matchmaking.GetLobbyData(AppId, lobby.SteamID).ToTask();
            if (data.AppID != AppId || data.Lobby?.SteamID.ConvertToUInt64() != lobbyId)
                throw new InvalidDataException("Steam answered with another lobby's details.");
            lobby = data.Lobby;
        }
        var owner = lobby?.OwnerSteamID?.ConvertToUInt64() ?? 0;
        if (reply.AppID != AppId || lobby?.SteamID.ConvertToUInt64() != lobbyId || owner == 0)
            throw new InvalidDataException("Steam's lobby answer did not match the request.");
        if (owner != expectedOwner)
            throw new MultiplayerException("lobby", "This lobby has a different host now. Pick the current host from the list.");
        return owner;
    }

    internal static async Task LeaveAsync(SteamClient client, ulong lobbyId)
    {
        var reply = await client.GetHandler<SteamMatchmaking>().LeaveLobby(AppId, new SteamID(lobbyId)).ToTask();
        if (reply.Result != EResult.OK)
            throw new IOException("Leaving the lobby failed: " + reply.Result);
    }
}
