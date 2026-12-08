using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.Patches;

// Steam friends on the join screen, next to LAN games.
//
// When the screen opens, the friends hosting a joinable StS2 lobby are listed with the game's own
// friend buttons (labelled "Steam"). The address box also takes a friend's friend code or Steam ID
// (see TryParseSteamId) for friends who don't show up. Joining goes through the game's own JoinGameAsync with
// Spirelink's Steam transport (SteamConnectionInitializer); the game handles the rest.
internal static partial class LanMultiplayerPatcher
{
    private static CancellationTokenSource _steamListing;
    private static readonly Dictionary<ulong, Node> SteamButtons = new();
    private static Label _steamStatus;

    // SteamID64 of a public individual account is this base plus the 32-bit account id.
    private const ulong IndividualSteamIdBase = 0x0110000100000000UL; // 76561197960265728

    // Turns what a player types into a friend's SteamID64. Accepted:
    //   76561198012345678                      SteamID64
    //   401416122                              friend code (Steam's "Add a friend" number = account id)
    //   [U:1:401416122] / U:1:401416122         SteamID3
    //   steamcommunity.com/profiles/7656...     profile link
    internal static bool TryParseSteamId(string text, out ulong steamId)
    {
        steamId = 0;
        var s = text?.Trim() ?? "";
        // Profile link: keep only the number after /profiles/.
        var profiles = s.IndexOf("/profiles/", StringComparison.OrdinalIgnoreCase);
        if (profiles >= 0)
            s = s.Substring(profiles + "/profiles/".Length).TrimEnd('/');
        // SteamID3: [U:1:<account id>]
        var id3 = s.Trim('[', ']');
        if (id3.StartsWith("U:1:", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(id3.Substring(4), out var account3) && FromAccountId(account3, out steamId);
        if (s.Length == 0 || !IsAllDigits(s) || !ulong.TryParse(s, out var number))
            return false;
        // Up to 10 digits fits a 32-bit account id: that's a friend code.
        if (number <= uint.MaxValue)
            return FromAccountId((uint)number, out steamId);
        // Otherwise it must be a SteamID64 of a public individual account
        // (universe 1, type 1), not a group or game server.
        if ((number >> 56) != 1 || ((number >> 52) & 0xF) != 1)
            return false;
        steamId = number;
        return true;
    }

    private static bool FromAccountId(uint account, out ulong steamId)
    {
        steamId = account == 0 ? 0 : IndividualSteamIdBase | account;
        return account != 0;
    }

    // Names from other people (a Steam persona name, a LAN computer's name) go into the game's
    // rich-text labels. "[lb]" is Godot's escape for "[", so tags such as [img], [url] or
    // [/center] in a name show as text instead of changing the join list.
    internal static string EscapeBbcode(string text)
        => (text ?? "").Replace("[", "[lb]");

    // True when the text is only digits (no dots), so it can't be a LAN address.
    internal static bool IsAllDigits(string s)
    {
        foreach (var c in s)
        {
            if (c < '0' || c > '9')
                return false;
        }
        return s.Length > 0;
    }

    private static void OpenSteamLobbies(object screen, Control buttonContainer)
    {
        CloseSteamLobbies();
        if (!SteamMultiplayerCredentials.TryGet(out var account, out var token))
        {
            SetSteamStatus("Sign in to Steam in the launcher to see friends' games.");
            return;
        }
        var listing = _steamListing = new CancellationTokenSource();
        SetSteamStatus("Looking for friends' Steam games...");
        _ = ListSteamLobbiesAsync(screen, buttonContainer, account, token, listing.Token);
    }

    private static async Task ListSteamLobbiesAsync(object screen, Control buttonContainer, string account, string token, CancellationToken cancellationToken)
    {
        SteamHostRoom[] rooms;
        try
        {
            SteamMultiplayerLibrary.Prepare(); // fail early if this build has no transport
            using var session = new SteamMultiplayerSession(account, token);
            await session.SignInAsync(cancellationToken);
            rooms = await session.ListFriendLobbiesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Friend lobby list failed: " + e.GetType().Name + ": " + e.Message);
            await GameThread.Switch();
            if (!cancellationToken.IsCancellationRequested)
                SetSteamStatus(e is MultiplayerException known ? known.Message : "Steam did not answer. Tap Refresh to try again.");
            return;
        }
        await GameThread.Switch();
        if (cancellationToken.IsCancellationRequested || !GodotObject.IsInstanceValid(buttonContainer))
            return;
        foreach (var room in rooms)
            AddSteamButton(screen, buttonContainer, room);
        SetSteamStatus(rooms.Length == 0
            ? "No Steam friends are hosting right now. You can also enter a friend's friend code below."
            : "");
        UpdateScreenContext();
    }

    private static void AddSteamButton(object screen, Control buttonContainer, SteamHostRoom room)
    {
        if (SteamButtons.ContainsKey(room.HostId))
            return;
        try
        {
            var button = (Node)_joinFriendButtonCreate.Invoke(null, new object[] { room.HostId });
            buttonContainer.AddChild(button);
            try
            {
                button.GetNode("%Text").Set("text", $"[center]{EscapeBbcode(room.Name)}\nSteam[/center]");
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"Steam button text failed: {ex.Message}");
            }
            var host = room.HostId;
            button.Connect("Released", Callable.From<Control>(_ => JoinSteamHost(screen, host)));
            SteamButtons[room.HostId] = button;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"AddSteamButton error: {ex.Message}");
        }
    }

    private static void JoinSteamHost(object screen, ulong host)
    {
        if (_joinInProgress)
            return;
        MultiplayerReport.Begin(host);
        SetSteamStatus("");
        StartJoin(screen, new SteamConnectionInitializer(host), $"Joining Steam host {host}");
    }

    // Runs the game's JoinGameAsync and allows another try once it has finished, whatever the
    // result (a failed join used to block retries until the screen was reopened).
    private static void StartJoin(object screen, object connectionInitializer, string logLine)
    {
        _joinInProgress = true;
        try
        {
            var task = (Task)_joinGameAsyncMethod.Invoke(screen, new[] { connectionInitializer });
            PatchHelper.Log(logLine);
            _ = task.ContinueWith(_ => Callable.From(() => _joinInProgress = false).CallDeferred(), TaskScheduler.Default);
            _taskHelperRunSafely?.Invoke(null, new object[] { task });
        }
        catch (Exception ex)
        {
            _joinInProgress = false;
            PatchHelper.Log($"Join failed to start: {ex}");
        }
    }

    private static void CloseSteamLobbies()
    {
        _steamListing?.Cancel();
        _steamListing?.Dispose();
        _steamListing = null;
        foreach (var button in SteamButtons.Values)
        {
            if (GodotObject.IsInstanceValid(button))
                button.QueueFree();
        }
        SteamButtons.Clear();
    }

    // A one-line status under the address box (friend list state).
    private static Label CreateSteamStatus()
    {
        _steamStatus = new Label
        {
            Name = "SteamStatus",
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            AnchorLeft = 0.1f,
            AnchorRight = 0.9f,
            AnchorTop = 1.0f,
            AnchorBottom = 1.0f,
            OffsetTop = -150,
            OffsetBottom = -104,
        };
        _steamStatus.AddThemeFontSizeOverride("font_size", 22);
        return _steamStatus;
    }

    private static void SetSteamStatus(string text)
    {
        if (_steamStatus != null && GodotObject.IsInstanceValid(_steamStatus))
            _steamStatus.Text = text ?? "";
    }
}
