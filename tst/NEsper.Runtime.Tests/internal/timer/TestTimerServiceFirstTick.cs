///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

using com.espertech.esper.compat;
using com.espertech.esper.compat.timers;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Real timers on the real clock: the internal clock ticks as soon as it is started,
    /// and then once per resolution.
    /// </summary>
    [TestFixture]
    public class TestTimerServiceFirstTick
    {
        private SupportTimerRange _range;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _range = new SupportTimerRange();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            _range?.Dispose();
        }

        [Test]
        public void ClockTicksAtOnceWhenStartedAndRestarted()
        {
            // A resolution far longer than the wait: only a tick that comes at once can be seen
            var service = new TimerServiceImpl(new SimpleTimerFactory(), null, 30_000);

            try {
                AssertTicksAtOnce(service, "start");
                service.StopInternalClock(true);
                AssertTicksAtOnce(service, "restart");
            }
            finally {
                service.StopInternalClock(false);
            }
        }

        [Test]
        public void ClockTicksOncePerResolutionFromItsStart()
        {
            var service = new TimerServiceImpl(_range.Factory, null, 100);

            try {
                AssertTicksPerResolution(service, "start");
                AssertTicksPerResolution(service, "restart");
            }
            finally {
                service.StopInternalClock(false);
            }
        }

        private static void AssertTicksAtOnce(
            TimerServiceImpl service,
            string label)
        {
            var recorder = new SupportTimerRecorder();
            service.Callback = recorder;

            var beforeStart = PerformanceObserver.MicroTime;
            service.StartInternalClock();
            var came = recorder.WaitForCount(1, TimeSpan.FromSeconds(10));

            TestContext.Out.WriteLine(
                came
                    ? $"{label}: first tick {SupportTimerRange.Millis(recorder.Times[0] - beforeStart)} after the start call"
                    : $"{label}: no tick {SupportTimerRange.Millis(PerformanceObserver.MicroTime - beforeStart)} after the start call");

            Assert.That(came, Is.True, $"{label}: no tick within the wait");
        }

        private void AssertTicksPerResolution(
            TimerServiceImpl service,
            string label)
        {
            const int tickCount = 10;

            var recorder = new SupportTimerRecorder();
            service.Callback = recorder;

            var beforeStart = PerformanceObserver.MicroTime;
            service.StartInternalClock();
            var afterStart = PerformanceObserver.MicroTime;

            recorder.WaitForCount(tickCount, SupportTimerRange.WaitLimit);
            service.StopInternalClock(true);

            _range.AssertInRange(
                label,
                beforeStart,
                afterStart,
                0,
                service.MsecTimerResolution,
                recorder.Times,
                tickCount);
        }
    }
} // end of namespace
