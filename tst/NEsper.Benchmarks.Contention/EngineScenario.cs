using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.@internal.kernel.service;

namespace NEsper.Benchmarks.Contention;

public class TradeEvent
{
    public string Symbol { get; set; } = string.Empty;
    public double Price { get; set; }
    public long Volume { get; set; }
}

/// <summary>
/// The engine end to end: N threads send events to one runtime. Every send takes two runtime-wide
/// reader-writer locks for read, the EventProcLock and the filter service's coarse lock. The variants
/// choose them through the reader-writer lock manager's category factories:
/// "default" registers nothing, so it measures the locks as shipped; "previous" registers
/// SlimReaderWriterLock for both; "previous-event" and "previous-filter" register it for one of them;
/// "void-all" (both) and "void" (the EventProcLock only) take no lock, the upper bound a lock-free
/// read side could reach. "previous" is the baseline of the vs_baseline column and runs first.
/// Each row names the type of both locks.
/// <list type="bullet">
/// <item>--mode disjoint: one stateless filter statement per thread, each thread sends its own
/// symbol, so no statement lock is shared: what remains shared is the EventProcLock and the
/// filter service.</item>
/// <item>--mode shared: one stateful statement (length window + avg) matched by every event, so
/// every send takes the same statement lock.</item>
/// <item>--mode mapped-typed and mapped-object: as disjoint, with Map events and statements that
/// select a mapped property, Props('k'). In mapped-typed the property value is a
/// Dictionary&lt;string, string&gt;, so each read looks its type up in MagicMarker's process-wide
/// cache; in mapped-object it is a Dictionary&lt;string, object&gt;, which needs no lookup.</item>
/// <item>--mode named-window: each thread inserts into its own named window, which has one
/// consuming statement, so every send also runs the named-window dispatch.</item>
/// <item>--mode pattern: each thread has its own event types and its own statement
/// every a=A -&gt; b=B(Key = a.Key), and sends A, B pairs, so each event changes the filters and
/// no statement lock is shared.</item>
/// <item>--mode pattern-mixed: one thread does as in pattern, the others as in disjoint.</item>
/// <item>--churn-ms N: a background thread deploys and undeploys a statement every N ms
/// (write side of the EventProcLock).</item>
/// </list>
/// </summary>
public static class EngineScenario
{
    public const string AllVariants = "previous,default,previous-event,previous-filter,void-all,void";

    private const string BaselineVariant = "previous";

    private const string EventProcLockCategory = "EventProcLock";

    /// <summary>The filter service's coarse lock (the READMOSTLY profile), also taken for read on every send.</summary>
    private const string FilterLockCategory = "com.espertech.esper.runtime.internal.filtersvcimpl.FilterServiceLockCoarse";

    public static void Run(Options options)
    {
        var mode = options.Get("mode", "disjoint");
        var churnMs = options.GetInt("churn-ms", 0);
        Report.Header($"engine: mode={mode}, churn every {churnMs} ms (0 = none)", options);
        // the baseline goes first, so that every other row can be compared with it
        foreach (var variant in options.Variants(AllVariants).OrderBy(v => v == BaselineVariant ? 0 : 1)) {
            foreach (var threads in options.Threads) {
                var r = RunOne(variant, mode, threads, churnMs, options.Seconds);
                Report.Row(r, BaselineVariant);
            }
        }
    }

    private static RunResult RunOne(string variant, string mode, int threads, int churnMs, double seconds)
    {
        var config = new Configuration();
        // compile on the calling thread: the compiler's thread pool gives each of its threads 10 s,
        // which the many statements of the pattern modes can exceed
        config.Compiler.ByteCode.ThreadPoolCompilerNumThreads = 0;
        config.Common.AddEventType(typeof(TradeEvent));
        // in the pattern modes, the threads below this index change the filters with their events
        var patternThreads = mode == "pattern" ? threads : mode == "pattern-mixed" ? 1 : 0;
        for (var t = 0; t < patternThreads; t++) {
            config.Common.AddEventType($"A{t}", new Dictionary<string, object> { { "Key", typeof(int) } });
            config.Common.AddEventType($"B{t}", new Dictionary<string, object> { { "Key", typeof(int) } });
        }

        config.Common.AddEventType("MapEvent", new Dictionary<string, object> {
            { "Symbol", typeof(string) }, { "Props", typeof(IDictionary<string, object>) }
        });
        var rwManager = (DefaultReaderWriterLockManager) config.Container.Resolve<IReaderWriterLockManager>();
        switch (variant) {
            case "default": break;
            case "previous":
                rwManager.RegisterCategoryLock(EventProcLockCategory, t => new SlimReaderWriterLock(t));
                rwManager.RegisterCategoryLock(FilterLockCategory, t => new SlimReaderWriterLock(t));
                break;
            case "previous-event": rwManager.RegisterCategoryLock(EventProcLockCategory, t => new SlimReaderWriterLock(t)); break;
            case "previous-filter": rwManager.RegisterCategoryLock(FilterLockCategory, t => new SlimReaderWriterLock(t)); break;
            case "void": rwManager.RegisterCategoryLock(EventProcLockCategory, _ => new VoidReaderWriterLock()); break;
            case "void-all":
                rwManager.RegisterCategoryLock(EventProcLockCategory, _ => new VoidReaderWriterLock());
                rwManager.RegisterCategoryLock(FilterLockCategory, _ => new VoidReaderWriterLock());
                break;
            default: throw new ArgumentException("unknown variant " + variant);
        }

        var runtime = EPRuntimeProvider.GetRuntime($"contention-{Guid.NewGuid()}", config);
        try {
            var compiler = EPCompilerProvider.Compiler;
            var args = new CompilerArguments(config);
            var epl = new StringBuilder();
            if (mode == "disjoint") {
                for (var t = 0; t < threads; t++) {
                    epl.Append($"@name('s{t}') select Symbol, Price from TradeEvent(Symbol='S{t}');\n");
                }
            }
            else if (mode.StartsWith("mapped-")) {
                for (var t = 0; t < threads; t++) {
                    epl.Append($"@name('s{t}') select Symbol, Props('k') as p from MapEvent(Symbol='S{t}');\n");
                }
            }
            else if (mode == "named-window") {
                for (var t = 0; t < threads; t++) {
                    epl.Append($"create window W{t}#lastevent as TradeEvent;\n");
                    epl.Append($"insert into W{t} select * from TradeEvent(Symbol='S{t}');\n");
                    epl.Append($"@name('s{t}') select Symbol, Price from W{t};\n");
                }
            }
            else if (patternThreads > 0) {
                for (var t = 0; t < threads; t++) {
                    epl.Append(t < patternThreads
                        ? $"@name('s{t}') select a.Key as k from pattern [every a=A{t} -> b=B{t}(Key = a.Key)];\n"
                        : $"@name('s{t}') select Symbol, Price from TradeEvent(Symbol='S{t}');\n");
                }
            }
            else if (mode == "shared") {
                epl.Append("@name('s0') select avg(Price) as avgPrice from TradeEvent#length(1000);\n");
            }
            else {
                throw new ArgumentException("unknown mode " + mode);
            }

            var deployment = runtime.DeploymentService.Deploy(compiler.Compile(epl.ToString(), args));
            long delivered = 0;
            var listener = new DelegateUpdateListener {
                ProcUpdate = (_, e) => Interlocked.Add(ref delivered, e.NewEvents?.Length ?? 0)
            };
            foreach (var s in deployment.Statements.Where(s => s.Name.StartsWith('s') && !s.Name.StartsWith("stmt"))) s.AddListener(listener);

            var churnCompiled = churnMs > 0
                ? compiler.Compile("select * from TradeEvent(Symbol='none')", args)
                : null;

            var eventsPerThread = Enumerable.Range(0, threads)
                .Select(t => Enumerable.Range(0, 1024)
                    .Select(i => new TradeEvent { Symbol = mode == "shared" ? "S0" : $"S{t}", Price = 100 + i, Volume = i })
                    .ToArray())
                .ToArray();

            var mapped = mode.StartsWith("mapped-");
            var mapsPerThread = Enumerable.Range(0, mapped ? threads : 0)
                .Select(t => Enumerable.Range(0, 1024)
                    .Select(_ => (IDictionary<string, object>) new Dictionary<string, object> {
                        { "Symbol", $"S{t}" },
                        { "Props", mode == "mapped-typed" ? new Dictionary<string, string> { { "k", "v" } } : new Dictionary<string, object> { { "k", "v" } } }
                    })
                    .ToArray())
                .ToArray();

            // each pattern thread alternates A and B of one key, so every pair completes its pattern
            var pairsPerThread = Enumerable.Range(0, patternThreads)
                .Select(_ => Enumerable.Range(0, 1024)
                    .Select(i => (IDictionary<string, object>) new Dictionary<string, object> { { "Key", i / 2 } })
                    .ToArray())
                .ToArray();
            var aNames = Enumerable.Range(0, patternThreads).Select(t => $"A{t}").ToArray();
            var bNames = Enumerable.Range(0, patternThreads).Select(t => $"B{t}").ToArray();

            var service = runtime.EventService;
            Action<int, int> sendPlain = mapped
                ? (t, i) => service.SendEventMap(mapsPerThread[t][i & 1023], "MapEvent")
                : (t, i) => service.SendEventBean(eventsPerThread[t][i & 1023], "TradeEvent");
            Action<int, int> send = patternThreads == 0
                ? sendPlain
                : (t, i) => {
                    if (t < patternThreads) {
                        service.SendEventMap(pairsPerThread[t][i & 1023], (i & 1) == 0 ? aNames[t] : bNames[t]);
                    }
                    else {
                        sendPlain(t, i);
                    }
                };
            // Warm up the send path on this thread.
            for (var i = 0; i < 2000; i++) send(0, i);

            long churns = 0;
            var churnStop = false;
            Thread? churnThread = null;
            if (churnCompiled != null) {
                churnThread = new Thread(() => {
                    while (!Volatile.Read(ref churnStop)) {
                        var d = runtime.DeploymentService.Deploy(churnCompiled);
                        runtime.DeploymentService.Undeploy(d.DeploymentId);
                        Interlocked.Increment(ref churns);
                        Thread.Sleep(churnMs);
                    }
                }) { IsBackground = true };
                churnThread.Start();
            }

            var result = Runner.Run("engine-" + mode, variant, threads, seconds, t => stop => {
                var r = new ThreadResult();
                var i = 0;
                while (!stop.Stop) {
                    send(t, i++);
                    r.Ops++;
                }
                return r;
            });

            Volatile.Write(ref churnStop, true);
            churnThread?.Join();
            result.Extra = $"lock={runtime.RuntimeInstanceWideLock.GetType().Name};filter_lock={FilterLockOf(runtime).GetType().Name};delivered={Interlocked.Read(ref delivered)};churns={churns};wait_fraction=not measured";
            return result;
        }
        finally {
            runtime.Destroy();
        }
    }

    /// <summary>The filter service's lock is not public, so it is read through reflection.</summary>
    private static IReaderWriterLock FilterLockOf(EPRuntime runtime)
    {
        var filterService = ((EPRuntimeImpl) runtime).ServicesContext.FilterService;
        var field = filterService.GetType().GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("no lock field on " + filterService.GetType().Name);
        return (IReaderWriterLock) field.GetValue(filterService)!;
    }
}
