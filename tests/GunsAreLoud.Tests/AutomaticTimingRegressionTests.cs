using System;
using System.Collections.Generic;
using GunsAreLoud.Client.Audio;
using GunsAreLoud.Client.Runtime;
using NUnit.Framework;

namespace GunsAreLoud.Tests
{
    [TestFixture]
    internal class AutomaticTimingRegressionTests
    {
        [Test]
        public void RebindingRunningSourceKeepsCurrentShotAndFollowingBeat()
        {
            // 16 beats of 4800 frames; observation is 5 ms into the second beat.
            double current = AutomaticBeatTiming.CalculateCurrentBoundary(
                0.105, 5040, 76800, 48000, 1f);
            var timing = new AutomaticShotTiming();
            timing.Begin(current, 0.1f);
            Assert.That(current, Is.EqualTo(0.1).Within(0.000001));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.2).Within(0.000001));
            Assert.That(AutomaticBeatTiming.CalculateCurrentBoundary(
                1.6, 76800, 76800, 48000, 1f), Is.EqualTo(1.6).Within(0.000001));
        }

        [Test]
        public void ConstantPitchProducesOneStrictlySequentialBoundaryPerShot()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(10.0);

            Assert.That(timing.FirstBoundary, Is.EqualTo(10.0));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(10.1).Within(0.000001));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(10.2).Within(0.000001));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(10.3).Within(0.000001));
        }

        [Test]
        public void PitchChangePreservesElapsedPhaseAndChangesOnlyFutureInterval()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(20.0);
            double second = timing.Advance(0.1f);
            timing.ChangeInterval(20.15, 0.08f);
            double third = timing.Advance(0.08f);
            double fourth = timing.Advance(0.08f);

            Assert.That(second, Is.EqualTo(20.1).Within(0.000001));
            Assert.That(third, Is.EqualTo(20.19).Within(0.000001));
            Assert.That(fourth, Is.EqualTo(20.27).Within(0.000001));
        }

        [TestCase(1.100, 1.000, AutomaticShotScheduleResult.Scheduled)]
        [TestCase(1.000, 1.020, AutomaticShotScheduleResult.LateWithinTolerance)]
        [TestCase(1.000, 1.051, AutomaticShotScheduleResult.TooLate)]
        public void LatePolicySchedulesOnceOrDropsWithoutMovingToAnotherBoundary(
            double requested, double now, AutomaticShotScheduleResult expected)
        {
            Assert.That(
                AutomaticShotTiming.Classify(requested, now, 0.0, 0.05),
                Is.EqualTo(expected));
        }

        [Test]
        public void LateBudgetIsOneClockStepPlusAQuarterOfTheInterval()
        {
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(1024, 48000, 0.0923f),
                Is.EqualTo(0.021333 + 0.023075).Within(0.00001));
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(256, 48000, 0.0667f),
                Is.EqualTo(0.005333 + 0.016675).Within(0.00001),
                "A short buffer shortens only the clock's share: what the main thread " +
                "may be late by does not depend on the buffer.");
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(1024, 48000, 0.09f),
                Is.LessThan(0.045),
                "The 1.0.0 budget here was 87ms — most of a whole fire interval.");
        }

        [Test]
        public void TheLateToleranceControlScalesTheIntervalShareAndNeverTheClockStep()
        {
            double step = AutomaticShotTiming.ClockStepSeconds(1024, 48000);
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(1024, 48000, 0.08f, 2f),
                Is.EqualTo(step + 0.04).Within(0.00001));
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(1024, 48000, 0.08f, 0.25f),
                Is.EqualTo(step + 0.005).Within(0.00001));
            Assert.That(AutomaticShotTiming.ProvisionalLateTolerance(1024, 48000, 0.08f, 0f),
                Is.EqualTo(step).Within(0.00001),
                "No setting makes the clock finer than it is: a round reported on " +
                "time can find it a whole step past the round's place.");
        }

        // --- The audio clock as the main thread sees it ----------------------

        private const int Rate = 48000;
        private const double Lead = AutomaticBeatTimeline.MinimumSchedulingLeadSeconds;

        /// <summary>The game starts a local shot's source this long after the stamp: 0.64 m of sound.</summary>
        private const double SonicDelay = 0.0019;

        /// <summary>
        /// <c>AudioSettings.dspTime</c> read from the main thread: it stands
        /// still while a buffer is mixed and then jumps a whole buffer. Tests
        /// that move the clock continuously cannot see what that does.
        /// </summary>
        private sealed class SteppedClock
        {
            private readonly double _step;
            private readonly double _phase;

            internal SteppedClock(int bufferFrames, double phase)
            {
                _step = AutomaticShotTiming.ClockStepSeconds(bufferFrames, Rate);
                _phase = phase;
            }

            internal double Step => _step;

            internal double Read(double realTime) => Math.Floor((realTime - _phase) / _step) * _step;
        }

        private sealed class BurstResult
        {
            internal readonly List<AutomaticCopyPlacement> Placements = new List<AutomaticCopyPlacement>();
            internal readonly List<double> Starts = new List<double>();
            internal int Dropped, Collapsed;
            internal double WorstLate;
        }

        /// <summary>
        /// One burst as the timeline runs it: the first round where the game's
        /// source starts, every later one on the round clock.
        /// </summary>
        /// <param name="calls">When the game reports each round, in real time.</param>
        /// <param name="playOnGap">From the shot being stamped to its source being started.</param>
        private static BurstResult FireBurst(
            SteppedClock clock, int buffer, float reportedBeat, IReadOnlyList<double> calls,
            double playOnGap, float lateScale = 1f)
        {
            var result = new BurstResult();
            var timing = new AutomaticShotTiming();
            double previousStart = double.NegativeInfinity;
            for (int round = 0; round < calls.Count; round++)
            {
                double now;
                double boundary;
                float interval;
                if (round == 0)
                {
                    double stamp = clock.Read(calls[0]) + SonicDelay;
                    now = clock.Read(calls[0] + playOnGap);
                    boundary = AutomaticBeatTiming.CalculateStartedBoundary(stamp, now);
                    timing.Begin(boundary, reportedBeat);
                    interval = timing.ObserveRound(now, reportedBeat, clock.Step);
                }
                else
                {
                    now = clock.Read(calls[round]);
                    interval = timing.ObserveRound(now, reportedBeat, clock.Step);
                    boundary = timing.Advance(interval);
                }

                AutomaticCopyPlacement placement = timing.Place(
                    boundary, 0.0, now, Lead, buffer, Rate, interval, lateScale, previousStart);
                result.Placements.Add(placement);
                if (placement.Result == AutomaticShotScheduleResult.TooLate) { result.Dropped++; continue; }
                if (placement.Collapsed) { result.Collapsed++; continue; }
                Assert.That(placement.Start, Is.GreaterThanOrEqualTo(now + Lead - 1e-9),
                    "A copy cannot be started before the present plus the scheduling lead.");
                Assert.That(placement.LateSeconds, Is.LessThanOrEqualTo(
                    AutomaticShotTiming.ProvisionalLateTolerance(buffer, Rate, interval, lateScale) + 1e-9),
                    "No copy may be played further behind its round than the budget.");
                if (!double.IsNegativeInfinity(previousStart))
                    Assert.That(Math.Abs(placement.Start - previousStart),
                        Is.GreaterThanOrEqualTo(interval * 0.5 - 1e-9),
                        $"round {round} landed on top of the previous copy");
                result.WorstLate = Math.Max(result.WorstLate, placement.LateSeconds);
                result.Starts.Add(placement.Start);
                previousStart = placement.Start;
            }
            return result;
        }

        /// <summary>
        /// When the game reports each round of a burst: the frame in which the
        /// round falls due. A frame that stalls reports every round it held back,
        /// one after another.
        /// </summary>
        private static List<double> ReportTimes(
            Random random, double fireInterval, int rounds, double frameMin, double frameMax,
            double stallSeconds = 0.0, int stallEveryFrames = 0)
        {
            var calls = new List<double>();
            double time = 100.0 + random.NextDouble();
            calls.Add(time);
            double due = time + fireInterval;
            int frame = 0;
            while (calls.Count < rounds)
            {
                frame++;
                time += stallEveryFrames > 0 && frame % stallEveryFrames == 0
                    ? stallSeconds
                    : frameMin + random.NextDouble() * (frameMax - frameMin);
                while (due <= time && calls.Count < rounds)
                {
                    calls.Add(time);
                    due += fireInterval;
                }
            }
            return calls;
        }

        /// <summary>
        /// A first round without its copy is heard as a shot without the added
        /// low end. The game stamps a shot's start when it is fired and starts
        /// the source a millisecond or two later in the same frame. If the audio
        /// clock steps in between, the stamp is a whole buffer in the past:
        /// measured against the stamp the copy looks late by a buffer, although
        /// the source itself only starts with the next buffer and the copy
        /// starts right with it. At a 1024-sample buffer that is one first
        /// round in ten to fifteen, so the round is measured from where the
        /// source starts.
        /// </summary>
        [TestCase(256)]
        [TestCase(512)]
        [TestCase(1024)]
        [TestCase(2048)]
        public void TheFirstRoundOfABurstAlwaysGetsItsCopy(int buffer)
        {
            const float Beat = 0.0923f;
            double step = AutomaticShotTiming.ClockStepSeconds(buffer, Rate);
            int steppedBetween = 0;
            foreach (float scale in new[] { 0.25f, 1f, 4f })
                for (int phaseIndex = 0; phaseIndex < 256; phaseIndex++)
                    for (double gap = 0.0; gap <= 0.003001; gap += 0.00025)
                    {
                        var clock = new SteppedClock(buffer, step * phaseIndex / 256.0);
                        const double Fired = 100.0;
                        double stamp = clock.Read(Fired) + SonicDelay;
                        double now = clock.Read(Fired + gap);
                        if (now > stamp)
                        {
                            steppedBetween++;
                            Assert.That(now + Lead - stamp, Is.GreaterThan(step),
                                "The scenario must reproduce the defect: against the stamp " +
                                "this copy is more than a whole clock step late.");
                        }

                        BurstResult burst = FireBurst(clock, buffer, Beat, new[] { Fired }, gap, scale);

                        Assert.That(burst.Dropped + burst.Collapsed, Is.Zero,
                            $"phase {phaseIndex}/256, gap {gap * 1000:0.00} ms, tolerance {scale * 100:0}%");
                        Assert.That(burst.WorstLate, Is.LessThanOrEqualTo(Lead + 1e-9),
                            "The copy starts with the source, the scheduling lead at most behind it.");
                    }

            Assert.That(steppedBetween, Is.GreaterThan(0),
                "The sweep must include shots where the clock stepped before the source started.");
        }

        /// <summary>
        /// The same clock through a whole burst. A round reported on time can
        /// find the clock up to a step past its place; with the frame's own
        /// delay on top, a budget of one step dropped a few percent of the rounds
        /// of an ordinary burst, and far more on a shorter buffer.
        /// </summary>
        [Test]
        public void ABurstLosesNoCopyToTheClockStepOrToOrdinaryFrames(
            [Values(256, 512, 1024, 2048)] int buffer,
            [Values(650, 900)] int roundsPerMinute,
            [Values(0.0, 0.0017, -0.0017)] double beatError)
        {
            double fireInterval = 60.0 / roundsPerMinute;
            float beat = (float)(fireInterval + beatError);
            var random = new Random(buffer * 31 + roundsPerMinute);
            double step = AutomaticShotTiming.ClockStepSeconds(buffer, Rate);
            int rounds = 0, dropped = 0, collapsed = 0;
            for (int burstIndex = 0; burstIndex < 400; burstIndex++)
            {
                var clock = new SteppedClock(buffer, random.NextDouble() * step);
                // Frames of 4 to 14 ms: ten milliseconds of jitter, no stall.
                List<double> calls = ReportTimes(random, fireInterval, 40, 0.004, 0.014);
                BurstResult burst = FireBurst(clock, buffer, beat, calls, random.NextDouble() * 0.003);
                rounds += calls.Count;
                dropped += burst.Dropped;
                collapsed += burst.Collapsed;
            }

            // A clock on the game's own beat, or behind a weapon that fires faster,
            // loses nothing. One that runs ahead of the weapon is put right by the
            // copy that shows it; before that copy comes, the clock's step can
            // carry a round past the budget once in several thousand.
            Assert.That(dropped, Is.LessThanOrEqualTo(beatError < 0.0 ? rounds / 4000 : 0),
                $"{dropped} of {rounds} rounds lost their copy without a stall.");
            Assert.That(collapsed, Is.Zero);
        }

        /// <summary>
        /// A stalling main thread hands the timeline several rounds at once, all
        /// of them already in the past. None of them may be played behind its own
        /// place by more than the budget, and none may be stacked onto another
        /// copy's start.
        /// </summary>
        [Test]
        public void AStallingFrameNeverReleasesItsHeldBackCopiesAsAVolley(
            [Values(256, 1024, 2048)] int buffer,
            [Values(0.05, 0.12, 0.25)] double stallSeconds)
        {
            const float Beat = 0.09f;
            var random = new Random(buffer + (int)(stallSeconds * 1000));
            double step = AutomaticShotTiming.ClockStepSeconds(buffer, Rate);
            int rounds = 0, played = 0, dropped = 0, collapsed = 0;
            for (int burstIndex = 0; burstIndex < 200; burstIndex++)
            {
                var clock = new SteppedClock(buffer, random.NextDouble() * step);
                List<double> calls = ReportTimes(random, Beat, 60, 0.006, 0.012, stallSeconds, 40);
                // FireBurst itself asserts that no played copy is behind its place by
                // more than the budget or within half an interval of the previous one.
                BurstResult burst = FireBurst(clock, buffer, Beat, calls, 0.001);
                rounds += calls.Count;
                played += burst.Starts.Count;
                dropped += burst.Dropped;
                collapsed += burst.Collapsed;
            }

            Assert.That(played + dropped + collapsed, Is.EqualTo(rounds));
            Assert.That(played, Is.GreaterThan(rounds / 3),
                "Fire must still be heard through a stall: dropping the round that " +
                "cannot be placed moves the clock to the present, so the next one fits.");
            if (stallSeconds > AutomaticShotTiming.ProvisionalLateTolerance(buffer, Rate, Beat) + Beat)
                Assert.That(dropped + collapsed, Is.GreaterThan(0),
                    "A stall longer than a round and its budget must cost the rounds it held back.");
            TestContext.WriteLine($"rounds={rounds} played={played} dropped={dropped} collapsed={collapsed}");
        }

        /// <summary>
        /// The interval the game reports is not exactly the one it fires on: the
        /// error is a millisecond or two per round and always the same sign. Free
        /// running, the clock falls further behind every round until every copy is
        /// past the late budget, and the added low end goes silent a couple of
        /// seconds into a held burst. A clock that is behind has to be moved, and
        /// moving it must not cost the burst its rounds.
        /// </summary>
        [TestCase(0.0017)]   // as measured in the range: ~10 ms per six rounds
        [TestCase(-0.0017)]  // and the same the other way
        public void AClockThatDriftsFromTheRealFireRateIsMovedWithoutLosingRounds(
            double driftPerRound)
        {
            const float ReportedBeat = 0.09f;
            const int Buffer = 1024;
            double realInterval = ReportedBeat + driftPerRound;
            double step = AutomaticShotTiming.ClockStepSeconds(Buffer, Rate);
            var timing = new AutomaticShotTiming();
            double now = 500.0;
            timing.Begin(now, ReportedBeat);

            int played = 0, dropped = 0;
            double previousStart = double.NegativeInfinity, worstLate = 0.0;
            for (int round = 0; round < 200; round++)
            {
                now += realInterval;
                // The reported beat throughout: the clock is not allowed to learn
                // the real pace here, only to be corrected.
                AutomaticCopyPlacement placement = timing.Place(
                    timing.Advance(ReportedBeat), 0.0, now, Lead, Buffer, Rate, ReportedBeat, 1f, previousStart);
                if (!placement.Plays) { dropped++; continue; }
                played++;
                previousStart = placement.Start;
                worstLate = Math.Max(worstLate, placement.LateSeconds);
            }

            Assert.That(dropped, Is.Zero,
                "A clock that is merely running behind is put right by the copy that shows it.");
            Assert.That(played, Is.EqualTo(200));
            Assert.That(worstLate, Is.LessThanOrEqualTo(step + Math.Abs(driftPerRound) + 1e-9),
                "Once a copy is more than a clock step behind, the clock follows it: " +
                "the lag never builds up towards the budget.");
        }

        [Test]
        public void ACopyMoreThanAClockStepBehindTakesTheClockWithItAndOneWithinAStepDoesNot()
        {
            const int Buffer = 1024;
            double step = AutomaticShotTiming.ClockStepSeconds(Buffer, Rate);

            var within = new AutomaticShotTiming();
            within.Begin(10.0, 0.09f);
            AutomaticCopyPlacement late = within.Place(
                within.Advance(0.09f), 0.0, 10.09 + step - Lead - 0.001, Lead, Buffer, Rate, 0.09f, 1f, 10.0);
            Assert.That(late.Result, Is.EqualTo(AutomaticShotScheduleResult.LateWithinTolerance));
            Assert.That(within.Advance(0.09f), Is.EqualTo(10.18).Within(0.000001),
                "Up to one step behind says nothing about the clock: it stays where it is.");

            var beyond = new AutomaticShotTiming();
            beyond.Begin(10.0, 0.09f);
            AutomaticCopyPlacement later = beyond.Place(
                beyond.Advance(0.09f), 0.0, 10.09 + step + 0.005, Lead, Buffer, Rate, 0.09f, 1f, 10.0);
            Assert.That(later.Plays, Is.True);
            Assert.That(later.Start, Is.EqualTo(10.09 + step + 0.005 + Lead).Within(0.000001));
            Assert.That(beyond.Advance(0.09f), Is.EqualTo(later.Start + 0.09).Within(0.000001),
                "Further behind than a step, the next round follows this copy by an interval.");
        }

        [Test]
        public void ARoundBroughtBackFromTooFarAheadCannotStackOntoThePreviousCopy()
        {
            const int Buffer = 1024;
            var timing = new AutomaticShotTiming();
            timing.Begin(10.0, 0.09f);
            double early = AutomaticShotTiming.ProvisionalEarlyTolerance(Buffer, Rate, 0.09f);

            // Two rounds reported at the same instant, both far ahead of the
            // clock: the first is brought back to the edge of the early budget,
            // the second would be brought back onto the very same start.
            AutomaticCopyPlacement first = timing.Place(
                10.5, 0.0, 10.0, Lead, Buffer, Rate, 0.09f, 1f, double.NegativeInfinity);
            Assert.That(first.Result, Is.EqualTo(AutomaticShotScheduleResult.TooEarly));
            Assert.That(first.Start, Is.EqualTo(10.0 + Lead + early).Within(0.000001));

            AutomaticCopyPlacement second = timing.Place(
                timing.Advance(0.09f), 0.0, 10.0, Lead, Buffer, Rate, 0.09f, 1f, first.Start);
            Assert.That(second.Collapsed, Is.True);
            Assert.That(second.Plays, Is.False);
        }

        /// <summary>
        /// What one tester heard as a shot two seconds after a long burst. The
        /// clock ran on the recording's beat, 97.2 ms, while the rifle fired every
        /// 77.2 ms: each copy was placed 20 ms further ahead of its round than the
        /// last, and after 98 rounds the final copy — a whole report, attack
        /// included — was still queued 1.97 s out. The log showed exactly that
        /// lead. Nothing corrected it, because only a late copy moved the clock.
        /// </summary>
        [TestCase(0.0972, 0.0772, 98)]   // the reported rifle, as logged
        [TestCase(0.0518, 0.0456, 120)]  // a machine pistol, ~6 ms per round
        [TestCase(0.0930, 0.0850, 100)]  // a machine gun, ~8 ms per round
        [TestCase(0.0900, 0.0900, 200)]  // a weapon whose beat is right
        [TestCase(0.0900, 0.0883, 200)]  // the small drift the late budget already handles
        public void AWeaponFiringFasterThanItsBeatNeverQueuesACopyAfterTheBurst(
            double reportedBeat, double realInterval, int rounds)
        {
            const int Buffer = 1024, Rate = 48000;
            const double MinimumLead = 0.004;
            double bufferSeconds = Buffer / (double)Rate;
            var jitter = new Random(1234);
            double Observed(double shotTime) =>
                // The main thread hears of a round up to a frame later, and reads
                // an audio clock that only moves a buffer at a time.
                Math.Floor((shotTime + jitter.NextDouble() * 0.017) / bufferSeconds) * bufferSeconds;

            double unfixedLead = 0.0;
            {
                var unfixed = new AutomaticShotTiming();
                double first = Observed(100.0);
                unfixed.Begin(first, (float)reportedBeat);
                double boundary = first;
                for (int round = 1; round < rounds; round++)
                    boundary = unfixed.Advance((float)reportedBeat);
                unfixedLead = boundary - Observed(100.0 + (rounds - 1) * realInterval);
            }

            var timing = new AutomaticShotTiming();
            double worstLead = double.NegativeInfinity, lastStart = 0.0, lastRound = 0.0;
            double worstUnevenness = 0.0, previousStart = double.NaN;
            int played = 0, early = 0;
            for (int round = 0; round < rounds; round++)
            {
                double shotTime = 100.0 + round * realInterval;
                double now = Observed(shotTime);
                float interval;
                double boundary;
                if (round == 0)
                {
                    timing.Begin(now, (float)reportedBeat);
                    interval = timing.ObserveRound(now, (float)reportedBeat, bufferSeconds);
                    boundary = now;
                }
                else
                {
                    interval = timing.ObserveRound(now, (float)reportedBeat, bufferSeconds);
                    boundary = timing.Advance(interval);
                }

                AutomaticCopyPlacement placement = timing.Place(
                    boundary, 0.0, now, MinimumLead, Buffer, Rate, interval, 1f,
                    double.IsNaN(previousStart) ? double.NegativeInfinity : previousStart);
                if (!placement.Plays)
                {
                    previousStart = double.NaN;
                    continue;
                }
                if (placement.Result == AutomaticShotScheduleResult.TooEarly) early++;

                double start = placement.Start;
                worstLead = Math.Max(worstLead, start - now);
                played++;
                if (round >= AutomaticShotTiming.MinimumObservedRounds * 2 && !double.IsNaN(previousStart))
                    worstUnevenness = Math.Max(worstUnevenness, Math.Abs(start - previousStart - realInterval));
                previousStart = start;
                lastStart = start;
                lastRound = now;
            }

            if (realInterval < reportedBeat * 0.95)
                Assert.That(unfixedLead, Is.GreaterThan(0.5),
                    "The scenario must reproduce the bug: on the reported beat alone the " +
                    "last copy is queued far beyond the burst.");
            double budget = AutomaticShotTiming.ProvisionalEarlyTolerance(Buffer, Rate, (float)reportedBeat);
            Assert.That(worstLead, Is.LessThanOrEqualTo(budget + MinimumLead + 1e-9),
                $"No copy may be placed further ahead of its round than the early budget; worst {worstLead * 1000:0.0} ms.");
            Assert.That(lastStart - lastRound, Is.LessThanOrEqualTo(budget + MinimumLead + 1e-9),
                "The last round's copy must start with the last round, not after the burst.");
            Assert.That(played, Is.GreaterThanOrEqualTo(rounds * 0.95),
                "Keeping copies on time must not cost the burst its rounds.");
            TestContext.WriteLine($"played={played}/{rounds} early={early} worstLead={worstLead * 1000:0.0}ms " +
                $"unevenness={worstUnevenness * 1000:0.0}ms unfixedLead={unfixedLead * 1000:0}ms");
            Assert.That(worstUnevenness, Is.LessThanOrEqualTo(bufferSeconds + 1e-9),
                "Once the burst's pace is known the copies follow it: no two land further " +
                "from the weapon's own spacing than one audio buffer.");
        }

        [Test]
        public void ObservedPaceIgnoresJitterAndAGapBetweenBursts()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(0.0, 0.09f);
            float interval = 0f;
            for (int round = 0; round <= AutomaticShotTiming.MinimumObservedRounds; round++)
                interval = timing.ObserveRound(round * 0.09 + (round % 2 == 0 ? 0.0 : 0.012), 0.09f, 0.0213);
            Assert.That(interval, Is.EqualTo(0.09f), "Frame jitter alone is not a different pace.");
            Assert.That(timing.FollowsObservedPace, Is.False);

            for (int round = 0; round <= AutomaticShotTiming.MinimumObservedRounds; round++)
                interval = timing.ObserveRound(10.0 + round * 0.072, 0.09f, 0.0213);
            Assert.That(interval, Is.EqualTo(0.072f).Within(0.0005f),
                "A burst that fires a fifth faster than its beat is followed at its own pace…");
            Assert.That(timing.FollowsObservedPace, Is.True);

            Assert.That(timing.ObserveRound(20.0, 0.09f, 0.0213), Is.EqualTo(0.09f),
                "…and a pause of several beats starts the measurement over.");
            Assert.That(timing.FollowsObservedPace, Is.False);
        }

        [TestCase(1.000, 1.000, AutomaticShotScheduleResult.Scheduled)]
        [TestCase(1.040, 1.000, AutomaticShotScheduleResult.Scheduled)]
        [TestCase(1.060, 1.000, AutomaticShotScheduleResult.TooEarly)]
        public void EarlyPolicyOnlyTriggersBeyondItsBudget(
            double requested, double now, AutomaticShotScheduleResult expected)
        {
            Assert.That(
                AutomaticShotTiming.Classify(requested, now, 0.0, 0.05, 0.05),
                Is.EqualTo(expected));
        }

        [Test]
        public void EarlyBudgetIsABufferAndAQuarterIntervalButNeverHalfAnInterval()
        {
            Assert.That(AutomaticShotTiming.ProvisionalEarlyTolerance(1024, 48000, 0.0972f),
                Is.EqualTo(0.02133 + 0.0243).Within(0.0001));
            Assert.That(AutomaticShotTiming.ProvisionalEarlyTolerance(1024, 48000, 0.05f),
                Is.EqualTo(0.025).Within(0.00001),
                "On a fast weapon half the interval binds, so a copy never sits nearer the next round than its own.");
        }

        [Test]
        public void RebasingPutsTheNextRoundBackOnTheGridWithoutReplayingTheBacklog()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(10.0, 0.09f);
            timing.Advance(0.09f);

            timing.Rebase(12.5, 0.09f);

            Assert.That(timing.Advance(0.09f), Is.EqualTo(12.59).Within(0.000001),
                "The next boundary is one interval after the present…");
            Assert.That(timing.Advance(0.09f), Is.EqualTo(12.68).Within(0.000001),
                "…and the grid continues from there, with nothing owed.");
        }

        [Test]
        public void OriginalBandKeepsExactSourceBoundaryWhileScheduledVoiceGetsLead()
        {
            Assert.That(AutomaticShotTiming.ResolveStart(10.0, 10.002, 0.004, false),
                Is.EqualTo(10.0));
            Assert.That(AutomaticShotTiming.ResolveStart(10.0, 10.002, 0.004, true),
                Is.EqualTo(10.006).Within(0.000001));
        }

        [Test]
        public void HitchDropsBacklogAndNextRealShotResumesAtFutureLoopPhase()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(0.0, 0.1f);
            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.1).Within(0.000001));
            timing.CatchUp(0.5, 0.1f);

            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.6).Within(0.000001));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.7).Within(0.000001));
        }

        [Test]
        public void PitchChangeAtBoundaryReplacesEntirePendingInterval()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(20.0, 0.1f);
            timing.ChangeInterval(20.0, 0.08f);
            Assert.That(timing.Advance(0.08f), Is.EqualTo(20.08).Within(0.000001));
        }

        [Test]
        public void LatePitchObservationCatchesUpOldPhaseBeforeChangingRemainder()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(0.0, 0.1f);
            timing.ChangeInterval(0.25, 0.08f);
            Assert.That(timing.Advance(0.08f), Is.EqualTo(0.1).Within(0.000001));
            Assert.That(timing.Advance(0.08f), Is.EqualTo(0.29).Within(0.000001));
        }

        [Test]
        public void UnchangedPitchAfterBoundaryDoesNotConsumePendingRealShot()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(0.0, 0.1f);
            // Integration components suppress this unchanged update.
            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.1).Within(0.000001));
            Assert.That(timing.Advance(0.1f), Is.EqualTo(0.2).Within(0.000001));
        }

        [Test]
        public void GenuinePitchChangeAfterBoundaryPreservesCurrentShotThenFuturePhase()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(0.0, 0.1f);
            timing.ChangeInterval(0.105, 0.08f);
            Assert.That(timing.Advance(0.08f), Is.EqualTo(0.1).Within(0.000001));
            Assert.That(timing.Advance(0.08f), Is.EqualTo(0.181).Within(0.000001));
        }

        [TestCase(true, 1, 1, false)]
        [TestCase(false, 1, 1, true)]
        [TestCase(true, 1, 2, true)]
        public void RouteTransitionRebindsOnlyForMissingOrChangedRoute(
            bool active, int previous, int selected, bool expected)
        {
            Assert.That(AutomaticRouteTransition.ShouldRebind(active, previous, selected),
                Is.EqualTo(expected));
        }

        [Test]
        public void BurstRoutingIsSharedButPerShotTailFlagsAreIndependent()
        {
            var routing = new AutomaticBurstRouting();
            var first = new AutomaticShotContext(routing) { FullReportScheduled = true };
            var second = new AutomaticShotContext(routing);

            Assert.That(first.Routing, Is.SameAs(second.Routing));
            Assert.That(first.ShouldPlayReleaseCopy, Is.False);
            Assert.That(second.ShouldPlayReleaseCopy, Is.True);
        }

        [Test]
        public void NewBurstRestartsAtItsOwnFirstBoundary()
        {
            var timing = new AutomaticShotTiming();
            timing.Begin(3.0);
            timing.Advance(0.1f);
            timing.Begin(8.0, 0.12f);

            Assert.That(timing.FirstBoundary, Is.EqualTo(8.0));
            Assert.That(timing.Advance(0.12f), Is.EqualTo(8.12).Within(0.000001));
        }
    }
}
