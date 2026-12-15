using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Saves;

namespace STS2Mobile.Patches;

internal static partial class PlatformPatches
{
    private static bool InitializePlatformPrefix(ref Task<bool> __result)
    {
        PatchHelper.Log("Skipping Steam initialization (mobile)");
        __result = Task.FromResult(true);
        return false;
    }

    private static bool SkipPrefix() => false;

    private static bool ReturnFalsePrefix(ref bool __result)
    {
        __result = false;
        return false;
    }

    // Skip paths that aren't valid Godot absolute paths (must contain "://").
    private static bool CreateDirectoryPrefix(GodotFileIo __instance, string directoryPath)
    {
        var fullPath = __instance.GetFullPath(directoryPath);
        if (!fullPath.Contains(GodotAbsolutePathMarker))
            return false;
        return true;
    }

    private static bool GetRawLanguagePrefix(ref string __result)
    {
        __result = Godot.OS.GetLocale();
        return false;
    }

    private static bool GetSupportedWindowModePrefix(ref SupportedWindowMode __result)
    {
        __result = SupportedWindowMode.FullscreenOnly;
        return false;
    }

    // During a Steam multiplayer session, players get their Steam names and this account's Steam
    // id from the session, whichever platform the game asks about: much of the game asks with
    // the primary platform, which is not Steam on Android, and the local id must match the
    // id the host knows this player by.
    private static bool GetPlayerNamePrefix(PlatformType platformType, ulong playerId, ref string __result)
    {
        // Joined or hosting: whichever Steam session is live (only one can be).
        var join = STS2Mobile.Steam.Multiplayer.SteamMultiplayerSession.Current;
        var host = STS2Mobile.Steam.Multiplayer.SteamHostSession.Current;
        if ((join != null || host != null) && (platformType == PlatformType.Steam || (playerId >> 52) == 0x011))
        {
            var name = join != null ? join.PlayerName(playerId) : host.PlayerName(playerId);
            __result = string.IsNullOrWhiteSpace(name) ? playerId.ToString() : name;
            return false;
        }
        __result = PlayerNameFallback;
        return false;
    }

    private static bool GetLocalPlayerIdPrefix(PlatformType platformType, ref ulong __result)
    {
        var join = STS2Mobile.Steam.Multiplayer.SteamMultiplayerSession.Current;
        var host = STS2Mobile.Steam.Multiplayer.SteamHostSession.Current;
        __result = join != null ? join.Self : host != null ? host.Self : LocalPlayerIdFallback;
        return false;
    }

    // No platform overlay on Android; the Invite button shows only while hosting over Steam,
    // where it opens Spirelink's own friend list (SteamHostingPatches).
    private static bool SupportsInviteDialogPrefix(PlatformType platformType, ref bool __result)
    {
        __result = SteamHostingPatches.InviteAvailable(platformType);
        return false;
    }

    private static bool GetFriendsWithOpenLobbiesPrefix(ref Task<IEnumerable<ulong>> __result)
    {
        __result = Task.FromResult<IEnumerable<ulong>>(Array.Empty<ulong>());
        return false;
    }

    // Keep locale resolution resilient across unusual BCP-47 tags and malformed data.
    private static bool GetThreeLetterLanguageCodePrefix(ref string __result)
    {
        __result = ResolveThreeLetterLanguageCode();
        return false;
    }
}
