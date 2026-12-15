using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// "sample -- &lt;command&gt; [args]": runs a command (for example a unit-test run) and samples, every
/// <c>--interval-ms</c>, the CPU used by every process whose name matches <c>--match</c>
/// (default "testhost,dotnet,vstest"), counted as busy logical processors, and the number of
/// their threads seen in the Running state. Prints a summary and, with <c>--timeline</c>, one
/// row per sample.
/// </summary>
public static class CpuSampler
{
    public static int Run(string[] args)
    {
        var split = Array.IndexOf(args, "--");
        if (split < 0 || split == args.Length - 1) {
            Console.Error.WriteLine("usage: sample [--interval-ms 1000] [--match testhost,dotnet] [--timeline] -- <command> [args]");
            return 2;
        }
        var options = new Options(args.Take(split));
        var command = args[split + 1];
        var commandArgs = args.Skip(split + 2).ToArray();
        var interval = options.GetInt("interval-ms", 1000);
        var match = options.Get("match", "testhost,dotnet,vstest").Split(',');
        var timeline = options.Has("timeline");
        var cpus = Environment.ProcessorCount;
        var self = Environment.ProcessId;

        Console.WriteLine($"# sample: {command} {string.Join(" ", commandArgs)}");
        Console.WriteLine($"# machine: {Report.CpuName()}, logical processors {cpus}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, .NET {Environment.Version}");
        var psi = new ProcessStartInfo(command) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in commandArgs) psi.ArgumentList.Add(a);
        var output = new List<string>();
        using var child = Process.Start(psi)!;
        child.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        child.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();

        var last = new Dictionary<int, (string name, TimeSpan cpu)>();
        var samples = new List<(double t, double busy, int procs, int running, int threads, string top)>();
        var perProcessCpu = new Dictionary<string, double>();
        var sw = Stopwatch.StartNew();
        var lastT = 0.0;
        while (!child.HasExited) {
            Thread.Sleep(interval);
            var now = sw.Elapsed.TotalSeconds;
            var dt = now - lastT;
            lastT = now;
            double busy = 0;
            int procs = 0, running = 0, threads = 0;
            var tops = new List<(string, double)>();
            var seen = new Dictionary<int, (string, TimeSpan)>();
            foreach (var p in Process.GetProcesses()) {
                try {
                    if (p.Id == self || !match.Any(m => p.ProcessName.StartsWith(m, StringComparison.OrdinalIgnoreCase))) continue;
                    var cpu = p.TotalProcessorTime;
                    seen[p.Id] = (p.ProcessName, cpu);
                    procs++;
                    var th = p.Threads;
                    threads += th.Count;
                    foreach (ProcessThread t in th) {
                        if (t.ThreadState == System.Diagnostics.ThreadState.Running) running++;
                    }
                    if (last.TryGetValue(p.Id, out var prev)) {
                        var cores = (cpu - prev.cpu).TotalSeconds / dt;
                        busy += cores;
                        tops.Add(($"{p.ProcessName}:{p.Id}", cores));
                        var key = $"{p.ProcessName}:{p.Id}";
                        perProcessCpu[key] = perProcessCpu.GetValueOrDefault(key) + (cpu - prev.cpu).TotalSeconds;
                    }
                }
                catch {
                    // process exited or access denied: skip it
                }
                finally {
                    p.Dispose();
                }
            }
            last = seen;
            var top = string.Join(" ", tops.OrderByDescending(x => x.Item2).Take(4).Select(x => $"{x.Item1}={x.Item2:F2}"));
            samples.Add((now, busy, procs, running, threads, top));
            if (timeline) {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "t={0,7:F1}s busy_cores={1,6:F2} machine_pct={2,5:F1} procs={3,2} running_threads={4,3} threads={5,4} top: {6}",
                    now, busy, 100 * busy / cpus, procs, running, threads, top));
            }
        }
        child.WaitForExit();

        var busySamples = samples.Where(s => s.procs > 0).ToList();
        Console.WriteLine();
        Console.WriteLine($"exit code: {child.ExitCode}; wall {sw.Elapsed.TotalSeconds:F1} s; samples {samples.Count} at {interval} ms");
        if (busySamples.Count > 0) {
            var avg = busySamples.Average(s => s.busy);
            var sorted = busySamples.Select(s => s.busy).OrderBy(x => x).ToArray();
            double Pct(double q) => sorted[(int) Math.Min(sorted.Length - 1, Math.Floor(q * sorted.Length))];
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "busy logical processors: mean {0:F2} ({1:F1}% of {2}), median {3:F2}, p90 {4:F2}, max {5:F2}",
                avg, 100 * avg / cpus, cpus, Pct(0.5), Pct(0.9), sorted[^1]));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "matching processes alive per sample: mean {0:F1}, max {1}; threads in Running state per sample: mean {2:F1}, max {3}",
                busySamples.Average(s => s.procs), busySamples.Max(s => s.procs),
                busySamples.Average(s => s.running), busySamples.Max(s => s.running)));
            Console.WriteLine("histogram of busy logical processors (samples):");
            foreach (var bucket in busySamples.GroupBy(s => (int) Math.Floor(s.busy)).OrderBy(g => g.Key)) {
                Console.WriteLine($"  [{bucket.Key,2},{bucket.Key + 1,2}) {bucket.Count(),4}");
            }
            Console.WriteLine("CPU seconds by process (top 12):");
            foreach (var kv in perProcessCpu.OrderByDescending(kv => kv.Value).Take(12)) {
                Console.WriteLine($"  {kv.Key,-28} {kv.Value,8:F1}");
            }
        }
        Console.WriteLine("last lines of the command's output:");
        lock (output) {
            foreach (var line in output.Skip(Math.Max(0, output.Count - 25))) Console.WriteLine("  | " + line);
        }
        return child.ExitCode;
    }
}
