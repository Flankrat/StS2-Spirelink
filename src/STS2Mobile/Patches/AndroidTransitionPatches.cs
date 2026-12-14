using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;

namespace STS2Mobile.Patches;

// Shorter screen fades on Android.
//
// Every room change fades the screen out (NTransition.FadeOut, 0.8 s) before the next room loads and
// fades it back in (FadeIn, 0.8 s, cubic ease-in, so it stays nearly black for most of it). On a
// desktop the loads hide inside those fades; on a phone the loads add their own time, and the two
// fades then add about 1.6 s of mostly black screen to every room change. They are capped at
// 0.3 s here: still a fade, not a cut.
internal static class AndroidTransitionPatches
{
    private const float MaxFade = 0.3f;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var prefix = new HarmonyMethod(PatchHelper.Method(typeof(AndroidTransitionPatches), nameof(ShortenPrefix)));
        foreach (var name in new[] { nameof(NTransition.FadeOut), nameof(NTransition.FadeIn) })
        {
            var target = AccessTools.Method(typeof(NTransition), name)
                ?? throw new InvalidOperationException($"Transitions: NTransition.{name} changed.");
            harmony.Patch(target, prefix: prefix);
        }
    }

    private static void ShortenPrefix(ref float time)
    {
        if (time > MaxFade)
            time = MaxFade;
    }
}
