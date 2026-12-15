using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.Patches;

// The game-side hooks for joining over Steam (the join screen part is in
// LanMultiplayerPatcher.Steam.cs):
//  - a join that failed on our side shows our plain-words reason instead of the game's generic
//    network error, and a version or mod mismatch says exactly what differs (plan items G, H);
//  - the join report records when the game's own handshake accepted or refused us.
internal static class SteamMultiplayerPatches
{
    internal static void Apply(Harmony harmony)
    {
        GameThread.Initialize();
        harmony.Patch(
            AccessTools.Method(typeof(NErrorPopup), nameof(NErrorPopup.Create), new[] { typeof(NetErrorInfo) }),
            prefix: new HarmonyMethod(typeof(SteamMultiplayerPatches), nameof(ErrorPopupPrefix)));
        harmony.Patch(
            AccessTools.Method(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded)),
            postfix: new HarmonyMethod(typeof(SteamMultiplayerPatches), nameof(HandshakeSucceededPostfix)));
        harmony.Patch(
            AccessTools.Method(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeFailed)),
            postfix: new HarmonyMethod(typeof(SteamMultiplayerPatches), nameof(HandshakeFailedPostfix)));
        PatchHelper.Log("[SteamMP] Steam multiplayer patches applied");
    }

    private static void HandshakeSucceededPostfix(NetClientGameService __instance)
    {
        if (__instance.NetClient is SteamNetClient)
            MultiplayerReport.Connected();
    }

    private static void HandshakeFailedPostfix(NetClientGameService __instance, NetErrorInfo info)
    {
        // Steam or LAN: a different branch on the host gets a one-tap switch.
        BranchSwitchOffer.ShowFor(info);
        if (__instance.NetClient is not SteamNetClient)
            return;
        MultiplayerReport.Note(HandshakeDiagnostics.Details(info));
        MultiplayerReport.Fail(new MultiplayerException("compatibility", HandshakeDiagnostics.Describe(info)));
    }

    // Our own failures and compatibility refusals get a popup that says what happened. Each
    // Steam failure is used once, so a later LAN error still gets the game's own popup.
    private static bool ErrorPopupPrefix(NetErrorInfo info, ref NErrorPopup __result)
    {
        try
        {
            if (!MultiplayerReport.TryTakeFailure(out var body))
                return true;
            var hosting = MultiplayerReport.Hosting;
            PatchHelper.Log("[SteamMP] " + (hosting ? "Hosting" : "Join") + " failed (" + info.GetReason() + "); showing: " + body);
            __result = NErrorPopup.Create(hosting ? "Couldn't host over Steam" : "Couldn't join over Steam", body, false);
            return false;
        }
        catch (Exception e)
        {
            PatchHelper.Log("[SteamMP] Error popup rewrite failed: " + e.Message);
            return true;
        }
    }
}
