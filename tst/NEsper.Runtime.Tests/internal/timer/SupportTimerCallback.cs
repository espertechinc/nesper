///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;
using System.Diagnostics;

namespace com.espertech.esper.runtime.@internal.timer
{
    /// <summary>
    /// Counts timer callbacks and records when each one arrived, as a <see cref="Stopwatch"/> timestamp.
    /// Kept cheap because it runs on the timer thread.
    /// </summary>
    public class SupportTimerCallback : ITimerCallback
    {
        private readonly object _lock = new object();
        private readonly List<long> _timestamps = new List<long>();

        public void TimerCallback()
        {
            lock (_lock)
            {
                _timestamps.Add(Stopwatch.GetTimestamp());
            }
        }

        public long Count
        {
            get
            {
                lock (_lock)
                {
                    return _timestamps.Count;
                }
            }
        }

        public long GetAndResetCount()
        {
            lock (_lock)
            {
                long count = _timestamps.Count;
                _timestamps.Clear();
                return count;
            }
        }

        /// <summary>
        /// Returns a copy of the timestamps of the callbacks counted so far, oldest first.
        /// </summary>
        public long[] GetTimestamps()
        {
            lock (_lock)
            {
                return _timestamps.ToArray();
            }
        }
    }
} // end of namespace
