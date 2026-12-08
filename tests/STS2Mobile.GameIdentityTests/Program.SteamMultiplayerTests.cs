using System;
using STS2Mobile.Patches;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // Steam sends presence as deltas: a missing field only means "none" when its whole group was
    // sent. Getting this wrong hides a friend's lobby or keeps a closed one.
    private static void SteamFriendPresenceDeltas()
    {
        const uint sts2 = 2868840;
        var presence = new FriendPresence(42);
        Equal(false, presence.TryGetRoom(out _), "Nothing known yet");

        // Name-only update: no game group, no lobby group -> changes nothing.
        Equal(false, presence.Apply(false, false, null, null, null), "A name-only update erases nothing");

        // Game and lobby reported.
        presence.Apply(true, true, sts2, null, 777);
        Equal(true, presence.TryGetRoom(out var room), "Game and lobby known");
        Equal(777UL, room.LobbyId, "Lobby kept");

        // Lobby group sent without a lobby id -> the lobby closed.
        presence.Apply(false, true, null, null, null);
        presence.TryGetRoom(out room);
        Equal(0UL, room.LobbyId, "Lobby closed when its group says so");

        // Switched to another game: an old lobby must not survive.
        presence.Apply(true, true, sts2, null, 888);
        presence.Apply(true, false, 730, null, null);
        presence.TryGetRoom(out room);
        Equal(730u, room.AppId, "Other game");
        Equal(0UL, room.LobbyId, "Old lobby dropped after switching games");

        // The game id carries the app id in its low 24 bits.
        var fromGameId = new FriendPresence(43);
        fromGameId.Apply(false, true, null, (ulong)sts2 | (1UL << 32), 999);
        fromGameId.TryGetRoom(out room);
        Equal(sts2, room.AppId, "App id from the game id");
    }

    // The address box takes a friend's SteamID64; anything else stays a LAN address.
    private static void SteamIdInputIsRecognised()
    {
        Equal(true, LanMultiplayerPatcher.TryParseSteamId("76561198012345678", out var id), "SteamID64");
        Equal(76561198012345678UL, id, "Parsed value");
        Equal(true, LanMultiplayerPatcher.TryParseSteamId("  76561198012345678 ", out _), "Spaces ignored");
        Equal(false, LanMultiplayerPatcher.TryParseSteamId("192.168.1.20", out _), "IP address");
        Equal(false, LanMultiplayerPatcher.TryParseSteamId("103582791429521408", out _), "A group (clan) id is not a player");

        // Friend code (Steam's "Add a friend" number) = the 32-bit account id.
        Equal(true, LanMultiplayerPatcher.TryParseSteamId("401416122", out id), "Friend code");
        Equal(76561197960265728UL + 401416122UL, id, "Friend code becomes SteamID64");
        Equal(true, LanMultiplayerPatcher.TryParseSteamId("[U:1:401416122]", out id), "SteamID3");
        Equal(76561197960265728UL + 401416122UL, id, "SteamID3 value");
        Equal(true, LanMultiplayerPatcher.TryParseSteamId("https://steamcommunity.com/profiles/76561198012345678/", out id), "Profile link");
        Equal(76561198012345678UL, id, "Profile link value");
        Equal(false, LanMultiplayerPatcher.TryParseSteamId("0", out _), "Account 0 is nobody");
        Equal(false, LanMultiplayerPatcher.TryParseSteamId("99999999999", out _), "11 digits: neither a friend code nor a SteamID64");
        Equal(false, LanMultiplayerPatcher.TryParseSteamId("https://steamcommunity.com/id/somename", out _), "Custom profile links can't be resolved");
        Equal(true, LanMultiplayerPatcher.IsAllDigits("401416122"), "Digits only");
        Equal(false, LanMultiplayerPatcher.IsAllDigits("192.168.1.20"), "An IP has dots");

        // A lobby owner reported with other instance bits is still the same friend.
        var friend = 76561198361681850UL;
        Equal(true, SteamFriendLobbies.SameAccount(friend, friend), "Same id");
        Equal(true, SteamFriendLobbies.SameAccount(friend, friend & ~(0xFFFFFUL << 32) | (1UL << 52) | (1UL << 56)), "Instance 0");
        Equal(false, SteamFriendLobbies.SameAccount(friend, friend + 1), "Other account");
        Equal(false, SteamFriendLobbies.SameAccount(0, 0), "Nobody");
        Equal(false, SteamFriendLobbies.SameAccount(friend, 103582791429521408UL | (uint)friend), "A group with the same number is not the friend");
    }

    // relay.cfg: a typo must fail loudly, because Valve's library silently drops all logins when
    // the server, username and password lists differ in length.
    private static void RelaySettingsParse()
    {
        Equal(true, RelaySettings.Parse("") == null, "No file content, no relay");
        Equal(true, RelaySettings.Parse("# comment only\n\n") == null, "Comments only, no relay");

        var one = RelaySettings.Parse("server = 192.168.1.5:3478\r\nusername=spire\npassword=pw\nrelay_only=TRUE\n");
        Equal("192.168.1.5:3478", one.Servers, "Server trimmed");
        Equal("spire", one.Usernames, "Username");
        Equal(true, one.RelayOnly, "relay_only is case-insensitive");
        Equal(false, one.Describe().Contains("pw"), "Logins never reach the log");

        var two = RelaySettings.Parse("server=a.example:3478 , b.example:3478\nusername=u1,u2\npassword=p1,p2");
        Equal("a.example:3478,b.example:3478", two.Servers, "List normalized for the native side");
        Equal(2, two.ServerCount, "Two servers");
        Equal(false, two.RelayOnly, "Fallback mode by default");

        Equal(1, RelaySettings.Parse("server=open.example:3478").ServerCount, "A server without a login is allowed");
        Throws<FormatException>(() => RelaySettings.Parse("server=a:1,b:2\nusername=u1\npassword=p1"), "One login for two servers");
        Throws<FormatException>(() => RelaySettings.Parse("server=a:1\nusername=u1"), "Username without password");
        Throws<FormatException>(() => RelaySettings.Parse("server=relay.example"), "Missing port");
        Throws<FormatException>(() => RelaySettings.Parse("just text"), "Not key=value");
    }

    private static void Throws<TException>(Action action, string message) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message + ": expected " + typeof(TException).Name);
    }
}
