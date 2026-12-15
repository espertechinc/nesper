using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.concurrency;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.container;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// Compile latency and the CPU used while compiling, one caller thread, one module at a time.
/// A module with more than one statement is compiled on a pool of
/// <c>ThreadPoolCompilerNumThreads</c> threads that is created and shut down for each compile.
/// <list type="bullet">
/// <item>"pool-N": the compiler's own pool of N threads ("pool-8" is the default).</item>
/// <item>"pool-0": no pool, statements are compiled on the calling thread.</item>
/// <item>"clr-pool": the same number of submissions, run on the CLR thread pool through a
/// CompilerThreadPoolFactory, so there are no pool threads to join at shutdown.</item>
/// </list>
/// "shutdown" rows time <c>MultiThreadedTaskScheduler.Shutdown</c> alone, on an idle 8-thread
/// scheduler, <c>--idle-ms</c> after it was created.
/// </summary>
public static class CompileScenario
{
    public const string AllVariants = "pool-8,pool-0,clr-pool";

    public static void Run(Options options)
    {
        var iterations = options.GetInt("iterations", 15);
        var statementCounts = options.Get("statements", "1,2,3,10").Split(',').Select(int.Parse).ToArray();
        Console.WriteLine($"# compile: {iterations} compiles per row, after 3 warm-up compiles");
        Console.WriteLine($"# machine: {Report.CpuName()}, logical processors {Environment.ProcessorCount}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, .NET {Environment.Version}");
        Console.WriteLine("scenario\tvariant\tstatements\tmedian_ms\tmin_ms\tmax_ms\tbusy_cores\tcpu_ms_per_compile\tmonitor_contentions");
        foreach (var statements in statementCounts) {
            foreach (var variant in options.Variants(AllVariants)) {
                CompileRow(variant, statements, iterations);
            }
        }
        foreach (var idle in options.Get("idle-ms", "20,250,500,900").Split(',').Select(int.Parse)) {
            ShutdownRow(idle, iterations);
        }
    }

    private static void CompileRow(string variant, int statements, int iterations)
    {
        var config = new Configuration();
        config.Common.AddEventType(typeof(TradeEvent));
        if (variant == "clr-pool") {
            config.Container.Register<CompilerThreadPoolFactory>((_, _) => Executors.DefaultExecutor(), Lifespan.Singleton);
        }
        else if (variant.StartsWith("pool-")) {
            config.Compiler.ByteCode.ThreadPoolCompilerNumThreads = int.Parse(variant.Substring(5), CultureInfo.InvariantCulture);
        }
        else {
            throw new ArgumentException("unknown variant " + variant);
        }

        var epl = new StringBuilder();
        for (var i = 0; i < statements; i++) {
            epl.Append($"@name('s{i}') select Symbol, Price * {i + 1} as p from TradeEvent(Volume > {i});\n");
        }
        var args = new CompilerArguments(config);
        Row("compile", variant, statements.ToString(CultureInfo.InvariantCulture), iterations, () => {
            var sw = Stopwatch.StartNew();
            EPCompilerProvider.Compiler.Compile(epl.ToString(), args);
            return sw.Elapsed.TotalMilliseconds;
        });
    }

    private static void ShutdownRow(int idleMs, int iterations)
    {
        Row("shutdown", $"idle-{idleMs}ms", "-", iterations, () => {
            var scheduler = new MultiThreadedTaskScheduler(8);
            Thread.Sleep(idleMs);
            var sw = Stopwatch.StartNew();
            scheduler.Shutdown();
            return sw.Elapsed.TotalMilliseconds;
        });
    }

    private static void Row(string scenario, string variant, string statements, int iterations, Func<double> timed)
    {
        for (var i = 0; i < 3; i++) timed();
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpu0 = process.TotalProcessorTime;
        var contention0 = Monitor.LockContentionCount;
        var wall = Stopwatch.StartNew();
        var times = new List<double>();
        for (var i = 0; i < iterations; i++) times.Add(timed());
        wall.Stop();
        process.Refresh();
        var cpu = (process.TotalProcessorTime - cpu0).TotalMilliseconds;
        times.Sort();
        Console.WriteLine(string.Join("\t", scenario, variant, statements,
            F(times[times.Count / 2]), F(times[0]), F(times[^1]),
            (cpu / wall.Elapsed.TotalMilliseconds).ToString("F2", CultureInfo.InvariantCulture),
            F(cpu / iterations), Monitor.LockContentionCount - contention0));
    }

    private static string F(double v) => v.ToString("F0", CultureInfo.InvariantCulture);
}
