///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace com.espertech.esper.compat.threading.locks
{
    /// <summary>
    /// A recursive reader-writer lock whose read side scales with the number of readers. It suits a lock of
    /// which a process has few, that many threads read at the same time and that is written less often: each
    /// instance takes 128 bytes per reader slot, with at least two slots per processor.
    /// <para />
    /// A reader counts itself in one of many slots, each on cache lines of its own, so readers on different
    /// processors do not write to the same memory. A writer first takes the <i>turn</i> by raising the writer
    /// flag, which keeps new readers out, then waits until it has seen every slot empty, and then owns the lock.
    /// <para />
    /// Rules:
    /// <list type="bullet">
    /// <item>A thread that holds the lock for read can always read again, also while a writer waits. A thread
    /// that owns the lock for write can read and write again; a read taken that way stays valid when the write
    /// side is released first.</item>
    /// <item>A thread that holds only a read and asks for the write side gets a
    /// <see cref="LockRecursionException" /> at once, because it would wait for itself.</item>
    /// <item>While a writer waits for the readers, threads that hold no read wait behind it. Threads that wait
    /// for long are served in the order in which they came, readers and writers alike.</item>
    /// <item>A wait that runs out of time throws <see cref="TimeoutException" /> and leaves no trace in the lock.
    /// Nor does a wait that ends with a <see cref="ThreadInterruptedException" />. A timeout of 0 tries once; -1
    /// and anything above <see cref="int.MaxValue" /> wait for ever.</item>
    /// <item>The thread that acquired a side has to release it. Releasing a side that the thread does not hold
    /// throws <see cref="SynchronizationLockException" /> and changes nothing.</item>
    /// </list>
    /// <para />
    /// Why it is correct. The comments in the code refer to these steps by letter. They rely only on
    /// <see cref="Interlocked" /> operations being full fences and on the acquire and release semantics of
    /// <see cref="Volatile" />, not on a processor architecture.
    /// <list type="bullet">
    /// <item>(A) Exclusion: a reader increments its slot and then reads the flag; a writer raises the flag and
    /// then reads the slots. Each has a full fence in between, so at least one of them sees the other: the
    /// reader backs out, or the writer waits for it.</item>
    /// <item>(B) A reader leaves its slot with a full fence, and the writer reads the empty slot with acquire
    /// semantics: the writer sees everything the reader did.</item>
    /// <item>(C) A writer lowers the flag with release semantics; a reader that then sees it lowered, and a
    /// writer that then raises it, see everything the previous writer did. Threads that are handed the lock
    /// from the queue get the same from the event that wakes them.</item>
    /// <item>(D) No lost wake-up: a leaving reader decrements its slot and then reads the flag; a writer that is
    /// about to block resets its event and then reads the slots once more, again with a full fence in between on
    /// both sides. Either the writer sees the empty slot, or the reader sets the event after the reset.</item>
    /// </list>
    /// </summary>
    public sealed class StripedReaderWriterLock
        : IReaderWriterLock,
            IReaderWriterLockCommon
    {
        /// <summary>
        /// How long a wait spins before it joins the queue or blocks. A short write, such as a filter that is
        /// added, takes microseconds, but many threads that write form a line. Once a thread in that line goes to
        /// sleep, every hand-over costs a thread wake-up, the line gets longer, the rest go to sleep too, and
        /// throughput collapses. The limit has to outlast that line, which grows with the number of writing
        /// threads: with 64 of them 200 microseconds is too short, with 128 of them 500 microseconds is, and 2
        /// milliseconds is enough for both. It is a time and not a number of spins so that it means the same on
        /// any processor. A long wait pays it once and then sleeps.
        /// </summary>
        private const int SpinLimitMicroseconds = 2000;

        private static readonly long SpinLimitTicks = Stopwatch.Frequency * SpinLimitMicroseconds / 1_000_000;

        private static readonly int SlotCount = GetSlotCount();

        private static readonly Action<object> EnterMonitor = Monitor.Enter;
        private static readonly Action<ManualResetEventSlim> SetEvent = signal => signal.Set();

        [ThreadStatic] private static ThreadRecord _threadRecord;

        private readonly int _lockTimeout;

        /// <summary>
        /// The reader counts. A thread always uses the same slot, and the number of slots is a power of two.
        /// </summary>
        private readonly PaddedInt[] _slots = new PaddedInt[SlotCount];

        /// <summary>
        /// Guards the queue and the lowering of the flag. Spinning threads take a free lock without it: if they all
        /// came here when the flag drops, they would hold up the thread that passes the turn on.
        /// </summary>
        private readonly object _queueMonitor = new object();

        /// <summary>
        /// Wakes the writer that has the turn when a reader leaves. Only that writer resets it and waits for it.
        /// </summary>
        private readonly ManualResetEventSlim _readerLeft = new ManualResetEventSlim(false, 0);

        // The queue of blocked threads, readers and writers together, first come first served. It is empty whenever
        // the flag is 0: a thread joins only after it has seen the flag at 1 while it holds the monitor, and the
        // flag is lowered only by a thread that holds the monitor and finds the queue empty.
        private Waiter _queueHead;
        private Waiter _queueTail;

        // Managed ID of the thread that owns the write side, or 0, and how often it has acquired it. Any thread may
        // read the owner without a fence: it only compares it with its own ID, which no other thread ever writes.
        private int _ownerId;
        private int _ownerDepth;

        /// <summary>
        /// 1 while a writer has the turn, that is while it waits for the readers to leave or owns the lock. On its
        /// own cache lines because waiting threads poll it and every first read looks at it.
        /// </summary>
        private PaddedInt _writerFlag;

        /// <summary>
        /// Initializes a new instance of the <see cref="StripedReaderWriterLock"/> class.
        /// </summary>
        /// <param name="lockTimeout">the timeout in milliseconds for the methods that take none</param>
        public StripedReaderWriterLock(int lockTimeout)
        {
            _lockTimeout = lockTimeout;
            ReadLock = new CommonReadLock(this, lockTimeout);
            WriteLock = new CommonWriteLock(this, lockTimeout);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="StripedReaderWriterLock"/> class.
        /// </summary>
        public StripedReaderWriterLock() : this(LockConstants.DefaultTimeout)
        {
        }

        /// <summary>
        /// Gets the read-side lockable
        /// </summary>
        public ILockable ReadLock { get; }

        /// <summary>
        /// Gets the write-side lockable
        /// </summary>
        public ILockable WriteLock { get; }

        /// <summary>
        /// Indicates if the current thread holds the writer lock.
        /// </summary>
        public bool IsWriterLockHeld => _ownerId == Environment.CurrentManagedThreadId;

#if DEBUG
        /// <summary>
        /// Gets or sets a value indicating whether this lock is traced.
        /// </summary>
        public bool Trace { get; set; }
#endif

        public IDisposable AcquireReadLock()
        {
            AcquireReaderLock(_lockTimeout);
            return new TrackedDisposable(ReleaseReaderLock);
        }

        public IDisposable AcquireWriteLock()
        {
            AcquireWriterLock(_lockTimeout);
            return new TrackedDisposable(ReleaseWriterLock);
        }

        public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration)
        {
            AcquireWriterLock((long) lockWaitDuration.TotalMilliseconds);
            return new TrackedDisposable(ReleaseWriterLock);
        }

        /// <summary>
        /// Releases the write lock, as <see cref="ReleaseWriterLock" /> does.
        /// </summary>
        public void ReleaseWriteLock()
        {
            ReleaseWriterLock();
        }

        /// <summary>
        /// Acquires the reader lock.
        /// </summary>
        /// <param name="timeout">The timeout in milliseconds.</param>
        public void AcquireReaderLock(long timeout)
        {
            CheckTimeout(timeout);

            var record = _threadRecord ?? CreateThreadRecord();
            var hold = record.IndexOf(this);
            if (hold >= 0) {
                // The slot already counts this thread, so a writer that has the turn waits for this thread. Waiting
                // for that writer here would be a deadlock.
                record.Holds[hold].Depth++;
                return;
            }

            // Make room first: once the slot is incremented, nothing may throw before the hold is recorded.
            record.ReserveHold();
            var slot = record.Number & (_slots.Length - 1);
            if (_ownerId == Environment.CurrentManagedThreadId) {
                // The owner does not look at the flag, which it raised itself. The slot counts the read all the same:
                // if the write side is released first, the next writer waits for it.
                Interlocked.Increment(ref _slots[slot].Value);
            }
            else if (!TryEnterSlot(slot) && !WaitForRead(slot, new Deadline(timeout))) {
                throw TimeoutExpired();
            }

            record.AddHold(this);
        }

        /// <summary>
        /// Acquires the writer lock.
        /// </summary>
        /// <param name="timeout">The timeout in milliseconds.</param>
        public void AcquireWriterLock(long timeout)
        {
            CheckTimeout(timeout);

            var threadId = Environment.CurrentManagedThreadId;
            if (_ownerId == threadId) {
                _ownerDepth++;
                return;
            }

            var record = _threadRecord;
            if (record != null && record.IndexOf(this) >= 0) {
                throw new LockRecursionException(
                    "The write lock may not be acquired by a thread that holds only the read lock");
            }

            var deadline = new Deadline(timeout);
            if (!TryTakeTurn() && !WaitForTurn(deadline)) {
                throw TimeoutExpired();
            }

            var readersLeft = false;
            try {
                readersLeft = WaitForReaders(deadline);
            }
            finally {
                // Out of time or interrupted: let in the threads that came to wait behind this one.
                if (!readersLeft) {
                    PassTurn();
                }
            }

            if (!readersLeft) {
                throw TimeoutExpired();
            }

            _ownerDepth = 1;
            _ownerId = threadId;
        }

        /// <summary>
        /// Releases the reader lock.
        /// </summary>
        public void ReleaseReaderLock()
        {
            var record = _threadRecord;
            var hold = record == null ? -1 : record.IndexOf(this);
            if (hold < 0) {
                throw new SynchronizationLockException("The read lock is being released without being held");
            }

            if (--record.Holds[hold].Depth == 0) {
                record.RemoveHold(hold);
                LeaveSlot(record.Number & (_slots.Length - 1));
            }
        }

        /// <summary>
        /// Releases the writer lock.
        /// </summary>
        public void ReleaseWriterLock()
        {
            if (_ownerId != Environment.CurrentManagedThreadId) {
                throw new SynchronizationLockException("The write lock is being released without being held");
            }

            if (--_ownerDepth == 0) {
                // Before the turn is passed on, not after: from then on these fields belong to the next writer, which
                // may already own the lock.
                _ownerId = 0;
                PassTurn();
            }
        }

        /// <summary>
        /// Counts a first read in its slot, unless a writer has the turn.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryEnterSlot(int slot)
        {
            // This look only avoids needless writes to the slot. The second one decides.
            if (Volatile.Read(ref _writerFlag.Value) != 0) {
                return false;
            }

            // (A) Increment, full fence, read the flag. (C) The flag read as 0: what the last writer did is visible.
            Interlocked.Increment(ref _slots[slot].Value);
            if (Volatile.Read(ref _writerFlag.Value) == 0) {
                return true;
            }

            // The writer may have seen the increment and wait for it, so this has to wake it as any release does.
            LeaveSlot(slot);
            return false;
        }

        /// <summary>
        /// Takes a read out of its slot. An interrupt of the thread does not stop it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void LeaveSlot(int slot)
        {
            // (B) The full fence publishes what this reader did to the writer that sees the slot empty.
            // (D) Decrement, full fence, read the flag: either this thread sees that a writer has the turn, or that
            // writer sees the decrement.
            Interlocked.Decrement(ref _slots[slot].Value);
            if (Volatile.Read(ref _writerFlag.Value) != 0) {
                Uninterrupted(SetEvent, _readerLeft);
            }
        }

        /// <summary>
        /// Takes the turn if no writer has it.
        /// </summary>
        private bool TryTakeTurn()
        {
            // Looking first keeps spinning threads from fighting over the cache line.
            // (A) The compare-and-swap is the full fence between raising the flag and reading the slots.
            // (C) It also makes visible what the last writer did before it lowered the flag.
            return Volatile.Read(ref _writerFlag.Value) == 0 &&
                   Interlocked.CompareExchange(ref _writerFlag.Value, 1, 0) == 0;
        }

        /// <summary>
        /// Waits until the slot counts this thread's first read.
        /// </summary>
        /// <returns>false if the time ran out; the slot does not count the read then</returns>
        private bool WaitForRead(
            int slot,
            Deadline deadline)
        {
            var spin = new TimedSpin(deadline);
            while (spin.SpinOnce()) {
                if (TryEnterSlot(slot)) {
                    return true;
                }
            }

            if (deadline.IsExpired) {
                return false;
            }

            var waiter = new Waiter(slot);
            lock (_queueMonitor) {
                // A writer can raise the flag without the monitor, so this attempt looks at it twice as well. If it
                // fails, the flag is 1 and stays 1 while this thread holds the monitor.
                if (TryEnterSlot(slot)) {
                    return true;
                }

                Enqueue(waiter);
            }

            return WaitInQueue(waiter, deadline);
        }

        /// <summary>
        /// Waits until this thread has the turn.
        /// </summary>
        /// <returns>false if the time ran out; the thread does not have the turn then</returns>
        private bool WaitForTurn(Deadline deadline)
        {
            // Spinning comes before queueing, so that the turn goes to a thread that is running. If it went to a
            // spinning thread by name, that thread might just be off its processor while all the others wait for it.
            var spin = new TimedSpin(deadline);
            while (spin.SpinOnce()) {
                if (TryTakeTurn()) {
                    return true;
                }
            }

            if (deadline.IsExpired) {
                return false;
            }

            var waiter = new Waiter(Waiter.Writer);
            lock (_queueMonitor) {
                // If this fails, the flag is 1 and stays 1 while this thread holds the monitor.
                if (TryTakeTurn()) {
                    return true;
                }

                Enqueue(waiter);
            }

            return WaitInQueue(waiter, deadline);
        }

        /// <summary>
        /// Waits until another thread grants the lock to this one: its slot then counts its read, or it has the turn.
        /// </summary>
        /// <returns>false if the time ran out; the thread is no longer in the queue then</returns>
        private bool WaitInQueue(
            Waiter waiter,
            Deadline deadline)
        {
            try {
                if (waiter.Signal.Wait(deadline.RemainingMilliseconds)) {
                    return true;
                }
            }
            catch (ThreadInterruptedException) {
                if (!TryLeaveQueue(waiter)) {
                    // Granted meanwhile: give it back.
                    if (waiter.IsWriter) {
                        PassTurn();
                    }
                    else {
                        LeaveSlot(waiter.Slot);
                    }
                }

                throw;
            }

            // If the lock was granted at the last moment, this thread has it.
            return !TryLeaveQueue(waiter);
        }

        /// <summary>
        /// Waits until every reader that came before this writer's turn has left. The current thread has the turn.
        /// </summary>
        /// <returns>false if the time ran out; the thread still has the turn then</returns>
        private bool WaitForReaders(Deadline deadline)
        {
            // Slots below this index have been seen empty since the flag went up. They need no second look: a reader
            // that comes later increments its slot only to back out again.
            var next = 0;
            if (SeenAllEmpty(ref next)) {
                return true;
            }

            var spin = new TimedSpin(deadline);
            while (spin.SpinOnce()) {
                if (SeenAllEmpty(ref next)) {
                    return true;
                }
            }

            while (true) {
                // (D) Reset, full fence, read the slots. A reader that leaves after this look sets the event again.
                _readerLeft.Reset();
                Interlocked.MemoryBarrier();
                if (SeenAllEmpty(ref next)) {
                    return true;
                }

                var remaining = deadline.RemainingMilliseconds;
                if (remaining == 0) {
                    return false;
                }

                _readerLeft.Wait(remaining);
            }
        }

        private bool SeenAllEmpty(ref int next)
        {
            var slots = _slots;
            for (; next < slots.Length; next++) {
                // (A) The flag was raised before this read. (B) Reading 0 makes visible what the readers did.
                if (Volatile.Read(ref slots[next].Value) != 0) {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Gives up the turn: lets in the readers at the front of the queue, then gives the turn to the writer behind
        /// them or, if there is none, lowers the flag. An interrupt of the thread does not stop it.
        /// </summary>
        private void PassTurn()
        {
            Uninterrupted(EnterMonitor, _queueMonitor);
            try {
                while (_queueHead != null && !_queueHead.IsWriter) {
                    // (A) Counted while the flag is up, so the next writer sees these readers however it gets the turn.
                    Interlocked.Increment(ref _slots[_queueHead.Slot].Value);
                    GrantHead();
                }

                if (_queueHead != null) {
                    // The flag stays up: no new reader gets between this writer and the next.
                    GrantHead();
                }
                else {
                    // (C) Publishes what this writer did.
                    Volatile.Write(ref _writerFlag.Value, 0);
                }
            }
            finally {
                Monitor.Exit(_queueMonitor);
            }
        }

        private void GrantHead()
        {
            var waiter = _queueHead;
            Unlink(waiter);
            waiter.IsGranted = true;
            Uninterrupted(SetEvent, waiter.Signal);
        }

        /// <summary>
        /// Takes a waiter out of the queue. An interrupt of the thread does not stop it.
        /// </summary>
        /// <returns>false if the waiter had been granted the lock and was no longer in the queue</returns>
        private bool TryLeaveQueue(Waiter waiter)
        {
            Uninterrupted(EnterMonitor, _queueMonitor);
            try {
                if (waiter.IsGranted) {
                    return false;
                }

                Unlink(waiter);
                return true;
            }
            finally {
                Monitor.Exit(_queueMonitor);
            }
        }

        private void Enqueue(Waiter waiter)
        {
            waiter.Previous = _queueTail;
            if (_queueTail == null) {
                _queueHead = waiter;
            }
            else {
                _queueTail.Next = waiter;
            }

            _queueTail = waiter;
        }

        private void Unlink(Waiter waiter)
        {
            if (waiter.Previous == null) {
                _queueHead = waiter.Next;
            }
            else {
                waiter.Previous.Next = waiter.Next;
            }

            if (waiter.Next == null) {
                _queueTail = waiter.Previous;
            }
            else {
                waiter.Next.Previous = waiter.Previous;
            }

            waiter.Previous = null;
            waiter.Next = null;
        }

        /// <summary>
        /// Completes a step that other threads depend on even if this thread is interrupted, and raises the interrupt
        /// again afterwards. Entering a monitor and setting an event can both throw for an interrupt, and the event
        /// can do so after it is marked as set but before it has woken the waiting thread, so it is set again.
        /// </summary>
        private static void Uninterrupted<T>(
            Action<T> step,
            T argument)
        {
            var interrupted = false;
            while (true) {
                try {
                    step.Invoke(argument);
                    break;
                }
                catch (ThreadInterruptedException) {
                    interrupted = true;
                }
            }

            if (interrupted) {
                Thread.CurrentThread.Interrupt();
            }
        }

        private static void CheckTimeout(long timeout)
        {
            if (timeout < Timeout.Infinite) {
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout is less than -1");
            }
        }

        private static TimeoutException TimeoutExpired()
        {
            return new TimeoutException("ReaderWriterLock timeout expired");
        }

        private static ThreadRecord CreateThreadRecord()
        {
            return _threadRecord = new ThreadRecord();
        }

        /// <summary>
        /// The smallest power of two that gives every processor two slots, so that few threads share one. Sharing is
        /// correct, since a slot is a count, but costs the cache line.
        /// </summary>
        private static int GetSlotCount()
        {
            var count = 2;
            while (count < 2 * Environment.ProcessorCount) {
                count *= 2;
            }

            return count;
        }

        /// <summary>
        /// A number with at least 60 unused bytes on either side, so that it shares no 64-byte cache line with
        /// another field or slot.
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = 128)]
        private struct PaddedInt
        {
            [FieldOffset(64)] public int Value;
        }

        /// <summary>
        /// A lock that a thread holds for read, and how often.
        /// </summary>
        private struct Hold
        {
            public StripedReaderWriterLock Lock;
            public int Depth;
        }

        /// <summary>
        /// The reads that one thread holds, of all locks of this class. Only that thread uses it.
        /// </summary>
        private sealed class ThreadRecord
        {
            private static int _lastNumber;

            /// <summary>
            /// Picks the thread's slot in every lock. Dealt out in turn, so that threads spread over the slots.
            /// </summary>
            public readonly int Number = Interlocked.Increment(ref _lastNumber);

            /// <summary>
            /// The holds, without gaps from the start. A thread rarely has more than two, so a linear search is the
            /// fastest.
            /// </summary>
            public Hold[] Holds = new Hold[4];

            private int _count;

            public int IndexOf(StripedReaderWriterLock rwLock)
            {
                var holds = Holds;
                for (var i = 0; i < _count; i++) {
                    if (ReferenceEquals(holds[i].Lock, rwLock)) {
                        return i;
                    }
                }

                return -1;
            }

            public void ReserveHold()
            {
                if (_count == Holds.Length) {
                    Array.Resize(ref Holds, 2 * _count);
                }
            }

            public void AddHold(StripedReaderWriterLock rwLock)
            {
                Holds[_count].Lock = rwLock;
                Holds[_count].Depth = 1;
                _count++;
            }

            public void RemoveHold(int index)
            {
                // The last entry fills the gap. Its old place is cleared so that the thread keeps no unused lock alive.
                _count--;
                Holds[index] = Holds[_count];
                Holds[_count] = default;
            }
        }

        /// <summary>
        /// A blocked thread in the queue. The links and the grant are guarded by the queue's monitor.
        /// </summary>
        private sealed class Waiter
        {
            public const int Writer = -1;

            /// <summary>
            /// The slot of a reader, or <see cref="Writer" />.
            /// </summary>
            public readonly int Slot;

            // The thread has done its spinning, so the event does none.
            public readonly ManualResetEventSlim Signal = new ManualResetEventSlim(false, 0);

            public Waiter Previous;
            public Waiter Next;
            public bool IsGranted;

            public Waiter(int slot)
            {
                Slot = slot;
            }

            public bool IsWriter => Slot == Writer;
        }

        /// <summary>
        /// The moment at which an acquire runs out of time. One deadline covers all the waits of the acquire.
        /// </summary>
        private readonly struct Deadline
        {
            private const long Never = long.MaxValue;

            public readonly long Timestamp;

            public Deadline(long timeout)
            {
                Timestamp = timeout == Timeout.Infinite || timeout > int.MaxValue
                    ? Never
                    : Stopwatch.GetTimestamp() + timeout * Stopwatch.Frequency / 1000;
            }

            public bool IsExpired => RemainingMilliseconds == 0;

            /// <summary>
            /// The time left, rounded up so that it is 0 only when there is none, or -1 for no limit.
            /// </summary>
            public int RemainingMilliseconds {
                get {
                    if (Timestamp == Never) {
                        return Timeout.Infinite;
                    }

                    var remaining = Timestamp - Stopwatch.GetTimestamp();
                    if (remaining <= 0) {
                        return 0;
                    }

                    var milliseconds = (remaining * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                    return (int) Math.Min(milliseconds, int.MaxValue);
                }
            }
        }

        /// <summary>
        /// Spins until the spin limit or the deadline, whichever comes first.
        /// </summary>
        private struct TimedSpin
        {
            private readonly long _end;
            private SpinWait _spinner;

            public TimedSpin(Deadline deadline)
            {
                _end = Math.Min(Stopwatch.GetTimestamp() + SpinLimitTicks, deadline.Timestamp);
                _spinner = new SpinWait();
            }

            /// <summary>
            /// Spins or yields once, unless the time is up. Can throw for an interrupt.
            /// </summary>
            public bool SpinOnce()
            {
                if (Stopwatch.GetTimestamp() >= _end) {
                    return false;
                }

                // -1: give the processor to other threads that can run, but never sleep for a whole millisecond. With
                // more threads than processors, the thread that this one waits for may need the processor.
                _spinner.SpinOnce(-1);
                return true;
            }
        }
    }
}
