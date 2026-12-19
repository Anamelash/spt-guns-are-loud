using System.Collections.Generic;
using System.Reflection;
using Audio.ReverbSubsystem;
using GunsAreLoud.Client.Audio;
using HarmonyLib;
using UnityEngine;

namespace GunsAreLoud.Client.Patches
{
    // Both EFT's weapon queues and SEB's live pool borrow SuperSources.
    // Repair only actual off-to-on transitions, including a single channel.
    [HarmonyPatch]
    internal static class PooledGunshotFilterPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(SuperSource), nameof(SuperSource.SetActive));
            yield return AccessTools.DeclaredMethod(typeof(SuperSource), nameof(SuperSource.Enable));
        }

        private static void Prefix(SuperSource __instance, bool __0, out (bool A, bool B) __state)
        {
            __state = __0 ? (!__instance.source1.enabled, !__instance.source2.enabled) : default;
        }

        private static void Postfix(SuperSource __instance, (bool A, bool B) __state)
        {
            if (!__state.A && !__state.B) return;
            GalSourceBinding binding = GalSourceBinding.Find(__instance);
            if (binding == null) return;
            if (__state.A) binding.RestoreDisabledFilters(__instance.source1);
            if (__state.B) binding.RestoreDisabledFilters(__instance.source2);
        }
    }

    // SetActive leaves the wet channels off. EFT enables them one at a time
    // in Prewarm, immediately before scheduling the corresponding room copy.
    [HarmonyPatch(typeof(ReverbSuperSource), nameof(ReverbSuperSource.Prewarm))]
    internal static class PooledReverbFilterPatch
    {
        private static void Prefix(AudioSource __0, out bool __state) => __state = !__0.enabled;

        private static void Postfix(ReverbSuperSource __instance, AudioSource __0, bool __state)
        {
            if (__state) GalSourceBinding.Find(__instance)?.RestoreDisabledFilters(__0);
        }
    }
}
