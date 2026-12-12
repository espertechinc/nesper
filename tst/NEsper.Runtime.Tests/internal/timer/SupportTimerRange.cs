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
using System.Linq;
using System.Text;
using System.Threading;

using com.espertech.esper.compat;
using com.espertech.esper.compat.timers;

using NUnit.Framework;

using ITimer = com.espertech.esper.compat.timers.ITimer;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Records the time of every callback, on the clock the timer factories use, and lets
    /// the test thread wait for callbacks up to a limit.
    /// </summary>
    public class SupportTimerRecorder : ITimerCallback
    {
        private readonly object _lock = new object();
        private readonly List<long> _times = new List<long>();

        public void Record()
        {
            lock (_lock) {
                _times.Add(PerformanceObserver.MicroTime);
                Monitor.PulseAll(_lock);
            }
        }

        public void TimerCallback()
        {
            Record();
        }

        /// <summary>
        /// Recorded callback times in microseconds, in the order they came.
        /// </summary>
        public long[] Times {
            get {
                lock (_lock) {
                    return _times.ToArray();
                }
            }
        }

        public bool WaitForCount(int count, TimeSpan limit)
        {
            return WaitUntil(times => times.Count >= count, limit);
        }

        public bool WaitForCallbackAfter(long time, TimeSpan limit)
        {
            return WaitUntil(times => times.Count > 0 && times[times.Count - 1] > time, limit);
        }

        private bool WaitUntil(Predicate<List<long>> condition, TimeSpan limit)
        {
            var elapsed = Stopwatch.StartNew();
            lock (_lock) {
                while (!condition(_times)) {
                    var remaining = limit - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero) {
                        return false;
                    }

                    Monitor.Wait(_lock, remaining);
                }

                return true;
            }
        }
    }

    /// <summary>
    /// A system timer factory with a probe timer ticking on it. The probe shows how far apart
    /// the factory's ticks really are on this machine, and so how late a callback may be.
    /// </summary>
    public class SupportTimerRange : IDisposable
    {
        public static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

        private const long BaseTickMicros = 10_000;

        private readonly SupportTimerRecorder _probeTicks = new SupportTimerRecorder();
        private readonly ITimer _probe;

        public SupportTimerRange()
        {
            Factory = new SystemTimerFactory();
            _probe = Factory.CreateTimer(state => _probeTicks.Record(), 0, 10);

            if (!_probeTicks.WaitForCount(3, WaitLimit)) {
                _probe.Dispose();
                Assert.Fail("the probe timer did not tick");
            }
        }

        public SystemTimerFactory Factory { get; }

        /// <summary>
        /// Writes the measured times to the test output and asserts that each of the first
        /// <paramref name="count"/> callbacks came inside its range: no earlier than it is due
        /// counted from just before the timer was created, and no later than it is due counted
        /// from just after, plus the allowance measured by the probe.
        /// </summary>
        public void AssertInRange(
            string label,
            long beforeCreate,
            long afterCreate,
            long offsetMillis,
            long intervalMillis,
            long[] callbacks,
            int count)
        {
            var checkedCount = Math.Min(count, callbacks.Length);
            var end = callbacks.Length >= count ? callbacks[count - 1] : PerformanceObserver.MicroTime;
            var probeClosed = _probeTicks.WaitForCallbackAfter(end, WaitLimit);

            // Gaps from the last probe tick before the create call to the first after the last callback
            var ticks = _probeTicks.Times;
            var first = Math.Max(0, Array.FindLastIndex(ticks, tick => tick <= beforeCreate));
            var last = Array.FindIndex(ticks, tick => tick > end);
            if (last < 0) {
                last = ticks.Length - 1;
            }

            var gaps = new List<long>();
            for (var ii = first + 1; ii <= last; ii++) {
                gaps.Add(ticks[ii] - ticks[ii - 1]);
            }

            gaps.Sort();
            var longestGap = gaps.Count > 0 ? gaps[gaps.Count - 1] : 0L;
            var medianGap = gaps.Count > 0 ? gaps[gaps.Count / 2] : 0L;
            var allowance = 2 * longestGap + BaseTickMicros;
            var createMicros = afterCreate - beforeCreate;

            var earliest = Enumerable.Range(0, checkedCount)
                .Select(k => (offsetMillis + k * intervalMillis) * 1000)
                .ToArray();
            var latest = earliest
                .Select(due => due + createMicros + allowance)
                .ToArray();
            var actual = callbacks
                .Take(checkedCount)
                .Select(time => time - beforeCreate)
                .ToArray();

            var report = new StringBuilder();
            report.AppendLine($"{label}: first delay {offsetMillis} ms, interval {intervalMillis} ms, times after the create call");
            report.AppendLine($"  create call took {Millis(createMicros)}");
            report.AppendLine($"  probe gap: median {Millis(medianGap)}, longest {Millis(longestGap)}; allowance {Millis(allowance)}");
            for (var k = 0; k < checkedCount; k++) {
                report.AppendLine(
                    $"  callback {k}: due {Millis(earliest[k])} (latest {Millis(latest[k])}), came {Millis(actual[k])}");
            }

            TestContext.Out.Write(report.ToString());

            Assert.That(callbacks.Length, Is.GreaterThanOrEqualTo(count), $"{label}: callbacks within the wait limit");
            Assert.That(probeClosed, Is.True, $"{label}: the probe timer stopped ticking");
            Assert.Multiple(
                () => {
                    for (var k = 0; k < checkedCount; k++) {
                        Assert.That(
                            actual[k],
                            Is.GreaterThanOrEqualTo(earliest[k]),
                            $"{label}: callback {k} came early (microseconds after the create call)");
                        Assert.That(
                            actual[k],
                            Is.LessThanOrEqualTo(latest[k]),
                            $"{label}: callback {k} came late (microseconds after the create call)");
                    }
                });
        }

        public static string Millis(long micros)
        {
            return $"{micros / 1000.0:F1} ms";
        }

        public void Dispose()
        {
            _probe.Dispose();
        }
    }
} // end of namespace
