using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using STS2Mobile.Steam.Multiplayer;

namespace STS2Mobile.Patches;

// Hosting over Steam from the phone. Ported from JesseChagas/StS2-Mobile (SteamHostingPatches, MIT).
//
// The game's two Host flows (new run: NMultiplayerHostSubmenu.StartHostAsync; continue a saved
// run: NMultiplayerSubmenu.StartHostAsync) pick Steam when SteamInitializer.Initialized and LAN
// otherwise. On Android the desktop Steam API never initialises, so they always picked LAN.
//  - Tapping Host now asks Steam or LAN (only when the launcher has a Steam sign-in).
//  - The flows read our choice instead of SteamInitializer.Initialized (transpiler).
//  - NetHostGameService.StartSteamHost builds our SteamNetHost instead of the desktop SteamHost.
//  - The game's Invite button opens a Steam friend list while the phone hosts over Steam.
// Everything after that (lobby screens, handshake, the run) is the game's own code.
internal static class SteamHostingPatches
{
    [ThreadStatic] private static bool _bypass;

    // Read by the patched Host flows in place of SteamInitializer.Initialized.
    public static bool UseSteamHosting { get; private set; }

    internal static void Apply(Harmony harmony)
    {
        foreach (var type in new[] { typeof(NMultiplayerHostSubmenu), typeof(NMultiplayerSubmenu) })
        {
            var original = AccessTools.Method(type, "StartHostAsync")
                ?? throw new MissingMethodException(type.Name, "StartHostAsync");
            var stateMachine = original.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            var moveNext = stateMachine?.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMethodException(type.Name, "StartHostAsync MoveNext");
            harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(SteamHostingPatches), nameof(ChooseTransport)));
            harmony.Patch(original, prefix: new HarmonyMethod(typeof(SteamHostingPatches), nameof(ChooseHostPrefix)));
        }
        harmony.Patch(
            AccessTools.Method(typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost)),
            prefix: new HarmonyMethod(typeof(SteamHostingPatches), nameof(StartSteamHostPrefix)));
        harmony.Patch(
            AccessTools.Method(typeof(PlatformUtil), nameof(PlatformUtil.TryOpenInviteDialog)),
            prefix: new HarmonyMethod(typeof(SteamHostingPatches), nameof(TryOpenInviteDialogPrefix)));
        PatchHelper.Log("[SteamHost] Host flows can now host over Steam");
    }

    // Swaps the one SteamInitializer.Initialized read in each Host flow for UseSteamHosting.
    public static IEnumerable<CodeInstruction> ChooseTransport(IEnumerable<CodeInstruction> instructions)
    {
        var desktopSteam = AccessTools.PropertyGetter(typeof(SteamInitializer), nameof(SteamInitializer.Initialized));
        var ours = AccessTools.PropertyGetter(typeof(SteamHostingPatches), nameof(UseSteamHosting));
        var changed = 0;
        var list = instructions.ToList();
        foreach (var instruction in list)
        {
            if (instruction.Calls(desktopSteam))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = ours;
                changed++;
            }
        }
        // A game update that moves this check must fail loudly, not host over the wrong transport.
        if (changed != 1)
            throw new InvalidOperationException("Unexpected Host flow: " + changed + " Steam checks");
        return list;
    }

    // Asks Steam or LAN first, then runs the game's own flow with that choice.
    public static bool ChooseHostPrefix(object __instance, MethodBase __originalMethod, object[] __args, ref Task __result)
    {
        if (_bypass)
            return true;
        if (!SteamMultiplayerCredentials.TryGet(out _, out _))
        {
            UseSteamHosting = false; // no Steam sign-in: LAN as before
            return true;
        }
        var anchor = __instance as Node ?? __args.OfType<Node>().FirstOrDefault();
        if (anchor == null)
        {
            UseSteamHosting = false;
            return true;
        }
        __result = ChooseAndStartAsync(anchor, __instance, (MethodInfo)__originalMethod, __args);
        return false;
    }

    private static async Task ChooseAndStartAsync(Node anchor, object instance, MethodInfo method, object[] args)
    {
        var choice = await SteamHostDialogs.ChooseHostKindAsync(anchor);
        await GameThread.Switch();
        if (choice == null || !GodotObject.IsInstanceValid(anchor))
            return;
        UseSteamHosting = choice.Value;
        PatchHelper.Log("[SteamHost] Host chosen: " + (choice.Value ? "Steam" : "LAN"));
        Task start;
        _bypass = true;
        try
        {
            // Runs synchronously up to its first await, which is after the Steam check.
            start = (Task)method.Invoke(instance, args);
        }
        finally
        {
            _bypass = false;
        }
        await start;
    }

    // Our host instead of the desktop SteamHost; set up exactly as the original does.
    public static bool StartSteamHostPrefix(NetHostGameService __instance, int maxClients, ref Task<NetErrorInfo?> __result)
    {
        var host = new SteamNetHost(__instance);
        AccessTools.Field(typeof(NetHostGameService), "_netHost").SetValue(__instance, host);
        AccessTools.Property(typeof(NetHostGameService), nameof(NetHostGameService.Platform)).SetValue(__instance, PlatformType.Steam);
        __result = host.StartAsync(maxClients);
        return false;
    }

    // The desktop game opens Steam's overlay here; the phone shows its own friend list.
    public static bool TryOpenInviteDialogPrefix(INetGameService netService, ref bool __result)
    {
        var session = SteamHostSession.Current;
        if (session == null || netService?.Platform != PlatformType.Steam)
        {
            __result = false;
            return false;
        }
        var anchor = (Engine.GetMainLoop() as SceneTree)?.Root;
        if (anchor != null)
            SteamHostDialogs.ShowInvites(anchor, session);
        __result = true;
        return false;
    }

    // PlatformPatches asks this for the game's Invite button: shown only while hosting over Steam.
    internal static bool InviteAvailable(PlatformType platformType)
        => platformType == PlatformType.Steam && SteamHostSession.Current != null;
}
