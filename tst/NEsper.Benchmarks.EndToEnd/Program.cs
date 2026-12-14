using BenchmarkDotNet.Running;
using NEsper.Benchmarks.EndToEnd.Threading;

// "sendpath" is the two-build throughput comparison, which is not a BenchmarkDotNet benchmark
if (args.Length > 0 && args[0] == "sendpath")
{
    SendPathThroughput.Run();
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
