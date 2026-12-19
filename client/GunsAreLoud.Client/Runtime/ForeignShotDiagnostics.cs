using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Audio.ReverbSubsystem;
using EFT;
using EFT.InventoryLogic;
using GunsAreLoud.Client.Audio;
using GunsAreLoud.Client.Patches;
using UnityEngine;
using UnityEngine.Audio;
using static System.FormattableString;

namespace GunsAreLoud.Client.Runtime
{
    // All observations run on the game thread. Weak keys follow the lifetime of
    // pooled objects. Only pending DSP checks (at most 64) keep a source alive.
    internal sealed class ForeignShotDiagnostics
    {
        internal static ForeignShotDiagnostics Active { get; private set; }

        internal static void SetEnabled(bool enabled)
        {
            enabled &= DetailedDiagnostics.Enabled;
            if (enabled == (Active != null)) return;
            Active = enabled ? new ForeignShotDiagnostics() : null;
            HeadphoneNativePlugin.SetReductionProbe(enabled);
        }

        private static readonly HarmonyLib.AccessTools.FieldRef<WeaponSoundPlayer, bool> Firing =
            EftAudioFields.Resolve<WeaponSoundPlayer, bool>("_isFiring");
        private static readonly HarmonyLib.AccessTools.FieldRef<WeaponSoundPlayer, AudioMixerGroup> Group =
            EftAudioFields.Resolve<WeaponSoundPlayer, AudioMixerGroup>("_currentMixerGroup");

        internal sealed class Shot
        {
            internal DiagnosticShotToken Token;
            internal DiagnosticEventKind Kind;
            internal int PlayerId;
            internal int Parts;
            internal void Log(string text) => DetailedDiagnostics.Commit(Token, Kind, text);
        }

        internal sealed class Scope
        {
            internal Scope Previous;
            internal Shot Shot;
            internal bool Stop;
            internal bool Local;
            internal int Enqueued;
            internal int Direct;
        }

        internal enum Window { Wait, Scheduled, Early, Main, Tail, LateTail, Done }

        internal sealed class Part
        {
            internal Shot Shot;
            internal string Label;
            internal double Start;
            internal double ScheduledAt;
            internal double End;
            internal bool Scheduled;
            internal int SourceId;
            internal bool? Armed;
            internal bool Local;
            private bool _earlyTaken;
            internal bool MainTaken { get; private set; }
            internal int TailProbes { get; private set; }
            private double _lastProbe;

            // A following round can end the current one before the 75 ms check.
            // Skip a missed window instead of reporting the same frame twice.
            internal bool TakeEarlyWindow(double now)
            {
                if (_earlyTaken || now < Math.Max(Start, ScheduledAt) + 0.025 ||
                    now >= Start + 0.075 || (End > 0 && now >= End)) return false;
                _earlyTaken = true;
                return true;
            }

            // The first tail window falls inside SEB's release during bursts.
            // The second catches longer reports. Respect newly scheduled cuts
            // and never replay missed windows from the same DSP block.
            internal Window TakeWindow(double now)
            {
                if (!MainTaken)
                {
                    if (now < Start + 0.075)
                        return TakeEarlyWindow(now) ? Window.Early : Window.Wait;
                    MainTaken = true;
                    _lastProbe = now;
                    return Window.Main;
                }

                if (End > 0 && now >= End) return Window.Done;
                bool late = TailProbes != 0 || _lastProbe >= Start + 0.175 || now >= Start + 0.500;
                double due = Start + (late ? 0.500 : 0.200);
                if (End > 0) due = Math.Min(due, End - 0.025);
                if (due < _lastProbe + 0.025) return Window.Done;
                if (now < due) return Window.Wait;
                _lastProbe = now;
                TailProbes++;
                return late ? Window.LateTail : Window.Tail;
            }

            internal void Log(string phase, string text) => Shot?.Log($"phase={phase} {Label} {text}");
        }

        internal sealed class Voice
        {
            internal Part Current;
            internal bool? PreviousLocal;
            internal double LastLocal = double.NaN;
        }

        private readonly ConditionalWeakTable<WeaponSoundPlayer, Shot> _loops = new ConditionalWeakTable<WeaponSoundPlayer, Shot>();
        private readonly ConditionalWeakTable<SuperBetterAudioQueue, Shot> _queues = new ConditionalWeakTable<SuperBetterAudioQueue, Shot>();
        private readonly ConditionalWeakTable<SuperAudioSample, Part> _samples = new ConditionalWeakTable<SuperAudioSample, Part>();
        private readonly ConditionalWeakTable<BetterSource, Voice> _voices = new ConditionalWeakTable<BetterSource, Voice>();
        internal readonly ForeignShotSnapshot Snapshot = new ForeignShotSnapshot();
        private readonly List<Probe> _pending = new List<Probe>(64);
        private Scope _scope;
        private Part _playing;
        private double _lastLocal = double.NaN;

        private static int QueueId(SuperBetterAudioQueue queue) =>
            queue == null ? 0 : RuntimeHelpers.GetHashCode(queue);

        private static string IsFiring(WeaponSoundPlayer player) =>
            Firing == null ? "unknown" : Firing(player).ToString();

        internal Scope Push(bool stop)
        {
            _scope = new Scope { Previous = _scope, Stop = stop };
            return _scope;
        }

        internal Scope Begin(WeaponSoundPlayer player, bool stop, bool multi = false,
            bool malfunction = false, bool burst = false)
        {
            var scope = Push(stop);
            try
            {
                var bridge = ShotDescriptorFactory.PlayerBridge(player);
                var shooter = bridge?.iPlayer;
                if (shooter == null) return scope;
                scope.Local = shooter.IsYourPlayer;
                if (scope.Local)
                {
                    if (!stop) _lastLocal = AudioSettings.dspTime;
                    return scope;
                }

                _loops.TryGetValue(player, out Shot loop);
                if (stop)
                {
                    scope.Shot = loop;
                    _loops.Remove(player);
                    return scope;
                }

                bool continuing = Firing != null && Firing(player);
                if (!continuing) _loops.Remove(player);
                float distance = player.Distance;
                var kind = distance <= 30f ? DiagnosticEventKind.ForeignShot : DiagnosticEventKind.ForeignDistantShot;
                if (!DetailedDiagnostics.TryBeginToken(kind, out DiagnosticShotToken token)) return scope;
                var shot = new Shot { Token = token, Kind = kind, PlayerId = shooter.Id };
                scope.Shot = shot;
                if (!continuing || loop == null) _loops.Add(player, shot);

                SoundBank bank = multi ? (player.IsSilenced ? player.DoubletSilenced : player.Doublet) :
                    (player.IsSilenced ? player.BodySilenced : player.Body);
                var queue = EftAudioFields.Queue(player);
                var route = HeadphoneRouteRuntime.Instance?.Status;
                shot.Log(Invariant($"phase=FireBullet frame={Time.frameCount} dsp={AudioSettings.dspTime:F6} player={shooter.Id} name=\"{ForeignShotSnapshot.Safe(shooter.Profile?.Nickname)}\" ai={shooter.IsAI} weapon={(bridge.Weapon as Weapon)?.TemplateId} distance={distance:F2}m env={bridge.Environment} ") +
                    $"bank={ForeignShotSnapshot.Name(bank)} silenced={player.IsSilenced} auto={player.IsAutoWeapon} trigger={bridge.isWeaponTriggerPressed} malfunction={malfunction} burst2={burst} firing={IsFiring(player)} loopShot={(continuing ? loop?.Token.Id : null)} " +
                    Invariant($"queue={QueueId(queue)} localAgoMs={(AudioSettings.dspTime - _lastLocal) * 1000:F1} headset={route?.Effective}/{route?.ProfileId} reductionDb={HeadphoneNativePlugin.ReductionDb()}"));
            }
            catch (Exception error) { Warn(error); }
            return scope;
        }

        internal void End(WeaponSoundPlayer player, Scope scope, Exception exception)
        {
            if (scope == null || scope != _scope) return;
            _scope = scope.Previous;
            if (scope.Shot == null) return;
            try
            {
                var queue = EftAudioFields.Queue(player);
                var group = Group == null ? null : Group(player);
                string phase = scope.Stop ? "StopFiringLoop" : "FireResult";
                scope.Shot.Log($"phase={phase} enqueued={scope.Enqueued} direct={scope.Direct} firing={IsFiring(player)} group={ForeignShotSnapshot.Name(group)} queue={QueueId(queue)} error={exception?.GetType().Name ?? "-"} " +
                    Snapshot.Queue(scope.Shot.PlayerId, queue));
                // Automatic fire may only rebalance an existing body. No new
                // sample or PlayScheduled callback is expected for those rounds.
                if (!scope.Stop && scope.Enqueued == 0 && scope.Direct == 0 &&
                    queue?.AudioSources != null && Firing != null && Firing(player))
                    ObserveLoop(scope.Shot, queue);
            }
            catch (Exception error) { Warn(error); }
        }

        private void ObserveLoop(Shot shot, SuperBetterAudioQueue queue)
        {
            foreach (var slot in queue.AudioSources)
            {
                if (!(slot is SuperSource source) || source == null || !source.Loop ||
                    !_voices.TryGetValue(source, out Voice voice) || voice.Current == null) continue;
                var body = voice.Current;
                if (body.Shot.PlayerId != shot.PlayerId) continue;
                double now = AudioSettings.dspTime;
                shot.Log(Invariant($"phase=Loop bodyShot={body.Shot.Token.Id} {body.Label} source={body.SourceId} ageMs={(now - body.Start) * 1000:F1} ") +
                    Snapshot.Playback(shot.PlayerId, source, now >= body.Start));
            }
        }

        internal void Enqueued(SuperBetterAudioQueue queue, SuperAudioSample sample, double now)
        {
            try
            {
                _samples.Remove(sample);
                if (_scope?.Local == true)
                {
                    _samples.Add(sample, new Part { Local = true });
                    return;
                }
                Shot shot = _scope?.Shot;
                if (shot == null) return;
                _scope.Enqueued++;
                _queues.Remove(queue);
                _queues.Add(queue, shot);
                var part = new Part
                {
                    Shot = shot, Start = sample.Start, End = sample.End,
                    Label = $"queue={QueueId(queue)} part={++shot.Parts}"
                };
                _samples.Add(sample, part);
                part.Log("Enqueue", Invariant($"stop={_scope.Stop} depth={queue._samples.Count} dsp={now:F6} start={sample.Start:F6} end={sample.End:F6} ") +
                    Invariant($"a={ForeignShotSnapshot.Name(sample.Clip1)} b={ForeignShotSnapshot.Name(sample.Clip2)} balance={sample.Balance:F4} volume={sample.Volume:F4} pitch={sample.Pitch:F4}"));
            }
            catch (Exception error) { Warn(error); }
        }

        internal Part Take(SuperAudioSample sample)
        {
            if (!_samples.TryGetValue(sample, out Part part)) return null;
            _samples.Remove(sample);
            return part;
        }

        internal Part BeginPlay(SuperAudioSample sample, SuperSource source)
        {
            var previous = _playing;
            Part part = _playing = Take(sample);
            if (part == null) return previous;
            try
            {
                if (part.Shot != null)
                {
                    part.Armed = GalSourceBinding.Find(source)?.Armed;
                    part.Log("PlayOn", Invariant($"source={source.GetInstanceID()} dsp={AudioSettings.dspTime:F6} pitch={sample.Pitch:F4}"));
                }
            }
            catch (Exception error) { Warn(error); }
            return previous;
        }

        internal void EndPlay(Part previous, Exception error)
        {
            Part part = _playing;
            _playing = previous;
            if (part?.Shot != null && (!part.Scheduled || error != null))
                part.Log("PlayOnEnd", $"scheduled={part.Scheduled} error={error?.GetType().Name ?? "-"}");
        }

        internal void Scheduled(SuperSource source, double time)
        {
            try
            {
                Part part = _playing;
                if (part == null && _scope?.Shot != null)
                {
                    Shot shot = _scope.Shot;
                    _scope.Direct++;
                    part = new Part { Shot = shot, Start = time, Label = $"queue=0 part={++shot.Parts}" };
                }
                bool local = part?.Local ?? (_scope?.Local == true);
                if (!_voices.TryGetValue(source, out Voice voice))
                {
                    if (part == null && !local) return;
                    _voices.Add(source, voice = new Voice());
                }
                double now = AudioSettings.dspTime;
                Close(voice, "replaced", now);
                bool? previousLocal = voice.PreviousLocal;
                voice.PreviousLocal = local;
                if (local) voice.LastLocal = now;
                if (part?.Shot == null) return;
                part.SourceId = source.GetInstanceID();
                part.ScheduledAt = now;
                var probe = new Probe(part, source, source.source1.clip, source.source2.clip);
                Track(voice, probe, time);
                bool primedA = Snapshot.Prime(source.source1);
                bool primedB = Snapshot.Prime(source.source2);
                bool primedMix = Snapshot.ListenerWindow(null, source);
                part.Log("PlayScheduled", Invariant($"source={part.SourceId} frame={Time.frameCount} dsp={now:F6} start={time:F6} leadMs={(time - now) * 1000:F1} ") +
                    $"primedA={primedA} primedB={primedB} primedMix={primedMix} reverbSource={source is ReverbSuperSource} " +
                    Invariant($"armedBefore={part.Armed?.ToString() ?? "-"} previousLocal={previousLocal?.ToString() ?? "unknown"} sourceLocalAgoMs={(now - voice.LastLocal) * 1000:F1} ") +
                    Snapshot.Playback(part.Shot.PlayerId, source, false));
                if (source is ReverbSuperSource reverb)
                    part.Log("Reverb", Snapshot.Reverb(reverb, probe, now, Window.Scheduled, false));
            }
            catch (Exception error) { Warn(error); }
        }

        internal void Cut(SuperSource source, double end)
        {
            try
            {
                if (!_voices.TryGetValue(source, out Voice voice) || voice.Current == null) return;
                Part part = voice.Current;
                part.End = end;
                part.Log("SetScheduledEndTime", Invariant($"source={source.GetInstanceID()} dsp={AudioSettings.dspTime:F6} end={end:F6} durationMs={(end - part.Start) * 1000:F1}"));
            }
            catch (Exception error) { Warn(error); }
        }

        internal void EndSource(BetterSource source, string reason)
        {
            try
            {
                if (_voices.TryGetValue(source, out Voice voice) && voice.Current != null)
                    Close(voice, reason, AudioSettings.dspTime);
            }
            catch (Exception error) { Warn(error); }
        }

        internal void Close(Voice voice, string reason, double now)
        {
            Part part = voice.Current;
            if (part == null) return;
            voice.Current = null;
            bool pending = false;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Part != part) continue;
                _pending.RemoveAt(i);
                pending = !part.MainTaken;
            }
            part.Log("SourceEnd", Invariant($"status={reason} beforeProbe={pending} source={part.SourceId} ageMs={(now - part.Start) * 1000:F1} tailProbes={part.TailProbes}"));
        }

        internal void ReleaseQueue(SuperBetterAudioQueue queue, double now)
        {
            try
            {
                if (_queues.TryGetValue(queue, out Shot shot))
                {
                    _queues.Remove(queue);
                    shot.Log(Invariant($"phase=ReleaseQueue queue={QueueId(queue)} pending={queue._samples.Count} dsp={now:F6}"));
                }
                foreach (var sample in queue._samples)
                {
                    if (!_samples.TryGetValue(sample, out Part part)) continue;
                    _samples.Remove(sample);
                    part.Log("Dropped", "status=released-before-play");
                }
            }
            catch (Exception error) { Warn(error); }
        }

        internal readonly struct Probe
        {
            internal readonly Part Part;
            internal readonly SuperSource Source;
            internal readonly AudioClip A, B;
            internal readonly AudioSource WetA, WetB;

            internal Probe(Part part, SuperSource source, AudioClip a, AudioClip b)
            {
                Part = part;
                Source = source;
                A = a;
                B = b;
                var reverb = source as ReverbSuperSource;
                WetA = reverb?._reverbSourceA;
                WetB = reverb?._reverbSourceB;
            }
        }

        internal void Track(Voice voice, Probe probe, double time)
        {
            Part part = probe.Part;
            part.Scheduled = true;
            voice.Current = part;
            part.Start = time;
            if (_pending.Count < 64) _pending.Add(probe);
            else part.Log("Probe", "status=capacity");
        }

        internal int Pending => _pending.Count;

        internal void Tick()
        {
            if (_pending.Count != 0) Tick(AudioSettings.dspTime);
        }

        internal void Tick(double now)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                Probe probe = _pending[i];
                Part part = probe.Part;
                Window window = part.TakeWindow(now);
                if (window == Window.Wait) continue;
                bool keep = false;
                try
                {
                    if (window == Window.Done || !DetailedDiagnostics.IsActive(part.Shot.Token)) continue;
                    SuperSource source = probe.Source;
                    if (ReferenceEquals(source, null) || source == null)
                    {
                        keep = window == Window.Early;
                        if (window == Window.Main) part.Log("Probe", "status=destroyed");
                        continue;
                    }
                    keep = window == Window.Early;
                    keep |= Measure(probe, now, window);
                }
                catch (Exception error) { Warn(error); }
                finally { if (!keep) _pending.RemoveAt(i); }
            }
        }

        // Keep native AudioSource reads out of the scheduler. Only a live,
        // unchanged reverb source needs to remain pending after the main probe.
        private bool Measure(Probe probe, double now, Window window)
        {
            SuperSource source = probe.Source;
            Part part = probe.Part;
            bool changed = source.source1.clip != probe.A || source.source2.clip != probe.B;
            if (window == Window.Early || window == Window.Main)
            {
                string pastEnd = part.End > 0 ? (now >= part.End).ToString() : "unknown";
                part.Log(window == Window.Early ? "EarlyProbe" : "Probe", Invariant($"source={source.GetInstanceID()} frame={Time.frameCount} dsp={now:F6} ageMs={(now - part.Start) * 1000:F1} sinceCallMs={(now - part.ScheduledAt) * 1000:F1} pastEnd={pastEnd} changed={changed} ") +
                    Snapshot.Playback(part.Shot.PlayerId, source, !changed));
            }
            if (!(source is ReverbSuperSource reverb)) return false;
            part.Log("Reverb", Snapshot.Reverb(reverb, probe, now, window, changed));
            return !changed && window != Window.LateTail && (part.End <= 0 || now < part.End);
        }

        internal static void Warn(Exception error)
        {
            if (DetailedDiagnostics.TryBegin(DiagnosticEventKind.Warning, out DiagnosticReservation reservation))
                DetailedDiagnostics.Commit(reservation, $"Foreign shot observation failed: {error.GetType().Name} {error.Message}");
        }
    }
}
