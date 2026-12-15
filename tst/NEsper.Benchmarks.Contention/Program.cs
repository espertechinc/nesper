using System;
using System.Linq;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// Lock-contention harness. Each scenario runs N threads for a fixed time per point and prints a
/// tab-separated table: throughput, scaling against one thread, ratio against the scenario's
/// baseline variant, CPU as a percentage of the machine, the fraction of thread time spent
/// waiting to acquire the lock, and Monitor.LockContentionCount.
/// <code>
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- exclusive [--threads 1,2,4,8,16,32] [--seconds 2] [--inner 20] [--outer 200] [--variants a,b]
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- read-lock [--inner 200] [--outer 0] [--writer-ms 0] [--writer-hold 2000]
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- magictype [--outer 0]
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- engine [--mode disjoint|shared|mapped-typed|mapped-object|named-window|pattern|pattern-mixed] [--churn-ms 0] [--variants previous,default]
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- sample [--timeline] -- pwsh ./run-unit-tests.ps1 -NoBuild
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- compile [--statements 1,2,3,10] [--iterations 15]
/// dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Contention -- stacks --tool dotnet-stack -- dotnet test ... --no-build
/// </code>
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0) {
            Console.Error.WriteLine("scenarios: exclusive | read-lock | magictype | engine | compile | sample | stacks (see Program.cs)");
            return 2;
        }
        var rest = args.Skip(1).ToArray();
        switch (args[0]) {
            case "exclusive": ExclusiveLockScenario.Run(new Options(rest)); return 0;
            case "read-lock": ReadLockScenario.Run(new Options(rest)); return 0;
            case "magictype": MagicTypeScenario.Run(new Options(rest)); return 0;
            case "engine": EngineScenario.Run(new Options(rest)); return 0;
            case "compile": CompileScenario.Run(new Options(rest)); return 0;
            case "stacks": return StackSampler.Run(rest);
            case "sample": return CpuSampler.Run(rest);
            default:
                Console.Error.WriteLine("unknown scenario " + args[0]);
                return 2;
        }
    }
}
