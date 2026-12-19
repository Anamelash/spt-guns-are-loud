using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using GunsAreLoud.Client.Patches;
using GunsAreLoud.Client.Runtime;
using HarmonyLib;
using NUnit.Framework;
using Trace = GunsAreLoud.Client.Runtime.ForeignShotDiagnostics;
using Window = GunsAreLoud.Client.Runtime.ForeignShotDiagnostics.Window;

namespace GunsAreLoud.Tests
{
    [TestFixture, NonParallelizable]
    public sealed class ForeignShotDiagnosticsTests
    {
        private string _path;

        [SetUp]
        public void Start()
        {
            _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log");
            DetailedDiagnostics.Start(_path);
        }

        [TearDown]
        public void Stop()
        {
            Assert.That(DetailedDiagnostics.Shutdown(2000), Is.True);
            if (File.Exists(_path)) File.Delete(_path);
        }

        private string ReadLog()
        {
            Assert.That(DetailedDiagnostics.Shutdown(2000), Is.True);
            return File.ReadAllText(_path);
        }

        private static Trace.Shot NewShot()
        {
            Assert.That(DetailedDiagnostics.TryBeginToken(DiagnosticEventKind.ForeignShot, out var token), Is.True);
            return new Trace.Shot { Token = token, Kind = DiagnosticEventKind.ForeignShot };
        }

        [Test]
        public void NoTrackingUntilEnabledAndNoOutstandingProbesAcrossF12Changes()
        {
            Assert.That(Trace.Active, Is.Null);
            Assert.That(DetailedDiagnostics.TryBeginToken(DiagnosticEventKind.ForeignShot, out _), Is.False);
            Assert.That(File.Exists(_path), Is.False);
            DetailedDiagnostics.SetEnabled(true);
            Trace first = Trace.Active;
            var shot = NewShot();
            first.Track(new Trace.Voice(), new Trace.Probe(new Trace.Part { Shot = shot }, null, null, null), 1);
            Assert.That(first.Pending, Is.EqualTo(1));
            DetailedDiagnostics.SetEnabled(false);
            Assert.That(Trace.Active, Is.Null);
            DetailedDiagnostics.SetEnabled(true);
            Assert.That(Trace.Active, Is.Not.SameAs(first));
            Assert.That(Trace.Active.Pending, Is.Zero);
            Assert.That(DetailedDiagnostics.IsActive(shot.Token), Is.False);
            shot.Log("stale");
            NewShot().Log("new-session");
            string log = ReadLog();
            Assert.That(log, Does.Not.Contain("stale").And.Contain("new-session"));
            Assert.That(Trace.Active, Is.Null);
        }

        [Test]
        public void BusyDistantFireCannotConsumeNearbyOrLocalReservations()
        {
            DetailedDiagnostics.SetEnabled(true);
            for (int i = 0; i < 6; i++)
                Assert.That(DetailedDiagnostics.TryBeginToken(DiagnosticEventKind.ForeignDistantShot, out _), Is.True);
            Assert.That(DetailedDiagnostics.TryBeginToken(DiagnosticEventKind.ForeignDistantShot, out _), Is.False);
            var shot = NewShot();
            for (int i = 1; i < 36; i++) NewShot();
            Assert.That(DetailedDiagnostics.TryBeginToken(DiagnosticEventKind.ForeignShot, out _), Is.False);
            Assert.That(DetailedDiagnostics.TryBeginLocalShot(out var local), Is.True);
            Assert.That(local.Id, Is.Not.EqualTo(shot.Token.Id));
            shot.Log("phase=late-tail");
            Assert.That(ReadLog(), Does.Contain($"event=ForeignShot shot={shot.Token.Id} phase=late-tail"));
        }

        [Test]
        public void BurstGateAllowsSeveralReservationsInTheSameFrame()
        {
            var gate = new DiagnosticBurstGate(2);
            Assert.That(gate.TryAcquire(0), Is.True);
            Assert.That(gate.TryAcquire(0), Is.True);
            Assert.That(gate.TryAcquire(Stopwatch.Frequency - 1), Is.False);
            Assert.That(gate.TryAcquire(Stopwatch.Frequency), Is.True);
            gate.Reset();
            Assert.That(gate.TryAcquire(Stopwatch.Frequency), Is.True);
        }

        [Test]
        public void QueueFollowsSampleIdentityAndReleaseCancelsOnlyItsOwnUnplayedTail()
        {
            DetailedDiagnostics.SetEnabled(true);
            Trace trace = Trace.Active;
            var queue = new SuperBetterAudioQueue();
            var body = new SuperAudioSample(null, null, 1, 10.1, 0);
            var tail = new SuperAudioSample(null, null, 1, 10.23, 12);
            var scope = trace.Push(false);
            var shot = scope.Shot = NewShot();
            queue._samples.Enqueue(body);
            trace.Enqueued(queue, body, 10);
            queue._samples.Enqueue(tail);
            trace.Enqueued(queue, tail, 10);
            Assert.That(scope.Enqueued, Is.EqualTo(2));
            Trace.Part part = trace.Take(queue._samples.Dequeue());
            Assert.That(part.Shot, Is.SameAs(shot));
            Assert.That(part.Start, Is.EqualTo(10.1));
            Assert.That(trace.Take(body), Is.Null);
            trace.ReleaseQueue(queue, 10.15);
            Assert.That(trace.Take(tail), Is.Null);
            Assert.That(queue._samples.Peek(), Is.SameAs(tail), "Diagnostics must never drain the game queue.");
            var local = trace.Push(false);
            local.Local = true;
            trace.Enqueued(queue, tail, 11);
            Assert.That(trace.Take(tail).Local, Is.True);
            trace.End(null, local, null);
            trace.Enqueued(queue, body, 11.1);
            Assert.That(trace.Take(body).Shot, Is.SameAs(shot), "Restore the outer scope.");
            string log = ReadLog();
            Assert.That(log, Does.Contain("phase=Enqueue").And.Contain("part=2 status=released-before-play"));
            Assert.That(log, Does.Not.Contain("part=1 status=released").And.Not.Contain("event=Warning"));
        }

        [Test]
        public void SourceAndListenerWindowsReportAbsolutePeaksWithoutClippingOrChangingSamples()
        {
            var samples = new float[1024];
            Assert.That(ForeignShotSnapshot.Peak(samples), Is.Zero);
            samples[0] = 0.8f;
            samples[1023] = -1.2f;
            Assert.That(ForeignShotSnapshot.Peak(samples), Is.EqualTo(1.2f));
            Assert.That(samples[1023], Is.EqualTo(-1.2f));
        }

        [Test]
        public void ShortRoundHasOneEarlyWindowBeforeTheFollowingCut()
        {
            var part = new Trace.Part { Start = 10, ScheduledAt = 9.95, End = 10.0375 };
            Assert.That(part.TakeEarlyWindow(10.02), Is.False);
            Assert.That(part.TakeEarlyWindow(10.03), Is.True);
            Assert.That(part.TakeEarlyWindow(10.032), Is.False);
        }

        [Test]
        public void EarlyWindowWaitsForLateCallsAndSkipsMissedOrEndedRounds()
        {
            var late = new Trace.Part { Start = 10, ScheduledAt = 10.02 };
            Assert.That(late.TakeEarlyWindow(10.04), Is.False);
            Assert.That(late.TakeEarlyWindow(10.05), Is.True);
            var ended = new Trace.Part { Start = 10, End = 10.0375 };
            Assert.That(ended.TakeEarlyWindow(10.04), Is.False);
            var missed = new Trace.Part { Start = 10 };
            Assert.That(missed.TakeEarlyWindow(10.075), Is.False);
        }

        [Test]
        public void ReverbWindowsFollowDspStartOncePerStage()
        {
            var part = new Trace.Part { Start = 10, ScheduledAt = 9.95 };
            Assert.That(part.TakeWindow(9.98), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(10.032), Is.EqualTo(Window.Early));
            Assert.That(part.TakeWindow(10.052), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(10.081), Is.EqualTo(Window.Main));
            Assert.That(part.TakeWindow(10.190), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(10.213), Is.EqualTo(Window.Tail));
            Assert.That(part.TakeWindow(10.213), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(10.507), Is.EqualTo(Window.LateTail));
            Assert.That(part.TakeWindow(10.600), Is.EqualTo(Window.Done));
            Assert.That(part.TailProbes, Is.EqualTo(2));
        }

        [Test]
        public void UpdatedCutMovesTailBeforeEndOrCancelsItWhenTooLate()
        {
            var part = new Trace.Part { Start = 3 };
            Assert.That(part.TakeWindow(3.08), Is.EqualTo(Window.Main));
            part.End = 3.16;
            Assert.That(part.TakeWindow(3.12), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(3.14), Is.EqualTo(Window.Tail));
            Assert.That(part.TakeWindow(3.15), Is.EqualTo(Window.Done));
            var clipped = new Trace.Part { Start = 3, End = 3.07 };
            Assert.That(clipped.TakeWindow(3.036), Is.EqualTo(Window.Early));
            Assert.That(clipped.TakeWindow(3.08), Is.EqualTo(Window.Main), "Preserve the pastEnd observation");
            Assert.That(clipped.TakeWindow(3.12), Is.EqualTo(Window.Done));
        }

        [Test]
        public void DelayedFramesNeverDuplicateASignalBlock()
        {
            var part = new Trace.Part { Start = 3 };
            Assert.That(part.TakeWindow(3.245), Is.EqualTo(Window.Main));
            Assert.That(part.TakeWindow(3.245), Is.EqualTo(Window.Wait));
            Assert.That(part.TakeWindow(3.510), Is.EqualTo(Window.LateTail));
            Assert.That(part.TailProbes, Is.EqualTo(1));
            var skipped = new Trace.Part { Start = 3 };
            Assert.That(skipped.TakeWindow(3.086), Is.EqualTo(Window.Main));
            Assert.That(skipped.TakeWindow(3.58), Is.EqualTo(Window.LateTail));
            Assert.That(skipped.TakeWindow(3.58), Is.EqualTo(Window.Done));
        }

        [TestCase("stopped")]
        [TestCase("released")]
        [TestCase("replaced")]
        public void ReturningToPoolAfterMainProbeCancelsOnlyTheRemainingTail(string reason)
        {
            DetailedDiagnostics.SetEnabled(true);
            Trace trace = Trace.Active;
            var voice = new Trace.Voice();
            var part = new Trace.Part { Shot = NewShot(), Label = "part=1" };
            trace.Track(voice, new Trace.Probe(part, null, null, null), 1);
            Assert.That(part.TakeWindow(1.09), Is.EqualTo(Window.Main));
            Assert.That(part.TakeWindow(1.21), Is.EqualTo(Window.Tail));
            trace.Close(voice, reason, 1.33);
            Assert.That(trace.Pending, Is.Zero);
            trace.Tick(1.52);
            Assert.That(ReadLog(), Does.Contain($"part=1 status={reason} beforeProbe=False")
                .And.Contain("tailProbes=1").And.Not.Contain("phase=Reverb"));
        }

        [Test]
        public void ProbesFollowDspStartAndNeverReadAReplacementEvenWithIdenticalClips()
        {
            DetailedDiagnostics.SetEnabled(true);
            Trace trace = Trace.Active;
            var voice = new Trace.Voice();
            var first = new Trace.Part { Shot = NewShot(), Label = "part=1" };
            var second = new Trace.Part { Shot = NewShot(), Label = "part=2" };
            trace.Track(voice, new Trace.Probe(first, null, null, null), 8);
            trace.Tick(8.074);
            Assert.That(trace.Pending, Is.EqualTo(1));
            trace.Close(voice, "replaced", 8.074);
            trace.Track(voice, new Trace.Probe(second, null, null, null), 8.1);
            trace.Tick(8.12);
            Assert.That(trace.Pending, Is.EqualTo(1));
            trace.Tick(8.18);
            Assert.That(trace.Pending, Is.Zero);
            trace.Close(voice, "released", 8.3);
            string log = ReadLog();
            Assert.That(log, Does.Contain("part=1 status=replaced beforeProbe=True"));
            Assert.That(log, Does.Not.Contain("phase=Probe part=1"));
            Assert.That(log, Does.Contain("phase=Probe part=2 status=destroyed"));
            Assert.That(log, Does.Contain("part=2 status=released beforeProbe=False"));
        }

        [Test]
        public void NamesStayOnOneLogLine()
        {
            Assert.That(ForeignShotSnapshot.Safe("bot\"\nshot=7\r"), Is.EqualTo("bot' shot=7 "));
        }

        [Test]
        public void ObservationPatchesResolveToInstalledGameMethods()
        {
            var patches = typeof(ForeignFirePatch).Assembly.GetTypes()
                .Where(type => type.Namespace == typeof(ForeignFirePatch).Namespace &&
                    type.Name.StartsWith("Foreign") && type.GetCustomAttribute<HarmonyPatch>() != null);
            int checkedMethods = 0;
            foreach (Type patch in patches)
            {
                var info = patch.GetCustomAttribute<HarmonyPatch>().info;
                if (info.declaringType == null || info.methodName == null) continue;
                MethodInfo original = AccessTools.DeclaredMethod(info.declaringType, info.methodName, info.argumentTypes);
                Assert.That(original, Is.Not.Null, patch.Name);
                foreach (var hook in patch.GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
                foreach (var parameter in hook.GetParameters().Where(p => !p.Name.StartsWith("__")))
                    Assert.That(original.GetParameters().Any(p => p.Name == parameter.Name &&
                        p.ParameterType == parameter.ParameterType), Is.True, patch.Name + "." + parameter.Name);
                checkedMethods++;
            }
            Assert.That(checkedMethods, Is.GreaterThanOrEqualTo(10));
        }
    }
}
