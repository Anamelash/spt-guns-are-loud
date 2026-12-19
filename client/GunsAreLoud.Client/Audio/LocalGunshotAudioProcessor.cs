using System.Runtime.CompilerServices;
using Audio.ReverbSubsystem;
using Audio.SpatialSystem;
using GunsAreLoud.Client.Configuration;
using GunsAreLoud.Client.Runtime;
using UnityEngine;

namespace GunsAreLoud.Client.Audio
{
    internal static class LocalGunshotAudioProcessor
    {
        private static readonly ConditionalWeakTable<ReverbSuperSource, RoomResponseState> RoomStates =
            new ConditionalWeakTable<ReverbSuperSource, RoomResponseState>();

        internal static bool Apply(SuperSource source, LocalGunshotAudioTuning tuning,
            bool automaticBodyLoop = false, double scheduledStart = 0.0)
        {
            if (source == null)
            {
                return false;
            }

            GalSourceBinding binding = GalSourceBinding.Of(source);
            if (source is ReverbSuperSource reverbSource)
            {
                if (tuning.ApplyIndoorRoom)
                {
                    ApplyRoomResponse(reverbSource, tuning);
                }
                else
                {
                    RestoreRoomResponse(reverbSource);
                }

                return true;
            }

            return false;
        }

        // These filters stay attached on purpose: EFT re-issues its pooled weapon
        // sources within milliseconds, and add/destroy per shot is real churn.
        // They are switched off instead, so a source playing someone else's sound
        // receives no callback of ours at all, and the whole undo is one component
        // lookup and a flag test once per issuance.
        internal static void Bypass(BetterSource source)
        {
            if (source == null)
            {
                return;
            }

            GalSourceBinding binding = GalSourceBinding.Find(source);
            if (binding == null || !binding.MarkBypassed())
            {
                return;
            }

            BypassChannel(binding, source.source1);
            if (source is SuperSource superSource)
            {
                BypassChannel(binding, superSource.source2);
            }
            if (source is ReverbSuperSource reverbSource)
            {
                BypassChannel(binding, reverbSource._reverbSourceA);
                BypassChannel(binding, reverbSource._reverbSourceB);
                RestoreRoomResponse(reverbSource);
            }
            binding.Direct = DirectLevelDecision.None;
            PitchedGunshotLayer.StopForSource(source);
            binding.BeatTimeline()?.StopTimeline();
        }

        /// <summary>
        /// Puts the correction of this shot on both channels of the source and,
        /// on a source with EFT's wet room copies, on those too: the room follows
        /// the shot it belongs to. It stays until the source is bypassed for
        /// another sound. A gain of exactly 1 leaves the channels without an
        /// active filter.
        /// </summary>
        internal static void ApplyDirectGain(SuperSource source, DirectLevelDecision decision)
        {
            if (source == null) return;
            GalSourceBinding binding = GalSourceBinding.Of(source);
            binding.Direct = decision;
            float gain = decision.Linear;
            SetDirectGain(binding, source.source1, gain);
            SetDirectGain(binding, source.source2, gain);
            if (source is ReverbSuperSource reverbSource)
            {
                SetDirectGain(binding, reverbSource._reverbSourceA, gain);
                SetDirectGain(binding, reverbSource._reverbSourceB, gain);
            }
        }

        /// <summary>The linear direct correction the source currently carries; 1 when none.</summary>
        internal static float DirectGain(BetterSource source)
        {
            GalSourceBinding binding = GalSourceBinding.Find(source);
            return binding != null && binding.Armed ? binding.Direct.Linear : 1f;
        }

        /// <summary>The factor the copy of the source's shot plays at: the correction times the copy's share of its ratio; 1 when none.</summary>
        internal static float CopyGain(BetterSource source)
        {
            GalSourceBinding binding = GalSourceBinding.Find(source);
            return binding != null && binding.Armed ? binding.Direct.CopyLinear : 1f;
        }

        private static void SetDirectGain(GalSourceBinding binding, AudioSource channel, float gain)
        {
            if (channel == null) return;
            if (gain == 1f)
            {
                DirectLevelGainFilter existing = binding.DirectFilter(channel);
                if (existing != null) { existing.SetGain(1f); SetActive(existing, false); }
                return;
            }
            GalSourceCensus.NoteSource(channel.GetInstanceID());
            DirectLevelGainFilter filter = binding.EnsureDirectFilter(channel);
            filter.SetGain(gain);
            SetActive(filter, true);
        }

        internal static void PrepareAutomaticPitchedBeat(
            SuperSource source,
            LocalGunshotAudioTuning tuning,
            AudioClip clipA,
            AudioClip clipB,
            double scheduledStart,
            float durationSeconds)
        {
            if (source == null) return;
            GalSourceBinding binding = GalSourceBinding.Of(source);
            if (tuning.AutomaticPitchedRoute != AutomaticPitchedRoute.CachedReport ||
                durationSeconds <= 0.001f)
            {
                CancelCapture(binding, source.source1);
                CancelCapture(binding, source.source2);
                return;
            }

            // A cached route must not inherit an active built-in DSP voice from
            // an F12 route change on a pooled EFT source.
            binding.PitchedFilter(source.source1)?.Bypass();
            binding.PitchedFilter(source.source2)?.Bypass();
            ArmCapture(
                binding,
                source.source1,
                clipA,
                scheduledStart,
                durationSeconds);
            ArmCapture(
                binding,
                source.source2,
                clipB,
                scheduledStart,
                durationSeconds);
        }

        internal static bool PlayPreparedAutomaticPitchedBeat(
            SuperSource source,
            LocalGunshotAudioTuning tuning,
            AudioClip clipA,
            AudioClip clipB,
            double scheduledStart,
            float durationSeconds,
            AutomaticShotContext context = null)
        {
            if (source == null ||
                tuning.AutomaticPitchedRoute != AutomaticPitchedRoute.CachedReport)
            {
                return false;
            }

            // The burst's first round is where the game's source really starts,
            // which is where its copy belongs and where the round clock begins.
            AutomaticBeatTimeline timeline = GalSourceBinding.Of(source).EnsureBeatTimeline();
            return timeline.Begin(
                source,
                tuning,
                clipA,
                clipB,
                AutomaticBeatTiming.CalculateStartedBoundary(scheduledStart, AudioSettings.dspTime),
                durationSeconds,
                context);
        }

        internal static bool EnsureAutomaticRoute(
            SuperSource source, LocalGunshotAudioTuning tuning, AutomaticShotContext context,
            out bool played)
        {
            played = false;
            if (source == null || context == null) return false;
            bool cached = tuning.AutomaticPitchedRoute == AutomaticPitchedRoute.CachedReport;
            int selected = cached ? 2 : 3;
            AutomaticBurstRouting routing = context.Routing;
            int previous = !routing.RouteInitialized ? selected :
                routing.LastPitchedRoute == AutomaticPitchedRoute.CachedReport ? 2 : 3;
            GalSourceBinding binding = GalSourceBinding.Of(source);
            AutomaticBeatTimeline beat = binding.BeatTimeline();
            bool active = routing.RouteInitialized && ReferenceEquals(routing.BodySource, source) &&
                (cached ? beat?.Active == true : true);
            bool rebind = AutomaticRouteTransition.ShouldRebind(active, previous, selected);
            routing.BodySource = source;
            routing.LastPitchedRoute = tuning.AutomaticPitchedRoute;
            routing.RouteInitialized = true;
            if (!rebind) return false;

            if (previous != selected)
            {
                PitchedGunshotLayer.StopForSource(source);
                binding.PitchedFilter(source.source1)?.Bypass();
                binding.PitchedFilter(source.source2)?.Bypass();
            }

            AudioSource donor = source.source1 != null && source.source1.isPlaying
                ? source.source1 : source.source2;
            double now = AudioSettings.dspTime;
            double boundary = donor != null && donor.clip != null
                ? AutomaticBeatTiming.CalculateCurrentBoundary(
                    now, donor.timeSamples, donor.clip.samples, donor.clip.frequency, donor.pitch)
                : now;
            if (cached)
            {
                beat?.StopTimeline();
                if (beat == null) beat = binding.EnsureBeatTimeline();
                played = beat.Begin(source, tuning, source.source1?.clip, source.source2?.clip, boundary,
                    tuning.PitchedLayerLoopBeatSeconds, context);
                return true;
            }
            return false;
        }

        internal static void BindAutomaticRoutes(
            SuperSource source, LocalGunshotAudioTuning tuning, AudioClip clipA,
            AudioClip clipB, double firstBoundary, AutomaticShotContext context)
        {
            if (source == null) return;
            if (context != null)
            {
                context.Routing.BodySource = source;
                context.Routing.LastPitchedRoute = tuning.AutomaticPitchedRoute;
                context.Routing.RouteInitialized = true;
            }
            AutomaticBeatTimeline beat = GalSourceBinding.Of(source).EnsureBeatTimeline();
            if (tuning.AutomaticPitchedRoute != AutomaticPitchedRoute.CachedReport)
                beat.Bind(source, tuning, clipA, clipB,
                    AutomaticBeatTiming.CalculateStartedBoundary(firstBoundary, AudioSettings.dspTime),
                    tuning.PitchedLayerLoopBeatSeconds);
        }


        internal static void UpdateAutomaticInterval(SuperSource source, double changeTime, float beatSeconds)
        {
            GalSourceBinding binding = GalSourceBinding.Find(source);
            if (binding == null) return;
            binding.BeatTimeline()?.UpdateInterval(changeTime, beatSeconds);
        }

        internal static bool TriggerAutomaticPitchedBeat(
            SuperSource source,
            LocalGunshotAudioTuning tuning,
            float durationSeconds,
            AutomaticShotContext context = null)
        {
            if (source == null ||
                durationSeconds <= 0.001f)
            {
                return false;
            }

            GalSourceBinding binding = GalSourceBinding.Of(source);
            if (tuning.AutomaticPitchedRoute == AutomaticPitchedRoute.CachedReport)
            {
                return binding.BeatTimeline()?.TriggerNext(tuning, context) == true;
            }

            PitchedGunshotLayer.StopForSource(source);
            float donorOcclusion = Mathf.Clamp01(source.OcclusionVolumeFactor);
            float lowpassHz = PitchedGunshotLayer.CalculateOccludedLowpass(
                tuning.PitchedLayerLowpassHz,
                tuning.PitchedLayerOccludedLowpassHz,
                donorOcclusion,
                tuning.PitchedLayerOcclusion);
            float highpassHz = Mathf.Clamp(
                tuning.PitchedLayerHighpassHz,
                10f,
                Mathf.Max(10f, lowpassHz - 10f));
            float openGain = PitchedGunshotLayer.CalculateLayerGain(
                tuning.DirectBodyGain,
                tuning.EnergyIndex,
                tuning.PitchedLayerGainDb,
                tuning.CartridgeContrastDb) * tuning.HeadphonesDamping.BodyGain;
            float gain = PitchedGunshotLayer.CalculateOccludedGain(
                openGain,
                donorOcclusion,
                tuning.PitchedLayerOcclusion);
            float pitchRatio = PitchedGunshotLayer.CalculatePitchRatio(
                tuning.PitchedLayerSemitones);

            bool first = ConfigureAndTriggerAutomaticFilter(
                binding,
                source.source1,
                tuning.AutomaticPitchedRoute,
                pitchRatio,
                highpassHz,
                lowpassHz,
                durationSeconds,
                tuning.PitchedLayerFadePercent,
                gain,
                tuning.HeadphonesDamping.TailDbPerSecond);
            bool second = ConfigureAndTriggerAutomaticFilter(
                binding,
                source.source2,
                tuning.AutomaticPitchedRoute,
                pitchRatio,
                highpassHz,
                lowpassHz,
                durationSeconds,
                tuning.PitchedLayerFadePercent,
                gain,
                tuning.HeadphonesDamping.TailDbPerSecond);
            return first || second;
        }

        private static void BypassChannel(GalSourceBinding binding, AudioSource source)
        {
            if (source == null)
            {
                return;
            }

            AutomaticPitchedGunshotFilter pitched = binding.PitchedFilter(source);
            AutomaticBeatCapture capture = binding.Capture(source);
            DirectLevelGainFilter direct = binding.DirectFilter(source);
            if (direct != null) { direct.SetGain(1f); SetActive(direct, false); }
            pitched?.Bypass();
            capture?.Cancel();
            // Bypassing is not enough: a disabled behaviour receives no
            // OnAudioFilterRead at all, whereas a bypassed one still costs a
            // callback per buffer for every foreign sound on this pooled source.
            SetActive(pitched, false);
            // The capture component stays on until it has published its cache,
            // otherwise the next shot would find the cache cold again.
            if (capture == null || !capture.AwaitingPublish) SetActive(capture, false);
        }

        // Every filter resets its own audio-thread stream by generation when it is
        // configured, so re-enabling here cannot resume a stale envelope.
        private static void SetActive(Behaviour component, bool active)
        {
            if (component != null && component.enabled != active) component.enabled = active;
        }

        private static void CancelCapture(GalSourceBinding binding, AudioSource source)
        {
            if (source == null) return;
            AutomaticBeatCapture capture = binding.Capture(source);
            if (capture == null) return;
            capture.Cancel();
            if (!capture.AwaitingPublish) SetActive(capture, false);
        }

        private static void ArmCapture(
            GalSourceBinding binding,
            AudioSource source,
            AudioClip clip,
            double scheduledStart,
            float durationSeconds)
        {
            if (source == null || clip == null || durationSeconds <= 0.001f)
            {
                return;
            }

            // A warm cache needs no live tap. Ask before attaching one: the
            // component used to be added on the first automatic shot with every
            // weapon and then sat on the pooled source for the rest of the raid.
            int rate = Mathf.Max(8000, AudioRuntimeState.OutputSampleRate);
            float span = Mathf.Clamp(durationSeconds, 0.01f, 0.5f);
            if (AutomaticCopyCache.ContainsRoundBody(clip, span, rate))
            {
                CancelCapture(binding, source);
                return;
            }

            GalSourceCensus.NoteSource(source.GetInstanceID());
            AutomaticBeatCapture capture = binding.EnsureCapture(source);
            SetActive(capture, true);
            capture.Arm(
                clip,
                scheduledStart,
                durationSeconds,
                rate);
        }

        private static void GetCachedBeat(
            AudioClip clip,
            float durationSeconds,
            out CachedAutomaticCopy beat)
        {
            AutomaticCopyCache.TryGetRoundBody(
                clip,
                durationSeconds,
                AudioRuntimeState.OutputSampleRate,
                out beat);
        }

        private static bool ConfigureAndTriggerAutomaticFilter(
            GalSourceBinding binding,
            AudioSource source,
            AutomaticPitchedRoute route,
            float pitchRatio,
            float highpassHz,
            float lowpassHz,
            float durationSeconds,
            float fadePercent,
            float gain,
            float headphoneTailDbPerSecond)
        {
            if (source == null || source.clip == null || source.volume <= 0.0001f)
            {
                return false;
            }

            GalSourceCensus.NoteSource(source.GetInstanceID());
            AutomaticPitchedGunshotFilter filter = binding.EnsurePitchedFilter(source);
            SetActive(filter, true);

            filter.Configure(
                route,
                pitchRatio,
                highpassHz,
                lowpassHz,
                durationSeconds,
                fadePercent,
                gain,
                AudioRuntimeState.OutputSampleRate,
                headphoneTailDbPerSecond);
            filter.Trigger();
            return true;
        }

        private static void ApplyRoomResponse(ReverbSuperSource source, LocalGunshotAudioTuning tuning)
        {
            RoomResponseState state = GetRoomResponseState(source);
            if (!state.Captured)
            {
                state.Capture(source);
            }

            state.Apply(source, tuning);
            state.Overridden = true;
        }

        private static RoomResponseState GetRoomResponseState(ReverbSuperSource source)
        {
            if (RoomStates.TryGetValue(source, out RoomResponseState state))
            {
                return state;
            }

            state = new RoomResponseState();
            RoomStates.Add(source, state);
            return state;
        }

        private static void RestoreRoomResponse(ReverbSuperSource source)
        {
            if (!RoomStates.TryGetValue(source, out RoomResponseState state) || !state.Overridden)
            {
                return;
            }

            state.Restore(source);
        }

        private sealed class RoomResponseState
        {
            internal bool Captured;
            internal bool Overridden;
            private readonly ReverbOverride _reverb = new ReverbOverride();
            private SpatializerValues _a;
            private SpatializerValues _b;

            internal void Capture(ReverbSuperSource source)
            {
                _a = SpatializerValues.Capture(source._spatializerA);
                _b = SpatializerValues.Capture(source._spatializerB);
                Captured = true;
            }

            internal void Apply(ReverbSuperSource source, LocalGunshotAudioTuning tuning)
            {
                source.EnableReverb = _reverb.Apply(source.EnableReverb);
                _a.Apply(source._spatializerA, tuning);
                _b.Apply(source._spatializerB, tuning);
            }

            internal void Restore(ReverbSuperSource source)
            {
                if (_reverb.Restore(source.EnableReverb, out bool reverb)) source.EnableReverb = reverb;
                _a.Restore(source._spatializerA);
                _b.Restore(source._spatializerB);
                Overridden = false;
            }
        }

        /// <summary>
        /// The room response needs the source's reverb on. Turning it back off
        /// is this mod's business only if this mod turned it on: whoever owns
        /// the source may have set it since (Sound Engine Backport resets it to
        /// its own default right before releasing a source), and a blind
        /// restore of a value captured long ago would overwrite theirs.
        /// </summary>
        internal sealed class ReverbOverride
        {
            private bool _forced;

            internal bool Forced => _forced;

            /// <returns>The value to write: always on.</returns>
            internal bool Apply(bool current)
            {
                // Repeated shots on the same source keep the first decision
                // until it has been restored.
                if (!current) _forced = true;
                return true;
            }

            /// <returns>Whether to write <paramref name="value"/>.</returns>
            internal bool Restore(bool current, out bool value)
            {
                value = current;
                if (!_forced) return false;
                _forced = false;
                value = false;
                return current;
            }
        }

        private readonly struct SpatializerValues
        {
            private readonly float _earlyReflectionsSendDb;
            private readonly float _reverbSendDb;
            private readonly float _reverbReach;

            private SpatializerValues(float earlyReflectionsSendDb, float reverbSendDb, float reverbReach)
            {
                _earlyReflectionsSendDb = earlyReflectionsSendDb;
                _reverbSendDb = reverbSendDb;
                _reverbReach = reverbReach;
            }

            internal static SpatializerValues Capture(BaseSpatialAudioSource spatializer)
            {
                return spatializer == null
                    ? default
                    : new SpatializerValues(
                        spatializer.EarlyReflectionsSendDB,
                        spatializer.ReverbSendDB,
                        spatializer.ReverbReach);
            }

            internal void Restore(BaseSpatialAudioSource spatializer)
            {
                if (spatializer == null)
                {
                    return;
                }

                spatializer.EarlyReflectionsSendDB = _earlyReflectionsSendDb;
                spatializer.ReverbSendDB = _reverbSendDb;
                spatializer.ReverbReach = _reverbReach;
                spatializer.UpdateParameters();
            }

            internal void Apply(BaseSpatialAudioSource spatializer, LocalGunshotAudioTuning tuning)
            {
                if (spatializer == null)
                {
                    return;
                }

                float mix = Mathf.Clamp01(tuning.IndoorRoomMix);
                spatializer.EarlyReflectionsSendDB = IndoorHeadphonesModel.RoomSend(
                    _earlyReflectionsSendDb,
                    tuning.EarlyReflectionsSendDb,
                    mix,
                    tuning.HeadphonesDamping.EarlyAttenuationDb);
                spatializer.ReverbSendDB = IndoorHeadphonesModel.RoomSend(
                    _reverbSendDb,
                    tuning.ReverbSendDb,
                    mix,
                    tuning.HeadphonesDamping.ReverbAttenuationDb);
                spatializer.ReverbReach = Mathf.Lerp(
                    _reverbReach,
                    Mathf.Clamp01(tuning.ReverbReach),
                    mix) * tuning.HeadphonesDamping.ReachMultiplier;
                spatializer.UpdateParameters();
            }
        }
    }
}
