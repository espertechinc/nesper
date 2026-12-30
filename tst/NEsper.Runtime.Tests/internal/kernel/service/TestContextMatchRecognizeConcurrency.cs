using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Match-recognize in a context while several threads send events, each to a partition of its own:
    /// every match is output exactly once, with the values a single thread would get.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextMatchRecognizeConcurrency
    {
        private const int PARTITIONS = 8;
        private const int CHURNERS = 2;
        private const int MEASURES = 20;
        private const int PREV_CONDITIONS = 60;

        // only a hang reaches this
        private static readonly TimeSpan HangLimit = TimeSpan.FromMinutes(2);

        private const string INITIATED =
            "create context Ctx initiated by PartitionStart as s terminated by PartitionEnd(K = s.K);\n";

        private const string NESTED =
            "create context Ctx " +
            "context CtxOuter start @now, " +
            "context CtxInner initiated by PartitionStart as s terminated by PartitionEnd(K = s.K);\n";

        [Test]
        [TestCase("initiated")]
        [TestCase("partitioned")]
        [TestCase("partitioned-terminated")]
        [TestCase("hash")]
        [TestCase("category")]
        [TestCase("nested")]
        [TestCase("initiated-while-others-start-and-end")]
        public void MeasureAggregationsAreRightWhileSeveralPartitionsRun(string context)
        {
            var scenario = new Scenario {
                Rounds = 3,
                Matches = 1500,
                Match = AggregatedMatch
            };

            var from = "Item";
            var partitionBy = "";
            switch (context) {
                case "initiated":
                case "initiated-while-others-start-and-end":
                    scenario.Context = INITIATED;
                    from = "Item(K = context.s.K)";
                    scenario.StartsPartitions = true;
                    scenario.Churn = context != "initiated";
                    break;
                case "partitioned":
                    scenario.Context = "create context Ctx partition by K from Item;\n";
                    break;
                case "partitioned-terminated":
                    scenario.Context = "create context Ctx partition by K from Item terminated by Item(M = -3);\n";
                    break;
                case "hash":
                    scenario.Context =
                        "create context Ctx coalesce by consistent_hash_crc32(K) from Item granularity 65536;\n";
                    partitionBy = "partition by K ";
                    break;
                case "category":
                    scenario.Context =
                        "create context Ctx " +
                        string.Join(", ", Enumerable.Range(0, PARTITIONS).Select(p => $"group K = 'p{p}' as c{p}")) +
                        " from Item;\n";
                    break;
                case "nested":
                    scenario.Context = NESTED;
                    from = "Item(K = context.CtxInner.s.K)";
                    scenario.StartsPartitions = true;
                    break;
                default:
                    throw new ArgumentException(context);
            }

            var functions = new[] { "sum", "max", "min", "count" };
            var columns = string.Join(
                ", ",
                Enumerable.Range(0, MEASURES).Select(j => $"{functions[j % 4]}(B.N) + {j} as c{j}"));

            scenario.Columns = Enumerable.Range(0, MEASURES).Select(j => "c" + j).ToArray();
            scenario.Statement =
                $"@name('s0') context Ctx select * from {from} match_recognize (" +
                partitionBy +
                "measures A.K as K, A.Id as AId, " +
                columns +
                " pattern (A B B C)" +
                " define A as A.M = -1, B as B.M >= 0, C as C.M = -2)";

            Run(scenario);
        }

        [Test]
        [TestCase("initiated")]
        [TestCase("nested")]
        public void EveryMatchThatUsesPrevIsOutputWhileOtherPartitionsStartAndEnd(string context)
        {
            var nested = context == "nested";
            var from = nested ? "Item(K = context.CtxInner.s.K)" : "Item(K = context.s.K)";

            // each condition holds when the event before has the id before
            var conditions = string.Join(
                " and ",
                Enumerable.Range(1, PREV_CONDITIONS).Select(c => $"prev(B.Id, 1) + {c} = B.Id + {c - 1}"));

            Run(
                new Scenario {
                    Rounds = 10,
                    Matches = 2500,
                    Match = PrevMatch,
                    Context = nested ? NESTED : INITIATED,
                    StartsPartitions = true,
                    Churn = true,
                    Columns = new[] { "BId" },
                    Statement =
                        $"@name('s0') context Ctx select * from {from} match_recognize (" +
                        "measures A.K as K, A.Id as AId, B.Id as BId" +
                        " pattern (A B)" +
                        " define B as " +
                        conditions +
                        ")"
                });
        }

        /// <summary>
        /// The events of one match of (A B B C), and the values its columns must have.
        /// </summary>
        private static Match AggregatedMatch(
            string key,
            int seed)
        {
            var id = seed * 10;
            var first = seed * 7 + 1;
            var second = first + 2;
            var byFunction = new long[] { first + second, second, first, 2 };

            return new Match(
                id,
                new[] {
                    Item(key, id, 0, -1),
                    Item(key, id + 1, first, 0),
                    Item(key, id + 2, second, 0),
                    Item(key, id + 3, 0, -2)
                },
                Enumerable.Range(0, MEASURES).Select(j => byFunction[j % 4] + j).ToArray());
        }

        /// <summary>
        /// The events of one match of (A B), where the ids of one match and the next are not adjacent.
        /// </summary>
        private static Match PrevMatch(
            string key,
            int seed)
        {
            var id = seed * 10;
            return new Match(
                id,
                new[] {
                    Item(key, id, 0, 0),
                    Item(key, id + 1, 0, 0)
                },
                new long[] { id + 1 });
        }

        private static IDictionary<string, object> Item(
            string key,
            int id,
            int n,
            int m)
        {
            return new Dictionary<string, object> {
                { "K", key },
                { "Id", id },
                { "N", n },
                { "M", m }
            };
        }

        private static void Run(Scenario scenario)
        {
            for (var round = 1; round <= scenario.Rounds; round++) {
                RunRound(scenario, round);
            }
        }

        private static void RunRound(
            Scenario scenario,
            int round)
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(MatchConcurrencyExceptionHandlerFactory));
            configuration.Common.AddEventType(
                "Item",
                new Dictionary<string, object> {
                    { "K", typeof(string) },
                    { "Id", typeof(int) },
                    { "N", typeof(int) },
                    { "M", typeof(int) }
                });
            var keyOnly = new Dictionary<string, object> { { "K", typeof(string) } };
            configuration.Common.AddEventType("PartitionStart", keyOnly);
            configuration.Common.AddEventType("PartitionEnd", keyOnly);
            MatchConcurrencyExceptionHandlerFactory.Reset();

            var runtime = EPRuntimeProvider.GetRuntime("match-concurrency-" + Guid.NewGuid(), configuration);
            var finished = false;
            try {
                var compiled = EPCompilerProvider.Compiler.Compile(
                    scenario.Context + scenario.Statement,
                    new CompilerArguments(configuration));
                var deployment = runtime.DeploymentService.Deploy(compiled);
                var statement = runtime.DeploymentService.GetStatement(deployment.DeploymentId, "s0");

                var outputs = new ConcurrentQueue<Output>();
                statement.Events += (
                    sender,
                    args) => {
                    if (args.NewEvents == null) {
                        return;
                    }

                    foreach (var row in args.NewEvents) {
                        outputs.Enqueue(
                            new Output(
                                (string) row.Get("K"),
                                (int) row.Get("AId"),
                                scenario.Columns
                                    .Select(c => row.Get(c))
                                    .Select(v => v == null ? (long?) null : Convert.ToInt64(v))
                                    .ToArray()));
                    }
                };

                var events = runtime.EventService;
                var expected = new ConcurrentDictionary<(string, int), long[]>();
                var errors = new ConcurrentQueue<Exception>();

                void Send(Action send)
                {
                    try {
                        send();
                    }
                    catch (Exception e) {
                        errors.Enqueue(e);
                    }
                }

                void SendMatch(
                    string key,
                    int seed)
                {
                    var match = scenario.Match(key, seed);
                    expected[(key, match.Id)] = match.Values;
                    foreach (var item in match.Events) {
                        Send(() => events.SendEventMap(item, "Item"));
                    }
                }

                void SendKey(
                    string key,
                    string eventTypeName)
                {
                    Send(
                        () => events.SendEventMap(
                            new Dictionary<string, object> { { "K", key } },
                            eventTypeName));
                }

                for (var p = 0; p < PARTITIONS; p++) {
                    if (scenario.StartsPartitions) {
                        SendKey("p" + p, "PartitionStart");
                    }

                    SendMatch("p" + p, p * 10_000);
                }

                using var go = new ManualResetEventSlim();
                var done = false;
                var churnSeed = 100_000;

                var senders = Enumerable.Range(0, PARTITIONS)
                    .Select(
                        p => StartThread(
                            () => {
                                go.Wait();
                                for (var i = 1; i <= scenario.Matches; i++) {
                                    SendMatch("p" + p, p * 10_000 + i);
                                }
                            },
                            errors))
                    .ToList();

                var churners = Enumerable.Range(0, scenario.Churn ? CHURNERS : 0)
                    .Select(
                        t => StartThread(
                            () => {
                                go.Wait();
                                for (var i = 0; !Volatile.Read(ref done); i++) {
                                    var key = "x" + t + "-" + i;
                                    SendKey(key, "PartitionStart");
                                    SendMatch(key, Interlocked.Increment(ref churnSeed));
                                    SendKey(key, "PartitionEnd");
                                }
                            },
                            errors))
                    .ToList();

                go.Set();
                var sendersJoined = senders.All(thread => thread.Join(HangLimit));
                Volatile.Write(ref done, true);
                var churnersJoined = churners.All(thread => thread.Join(HangLimit));
                Assert.That(sendersJoined && churnersJoined, Is.True, $"round {round}: the sends did not complete");
                finished = true;

                var problems = Check(expected, outputs, errors, MatchConcurrencyExceptionHandlerFactory.Handled);
                Assert.That(problems, Is.Empty, $"round {round}: " + problems);
            }
            finally {
                // destroying a runtime whose threads hang could block
                if (finished) {
                    runtime.Destroy();
                }
            }
        }

        /// <summary>
        /// Describes everything that is wrong with a round, or returns an empty string.
        /// </summary>
        private static string Check(
            IDictionary<(string, int), long[]> expected,
            IEnumerable<Output> outputs,
            IEnumerable<Exception> sendErrors,
            IEnumerable<Exception> handled)
        {
            var seen = new HashSet<(string, int)>();
            var repeated = new List<string>();
            var unknown = new List<string>();
            var wrong = new List<string>();
            var withNull = 0;

            foreach (var output in outputs) {
                var match = (output.Key, output.Id);
                if (!expected.TryGetValue(match, out var values)) {
                    unknown.Add(match.ToString());
                    continue;
                }

                if (!seen.Add(match)) {
                    repeated.Add(match.ToString());
                }

                if (!output.Values.SequenceEqual(values.Select(v => (long?) v))) {
                    if (output.Values.Any(v => v == null)) {
                        withNull++;
                    }

                    wrong.Add(
                        match + " expected [" + string.Join(",", values) + "] got [" +
                        string.Join(",", output.Values.Select(v => v?.ToString() ?? "null")) + "]");
                }
            }

            var missing = expected.Keys.Where(k => !seen.Contains(k)).Select(k => k.ToString()).ToList();

            var report = new StringBuilder();
            Describe(report, "missing matches", missing);
            Describe(report, "repeated matches", repeated);
            Describe(report, "matches that were not sent", unknown);
            Describe(report, $"matches with wrong values ({withNull} of them with nulls)", wrong);
            Describe(report, "exceptions thrown by a send", sendErrors.Select(Name).ToList());
            Describe(report, "exceptions given to the exception handler", handled.Select(Name).ToList());
            return report.ToString();
        }

        private static string Name(Exception exception)
        {
            var innermost = exception.GetBaseException();
            return exception.GetType().Name + " / " + innermost.GetType().Name + ": " + innermost.Message;
        }

        private static void Describe(
            StringBuilder report,
            string what,
            IList<string> items)
        {
            if (items.Count > 0) {
                report.Append($"\n{items.Count} {what}, for example: {string.Join("; ", items.Take(3))}");
            }
        }

        private static Thread StartThread(
            Action action,
            ConcurrentQueue<Exception> errors)
        {
            var thread = new Thread(
                () => {
                    try {
                        action();
                    }
                    catch (Exception e) {
                        errors.Enqueue(e);
                    }
                }) {
                IsBackground = true
            };
            thread.Start();
            return thread;
        }

        private class Scenario
        {
            public string Context { get; set; }
            public string Statement { get; set; }
            public string[] Columns { get; set; }
            public bool StartsPartitions { get; set; }
            public bool Churn { get; set; }
            public int Rounds { get; set; }
            public int Matches { get; set; }
            public Func<string, int, Match> Match { get; set; }
        }

        private class Match
        {
            public Match(
                int id,
                IDictionary<string, object>[] events,
                long[] values)
            {
                Id = id;
                Events = events;
                Values = values;
            }

            public int Id { get; }
            public IDictionary<string, object>[] Events { get; }
            public long[] Values { get; }
        }

        private class Output
        {
            public Output(
                string key,
                int id,
                long?[] values)
            {
                Key = key;
                Id = id;
                Values = values;
            }

            public string Key { get; }
            public int Id { get; }
            public long?[] Values { get; }
        }
    }

    /// <summary>
    /// Keeps what the runtime's exception handler is given by the statements of
    /// <see cref="TestContextMatchRecognizeConcurrency"/>.
    /// </summary>
    public class MatchConcurrencyExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public static ConcurrentQueue<Exception> Handled { get; private set; } = new ConcurrentQueue<Exception>();

        public static void Reset()
        {
            Handled = new ConcurrentQueue<Exception>();
        }

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => Handled.Enqueue(args.Context.Exception);
        }
    }
}
