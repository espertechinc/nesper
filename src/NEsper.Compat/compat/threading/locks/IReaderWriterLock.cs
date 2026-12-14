///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

namespace com.espertech.esper.compat.threading.locks
{
    public interface IReaderWriterLock
    {
        /// <summary>
        /// Gets the read-side lockable
        /// </summary>
        ILockable ReadLock { get; }

        /// <summary>
        /// Gets the write-side lockable
        /// </summary>
        ILockable WriteLock { get; }

        /// <summary>
        /// Acquires the read lock; the lock is released when the disposable
        /// object that was returned is disposed.
        /// </summary>
        /// <returns></returns>
        IDisposable AcquireReadLock();

        /// <summary>
        /// Acquires the write lock; the lock is released when the disposable
        /// object that was returned is disposed.
        /// </summary>
        /// <returns></returns>
        IDisposable AcquireWriteLock();

        IDisposable AcquireWriteLock(TimeSpan lockWaitDuration);

        /// <summary>
        /// Acquires the write lock as <see cref="AcquireWriteLock()"/> does, for a caller that releases it with
        /// <see cref="ReleaseWriteLock"/> and has no use for a disposable. Every enter needs exactly one
        /// <see cref="ReleaseWriteLock"/>. A lock on the path of every event implements this without
        /// allocating the disposable.
        /// </summary>
        void EnterWriteLock() => AcquireWriteLock();

        /// <summary>
        /// Releases the write lock, canceling the lock semantics managed by any current holder.
        /// </summary>
        void ReleaseWriteLock();

        /// <summary>
        /// Indicates if the writer lock is held.
        /// </summary>
        /// <value>
        /// The is writer lock held.
        /// </value>
        bool IsWriterLockHeld { get; }

#if DEBUG
        bool Trace { get; set; }
#endif
    }
}
