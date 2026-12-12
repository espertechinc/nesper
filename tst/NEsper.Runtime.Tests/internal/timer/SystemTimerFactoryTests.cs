///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using com.espertech.esper.compat;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Real timers on the real clock: the system timer factory honours the first delay and
    /// the interval it is given.
    /// </summary>
    [TestFixture]
    public class SystemTimerFactoryTests
    {
        private const int CallbackCount = 6;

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
