///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Threading;

using com.espertech.esper.compat;
using com.espertech.esper.compat.timers;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Real timers on the real clock: the system timer factory honours the first delay and
    /// the interval it is given, also after it has been idle.
    /// </summary>
    [TestFixture]
    public class SystemTimerFactoryTests
    {
        private const int CallbackCount = 6;

        // The factory stops its base timer after 1000 base ticks without a timer, and drops a
        // disposed timer within 200 base ticks.
        private const int IdleLimitTicks = 1000 + 200;
        private const long BaseTickMicros = 10_000;
        private const long IdleMarginMicros = 2_000_000;

        private SupportTimerRange _range;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            // One factory for the fixture: a process only gets a few multimedia timers
            _range = new SupportTimerRange();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            _range?.Dispose();
        }

        [Test]
        public void FirstCallbackWaitsForTheOffsetInMilliseconds()
        {
            AssertCallbacksInRange(500, 100);
        }

        [Test]
        public void ZeroOffsetFiresAtTheNextBaseTick()
        {
            AssertCallbacksInRange(0, 100);
        }

        [Test]
        public void TimerCreatedAfterAnIdlePeriodMakesCallbacks()
        {
            // A factory of its own with no probe timer: any other timer would keep it busy
            var factory = new SystemTimerFactory();

            var first = new SupportTimerRecorder();
            var firstTimer = factory.CreateTimer(state => first.Record(), 0, 10);
            bool firstTicked;
            try {
                firstTicked = first.WaitForCount(101, SupportTimerRange.WaitLimit);
            }
            finally {
                firstTimer.Dispose();
            }

            var countAtDispose = first.Times.Length;
            Assert.That(firstTicked, Is.True, "callbacks of the first timer within the wait limit");

            // The base ticks may be further apart than asked for, so count the idle limit in
            // the intervals just measured when they are longer.
            var tickMicros = Math.Max(BaseTickMicros, MedianInterval(first.Times));
            var idleMicros = IdleLimitTicks * tickMicros + IdleMarginMicros;
            Thread.Sleep(TimeSpan.FromMilliseconds(idleMicros / 1000.0));

            var recorder = new SupportTimerRecorder();
            var beforeCreate = PerformanceObserver.MicroTime;
            var timer = factory.CreateTimer(state => recorder.Record(), 500, 100);
            try {
                recorder.WaitForCount(CallbackCount, SupportTimerRange.WaitLimit);
            }
            finally {
                timer.Dispose();
            }

            var times = recorder.Times;
            Assert.That(
                times.Length,
                Is.GreaterThanOrEqualTo(CallbackCount),
                "callbacks of the timer created after the idle period");
            Assert.Multiple(
                () => {
                    for (var k = 0; k < CallbackCount; k++) {
                        Assert.That(
                            times[k] - beforeCreate,
                            Is.GreaterThanOrEqualTo((500 + k * 100) * 1000L),
                            $"callback {k} came early (microseconds after the create call)");
                    }
                });

            // One callback may already have been under way when the first timer was disposed
            Assert.That(
                first.Times.Length,
                Is.LessThanOrEqualTo(countAtDispose + 1),
                "callbacks of the disposed timer");
        }

        private static long MedianInterval(long[] times)
        {
            var intervals = new long[times.Length - 1];
            for (var ii = 0; ii < intervals.Length; ii++) {
                intervals[ii] = times[ii + 1] - times[ii];
            }

            Array.Sort(intervals);
            return intervals[intervals.Length / 2];
        }

        private void AssertCallbacksInRange(
            long offsetMillis,
            long intervalMillis)
        {
            var recorder = new SupportTimerRecorder();

            var beforeCreate = PerformanceObserver.MicroTime;
            var timer = _range.Factory.CreateTimer(state => recorder.Record(), offsetMillis, intervalMillis);
            var afterCreate = PerformanceObserver.MicroTime;

            try {
                recorder.WaitForCount(CallbackCount, SupportTimerRange.WaitLimit);
            }
            finally {
                timer.Dispose();
            }

            _range.AssertInRange(
                "timer",
                beforeCreate,
                afterCreate,
                offsetMillis,
                intervalMillis,
                recorder.Times,
                CallbackCount);
        }
    }
} // end of namespace
