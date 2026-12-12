///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

using com.espertech.esper.compat.timers;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Tests the internal clock service on the real system timer and in real time, so that the test
    /// also shows how real wake-ups differ from the resolution asked for.
    /// <para />
    /// A clock is judged by its pace over many callbacks: it is never ahead of one callback per
    /// resolution, and after a delay it catches up. Both rules allow for the tick granularity measured
    /// in the same run. Single intervals are reported but not asserted, and no result depends on a
    /// callback arriving within a fixed sleep.
    /// </summary>
    [TestFixture]
    public class TestTimerServiceImpl
    {
        private const long GranularityResolution = 10;
        private const long SlowResolution = 100;
        private const int PollMillis = 5;
        private const double LimitMillis = 30000;

        private readonly List<Clock> _clocks = new List<Clock>();
        private SystemTimerFactory _timerFactory;

        // Real tick granularity in milliseconds; zero until it has been measured.
        private double _granularity;

        [OneTimeSetUp]
        public void MeasureGranularity()
        {
            // One factory for all clocks: each factory holds a system multimedia timer.
            _timerFactory = new SystemTimerFactory();
            _granularity = 0;

            var clock = CreateClock(GranularityResolution);
            clock.Start();
            WaitUntil(
                () => clock.Callback.Count >= 100,
                () => Describe(clock, "at least 100 callbacks, to measure the granularity"));
            clock.Stop();

            var median = Median(Intervals(clock.Callback.GetTimestamps()));
            _granularity = Math.Max(GranularityResolution, median);
        }

        [TearDown]
        public void StopClocks()
        {
            foreach (var clock in _clocks)
            {
                clock.Service.StopInternalClock(false);
            }

            _clocks.Clear();
        }

        [OneTimeTearDown]
        public void StopRemainingClocks()
        {
            StopClocks();
        }

        [Test]
        public void TestClocking()
        {
            var clock = CreateClock(SlowResolution);
            Assert.That(clock.Callback.Count, Is.Zero, "callbacks before the clock was started");

            clock.Start();
            try
            {
                WaitUntilKeepingPace(clock, 20);
            }
            finally
            {
                Report(clock);
            }

            Assert.That(Intervals(clock.Callback.GetTimestamps()).Length, Is.GreaterThanOrEqualTo(19));
        }

        [Test]
        public void TenMillisecondClockShowsRealTickIntervals()
        {
            var clock = CreateClock(GranularityResolution);

            clock.Start();
            try
            {
                WaitUntilKeepingPace(clock, 100);
            }
            finally
            {
                Report(clock);
            }

            Assert.That(Intervals(clock.Callback.GetTimestamps()).Length, Is.GreaterThanOrEqualTo(99));
        }

        [Test]
        public void StoppedClockMakesNoFurtherCallbacks()
        {
            var stopped = CreateClock(SlowResolution);
            var running = CreateClock(SlowResolution);
            stopped.Start();
            running.Start();
            WaitForCallbacks(stopped, 3);
            WaitForCallbacks(running, 3);

            stopped.Stop();
            var countAtStop = stopped.Callback.Count;

            WaitForCallbacks(running, running.Callback.Count + 10);

            var countAfterwards = stopped.Callback.Count;
            Assert.That(
                countAfterwards,
                Is.LessThanOrEqualTo(countAtStop + 1),
                Describe(stopped, $"{countAtStop} to {countAtStop + 1} callbacks after the stop"));
        }

        [Test]
        public void RestartedClockMakesCallbacksAgain()
        {
            var clock = CreateClock(SlowResolution);
            clock.Start();
            WaitForCallbacks(clock, 3);
            clock.Stop();
            clock.Callback.GetAndResetCount();

            // Starting again restarts the elapsed time, so the pace is measured from this start.
            clock.Start();
            WaitUntilKeepingPace(clock, 10);
        }

        [Test]
        public void StartingARunningClockKeepsItsPace()
        {
            var clock = CreateClock(SlowResolution);
            clock.Start();
            WaitUntilKeepingPace(clock, 1);

            // Called on the service, so that the elapsed time stays measured from the first start.
            Assert.DoesNotThrow(() => clock.Service.StartInternalClock(), "second start of a running clock");
            Assert.DoesNotThrow(() => clock.Service.StartInternalClock(), "third start of a running clock");

            WaitUntilKeepingPace(clock, 20);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StoppingAStoppedClockChangesNothing(bool warnIfNotStarted)
        {
            var clock = CreateClock(SlowResolution);
            var running = CreateClock(SlowResolution);
            running.Start();
            WaitForCallbacks(running, 1);

            // Stop a clock that has never been started.
            Assert.DoesNotThrow(() => clock.Service.StopInternalClock(warnIfNotStarted), "stop before any start");
            Assert.That(clock.Callback.Count, Is.Zero, Describe(clock, "no callbacks from a clock never started"));
            WaitForCallbacks(running, running.Callback.Count + 3);
            Assert.That(clock.Callback.Count, Is.Zero, Describe(clock, "no callbacks from a clock never started"));

            clock.Start();
            WaitForCallbacks(clock, 3);

            // Stop it twice.
            Assert.DoesNotThrow(() => clock.Service.StopInternalClock(warnIfNotStarted), "first stop");
            var countAtStop = clock.Callback.Count;
            Assert.DoesNotThrow(() => clock.Service.StopInternalClock(warnIfNotStarted), "second stop");

            WaitForCallbacks(running, running.Callback.Count + 10);

            var countBeforeRestart = clock.Callback.Count;
            Assert.That(
                countBeforeRestart,
                Is.LessThanOrEqualTo(countAtStop + 1),
                Describe(clock, $"{countAtStop} to {countAtStop + 1} callbacks after the stop"));

            clock.Start();
            WaitForCallbacks(clock, countBeforeRestart + 3);
        }

        private Clock CreateClock(long resolution)
        {
            var clock = new Clock(_timerFactory, resolution);
            _clocks.Add(clock);
            return clock;
        }

        private void WaitForCallbacks(Clock clock, long count)
        {
            WaitUntil(
                () => clock.Callback.Count >= count,
                () => Describe(clock, $"at least {count} callbacks"));
        }

        /// <summary>
        /// Waits until the clock has made at least the given number of callbacks and is not behind its
        /// pace, checking at every poll that it is not ahead of it.
        /// </summary>
        private void WaitUntilKeepingPace(Clock clock, long minimumCount)
        {
            var resolution = (double) clock.Resolution;
            long least = 0;
            long most = 0;

            string Range() =>
                Describe(clock, $"{least} to {most} callbacks, and at least {minimumCount} before the pace is accepted");

            WaitUntil(
                () =>
                {
                    // The time read before the count is used for the lower bound and the time read
                    // after it for the upper bound, so a pause between the reads can only widen the range.
                    var before = Stopwatch.GetTimestamp();
                    var timestamps = clock.Callback.GetTimestamps();
                    var after = Stopwatch.GetTimestamp();

                    long count = timestamps.Length;
                    var elapsed = Millis(clock.StartedAt, after);
                    most = (long) Math.Floor((elapsed + _granularity) / resolution) + 1;
                    least = count == 0
                        ? 0
                        : Math.Max(0, (long) Math.Floor((Millis(timestamps[0], before) - _granularity) / resolution) + 1);

                    if (count > most)
                    {
                        Assert.Fail("The clock is ahead of its pace. " + Range());
                    }

                    return count >= minimumCount && count > 0 && count >= least;
                },
                Range);
        }

        private static void WaitUntil(Func<bool> condition, Func<string> describe)
        {
            var waitStart = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Millis(waitStart, Stopwatch.GetTimestamp()) > LimitMillis)
                {
                    Assert.Fail($"Gave up after {LimitMillis} ms. " + describe());
                }

                // Only yields the processor; no result depends on the length of this sleep.
                Thread.Sleep(PollMillis);
            }
        }

        private string Describe(Clock clock, string range)
        {
            var elapsed = clock.StartedAt == 0
                ? "not started"
                : Format(Millis(clock.StartedAt, Stopwatch.GetTimestamp())) + " ms since the last start";
            var granularity = _granularity > 0
                ? Format(_granularity) + " ms"
                : "not yet measured";

            return $"Resolution {clock.Resolution} ms: {clock.Callback.Count} callbacks, {elapsed}, " +
                   $"granularity g = {granularity}, expected {range}.";
        }

        private void Report(Clock clock)
        {
            var intervals = Intervals(clock.Callback.GetTimestamps());
            var figures = intervals.Length == 0
                ? "no intervals measured"
                : $"shortest {Format(intervals.Min())} ms, median {Format(Median(intervals))} ms, " +
                  $"longest {Format(intervals.Max())} ms";

            TestContext.Out.WriteLine(
                $"Resolution asked for {clock.Resolution} ms: {intervals.Length} intervals, {figures} " +
                $"(granularity g = {Format(_granularity)} ms)");
        }

        private static double[] Intervals(long[] timestamps)
        {
            var intervals = new double[Math.Max(0, timestamps.Length - 1)];
            for (var ii = 0; ii < intervals.Length; ii++)
            {
                intervals[ii] = Millis(timestamps[ii], timestamps[ii + 1]);
            }

            return intervals;
        }

        private static double Median(double[] values)
        {
            var sorted = values.OrderBy(value => value).ToArray();
            var middle = sorted.Length / 2;
            return sorted.Length % 2 == 1
                ? sorted[middle]
                : (sorted[middle - 1] + sorted[middle]) / 2;
        }

        private static double Millis(long fromTimestamp, long toTimestamp)
        {
            return (toTimestamp - fromTimestamp) * 1000.0 / Stopwatch.Frequency;
        }

        private static string Format(double millis)
        {
            return millis.ToString("F2", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// A clock service under test, its callback, and the time of its last start.
        /// </summary>
        private class Clock
        {
            public Clock(ITimerFactory timerFactory, long resolution)
            {
                Resolution = resolution;
                Callback = new SupportTimerCallback();
                Service = new TimerServiceImpl(timerFactory, null, resolution)
                {
                    Callback = Callback
                };
            }

            public long Resolution { get; }

            public SupportTimerCallback Callback { get; }

            public TimerServiceImpl Service { get; }

            public long StartedAt { get; private set; }

            public void Start()
            {
                StartedAt = Stopwatch.GetTimestamp();
                Service.StartInternalClock();
            }

            public void Stop()
            {
                Service.StopInternalClock(true);
            }
        }
    }
} // end of namespace
