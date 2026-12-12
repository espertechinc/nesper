using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;

namespace NEsper.Benchmarks.Contention;

public class TradeEvent
{
    public string Symbol { get; set; } = string.Empty;
    public double Price { get; set; }
    public long Volume { get; set; }
}

/// <summary>
/// The engine end to end: N threads call SendEventBean on one runtime. The EventProcLock is
/// swapped through the reader-writer lock manager's category factory ("EventProcLock"), with no
/// product change: "default" (SlimReaderWriterLock, as shipped), "void" (no lock: the upper bound
/// a lock-free read side could reach) and "striped" (the harness prototype). "void-all" and
/// "striped-all" also swap the filter service's coarse lock, the other runtime-wide
/// reader-writer lock every send takes for read, and "striped-filter" swaps only that one.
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
/// <item>--churn-ms N: a background thread deploys and undeploys a statement every N ms
/// (write side of the EventProcLock).</item>
/// </list>
/// </summary>
public static class EngineScenario
{
    public const string AllVariants = "void-all,void,default,striped,striped-filter,striped-all";

    /// <summary>The filter service's coarse lock (the READMOSTLY default), also taken for read on every send.</summary>
    private const string FilterLockCategory = "com.espertech.esper.runtime.internal.filtersvcimpl.FilterServiceLockCoarse";

    public static void Run(Options options)
    {
        var mode = options.Get("mode", "disjoint");
        var churnMs = options.GetInt("churn-ms", 0);
        Report.Header($"engine: mode={mode}, churn every {churnMs} ms (0 = none)", options);
        foreach (var variant in options.Variants(AllVariants)) {
            foreach (var threads in options.Threads) {
                var r = RunOne(variant, mode, threads, churnMs, options.Seconds);
                Report.Row(r, "void-all");
            }
        }
    }

    private static RunResult RunOne(string variant, string mode, int threads, int churnMs, double seconds)
    {
        var config = new Configuration();
        config.Common.AddEventType(typeof(TradeEvent));
        config.Common.AddEventType("MapEvent", new Dictionary<string, object> {
            { "Symbol", typeof(string) }, { "Props", typeof(IDictionary<string, object>) }
        });
        var rwManager = (DefaultReaderWriterLockManager) config.Container.Resolve<IReaderWriterLockManager>();
        switch (variant) {
            case "default": break;
            case "void": rwManager.RegisterCategoryLock("EventProcLock", _ => new VoidReaderWriterLock()); break;
            case "striped": rwManager.RegisterCategoryLock("EventProcLock", t => new StripedReaderWriterLock(t)); break;
            case "striped-filter": rwManager.RegisterCategoryLock(FilterLockCategory, t => new StripedReaderWriterLock(t)); break;
            case "void-all":
                rwManager.RegisterCategoryLock("EventProcLock", _ => new VoidReaderWriterLock());
                rwManager.RegisterCategoryLock(FilterLockCategory, _ => new VoidReaderWriterLock());
                break;
            case "striped-all":
                rwManager.RegisterCategoryLock("EventProcLock", t => new StripedReaderWriterLock(t));
                rwManager.RegisterCategoryLock(FilterLockCategory, t => new StripedReaderWriterLock(t));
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

            var service = runtime.EventService;
            Action<int, int> send = mapped
                ? (t, i) => service.SendEventMap(mapsPerThread[t][i & 1023], "MapEvent")
                : (t, i) => service.SendEventBean(eventsPerThread[t][i & 1023], "TradeEvent");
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
            result.Extra = $"lock={runtime.RuntimeInstanceWideLock.GetType().Name};delivered={Interlocked.Read(ref delivered)};churns={churns};wait_fraction=not measured";
            return result;
        }
        finally {
            runtime.Destroy();
        }
    }
}
