using System;
using System.Diagnostics;
using System.Threading;
using com.espertech.esper.compat.threading.locks;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// Exclusive locks: every thread repeatedly takes the same lock, does <c>--inner</c> work units
/// inside it and <c>--outer</c> units outside it. Variant "none" (no lock) and "monitor"
/// (C# lock statement) are the baselines for the NEsper lock types.
/// </summary>
public static class ExclusiveLockScenario
{
    public const string AllVariants = "none,monitor,MonitorLock.Acquire,MonitorLock.AcquireScope,MonitorSlimLock.Acquire,MonitorSpinLock.Acquire,SlimLock";

    public static void Run(Options options)
    {
        var inner = options.GetInt("inner", 20);
        var outer = options.GetInt("outer", 200);
        Report.Header($"exclusive: inner={inner} units, outer={outer} units", options);
        foreach (var variant in options.Variants(AllVariants)) {
            foreach (var threads in options.Threads) {
                var body = Body(variant, inner, outer); // one lock per run, shared by all its threads
                var r = Runner.Run("exclusive", variant, threads, options.Seconds, _ => body);
                r.Extra = $"inner={inner};outer={outer}";
                Report.Row(r, "none");
            }
        }
    }

    private static Func<StopFlag, ThreadResult> Body(string variant, int inner, int outer)
    {
        return variant switch {
            "none" => stop => Loop(stop, inner, outer, () => null, _ => { }),
            "monitor" => MonitorBody(new object(), inner, outer),
            "MonitorLock.Acquire" => DisposableBody(new MonitorLock(60000), inner, outer),
            "MonitorLock.AcquireScope" => ScopeBody(new MonitorLock(60000), inner, outer),
            "MonitorSlimLock.Acquire" => DisposableBody(new MonitorSlimLock(60000), inner, outer),
            "MonitorSpinLock.Acquire" => DisposableBody(new MonitorSpinLock(60000), inner, outer),
            "SlimLock" => SlimLockBody(new SlimLock(), inner, outer),
            _ => throw new ArgumentException("unknown variant " + variant)
        };
    }

    private static long _counter;

    private static ThreadResult Loop(StopFlag stop, int inner, int outer, Func<IDisposable?> enter, Action<IDisposable?> exit)
    {
        var result = new ThreadResult();
        while (!stop.Stop) {
            var t0 = Stopwatch.GetTimestamp();
            var token = enter();
            var t1 = Stopwatch.GetTimestamp();
            _counter++;
            Work.Spin(inner);
            exit(token);
            Work.Spin(outer);
            result.WaitTicks += t1 - t0;
            result.Ops++;
        }
        return result;
    }

    private static Func<StopFlag, ThreadResult> MonitorBody(object gate, int inner, int outer)
    {
        return stop => {
            var result = new ThreadResult();
            while (!stop.Stop) {
                var t0 = Stopwatch.GetTimestamp();
                lock (gate) {
                    var t1 = Stopwatch.GetTimestamp();
                    _counter++;
                    Work.Spin(inner);
                    result.WaitTicks += t1 - t0;
                }
                Work.Spin(outer);
                result.Ops++;
            }
            return result;
        };
    }

    private static Func<StopFlag, ThreadResult> DisposableBody(ILockable lk, int inner, int outer)
        => stop => Loop(stop, inner, outer, () => lk.Acquire(), d => d!.Dispose());

    private static Func<StopFlag, ThreadResult> ScopeBody(ILockable lk, int inner, int outer)
        => stop => {
            var result = new ThreadResult();
            while (!stop.Stop) {
                var t0 = Stopwatch.GetTimestamp();
                using (lk.AcquireScope()) {
                    var t1 = Stopwatch.GetTimestamp();
                    _counter++;
                    Work.Spin(inner);
                    result.WaitTicks += t1 - t0;
                }
                Work.Spin(outer);
                result.Ops++;
            }
            return result;
        };

    private static Func<StopFlag, ThreadResult> SlimLockBody(SlimLock lk, int inner, int outer)
        => stop => {
            var result = new ThreadResult();
            while (!stop.Stop) {
                var t0 = Stopwatch.GetTimestamp();
                lk.Enter(60000);
                var t1 = Stopwatch.GetTimestamp();
                _counter++;
                Work.Spin(inner);
                lk.Release();
                Work.Spin(outer);
                result.WaitTicks += t1 - t0;
                result.Ops++;
            }
            return result;
        };
}
