using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Audio.Effects;
using Audio.ReverbSubsystem;
using Audio.SpatialSystem;
using GunsAreLoud.Client.Audio;
using GunsAreLoud.Client.Patches;
using UnityEngine;
using UnityEngine.Audio;
using Window = GunsAreLoud.Client.Runtime.ForeignShotDiagnostics.Window;
using static System.FormattableString;

namespace GunsAreLoud.Client.Runtime
{
    internal sealed class ForeignShotSnapshot
    {
        private static readonly HarmonyLib.AccessTools.FieldRef<BetterSource, bool> Included =
            EftAudioFields.Resolve<BetterSource, bool>("IncludedInOcclusionProcess");
        private static readonly HarmonyLib.AccessTools.FieldRef<BetterSource, float> Pre =
            EftAudioFields.Resolve<BetterSource, float>("PreOcclusionVolume");
        private static readonly HarmonyLib.AccessTools.FieldRef<SuperSource, float> Second =
            EftAudioFields.Resolve<SuperSource, float>("_secondPreEffectsVolume");
        private static readonly HarmonyLib.AccessTools.FieldRef<BetterSource, IAudioEQFilter[]> Filters =
            EftAudioFields.Resolve<BetterSource, IAudioEQFilter[]>("_audioFilters");
        private static readonly HarmonyLib.AccessTools.FieldRef<AudioEQFilterBase, float> Low =
            EftAudioFields.Resolve<AudioEQFilterBase, float>("_currentLpf");
        private static readonly HarmonyLib.AccessTools.FieldRef<AudioEQFilterBase, float> Target =
            EftAudioFields.Resolve<AudioEQFilterBase, float>("_targetLpf");
        private static readonly HarmonyLib.AccessTools.FieldRef<AudioEQFilterBase, float> High =
            EftAudioFields.Resolve<AudioEQFilterBase, float>("_currentHpf");
        private static readonly HarmonyLib.AccessTools.FieldRef<SpatialAudioSystem, Dictionary<int, SoundOcclusionProcessor>> Processors =
            EftAudioFields.Resolve<SpatialAudioSystem, Dictionary<int, SoundOcclusionProcessor>>("_registeredPlayerProcessors");

        private sealed class Visits
        {
            internal int Updates, Cached;
        }

        private readonly ConditionalWeakTable<CombinedSpatialAudioOccluder, Visits> _visits =
            new ConditionalWeakTable<CombinedSpatialAudioOccluder, Visits>();
        private readonly float[] _output = new float[256];
        private readonly float[] _mix = new float[1024];

        internal void Visit(CombinedSpatialAudioOccluder occluder, bool cached)
        {
            if (!_visits.TryGetValue(occluder, out Visits visits)) return;
            if (cached) visits.Cached++;
            else visits.Updates++;
        }

        internal static string Safe(string name) =>
            name?.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'') ?? "-";

        internal static string Name(UnityEngine.Object item) =>
            item == null ? "-" : $"{Safe(item.name)}#{item.GetInstanceID()}";

        private CombinedSpatialAudioOccluder Room(int player, StringBuilder text)
        {
            if (!MonoBehaviourSingleton<SpatialAudioSystem>.Instantiated) return null;
            var system = MonoBehaviourSingleton<SpatialAudioSystem>.Instance;
            if (!system.TryGetPlayerAudioContainer(player, out var container) || container == null) return null;
            var emitter = container.CurrentAudioRoom;
            var listener = system.ListenerCurrentRoom;
            float fresh = emitter?.IsValid == true && listener?.IsValid == true
                ? system.GetIsolationFactor(emitter) : float.NaN;
            text.Append(Invariant($"room={emitter?.ID}/{listener?.ID} freshIsolation={fresh:F4} obstruction={container.ObstructionEffect:F4} propagation={container.PropagationEffect:F4} effect={container.OcclusionEffect:F4} "));
            if (Processors == null || !Processors(system).TryGetValue(player, out var processor) ||
                !(processor?._occluder is CombinedSpatialAudioOccluder occluder)) return null;
            if (!_visits.TryGetValue(occluder, out Visits visits))
                _visits.Add(occluder, visits = new Visits());
            text.Append($"processor={RuntimeHelpers.GetHashCode(occluder)} updates={visits.Updates} cachedUpdates={visits.Cached} ");
            return occluder;
        }

        internal string Queue(int player, SuperBetterAudioQueue queue)
        {
            if (queue?.AudioSources == null) return "slots=none";
            var text = new StringBuilder(512);
            var occluder = Room(player, text);
            for (int i = 0; i < queue.AudioSources.Length; i++)
            {
                var source = queue.AudioSources[i];
                text.Append($"slot{i}=[");
                if (source != null)
                {
                    Source(text, source, occluder);
                    text.Append($" group={Name(source.source1?.outputAudioMixerGroup)}");
                }
                text.Append("] ");
            }
            return text.ToString();
        }

        private static void Source(StringBuilder text, BetterSource source, CombinedSpatialAudioOccluder occluder)
        {
            int id = source.GetInstanceID();
            string included = Included == null ? "unknown" : Included(source).ToString();
            float preA = Pre == null ? float.NaN : Pre(source);
            float preB = Second != null && source is SuperSource pair ? Second(pair) : float.NaN;
            text.Append(Invariant($"id={id} included={included} occ={source.OcclusionVolumeFactor:F5} fade={source.FadeFactor:F4} pre={preA:F4}/{preB:F4}"));
            if (occluder != null && occluder._cachedOcclusionParams.TryGetValue(id, out var cached))
                text.Append(Invariant($" cachedIsolation={cached.IsolationFactor:F4} cachedOcc={cached.OcclusionVolumeFactor:F5}"));
            else text.Append(" cache=none");
        }

        internal string Playback(int player, SuperSource source, bool measure)
        {
            var text = new StringBuilder(1024);
            var occluder = Room(player, text);
            Source(text, source, occluder);
            var binding = GalSourceBinding.Find(source);
            text.Append($" armed={binding?.Armed.ToString() ?? "-"} reductionDb={HeadphoneNativePlugin.ReductionDb()}");
            Channel(text, "A", source.source1, measure);
            Channel(text, "B", source.source2, measure);
            if (measure)
            {
                AppendRoute(text, source);
                ListenerWindow(text, source);
            }
            if (Filters != null && Low != null && High != null && Target != null)
                foreach (var filter in Filters(source))
                    if (filter is AudioEQFilterBase eq && eq != null)
                        text.Append(Invariant($" eq=[id={eq.GetInstanceID()} enabled={eq.isActiveAndEnabled} lpf={Low(eq):F0} targetLpf={Target(eq):F0} hpf={High(eq):F0}]"));
            return text.ToString();
        }

        // A separate record keeps the existing dry, EQ and mixer snapshot
        // within the logger's payload limit. These are inputs to the room
        // effect, not an isolated measurement of its return at the listener.
        internal string Reverb(ReverbSuperSource source, ForeignShotDiagnostics.Probe probe,
            double now, Window window, bool changed)
        {
            var part = probe.Part;
            var text = new StringBuilder(2048);
            bool pastEnd = part.End > 0 && now >= part.End;
            text.Append(Invariant($"window={window} source={part.SourceId} frame={Time.frameCount} dsp={now:F6} ageMs={(now - part.Start) * 1000:F1} changed={changed} pastEnd={pastEnd} "));
            bool enabled = source.EnableReverb;
            bool spatial = source.EnableSpatialization;
            string route = !enabled ? "off" : spatial ? "spatialized" : "copies";
            text.Append(Invariant($"reverb={enabled} spatialization={spatial} route={route} fade={source.FadeFactor:F4}"));
            if (spatial)
                text.Append(Invariant($" sendDb={source.ReverbSendDB:F1} earlyDb={source.EarlyReflectionsSendDB:F1} reach={source.ReverbReach:F3}"));
            bool prime = window == Window.Scheduled;
            WetChannel(text, "wetA", source._reverbSourceA, probe.WetA, probe.A, source._spatializerA, prime, changed, pastEnd);
            WetChannel(text, "wetB", source._reverbSourceB, probe.WetB, probe.B, source._spatializerB, prime, changed, pastEnd);
            if (window == Window.Tail || window == Window.LateTail)
            {
                // At the onset these are already in EarlyProbe and Probe.
                Channel(text, "dryA", source.source1, !changed && !pastEnd);
                Channel(text, "dryB", source.source2, !changed && !pastEnd);
            }
            return text.ToString();
        }

        private void WetChannel(StringBuilder text, string label, AudioSource channel, AudioSource original,
            AudioClip donor, BaseSpatialAudioSource spatializer, bool prime, bool changed, bool pastEnd)
        {
            // Prewarm may leave a clip even when this particular donor was
            // empty. Never attribute that audio or a new pool occupant to it.
            string state = changed ? "changed" : donor == null ? "no-donor" :
                channel == null ? "missing" : channel != original ? "replaced" :
                channel.clip == null ? "no-clip" : channel.clip != donor ? "different-clip" :
                pastEnd ? "past-end" : "matched";
            bool matched = state == "matched";
            text.Append($" {label}=[state={state} ");
            if (prime) text.Append($"primed={matched && Prime(channel)} ");
            if (spatializer != null)
            {
                text.Append(Invariant($"reverb={spatializer.EnableReverb} directSound={spatializer.DirectSoundEnabled} spatialization={spatializer.EnableSpatialization} "));
                text.Append(Invariant($"sendDb={spatializer.ReverbSendDB:F1} earlyDb={spatializer.EarlyReflectionsSendDB:F1} reach={spatializer.ReverbReach:F3} "));
            }
            else text.Append("spatializer=missing ");
            AppendChannel(text, channel, !prime && matched);
            text.Append(']');
        }

        // Unity starts collecting output on demand. A first read after the pool
        // re-enables a channel can be all zeros even while the mixer is audible.
        // Discard that block before looking at any subsequent peak.
        internal bool Prime(AudioSource channel)
        {
            try
            {
                if (channel == null || channel.clip == null || !channel.isActiveAndEnabled) return false;
                channel.GetOutputData(_output, 0);
                return true;
            }
            catch (Exception error)
            {
                ForeignShotDiagnostics.Warn(error);
                return false;
            }
        }

        private static readonly string[] RouteParameters =
        {
            "MasterVolume", "WorldVolume", "InGame", "MainVolume", "GunsVolume",
            "OcclusionVolume"
        };

        private static void AppendRoute(StringBuilder text, SuperSource source)
        {
            try
            {
                text.Append(Invariant($" listenerVolume={AudioListener.volume:F3} listenerPaused={AudioListener.pause}"));
                AudioMixerGroup group = source.source1.outputAudioMixerGroup ?? source.source2.outputAudioMixerGroup;
                // Include a downstream game mixer when the shot mixer feeds one.
                for (int i = 0; i < 2 && group != null; i++)
                {
                    var mixer = group.audioMixer;
                    if (mixer == null) break;
                    text.Append($" route{i}=[mixer={Name(mixer)} input={Name(group)}");
                    // Unity logs an error for an unknown exposed parameter, even on GetFloat.
                    bool owned = HeadphoneMixerAsset.Owns(mixer);
                    if (owned || mixer.name == "MasterMixer")
                        foreach (string parameter in RouteParameters)
                            if (mixer.GetFloat(parameter, out float value))
                                text.Append(Invariant($" {parameter}={value:F2}"));
                    if (owned && mixer.GetFloat("GAL_PassiveVolume", out float passive))
                        text.Append(Invariant($" GAL_PassiveVolume={passive:F2}"));
                    text.Append(']');
                    group = mixer.outputAudioMixerGroup;
                }
            }
            catch (Exception error) { ForeignShotDiagnostics.Warn(error); }
        }

        // A null builder primes the history at scheduling. The front pair includes
        // the entire scene, so this cannot identify a particular shot in the mix.
        internal bool ListenerWindow(StringBuilder text, SuperSource source)
        {
            try
            {
                AudioListener listener = AudioRuntimeLookup.Listener;
                if (listener == null || !listener.isActiveAndEnabled)
                {
                    text?.Append(" listener=unavailable");
                    return false;
                }
                if (text != null)
                {
                    Vector3 pos = listener.transform.position;
                    text.Append(Invariant($" listener={listener.GetInstanceID()} listenerPos={pos.x:F2},{pos.y:F2},{pos.z:F2}"));
                    AppendEmitter(text, "A", source.source1, pos);
                    AppendEmitter(text, "B", source.source2, pos);
                }
                int channels = AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
                for (int i = 0; i < channels; i++)
                {
                    Array.Clear(_mix, 0, _mix.Length);
                    AudioListener.GetOutputData(_mix, i);
                    if (text != null) text.Append(Invariant($" mixPeak{i}={Peak(_mix):G5}"));
                }
                return true;
            }
            catch (Exception error)
            {
                ForeignShotDiagnostics.Warn(error);
                return false;
            }
        }

        private static void AppendEmitter(StringBuilder text, string label, AudioSource channel, Vector3 listener)
        {
            if (channel == null || channel.clip == null) return;
            Vector3 pos = channel.transform.position;
            text.Append(Invariant($" pos{label}={pos.x:F2},{pos.y:F2},{pos.z:F2} distance{label}={Vector3.Distance(pos, listener):F2}m"));
        }

        private static string State(Behaviour component) =>
            component == null ? "-" : component.enabled ? "on" : "off";

        private void Channel(StringBuilder text, string label, AudioSource channel, bool measure)
        {
            text.Append($" {label}=[");
            AppendChannel(text, channel, measure);
            text.Append(']');
        }

        private void AppendChannel(StringBuilder text, AudioSource channel, bool measure)
        {
            if (channel != null)
            {
                var clip = channel.clip;
                var group = channel.outputAudioMixerGroup;
                text.Append($"id={channel.GetInstanceID()} clip={Name(clip)} loadState={clip?.loadState} timeSamples={channel.timeSamples} clipSamples={clip?.samples} hz={clip?.frequency} isPlaying={channel.isPlaying} isVirtual={channel.isVirtual} loop={channel.loop} ");
                text.Append(Invariant($"volume={channel.volume:F6} pitch={channel.pitch:F4} mute={channel.mute} enabled={channel.enabled} active={channel.gameObject.activeInHierarchy} spatialBlend={channel.spatialBlend:F3} spatialize={channel.spatialize} "));
                text.Append(Invariant($"priority={channel.priority} range={channel.maxDistance:F2} mixer={Name(group?.audioMixer)} group={Name(group)}"));
                // Look directly. The binding's accessors populate its slot cache.
                var direct = channel.GetComponent<DirectLevelGainFilter>();
                text.Append(Invariant($" direct={State(direct)} gain={direct?.Gain:F4} pitched={State(channel.GetComponent<AutomaticPitchedGunshotFilter>())} capture={State(channel.GetComponent<AutomaticBeatCapture>())}"));
                if (measure && clip != null && clip.loadState == AudioDataLoadState.Loaded &&
                    channel.isActiveAndEnabled && channel.isPlaying && !channel.isVirtual)
                    AppendPeak(text, channel);
            }
        }

        private void AppendPeak(StringBuilder text, AudioSource channel)
        {
            try
            {
                // A short window on the source, upstream of the listener.
                // Never attach a filter or retain the audio in the log.
                Array.Clear(_output, 0, _output.Length);
                channel.GetOutputData(_output, 0);
                text.Append(Invariant($" peak0={Peak(_output):G5}"));
            }
            catch (Exception error)
            {
                text.Append(" peak0=unavailable");
                ForeignShotDiagnostics.Warn(error);
            }
        }

        internal static float Peak(float[] samples)
        {
            float peak = 0;
            for (int i = 0; i < samples.Length; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
            return peak;
        }
    }
}
