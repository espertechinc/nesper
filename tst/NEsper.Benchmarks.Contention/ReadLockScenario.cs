using System;
using System.Diagnostics;
using System.Threading;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.container;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// The read side of a reader-writer lock, the way the engine takes the EventProcessingRWLock on
/// every send: <c>ReadLock.AcquireScope()</c>, <c>--inner</c> work units, release, then
/// <c>--outer</c> units outside. No writer runs unless <c>--writer-ms</c> is given, so any loss
/// of scaling against "none" is the read side's own cost.
/// </summary>
public static class ReadLockScenario
{
    public const string AllVariants = "none,SlimReaderWriterLock,RWLockSlim.NoRecursion,default";

    public static void Run(Options options)
    {
        var inner = options.GetInt("inner", 200);
        var outer = options.GetInt("outer", 0);
        var writerMs = options.GetInt("writer-ms", 0);
        var writerHold = options.GetInt("writer-hold", 2000);
        Report.Header($"read-lock: inner={inner} units, outer={outer} units, writer every {writerMs} ms holding {writerHold} units", options);
        foreach (var variant in options.Variants(AllVariants)) {
            foreach (var threads in options.Threads) {
                var rw = Make(variant);
                using var writer = writerMs > 0 && rw != null ? new PeriodicWriter(rw, writerMs, writerHold) : null;
                var r = Runner.Run("read-lock", variant, threads, options.Seconds, _ => Body(rw, inner, outer));
                r.Extra = $"inner={inner};outer={outer};writes={writer?.Stop() ?? 0};release_fraction={r.ReleaseFraction:F3}";
                Report.Row(r, "none");
            }
        }
    }

    private static IReaderWriterLock? Make(string variant) => variant switch {
        "none" => null,
        "SlimReaderWriterLock" => new SlimReaderWriterLock(60000), // the engine's previous EventProcLock
        "RWLockSlim.NoRecursion" => new NoRecursionLock(),
        // the engine's EventProcLock as shipped
        "default" => new Configuration().Container.Resolve<IReaderWriterLockManager>().CreateLock("EventProcLock"),
        _ => throw new ArgumentException("unknown variant " + variant)
    };

    private static Func<StopFlag, ThreadResult> Body(IReaderWriterLock? rw, int inner, int outer)
    {
        if (rw == null) {
            return stop => {
                var result = new ThreadResult();
                while (!stop.Stop) {
                    Work.Spin(inner);
                    Work.Spin(outer);
                    result.Ops++;
                }
                return result;
            };
        }
        var read = rw.ReadLock;
        return stop => {
            var result = new ThreadResult();
            while (!stop.Stop) {
                var t0 = Stopwatch.GetTimestamp();
                long t1;
                using (read.AcquireScope()) {
                    result.WaitTicks += Stopwatch.GetTimestamp() - t0;
                    Work.Spin(inner);
                    t1 = Stopwatch.GetTimestamp();
                }
                result.ReleaseTicks += Stopwatch.GetTimestamp() - t1;
                Work.Spin(outer);
                result.Ops++;
            }
            return result;
        };
    }

    /// <summary>ReaderWriterLockSlim without recursion support, behind the same ILockable read side.</summary>
    private sealed class NoRecursionLock : IReaderWriterLock
    {
        private readonly ReaderWriterLockSlim _rw = new(LockRecursionPolicy.NoRecursion);
        public NoRecursionLock()
        {
            ReadLock = new Side(this, false);
            WriteLock = new Side(this, true);
        }
        public ILockable ReadLock { get; }
        public ILockable WriteLock { get; }
        public IDisposable AcquireReadLock() => ReadLock.Acquire();
        public IDisposable AcquireWriteLock() => WriteLock.Acquire();
        public IDisposable AcquireWriteLock(TimeSpan d) => WriteLock.Acquire();
        public void ReleaseWriteLock() => _rw.ExitWriteLock();
        public bool IsWriterLockHeld => _rw.IsWriteLockHeld;
#if DEBUG
        public bool Trace { get; set; }
#endif
        private sealed class Side : ILockable
        {
            private readonly NoRecursionLock _o;
            private readonly bool _write;
            public Side(NoRecursionLock o, bool write) { _o = o; _write = write; }
            private void Enter() { if (_write) _o._rw.EnterWriteLock(); else _o._rw.EnterReadLock(); }
            public void Release() { if (_write) _o._rw.ExitWriteLock(); else _o._rw.ExitReadLock(); }
            public IDisposable Acquire() { Enter(); return new com.espertech.esper.compat.TrackedDisposable(Release); }
            public IDisposable Acquire(long msec) => Acquire();
            public LockScope AcquireScope() { Enter(); return LockScopeFactory.For(this); }
            public LockScope AcquireScope(long msec) => AcquireScope();
            public IDisposable ReleaseAcquire() { Release(); return new com.espertech.esper.compat.TrackedDisposable(Enter); }
        }
    }
}

/// <summary>A background thread that takes the write lock every few milliseconds, like a deploy.</summary>
public sealed class PeriodicWriter : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _writes;

    public PeriodicWriter(IReaderWriterLock rw, int everyMs, int holdUnits)
    {
        _thread = new Thread(() => {
            while (!_stop) {
                Thread.Sleep(everyMs);
                using (rw.WriteLock.AcquireScope()) {
                    Work.Spin(holdUnits);
                }
                Interlocked.Increment(ref _writes);
            }
        }) { IsBackground = true, Name = "periodic-writer" };
        _thread.Start();
    }

    public long Stop()
    {
        _stop = true;
        _thread.Join();
        return Interlocked.Read(ref _writes);
    }

    public void Dispose()
    {
        if (!_stop) Stop();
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
