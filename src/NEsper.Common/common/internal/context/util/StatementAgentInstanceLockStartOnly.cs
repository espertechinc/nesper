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
using com.espertech.esper.compat.threading.locks;

namespace com.espertech.esper.common.@internal.context.util
{
    /// <summary>
    ///     The lock of a stateless statement's context partition. It is a real, re-entrant lock only until the thread
    ///     that starts the partition releases it; from then on it is open for good and every operation returns after
    ///     one volatile read, so that events are processed at the same time.
    ///     <para />
    ///     A thread that waited for the start passes through and holds nothing. The wait has no time limit unless the
    ///     caller gives one, since a sender that gave up would lose its event.
    /// </summary>
    public class StatementAgentInstanceLockStartOnly : StatementAgentInstanceLock
    {
        private static readonly IDisposable NothingHeld = new VoidDisposable();

        private readonly object _monitor = new object();

        // only the thread that holds the monitor reads or changes the depth
        private int _depth;

        // once set never cleared; the write also publishes the connected views to the threads that read it
        private volatile bool _open;

        public ILockable ReadLock => throw new NotSupportedException();

        public ILockable WriteLock => throw new NotSupportedException();

        public bool IsWriterLockHeld => !_open && Monitor.IsEntered(_monitor);

#if DEBUG
        public bool Trace { get; set; }
#endif

        public IDisposable AcquireReadLock()
        {
            return AcquireWriteLock();
        }

        public IDisposable AcquireWriteLock()
        {
            return Enter(Timeout.InfiniteTimeSpan) ? new TrackedDisposable(ReleaseWriteLock) : NothingHeld;
        }

        public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration)
        {
            return Enter(lockWaitDuration) ? new TrackedDisposable(ReleaseWriteLock) : NothingHeld;
        }

        public void EnterWriteLock()
        {
            Enter(Timeout.InfiniteTimeSpan);
        }

        public void ReleaseWriteLock()
        {
            // a thread that entered after the start, or waited for it, holds nothing
            if (_open) {
                return;
            }

            if (--_depth == 0) {
                _open = true;
            }

            Monitor.Exit(_monitor);
        }

        /// <summary>
        ///     Returns true if the calling thread now holds the lock, false if the lock is open.
        /// </summary>
        private bool Enter(TimeSpan lockWaitDuration)
        {
            if (_open) {
                return false;
            }

            if (!Monitor.TryEnter(_monitor, lockWaitDuration)) {
                throw new TimeoutException("Timeout expired waiting for the context partition to start");
            }

            if (_open) {
                Monitor.Exit(_monitor);
                return false;
            }

            _depth++;
            return true;
        }
    }
} // end of namespace
