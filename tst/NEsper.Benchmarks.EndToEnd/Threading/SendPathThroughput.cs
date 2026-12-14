using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

namespace NEsper.Benchmarks.EndToEnd.Threading;

/// <summary>
/// Measures send throughput in events per second, for comparing two builds. One run is one process that
/// measures four points, each after a warm-up: a windowed statement that all senders share, and a stateless
/// statement for each sender that matches only that sender's events, each with 1 and with 8 sending threads.
/// Every statement has a listener that does nothing. Not a BenchmarkDotNet benchmark; start it with
/// <c>dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.EndToEnd -- sendpath</c>.
/// </summary>
public static class SendPathThroughput
{
    private const int BatchSize = 100;

    private const int Warmup = 0;
    private const int Measure = 1;
    private const int Stop = 2;

    private static readonly TimeSpan WarmupTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MeasureTime = TimeSpan.FromSeconds(2);

    public static void Run()
    {
        Console.WriteLine(
            $"{RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} processors, " +
            $"server GC: {GCSettings.IsServerGC}");
        Console.WriteLine("case, senders, events per second");

        foreach (var senders in new[] { 1, 8 })
        {
            Report("shared window", senders, MeasurePoint(senders, true));
            Report("stateless", senders, MeasurePoint(senders, false));
        }
    }

    private static void Report(string name, int senders, double eventsPerSecond)
    {
        Console.WriteLine(
            $"{name}, {senders}, {eventsPerSecond.ToString("F0", CultureInfo.InvariantCulture)}");
    }

    private static double MeasurePoint(int senders, bool sharedWindow)
    {
        var config = new Configuration();
        config.Common.AddEventType(typeof(TradeEvent));
        var runtime = EPRuntimeProvider.GetRuntime($"sendpath-{Guid.NewGuid()}", config);
        try
        {
            if (sharedWindow)
            {
                Deploy(runtime, config, "select avg(Price) from TradeEvent#length(100)");
            }
            else
            {
                for (var s = 0; s < senders; s++)
                    Deploy(runtime, config, $"select * from TradeEvent(Symbol='S{s}')");
            }

            return SendFromThreads(runtime.EventService, senders);
        }
        finally
        {
            runtime.Destroy();
        }
    }

    private static void Deploy(EPRuntime runtime, Configuration config, string epl)
    {
        var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(config));
        var statement = runtime.DeploymentService.Deploy(compiled).Statements[0];
        statement.Events += (_, _) => { };
    }

    private static double SendFromThreads(EPEventService service, int senders)
    {
        var phase = Warmup;
        var sent = new long[senders];
        var threads = new Thread[senders];
        using var barrier = new Barrier(senders + 1);

        for (var t = 0; t < senders; t++)
        {
            var sender = t;
            var tradeEvent = new TradeEvent { Symbol = $"S{sender}", Price = 100.0 + sender, Volume = 1000L };
            threads[t] = new Thread(() =>
            {
                barrier.SignalAndWait();
                // counted locally, so that the senders do not share a cache line while they run
                var count = 0L;
                int current;
                while ((current = Volatile.Read(ref phase)) != Stop)
                {
                    for (var i = 0; i < BatchSize; i++)
                        service.SendEventBean(tradeEvent, "TradeEvent");
                    if (current == Measure)
                        count += BatchSize;
                }

                sent[sender] = count;
            });
            threads[t].Start();
        }

        barrier.SignalAndWait();
        Thread.Sleep(WarmupTime);

        var stopwatch = Stopwatch.StartNew();
        Volatile.Write(ref phase, Measure);
        Thread.Sleep(MeasureTime);
        Volatile.Write(ref phase, Stop);
        stopwatch.Stop();

        var total = 0L;
        for (var t = 0; t < senders; t++)
        {
            threads[t].Join();
            total += sent[t];
        }

        return total / stopwatch.Elapsed.TotalSeconds;
    }
}
