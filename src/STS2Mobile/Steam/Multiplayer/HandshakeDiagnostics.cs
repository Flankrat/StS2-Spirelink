using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;

namespace STS2Mobile.Steam.Multiplayer;

// Explains the game's own compatibility verdict in plain words (plan item H). It only reads the
// result: versions, data hashes, mods and the outcome of the game's checks are never changed.
// Adapted from JesseChagas/StS2-Mobile (HandshakeDiagnostics, MIT).
internal static class HandshakeDiagnostics
{
    internal static string Describe(NetErrorInfo info)
    {
        var extra = info.ConnectionExtraInfo;
        var reason = info.GetReason();
        if (extra == null)
            return $"The games did not match ({reason}). The host sent no version details.";
        var local = extra.localInfo;
        var remote = extra.remoteInfo;
        if (reason == NetError.VersionMismatch)
        {
            if (string.IsNullOrWhiteSpace(remote.version) || remote.version.StartsWith('<'))
                return "The host's game version could not be read. Make sure both of you have the latest game update.";
            if (local.version != remote.version || local.branch != remote.branch)
                return $"Your game versions differ: you have {Value(local.version)} ({local.branch}), your friend has "
                    + $"{Value(remote.version)} ({remote.branch}). "
                    + (local.branch != remote.branch
                        ? $"In the launcher, open Versions and pick the {remote.branch} branch, download it, then join again."
                        : "Update the game on the older device so both match.");
            if (local.idDatabaseHash != remote.idDatabaseHash)
                return $"Both games say {Value(local.version)}, but their game data differs. Verify the game files in the launcher, "
                    + "and check that you both use the same gameplay mods.";
        }
        if (reason == NetError.ModMismatch)
        {
            var missingHere = extra.GetMissingModsOnLocal(false);
            var missingThere = extra.GetMissingModsOnRemote(false);
            var parts = new List<string>();
            if (missingHere.Count > 0)
                parts.Add("you are missing: " + Mods(missingHere));
            if (missingThere.Count > 0)
                parts.Add("your friend is missing: " + Mods(missingThere));
            return "Your gameplay mods differ" + (parts.Count > 0 ? " (" + string.Join("; ", parts) + ")" : "") + ". Use the same gameplay mods on both devices.";
        }
        return $"The game refused the connection ({reason}).";
    }

    // Both sides' details, for the join report.
    internal static string Details(NetErrorInfo info)
    {
        if (info.ConnectionExtraInfo is not { } extra)
            return "compatibility=" + info.GetReason() + "; no peer details";
        return "compatibility=" + info.GetReason() + "\n" + Peer("local", extra.localInfo) + "\n" + Peer("host", extra.remoteInfo);
    }

    private static string Peer(string label, PeerVersionInfo version)
        => $"{label}: version={Value(version.version)}; branch={version.branch}; data-hash={version.idDatabaseHash}; "
            + $"gameplay-mods=[{Mods(version.gameplayAffectingMods)}]; other-mods=[{Mods(version.otherMods)}]";

    private static string Value(string text)
        => string.IsNullOrWhiteSpace(text) ? "?" : text.Replace('\n', ' ').Replace('\r', ' ')[..Math.Min(text.Length, 120)];

    private static string Mods(List<string> names)
        => names == null || names.Count == 0 ? "none" : string.Join(", ", names.Take(20).Select(Value));
}
