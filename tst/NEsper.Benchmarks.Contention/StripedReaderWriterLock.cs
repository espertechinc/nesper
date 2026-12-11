using System;
using System.Runtime.InteropServices;
using System.Threading;
using com.espertech.esper.compat;
using com.espertech.esper.compat.threading.locks;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// Prototype only (harness, not product): a reader-writer lock whose read side writes no shared
/// cache line. Each thread is given a reader slot on its own cache line; a reader increments its
/// slot and checks the writer flag, a writer raises the flag and waits for every slot to drain.
/// This is the per-CPU reader-counter technique (Linux percpu-rwsem, BRAVO): reads are
/// wait-free while no writer is present, and writers keep full exclusion against readers.
/// <para>
/// Limitations of the prototype: read recursion is tracked per thread for one lock instance at a
/// time (enough for the harness and a single-stage runtime); a read-to-write upgrade deadlocks,
/// as with ReaderWriterLockSlim; writers are not fair to each other.
/// </para>
/// </summary>
public sealed class StripedReaderWriterLock : IReaderWriterLock
{
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedCounter
    {
        [FieldOffset(64)] public int Value;
    }

    private readonly PaddedCounter[] _slots;
    private readonly int _mask;
    private readonly object _writerGate = new();
    private readonly int _timeoutMillis;
    private volatile int _writerActive;
    private Thread? _writerThread;
    private int _writerDepth;
    private static int _nextSlot;

    [ThreadStatic] private static int _threadSlot;
    [ThreadStatic] private static bool _threadSlotSet;
    [ThreadStatic] private static StripedReaderWriterLock? _readOwner;
    [ThreadStatic] private static int _readDepth;

    public StripedReaderWriterLock(int timeoutMillis = 60000)
    {
        var size = 1;
        while (size < Environment.ProcessorCount * 2) size <<= 1;
        _slots = new PaddedCounter[size];
        _mask = size - 1;
        _timeoutMillis = timeoutMillis;
        ReadLock = new ReadSide(this);
        WriteLock = new WriteSide(this);
    }

    public ILockable ReadLock { get; }
    public ILockable WriteLock { get; }
    public bool IsWriterLockHeld => _writerThread == Thread.CurrentThread;
#if DEBUG
    public bool Trace { get; set; }
#endif

    private static int Slot()
    {
        if (!_threadSlotSet) {
            _threadSlot = Interlocked.Increment(ref _nextSlot);
            _threadSlotSet = true;
        }
        return _threadSlot;
    }

    public void EnterRead()
    {
        if (_readOwner == this && _readDepth > 0) {
            _readDepth++;
            return;
        }
        if (_writerThread == Thread.CurrentThread) {
            // Read inside our own write: allowed, as with a recursive ReaderWriterLockSlim.
            _readOwner = this;
            _readDepth = 1;
            Interlocked.Increment(ref _slots[Slot() & _mask].Value);
            return;
        }
        ref var slot = ref _slots[Slot() & _mask].Value;
        var start = Environment.TickCount64;
        while (true) {
            Interlocked.Increment(ref slot); // full fence: the flag read below cannot move above it
            if (_writerActive == 0) {
                _readOwner = this;
                _readDepth = 1;
                return;
            }
            Interlocked.Decrement(ref slot);
            var spin = new SpinWait();
            while (_writerActive != 0) {
                spin.SpinOnce(sleep1Threshold: -1);
                if (Environment.TickCount64 - start > _timeoutMillis) throw new TimeoutException("read lock timeout");
            }
        }
    }

    public void ExitRead()
    {
        if (--_readDepth > 0) return;
        _readOwner = null;
        Interlocked.Decrement(ref _slots[Slot() & _mask].Value);
    }

    public void EnterWrite(int timeoutMillis)
    {
        if (_writerThread == Thread.CurrentThread) {
            _writerDepth++;
            return;
        }
        if (!Monitor.TryEnter(_writerGate, timeoutMillis)) throw new TimeoutException("write lock timeout");
        Interlocked.Exchange(ref _writerActive, 1);
        var start = Environment.TickCount64;
        var spin = new SpinWait();
        for (var i = 0; i < _slots.Length; i++) {
            while (Volatile.Read(ref _slots[i].Value) != 0) {
                spin.SpinOnce();
                if (Environment.TickCount64 - start > timeoutMillis) {
                    Interlocked.Exchange(ref _writerActive, 0);
                    Monitor.Exit(_writerGate);
                    throw new TimeoutException("write lock timeout");
                }
            }
        }
        _writerThread = Thread.CurrentThread;
        _writerDepth = 1;
    }

    public void ExitWrite()
    {
        if (--_writerDepth > 0) return;
        _writerThread = null;
        Interlocked.Exchange(ref _writerActive, 0);
        Monitor.Exit(_writerGate);
    }

    public IDisposable AcquireReadLock()
    {
        EnterRead();
        return new TrackedDisposable(ExitRead);
    }

    public IDisposable AcquireWriteLock()
    {
        EnterWrite(_timeoutMillis);
        return new TrackedDisposable(ExitWrite);
    }

    public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration)
    {
        EnterWrite((int) lockWaitDuration.TotalMilliseconds);
        return new TrackedDisposable(ExitWrite);
    }

    public void ReleaseWriteLock() => ExitWrite();

    private sealed class ReadSide : ILockable
    {
        private readonly StripedReaderWriterLock _owner;
        public ReadSide(StripedReaderWriterLock owner) => _owner = owner;
        public IDisposable Acquire() { _owner.EnterRead(); return new TrackedDisposable(_owner.ExitRead); }
        public IDisposable Acquire(long msec) => Acquire();
        public LockScope AcquireScope() { _owner.EnterRead(); return LockScopeFactory.For(this); }
        public LockScope AcquireScope(long msec) => AcquireScope();
        public IDisposable ReleaseAcquire() { _owner.ExitRead(); return new TrackedDisposable(_owner.EnterRead); }
        public void Release() => _owner.ExitRead();
    }

    private sealed class WriteSide : ILockable
    {
        private readonly StripedReaderWriterLock _owner;
        public WriteSide(StripedReaderWriterLock owner) => _owner = owner;
        public IDisposable Acquire() { _owner.EnterWrite(_owner._timeoutMillis); return new TrackedDisposable(_owner.ExitWrite); }
        public IDisposable Acquire(long msec) { _owner.EnterWrite((int) msec); return new TrackedDisposable(_owner.ExitWrite); }
        public LockScope AcquireScope() { _owner.EnterWrite(_owner._timeoutMillis); return LockScopeFactory.For(this); }
        public LockScope AcquireScope(long msec) { _owner.EnterWrite((int) msec); return LockScopeFactory.For(this); }
        public IDisposable ReleaseAcquire() { _owner.ExitWrite(); return new TrackedDisposable(() => _owner.EnterWrite(_owner._timeoutMillis)); }
        public void Release() => _owner.ExitWrite();
    }
}

/// <summary>LockScope's constructor is internal to NEsper.Compat; build one through reflection once.</summary>
internal static class LockScopeFactory
{
    private static readonly Func<ILockable, LockScope> Make = Build();

    private static Func<ILockable, LockScope> Build()
    {
        var ctor = typeof(LockScope).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, new[] { typeof(ILockable) }, null)!;
        var p = System.Linq.Expressions.Expression.Parameter(typeof(ILockable));
        return System.Linq.Expressions.Expression.Lambda<Func<ILockable, LockScope>>(
            System.Linq.Expressions.Expression.New(ctor, p), p).Compile();
    }

    public static LockScope For(ILockable lockable) => Make(lockable);
}
