using System;
using Audio.ReverbSubsystem;
using Audio.SpatialSystem;
using GunsAreLoud.Client.Runtime;
using HarmonyLib;

namespace GunsAreLoud.Client.Patches
{
    // SEB may handle the whole call in a prefix. Keep the scope open even when
    // the original is skipped and restore the outer scope on exceptional exits.
    [HarmonyPatch(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.FireBullet))]
    [HarmonyBefore(Integrations.Seb.SebIds.ClientGuid, Integrations.Seb.SebIds.ReleaseGuid)]
    [HarmonyPriority(Priority.First)]
    internal static class ForeignFirePatch
    {
        private static void Prefix(WeaponSoundPlayer __instance, bool multiShot, bool malfunctioned,
            bool burstOf2Start, out ForeignShotDiagnostics.Scope __state) =>
            __state = ForeignShotDiagnostics.Active?.Begin(__instance, false, multiShot, malfunctioned, burstOf2Start);

        private static void Finalizer(WeaponSoundPlayer __instance, ForeignShotDiagnostics.Scope __state, Exception __exception) =>
            ForeignShotDiagnostics.Active?.End(__instance, __state, __exception);
    }

    [HarmonyPatch(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.StopFiringLoop))]
    [HarmonyBefore(Integrations.Seb.SebIds.ClientGuid, Integrations.Seb.SebIds.ReleaseGuid)]
    [HarmonyPriority(Priority.First)]
    internal static class ForeignStopPatch
    {
        private static void Prefix(WeaponSoundPlayer __instance, out ForeignShotDiagnostics.Scope __state) =>
            __state = ForeignShotDiagnostics.Active?.Begin(__instance, true);

        private static void Finalizer(WeaponSoundPlayer __instance, ForeignShotDiagnostics.Scope __state, Exception __exception) =>
            ForeignShotDiagnostics.Active?.End(__instance, __state, __exception);
    }

    [HarmonyPatch(typeof(SuperAudioSample), nameof(SuperAudioSample.PlayOn))]
    [HarmonyPriority(Priority.First)]
    internal static class ForeignPlayPatch
    {
        private static void Prefix(SuperAudioSample __instance, SuperSource source, out ForeignShotDiagnostics.Part __state) =>
            __state = ForeignShotDiagnostics.Active?.BeginPlay(__instance, source);

        private static void Finalizer(ForeignShotDiagnostics.Part __state, Exception __exception) =>
            ForeignShotDiagnostics.Active?.EndPlay(__state, __exception);
    }

    // The override schedules the wet copies *after* base.PlayScheduled.
    // Observe each issuance exactly once, after its last Unity call.
    [HarmonyPatch(typeof(SuperSource), nameof(SuperSource.PlayScheduled), new[] { typeof(double) })]
    internal static class ForeignScheduledPatch
    {
        private static void Postfix(SuperSource __instance, double time)
        {
            if (!(__instance is ReverbSuperSource))
                ForeignShotDiagnostics.Active?.Scheduled(__instance, time);
        }
    }

    [HarmonyPatch(typeof(ReverbSuperSource), nameof(ReverbSuperSource.PlayScheduled), new[] { typeof(double) })]
    internal static class ForeignReverbScheduledPatch
    {
        private static void Postfix(ReverbSuperSource __instance, double time) =>
            ForeignShotDiagnostics.Active?.Scheduled(__instance, time);
    }

    [HarmonyPatch(typeof(SuperSource), nameof(SuperSource.SetScheduledEndTime))]
    internal static class ForeignCutPatch
    {
        private static void Postfix(SuperSource __instance, double time) =>
            ForeignShotDiagnostics.Active?.Cut(__instance, time);
    }

    [HarmonyPatch(typeof(BetterSource), nameof(BetterSource.Release))]
    internal static class ForeignReleasePatch
    {
        private static void Prefix(BetterSource __instance) => ForeignShotDiagnostics.Active?.EndSource(__instance, "released");
    }

    [HarmonyPatch(typeof(SuperSource), nameof(SuperSource.OnStop))]
    internal static class ForeignSourceStopPatch
    {
        private static void Prefix(SuperSource __instance) => ForeignShotDiagnostics.Active?.EndSource(__instance, "stopped");
    }

    [HarmonyPatch(typeof(CombinedSpatialAudioOccluder), nameof(CombinedSpatialAudioOccluder.OnUpdateOcclusionEffects))]
    internal static class ForeignOcclusionUpdatePatch
    {
        private static void Postfix(CombinedSpatialAudioOccluder __instance) =>
            ForeignShotDiagnostics.Active?.Snapshot.Visit(__instance, false);
    }

    [HarmonyPatch(typeof(CombinedSpatialAudioOccluder), nameof(CombinedSpatialAudioOccluder.ApplyCachedParamsToContainer))]
    internal static class ForeignOcclusionCachePatch
    {
        private static void Postfix(CombinedSpatialAudioOccluder __instance) =>
            ForeignShotDiagnostics.Active?.Snapshot.Visit(__instance, true);
    }
}
