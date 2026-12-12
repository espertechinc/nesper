using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace NEsper.Benchmarks.Contention;

/// <summary>Options shared by every scenario, parsed from "--name value" pairs.</summary>
public sealed class Options
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public Options(IEnumerable<string> args)
    {
        string? key = null;
        foreach (var arg in args) {
            if (arg.StartsWith("--")) {
                if (key != null) _values[key] = "true";
                key = arg.Substring(2);
            }
            else if (key != null) {
                _values[key] = arg;
                key = null;
            }
        }
        if (key != null) _values[key] = "true";
    }

    public string Get(string name, string defaultValue) => _values.TryGetValue(name, out var v) ? v : defaultValue;
    public int GetInt(string name, int defaultValue) => _values.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : defaultValue;
    public double GetDouble(string name, double defaultValue) => _values.TryGetValue(name, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : defaultValue;
    public bool Has(string name) => _values.ContainsKey(name);

    public int[] Threads => Get("threads", DefaultThreads()).Split(',').Select(int.Parse).ToArray();
    public double Seconds => GetDouble("seconds", 2.0);
    public string[] Variants(string defaults) => Get("variants", defaults).Split(',');

    private static string DefaultThreads()
    {
        var list = new List<int> { 1, 2, 4, 8, 16 };
        if (Environment.ProcessorCount > 16) list.Add(Environment.ProcessorCount);
        return string.Join(",", list.Where(t => t <= Math.Max(Environment.ProcessorCount, 1)));
    }
}

/// <summary>Calibrated busy work, so a critical section has a known length.</summary>
public static class Work
{
    private static double _nsPerUnit = double.NaN;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Spin(int units)
    {
        long x = units;
        for (var i = 0; i < units; i++) {
            x = x * 6364136223846793005L + 1442695040888963407L;
        }
        return x;
    }

    public static double NsPerUnit {
        get {
            if (double.IsNaN(_nsPerUnit)) {
                Spin(1_000_000);
                var sw = Stopwatch.StartNew();
                Spin(50_000_000);
                _nsPerUnit = sw.Elapsed.TotalMilliseconds * 1e6 / 50_000_000;
            }
            return _nsPerUnit;
        }
    }
}

/// <summary>Per-thread result of one measured run.</summary>
public struct ThreadResult
{
    public long Ops;
    public long WaitTicks;
    /// <summary>Time spent releasing the lock; only the read-lock scenario measures it.</summary>
    public long ReleaseTicks;
}

/// <summary>One measured run: N threads for a fixed time, with the process counters around it.</summary>
public sealed class RunResult
{
    public string Scenario = "";
    public string Variant = "";
    public int Threads;
    public double WallSeconds;
    public long Ops;
    public double CpuSeconds;
    public long LockContention;
    public long WaitTicks;
    public long ReleaseTicks;
    public int Gen0;
    public int Gen2;
    public string Extra = "";

    public double OpsPerSecond => Ops / WallSeconds;
    /// <summary>CPU used, as a percentage of the whole machine (all logical processors).</summary>
    public double MachineCpuPercent => 100.0 * CpuSeconds / (WallSeconds * Environment.ProcessorCount);
    public double ReleaseFraction => Threads == 0 ? 0 : (double) ReleaseTicks / Stopwatch.Frequency / (WallSeconds * Threads);
    /// <summary>Fraction of the worker threads' time spent waiting to acquire the lock under test.</summary>
    public double WaitFraction => Threads == 0 ? 0 : (double) WaitTicks / Stopwatch.Frequency / (WallSeconds * Threads);
}

public static class Runner
{
    /// <summary>
    /// Runs <paramref name="threads"/> copies of <paramref name="body"/> for <paramref name="seconds"/>.
    /// Each body loops until the stop flag is set and reports its op count and its lock-wait ticks.
    /// </summary>
    public static RunResult Run(
        string scenario,
        string variant,
        int threads,
        double seconds,
        Func<int, Func<StopFlag, ThreadResult>> bodyFactory)
    {
        var stop = new StopFlag();
        var results = new ThreadResult[threads];
        var bodies = Enumerable.Range(0, threads).Select(bodyFactory).ToArray();
        var ready = new CountdownEvent(threads);
        var go = new ManualResetEventSlim(false);
        var workers = new Thread[threads];
        for (var t = 0; t < threads; t++) {
            var index = t;
            workers[t] = new Thread(() => {
                ready.Signal();
                go.Wait();
                results[index] = bodies[index](stop);
            }) { IsBackground = true, Name = $"contention-{index}" };
            workers[t].Start();
        }

        ready.Wait();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpu0 = process.TotalProcessorTime;
        var contention0 = Monitor.LockContentionCount;
        var gen0 = GC.CollectionCount(0);
        var gen2 = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();
        go.Set();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        stop.Stop = true;
        foreach (var w in workers) w.Join();
        sw.Stop();
        process.Refresh();

        return new RunResult {
            Scenario = scenario,
            Variant = variant,
            Threads = threads,
            WallSeconds = sw.Elapsed.TotalSeconds,
            Ops = results.Sum(r => r.Ops),
            WaitTicks = results.Sum(r => r.WaitTicks),
            ReleaseTicks = results.Sum(r => r.ReleaseTicks),
            CpuSeconds = (process.TotalProcessorTime - cpu0).TotalSeconds,
            LockContention = Monitor.LockContentionCount - contention0,
            Gen0 = GC.CollectionCount(0) - gen0,
            Gen2 = GC.CollectionCount(2) - gen2,
        };
    }
}

public sealed class StopFlag
{
    public volatile bool Stop;
}

public static class Report
{
    public static void Header(string title, Options options)
    {
        Console.WriteLine($"# {title}");
        Console.WriteLine($"# machine: {CpuName()}, logical processors {Environment.ProcessorCount}, {RuntimeInformation.OSDescription}, .NET {Environment.Version}, {(IsDebug ? "Debug" : "Release")} build, ServerGC={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine($"# work unit: {Work.NsPerUnit:F2} ns; seconds per point: {options.Seconds}");
        Console.WriteLine("scenario\tvariant\tthreads\tops_per_sec\tscaling_vs_1t\tvs_baseline\tmachine_cpu_pct\twait_fraction\tmonitor_contentions\tgen0\tgen2\textra");
    }

    private static readonly Dictionary<string, double> SingleThread = new();
    private static readonly Dictionary<string, double> Baseline = new();

    public static void Row(RunResult r, string? baselineVariant)
    {
        var key = r.Scenario + "|" + r.Variant;
        if (r.Threads == 1) SingleThread[key] = r.OpsPerSecond;
        if (r.Variant == baselineVariant) Baseline[r.Scenario + "|" + r.Threads] = r.OpsPerSecond;
        var scaling = SingleThread.TryGetValue(key, out var s1) ? r.OpsPerSecond / s1 : double.NaN;
        var vsBase = Baseline.TryGetValue(r.Scenario + "|" + r.Threads, out var b) ? r.OpsPerSecond / b : double.NaN;
        Console.WriteLine(string.Join("\t",
            r.Scenario, r.Variant, r.Threads,
            r.OpsPerSecond.ToString("F0", CultureInfo.InvariantCulture),
            scaling.ToString("F2", CultureInfo.InvariantCulture),
            vsBase.ToString("F2", CultureInfo.InvariantCulture),
            r.MachineCpuPercent.ToString("F1", CultureInfo.InvariantCulture),
            r.WaitFraction.ToString("F3", CultureInfo.InvariantCulture),
            r.LockContention, r.Gen0, r.Gen2, r.Extra));
    }

#if DEBUG
    private const bool IsDebug = true;
#else
    private const bool IsDebug = false;
#endif

    public static string CpuName()
    {
        try {
            if (OperatingSystem.IsWindows()) {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "unknown CPU";
            }
            var line = System.IO.File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"));
            return line?.Split(':', 2)[1].Trim() ?? "unknown CPU";
        }
        catch {
            return "unknown CPU";
        }
    }
}
