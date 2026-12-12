using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// "stacks --tool &lt;path to dotnet-stack&gt; -- &lt;command&gt; [args]": runs a command and, about every
/// <c>--interval-ms</c>, takes a <c>dotnet-stack report</c> of the process whose name starts with
/// <c>--match</c> (default "testhost"; the one that has used most CPU, if several). In each report
/// it finds the thread with a frame containing <c>--thread</c> (default: NUnit running a test
/// method) and counts where it was: its innermost frame, and its innermost frame outside the
/// base class library. An innermost frame that is a wait, join or sleep means the thread was idle.
/// </summary>
public static class StackSampler
{
    private static readonly string[] IdleFrames = {
        "Monitor.Wait", "Thread.Join", "Thread.Sleep", "WaitHandle.Wait", "WaitOne", "WaitNative", "ManualResetEventSlim.Wait", "SemaphoreSlim.Wait", "LowLevelLifoSemaphore",
        // These two block in native code or an inlined Thread.Join, so they are the innermost managed frame.
        "MultiThreadedTaskScheduler.Shutdown", "GC.WaitForPendingFinalizers"
    };

    public static int Run(string[] args)
    {
        var split = Array.IndexOf(args, "--");
        if (split < 0 || split == args.Length - 1) {
            Console.Error.WriteLine("usage: stacks --tool <dotnet-stack> [--interval-ms 1000] [--match testhost] [--thread <frame text>] -- <command> [args]");
            return 2;
        }
        var options = new Options(args.Take(split));
        var tool = options.Get("tool", "dotnet-stack");
        var match = options.Get("match", "testhost");
        var threadFrame = options.Get("thread", "NUnit.Framework.Internal.Commands.TestMethodCommand");
        var interval = options.GetInt("interval-ms", 1000);

        var psi = new ProcessStartInfo(args[split + 1]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args.Skip(split + 2)) psi.ArgumentList.Add(a);
        var before = Process.GetProcesses().Where(p => Matches(p, match)).Select(p => p.Id).ToHashSet();
        using var child = Process.Start(psi)!;
        var lastLine = "";
        child.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lastLine = e.Data; };
        child.ErrorDataReceived += (_, _) => { };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();

        var counts = new Dictionary<string, int>();
        var tests = new Dictionary<string, (int total, int idle)>();
        int reports = 0, noTest = 0, idle = 0, timeouts = 0;
        while (!child.HasExited) {
            Thread.Sleep(interval);
            var target = Process.GetProcesses().Where(p => Matches(p, match) && !before.Contains(p.Id)).OrderByDescending(Cpu).FirstOrDefault();
            if (target == null) continue;
            var stack = TestThreadStack(tool, target.Id, threadFrame, out var gotReport);
            if (!gotReport) {
                // A diagnostic session can wedge a process that is unloading assemblies: give up, do not wait forever.
                if (!target.HasExited && ++timeouts == 3) {
                    Console.Error.WriteLine("three stack reports in a row failed: stopping the command");
                    child.Kill(entireProcessTree: true);
                    break;
                }
                continue;
            }
            timeouts = 0;
            reports++;
            if (stack == null) {
                noTest++;
                continue;
            }
            var leaf = stack[0];
            var isIdle = stack.Take(4).Any(f => IdleFrames.Any(f.Contains));
            var caller = stack.FirstOrDefault(f => !f.StartsWith("System.")) ?? "?";
            var test = stack.LastOrDefault(f => f.Contains("Tests!")) ?? "?";
            if (isIdle) idle++;
            var key = $"{(isIdle ? "idle" : "busy")}\t{Short(leaf)}\t{Short(caller)}";
            counts[key] = counts.GetValueOrDefault(key) + 1;
            var t = tests.GetValueOrDefault(test);
            tests[test] = (t.total + 1, t.idle + (isIdle ? 1 : 0));
        }
        child.WaitForExit();

        var inTest = reports - noTest;
        Console.WriteLine($"# stacks: {string.Join(" ", args.Skip(split + 1))}");
        Console.WriteLine($"exit code {child.ExitCode}; {reports} reports, {inTest} with a test running; test thread idle in {idle} of them ({100.0 * idle / Math.Max(1, inTest):F0}%)");
        Console.WriteLine("state\tinnermost frame\tinnermost frame outside System.*\tsamples");
        foreach (var kv in counts.OrderByDescending(kv => kv.Key.StartsWith("idle")).ThenByDescending(kv => kv.Value)) {
            Console.WriteLine($"{kv.Key}\t{kv.Value}");
        }
        Console.WriteLine();
        Console.WriteLine("test\tsamples\tidle");
        foreach (var kv in tests.OrderByDescending(kv => kv.Value.total)) {
            Console.WriteLine($"{Short(kv.Key)}\t{kv.Value.total}\t{kv.Value.idle}");
        }
        Console.WriteLine("last line of the command's output: " + lastLine);
        return child.ExitCode;
    }

    private static bool Matches(Process p, string match) => p.ProcessName.StartsWith(match, StringComparison.OrdinalIgnoreCase);

    private static TimeSpan Cpu(Process p)
    {
        try {
            return p.TotalProcessorTime;
        }
        catch {
            return TimeSpan.Zero;
        }
    }

    private static List<string>? TestThreadStack(string tool, int pid, string threadFrame, out bool gotReport)
    {
        var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("report");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(pid.ToString());
        using var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(20000)) p.Kill();
        var text = output.GetAwaiter().GetResult();
        gotReport = text.Contains("Thread (");
        List<string>? current = null;
        var threads = new List<List<string>>();
        foreach (var raw in text.Split('\n')) {
            var line = raw.Trim();
            if (line.StartsWith("Thread (")) threads.Add(current = new List<string>());
            else if (line.Length > 0 && !line.StartsWith("[")) current?.Add(line);
        }
        return threads.FirstOrDefault(t => t.Count > 0 && t.Any(f => f.Contains(threadFrame)));
    }

    /// <summary>"Module!Namespace.Type.Method(args)" without the argument list.</summary>
    private static string Short(string frame)
    {
        var paren = frame.IndexOf('(');
        return paren > 0 ? frame.Substring(0, paren) : frame;
    }
}
