using System;
using GunsAreLoud.Client.Runtime;
using UnityEngine;

namespace GunsAreLoud.Client.Audio
{
    internal static class AutomaticRouteTransition
    {
        internal static bool ShouldRebind(bool active, int previousRoute, int selectedRoute)
        {
            return !active || previousRoute != selectedRoute;
        }
    }

    internal enum AutomaticShotScheduleResult
    {
        Scheduled,
        LateWithinTolerance,
        TooLate,
        TooEarly
    }

    /// <summary>
    /// Pure rolling automatic-fire clock. Interval changes affect only the next
    /// unplayed interval; elapsed boundaries are never recalculated.
    /// </summary>
    internal sealed class AutomaticShotTiming
    {
        private double _lastBoundary;
        private double _nextBoundary;
        private float _interval;
        private double _followingBoundary = double.NaN;
        private bool _started;

        internal void Begin(double firstBoundary, float interval = 0.1f)
        {
            _lastBoundary = firstBoundary;
            _interval = Math.Max(0.001f, interval);
            _nextBoundary = firstBoundary + _interval;
            _followingBoundary = double.NaN;
            _started = true;
            _observedFrom = double.NaN;
            _observedRounds = 0;
        }

        internal double FirstBoundary => _lastBoundary;

        private double _observedFrom = double.NaN;
        private double _observedLast;
        private int _observedRounds;

        /// <summary>Rounds a burst must have fired before its own pace is trusted.</summary>
        internal const int MinimumObservedRounds = 8;

        /// <summary>
        /// The smallest difference from the reported interval the clock follows,
        /// as a share of it. Anything finer is left to the late and early budgets.
        /// </summary>
        internal const double ObservedIntervalFloor = 0.01;

        /// <summary>
        /// True once the clock runs on the pace the burst is actually firing at
        /// rather than the interval the game reports.
        /// </summary>
        internal bool FollowsObservedPace { get; private set; }

        /// <summary>
        /// Notes that a round was fired now and returns the interval the clock
        /// should run on for the rest of the burst.
        /// <para>
        /// The reported interval is the beat of the weapon's looping recording,
        /// corrected by a pitch the game clamps to a few percent. The rounds come
        /// at the weapon's own fire rate, which can be a fifth faster than that
        /// beat. A clock on the beat then falls behind by the difference every
        /// round; each copy is placed later than the last, and a long burst ends
        /// with its final copies still queued seconds ahead — heard as a shot
        /// after the trigger was released. The average over the burst is immune
        /// to frame jitter in a way a single interval is not.
        /// </para>
        /// </summary>
        /// <param name="clockResolutionSeconds">How coarsely <paramref name="now"/>
        /// moves — the audio buffer. Two of them over the rounds observed is how
        /// far the average can be off by timing alone, so a smaller difference is
        /// not trusted yet; a real one of a millisecond is followed within a few
        /// dozen rounds, a real one of twenty within the first eight.</param>
        internal float ObserveRound(double now, float reportedBeatSeconds, double clockResolutionSeconds)
        {
            float reported = Math.Max(0.001f, reportedBeatSeconds);
            // A gap of several beats is a new burst on the same timeline, not a
            // slow round: start measuring again rather than average across it.
            if (double.IsNaN(_observedFrom) || now < _observedLast ||
                now - _observedLast > reported * 3.0)
            {
                _observedFrom = now;
                _observedLast = now;
                _observedRounds = 0;
                FollowsObservedPace = false;
                return reported;
            }

            _observedLast = now;
            _observedRounds++;
            FollowsObservedPace = false;
            if (_observedRounds < MinimumObservedRounds) return reported;
            double observed = (now - _observedFrom) / _observedRounds;
            double noise = Math.Max(reported * ObservedIntervalFloor,
                2.0 * Math.Max(0.0, clockResolutionSeconds) / _observedRounds);
            if (observed < reported * 0.5 || observed > reported * 2.0 ||
                Math.Abs(observed - reported) <= noise)
                return reported;
            FollowsObservedPace = true;
            return (float)observed;
        }

        internal double Advance(float currentBeatSeconds)
        {
            if (!_started)
            {
                throw new InvalidOperationException("The automatic shot clock has not started.");
            }

            _interval = Math.Max(0.001f, currentBeatSeconds);
            _lastBoundary = _nextBoundary;
            _nextBoundary = double.IsNaN(_followingBoundary)
                ? _lastBoundary + _interval : _followingBoundary;
            _followingBoundary = double.NaN;
            return _lastBoundary;
        }

        internal void ChangeInterval(double changeTime, float newBeatSeconds)
        {
            if (!_started) return;
            float nextInterval = Math.Max(0.001f, newBeatSeconds);
            if (changeTime <= _lastBoundary)
            {
                _nextBoundary = _lastBoundary + nextInterval;
            }
            else if (changeTime <= _nextBoundary)
            {
                double remainingPhase = (_nextBoundary - changeTime) / _interval;
                _nextBoundary = changeTime + remainingPhase * nextInterval;
            }
            else
            {
                double elapsedPhase = (changeTime - _nextBoundary) / _interval;
                double fractionalPhase = elapsedPhase - Math.Floor(elapsedPhase);
                _followingBoundary = changeTime + (1.0 - fractionalPhase) * nextInterval;
            }
            _interval = nextInterval;
        }

        /// <summary>
        /// Puts the clock back on the present after a copy had to be dropped.
        /// <para>
        /// The rolling clock free-runs on the interval the game reports, and that
        /// interval is not exactly the one the game fires on: the error is a
        /// millisecond or two per round, always the same sign, and it accumulates.
        /// <see cref="CatchUp"/> cannot correct it — it only walks a clock whose
        /// next boundary is already in the past, and a clock that is merely
        /// running fast always has its next boundary in the future. So the lag
        /// grew round by round until every copy of a held burst was past the late
        /// budget and dropped, and the added low end fell silent a couple of
        /// seconds into the burst.
        /// </para>
        /// Re-anchoring here costs the one copy that was already being dropped and
        /// puts the next round back on time.
        /// </summary>
        internal void Rebase(double now, float beatSeconds)
        {
            if (!_started) return;
            _interval = Math.Max(0.001f, beatSeconds);
            _followingBoundary = double.NaN;
            _lastBoundary = now;
            _nextBoundary = now + _interval;
        }

        internal void CatchUp(double now, float beatSeconds)
        {
            if (!_started) return;
            _interval = Math.Max(0.001f, beatSeconds);
            _followingBoundary = double.NaN;
            CatchUpPast(now);
        }

        private void CatchUpPast(double time)
        {
            if (_nextBoundary > time) return;
            double elapsed = time - _nextBoundary;
            long steps = (long)Math.Floor(elapsed / _interval) + 1L;
            _lastBoundary = _nextBoundary + (steps - 1L) * _interval;
            _nextBoundary += steps * _interval;
            while (_nextBoundary <= time + 1e-7)
            {
                _lastBoundary = _nextBoundary;
                _nextBoundary += _interval;
            }
        }

        internal static AutomaticShotScheduleResult Classify(
            double requestedStart,
            double now,
            double minimumLeadSeconds,
            double lateToleranceSeconds,
            double earlyToleranceSeconds = double.PositiveInfinity)
        {
            double lateness = now + Math.Max(0.0, minimumLeadSeconds) - requestedStart;
            if (lateness <= 0.0)
            {
                return -lateness > Math.Max(0.0, earlyToleranceSeconds)
                    ? AutomaticShotScheduleResult.TooEarly
                    : AutomaticShotScheduleResult.Scheduled;
            }

            return lateness <= Math.Max(0.0, lateToleranceSeconds)
                ? AutomaticShotScheduleResult.LateWithinTolerance
                : AutomaticShotScheduleResult.TooLate;
        }

        /// <summary>
        /// How much of one fire interval a copy may still be late by, when the
        /// F12 control is unavailable. Also the shipped default of that control.
        /// </summary>
        internal const double LateToleranceIntervalFraction = 0.25;

        /// <summary>
        /// One step of the audio clock as the main thread reads it: the clock
        /// moves a whole buffer at a time.
        /// </summary>
        internal static double ClockStepSeconds(int dspBufferFrames, int sampleRate)
        {
            return Math.Max(1, dspBufferFrames) / (double)Math.Max(8000, sampleRate);
        }

        /// <summary>
        /// How late a copy may be and still be worth playing: one step of the
        /// audio clock plus this share of the fire interval.
        /// <para>
        /// The two terms answer for different things. The main thread learns of
        /// a round when the game reports it and reads a clock that moves a buffer
        /// at a time, so a round reported exactly on time can already find the
        /// clock up to one step past the round's place. That much is how the
        /// clock works, not a delay. The share of the interval is what the main
        /// thread itself may be late by — frame time, a short stall — before the
        /// copy would be heard as a hit of its own.
        /// </para>
        /// <para>
        /// A copy that cannot be placed inside this window is dropped and the
        /// clock is moved to the present instead, so the rounds a stall held
        /// back are never replayed as a volley.
        /// </para>
        /// </summary>
        /// <param name="scale">The F12 control, as a fraction of the interval
        /// share. The clock step is not scaled: no setting can make the clock
        /// finer than it is.</param>
        internal static double ProvisionalLateTolerance(
            int dspBufferFrames, int sampleRate, float beatSeconds, float scale = 1f)
        {
            double intervalShare =
                Math.Max(0.001f, beatSeconds) * LateToleranceIntervalFraction;
            return ClockStepSeconds(dspBufferFrames, sampleRate) + intervalShare * Math.Max(0f, scale);
        }

        /// <summary>
        /// How far behind its place a copy may start with the clock left where
        /// it is: one clock step, but never more than half the fire interval.
        /// <para>
        /// Up to a step behind is what the clock's own coarseness produces, so
        /// it says nothing about the clock. Past that the main thread is behind
        /// the clock, and the clock follows the copy. The half-interval limit
        /// keeps the next round, placed on an unmoved clock, from landing nearer
        /// to this copy than to its own place when the buffer is long and the
        /// weapon fast.
        /// </para>
        /// </summary>
        internal static double ClockFollowThreshold(int dspBufferFrames, int sampleRate, float beatSeconds)
        {
            return Math.Min(ClockStepSeconds(dspBufferFrames, sampleRate), Math.Max(0.001f, beatSeconds) * 0.5);
        }

        /// <summary>
        /// How far ahead of its own round a copy may be placed and still count as
        /// on time: one audio buffer plus a quarter of the fire interval, but
        /// never more than half of it.
        /// <para>
        /// The main thread reads an audio clock that moves a buffer at a time, so
        /// a clock on the right pace can look up to a buffer early. Anything past
        /// that is a clock running slower than the weapon, and left alone it only
        /// grows. A copy beyond this budget is pulled back to its edge and the
        /// clock with it — the round is real, so unlike a late copy it is not lost.
        /// </para>
        /// </summary>
        internal static double ProvisionalEarlyTolerance(
            int dspBufferFrames, int sampleRate, float beatSeconds)
        {
            double bufferSeconds = ClockStepSeconds(dspBufferFrames, sampleRate);
            double interval = Math.Max(0.001f, beatSeconds);
            return Math.Min(bufferSeconds + interval * LateToleranceIntervalFraction, interval * 0.5);
        }

        internal static double ResolveStart(
            double requestedStart, double now, double minimumLeadSeconds, bool requiresSchedulingLead)
        {
            return requiresSchedulingLead
                ? Math.Max(requestedStart, now + Math.Max(0.0, minimumLeadSeconds))
                : requestedStart;
        }

        /// <summary>
        /// True when a copy that was moved off its own place — a late one
        /// clamped forward to the present, a too-early one brought back to the
        /// edge of its budget — lands on a start the previous copy already
        /// occupies. Only moved copies can collapse: one on its own boundary
        /// keeps its place on the timeline even when the interval is short.
        /// </summary>
        internal static bool CollapsesOntoPreviousStart(
            double resolvedStart,
            bool moved,
            double previousStart,
            float beatSeconds)
        {
            if (!moved || double.IsNegativeInfinity(previousStart))
            {
                return false;
            }

            return Math.Abs(resolvedStart - previousStart) < Math.Max(0.001f, beatSeconds) * 0.5;
        }

        /// <summary>
        /// Decides where one round's copy goes, and moves the clock where the
        /// round shows it to be wrong.
        /// <list type="bullet">
        /// <item>On its place or ahead of it within the early budget: played
        /// there.</item>
        /// <item>Further ahead: brought back to the edge of that budget, and the
        /// clock with it.</item>
        /// <item>Behind its place within the late budget: played at once. Up to
        /// <see cref="ClockFollowThreshold"/> behind says nothing about the clock,
        /// which stays. More than that is the main thread running behind the
        /// clock, and the next round will most likely follow this one by an
        /// interval, so the clock follows the copy.</item>
        /// <item>Later than the late budget: dropped, and the clock is moved to
        /// the present.</item>
        /// <item>Moved onto the previous copy's start: dropped as a stack.</item>
        /// </list>
        /// </summary>
        /// <param name="boundary">The round's place on the clock.</param>
        /// <param name="onsetSeconds">How far into its place the copy's own
        /// attack is meant to start.</param>
        /// <param name="previousStart">Where the previous copy of the burst was
        /// started; negative infinity when there is none.</param>
        internal AutomaticCopyPlacement Place(
            double boundary,
            double onsetSeconds,
            double now,
            double minimumLeadSeconds,
            int dspBufferFrames,
            int sampleRate,
            float clockInterval,
            float lateToleranceScale,
            double previousStart)
        {
            double requestedStart = boundary + onsetSeconds;
            double earlyTolerance = ProvisionalEarlyTolerance(dspBufferFrames, sampleRate, clockInterval);
            AutomaticShotScheduleResult result = Classify(
                requestedStart,
                now,
                minimumLeadSeconds,
                ProvisionalLateTolerance(dspBufferFrames, sampleRate, clockInterval, lateToleranceScale),
                earlyTolerance);
            double lateness = Math.Max(0.0, now + Math.Max(0.0, minimumLeadSeconds) - requestedStart);
            if (result == AutomaticShotScheduleResult.TooLate)
            {
                // The clock moves to the present rather than keeping the missed
                // boundary, so the copies a stall held back are never released
                // together behind the rounds they belong to.
                Rebase(now, clockInterval);
                return new AutomaticCopyPlacement(result, false, double.NaN, lateness, 0.0, requestedStart - now);
            }

            double earlyBy = 0.0;
            if (result == AutomaticShotScheduleResult.TooEarly)
            {
                // The clock is behind the weapon. Pull this round back to the edge
                // of the budget — never leave it at a boundary that may lie seconds
                // ahead, after the trigger has been released. The edge rather than
                // the present: one reading of the audio clock is a step coarse, and
                // anchoring on it would put the next round behind its place.
                earlyBy = requestedStart - now;
                requestedStart = now + Math.Max(0.0, minimumLeadSeconds) + earlyTolerance;
                Rebase(requestedStart - onsetSeconds, clockInterval);
            }

            double start = ResolveStart(requestedStart, now, minimumLeadSeconds, true);
            double lateBy = Math.Max(0.0, start - requestedStart);
            bool moved = lateBy > 1e-9 || result == AutomaticShotScheduleResult.TooEarly;
            // A main-thread stall delivers several rounds in one frame. Each is
            // moved to the same earliest start, and the copies would sound as one
            // stack instead of a burst. Keep the first.
            if (CollapsesOntoPreviousStart(start, moved, previousStart, clockInterval))
            {
                CatchUp(now, clockInterval);
                return new AutomaticCopyPlacement(result, true, start, lateBy, earlyBy, requestedStart - now);
            }

            if (lateBy > ClockFollowThreshold(dspBufferFrames, sampleRate, clockInterval))
                Rebase(start - onsetSeconds, clockInterval);
            return new AutomaticCopyPlacement(result, false, start, lateBy, earlyBy, requestedStart - now);
        }
    }

    /// <summary>What the round clock decided for one round's copy.</summary>
    internal readonly struct AutomaticCopyPlacement
    {
        internal readonly AutomaticShotScheduleResult Result;

        /// <summary>The copy was moved onto the previous copy's start and is not played.</summary>
        internal readonly bool Collapsed;

        /// <summary>Where the copy starts; not a number for a dropped one.</summary>
        internal readonly double Start;

        /// <summary>How far behind its place the copy starts, or would have started.</summary>
        internal readonly double LateSeconds;

        /// <summary>How far ahead of the present the copy's place was before it was brought back.</summary>
        internal readonly double EarlySeconds;

        /// <summary>From the present to the place the copy was asked for; negative when that place has passed.</summary>
        internal readonly double LeadSeconds;

        internal bool Plays => Result != AutomaticShotScheduleResult.TooLate && !Collapsed;

        internal AutomaticCopyPlacement(
            AutomaticShotScheduleResult result, bool collapsed, double start,
            double lateSeconds, double earlySeconds, double leadSeconds)
        {
            Result = result;
            Collapsed = collapsed;
            Start = start;
            LateSeconds = lateSeconds;
            EarlySeconds = earlySeconds;
            LeadSeconds = leadSeconds;
        }
    }
}
