///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Diagnostics;
using System.Threading;

using com.espertech.esper.compat.logging;

namespace com.espertech.esper.compat.timers
{
    /// <summary>
    /// A periodic timer that ticks from a background thread of its own and works on any
    /// operating system.  The first tick comes at once.  Ticks never overlap and are never
    /// early; they are scheduled on a monotonic clock at fixed times, so that late wake-ups do
    /// not add up.  Ticks missed by more than one interval are dropped.
    /// </summary>
    internal class ThreadTimer : ITimer
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(ThreadTimer));

        private readonly TimerCallback _timerCallback;
        private readonly object _state;
        private readonly long _interval; // in stopwatch ticks
        private volatile bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="ThreadTimer"/> class and starts it.
        /// </summary>
        /// <param name="timerCallback">The timer callback.</param>
        /// <param name="state">The state passed to the callback.</param>
        /// <param name="intervalInMillis">The time between ticks, in milliseconds.</param>
        internal ThreadTimer(
            TimerCallback timerCallback,
            object state,
            int intervalInMillis)
        {
            _timerCallback = timerCallback;
            _state = state;
            _interval = intervalInMillis * Stopwatch.Frequency / 1000;

            var thread = new Thread(Run) {
                IsBackground = true,
                Name = "NEsper.ThreadTimer"
            };

            // The thread outlives the call that created it: don't keep the caller's execution context
            thread.UnsafeStart();
        }

        /// <summary>
        /// Stops the timer without waiting for its thread, so that a callback may dispose the
        /// timer that is calling it.  A tick that is already under way completes.
        /// </summary>
        public void Dispose()
        {
            _disposed = true;
        }

        private void Run()
        {
            var due = Stopwatch.GetTimestamp();

            while (WaitUntil(due)) {
                try {
                    _timerCallback(_state);
                }
                catch (Exception e) {
                    // Uncaught, the exception would end the process
                    Log.Error("Timer callback failed, the timer continues", e);
                }

                due += _interval;

                var now = Stopwatch.GetTimestamp();
                if (now - due > _interval) {
                    due = now;
                }
            }
        }

        /// <summary>
        /// Sleeps until the due time; returns false if the timer has been disposed.
        /// </summary>
        private bool WaitUntil(long due)
        {
            while (!_disposed) {
                var remaining = due - Stopwatch.GetTimestamp();
                if (remaining <= 0) {
                    return true;
                }

                // Round up, a sleep of zero would spin
                Thread.Sleep((int) Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
            }

            return false;
        }
    }
}
