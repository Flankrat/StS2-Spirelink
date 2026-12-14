using STS2Mobile.Patches;

namespace STS2Mobile;

internal static partial class StartupPatchOrchestrator
{
    private static readonly PatchGroup[] Groups = new PatchGroup[]
    {
        Core(),
        Gameplay(),
        Optional()
    };

    private static PatchGroup Core()
        => new(
            "core",
            true,
            new PatchStep[]
            {
                new("Platform compatibility", PlatformPatches.Apply),
                new("Controller input compatibility", ControllerInputPatches.Apply),
                new("Original mod framework integration", ModLoaderPatches.Apply),
                new("Launcher startup gate", LauncherPatches.Apply),
            }
        );

    private static PatchGroup Gameplay()
        => new(
            "gameplay",
            false,
            new PatchStep[]
            {
                new("Settings compatibility", SettingsPatches.Apply),
                new("Font substitution", FontSubstitutionPatches.Apply),
                new("UI scaling", UiScalePatches.Apply),
                new("Mobile layout", MobileLayoutPatches.Apply),
                new("Run history asset fallback", RunHistoryAssetPatches.Apply),
                new("Android atlas compatibility", AndroidAtlasCompatibilityPatches.Apply),
                new("Android asset preload frame budget", AndroidAssetPreloadPatches.Apply),
                new("Android VFX preload in parallel", AndroidVfxPreloadPatches.Apply),
                new("Android Common prefetch at startup", AndroidCommonPrefetch.Apply),
                new("Android missed assets remembered", AndroidMissedAssets.Apply),
                new("Android shorter fades", AndroidTransitionPatches.Apply),
                new("Android VFX pipeline warm-up", AndroidVfxWarmup.Apply),
                new("Android next room loaded ahead", AndroidNextRoomPrefetch.Apply),
                new("Deferred main-menu preload experiment", DeferredPreloadExperimentPatches.Apply),
                new("Dev console Android fallback", DevConsolePatches.Apply),
                new("Event layout", EventLayoutPatches.Apply),
                new("Merchant layout", MerchantLayoutPatches.Apply),
                new("App lifecycle", AppLifecyclePatches.Apply),
                new("Touch input", TouchInputPatches.Apply),
                new("Touch hover clean-up", TouchHoverCleanup.Apply),
                new("Touch targets", TouchTargetPatches.Apply),
                new("Touch confirm", TouchConfirmPatches.Apply),
                new("Touch menu layout", TouchMenuLayoutPatches.Apply),
                new("Touch map/top bar layout", TouchMapLayoutPatches.Apply),
                new("Touch screen layout", TouchScreenLayoutPatches.Apply),
                new("Card reward", CardRewardPatches.Apply),
                new("Early access disclaimer", EarlyAccessDisclaimerPatches.Apply),
                new("Combat background", CombatBackgroundPatches.Apply),
                new("Graphics performance settings", GraphicsSettingsPatches.Apply),
            }
        );

    private static PatchGroup Optional()
        => new(
            "optional",
            false,
            new PatchStep[]
            {
                new("LAN multiplayer", LanMultiplayerPatcher.Apply),
                new("Steam multiplayer", SteamMultiplayerPatches.Apply),
            }
        );
}
