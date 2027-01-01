using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// A distinct initiated-by context nested in another context runs at most one partition for each key in each
    /// outer partition, also when the event that starts the outer partition starts an inner one too.
    /// </summary>
    /// <remarks>
    /// Outputs are written "event/starter/count": the event's id, the id of the event that started the inner
    /// partition, and how many events that partition has seen. Each send is compared as one string, with the
    /// outputs of that send in ordinal order.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public class TestContextNestedDistinct
    {
        private const string OUTER_START = "start M(P=1) as o end Q";
        private const string INNER_BY_B = "initiated by distinct(m.K) M as m terminated by B(K=m.K)";

        private const string SELECT_M =
            "@name('s0') context Ctx select Id, context.CtxDistinct.m.Id as starter, count(*) as cnt from M;\n";

        private const string SELECT_X = "@name('s1') context Ctx select Id from X;\n";

        private EPRuntime _runtime;
        private EPEventService _events;
        private string _deploymentId;
        private List<string> _current;
        private List<string> _outputs;

        public enum OuterKind
        {
            StartEnd,
            InitiatedBy,
            InitiatedByDistinct,
            PartitionBy,
            Hash
        }

        public enum Ending
        {
            ByEvent,
            ByPattern,
            AfterTime
        }

        [SetUp]
        public void SetUp()
        {
            ContextNestedDistinctExceptionHandlerFactory.Errors.Clear();
            _current = new List<string>();
            _outputs = new List<string>();
        }

        [TearDown]
        public void TearDown()
        {
            _runtime?.Destroy();
            _runtime = null;
        }

        [Test]
        public void LaterEventOfTheSameKeyStartsNoSecondPartition(
            [Values] OuterKind outer,
            [Values] bool staged,
            [Values] bool prioritized)
        {
            var outerContext = outer switch {
                OuterKind.StartEnd => OUTER_START,
                OuterKind.InitiatedBy => "initiated by M(P=1) as o terminated by Q(Id=o.Id)",
                OuterKind.InitiatedByDistinct => "initiated by distinct(o.G) M as o terminated by Q(Id=o.Id)",
                OuterKind.PartitionBy => "partition by G from M",
                _ => "coalesce by consistent_hash_crc32(G) from M granularity 4"
            };

            // partitioned and hashed outer contexts allow only statements on M
            var withOtherStatement = outer != OuterKind.PartitionBy && outer != OuterKind.Hash;

            Deploy(
                Nested(outerContext, INNER_BY_B),
                withOtherStatement ? SELECT_M + SELECT_X : SELECT_M,
                staged,
                prioritized);

            var partitionCounts = new List<long>();
            void CountPartitions()
            {
                if (!staged) {
                    partitionCounts.Add(
                        _runtime.ContextPartitionService.GetContextPartitionCount(_deploymentId, "Ctx"));
                }
            }

            var expected = new List<string> { "1/1/1", "2/1/2", "3/1/3" };

            SendM(1, "a", p: 1);
            CountPartitions();
            SendM(2, "a");
            CountPartitions();
            SendM(3, "a");
            CountPartitions();
            if (withOtherStatement) {
                Send("X", ("Id", 4));
                CountPartitions();
                expected.Add("X4");
            }

            AssertOutputs(expected.ToArray());
            if (!staged) {
                Assert.That(partitionCounts, Is.All.EqualTo(1L), "context partition count after each send");
            }
        }

        [Test]
        public void LaterEventOfTheSameKeyStartsNoSecondPartitionInThreeLevels([Values] bool distinctInMiddle)
        {
            var context = distinctInMiddle
                ? "create context Ctx\n" +
                  "  context CtxOuter " + OUTER_START + ",\n" +
                  "  context CtxDistinct " + INNER_BY_B + ",\n" +
                  "  context CtxLast start @now end after 1 hour;\n"
                : "create context Ctx\n" +
                  "  context CtxOuter " + OUTER_START + ",\n" +
                  "  context CtxMiddle partition by G from M,\n" +
                  "  context CtxDistinct " + INNER_BY_B + ";\n";

            Deploy(context, SELECT_M);

            SendM(1, "a", p: 1);
            SendM(2, "a");
            SendM(3, "a");

            AssertOutputs("1/1/1", "2/1/2", "3/1/3");
        }

        [Test]
        public void NullKeyStartsNoSecondPartition()
        {
            Deploy(Nested(OUTER_START, INNER_BY_B), SELECT_M);

            SendM(1, null, p: 1);
            SendM(2, null);
            SendM(3, "a");

            AssertOutputs("1/1/1", "2/1/2", "3/1/3 3/3/1");
        }

        [Test]
        public void KeyOfSeveralExpressionsStartsNoSecondPartition()
        {
            Deploy(
                Nested(OUTER_START, "initiated by distinct(m.K, m.L) M as m terminated by B(K=m.K)"),
                SELECT_M);

            SendM(1, "a", l: "x", p: 1);
            SendM(2, "a", l: "x");
            SendM(3, "a", l: "y");

            AssertOutputs("1/1/1", "2/1/2", "3/1/3 3/3/1");
        }

        [Test]
        public void KeyStartsOnePartitionAfterItsPartitionEnds(
            [Values] Ending ending,
            [Values] bool staged,
            [Values] bool prioritized)
        {
            var terminated = ending switch {
                Ending.ByEvent => "terminated by B(K=m.K)",
                Ending.ByPattern => "terminated by pattern [B(K=m.K)]",
                _ => "terminated after 10 sec"
            };

            Deploy(
                Nested(OUTER_START, "initiated by distinct(m.K) M as m " + terminated),
                SELECT_M,
                staged,
                prioritized);

            SendM(1, "a", p: 1);
            if (ending == Ending.AfterTime) {
                Advance(10_000);
            }
            else {
                Send("B", ("K", "a"));
            }

            SendM(2, "a");
            SendM(3, "a");

            // the B event is a send of its own, with no output
            if (ending == Ending.AfterTime) {
                AssertOutputs("1/1/1", "2/2/1", "3/2/2");
            }
            else {
                AssertOutputs("1/1/1", "", "2/2/1", "3/2/2");
            }
        }

        [Test]
        public void KeyIsHeldUntilItsPartitionEndsAfterATime()
        {
            Deploy(
                Nested(OUTER_START, "initiated by distinct(m.K) M as m terminated after 10 sec"),
                SELECT_M);

            SendM(1, "a", p: 1); // at 0 s
            Advance(5_000);
            SendM(2, "a");
            Advance(5_000); // 10 s
            SendM(3, "a");
            SendM(4, "a");
            Advance(5_000); // 15 s
            SendM(5, "a");

            AssertOutputs("1/1/1", "2/1/2", "3/3/1", "4/3/2", "5/3/3");
        }

        [Test]
        public void KeyStartsOnePartitionAfterItsOuterPartitionEnds()
        {
            Deploy(Nested(OUTER_START, INNER_BY_B), SELECT_M);

            SendM(1, "a", p: 1);
            Send("Q", ("Id", 1));
            SendM(2, "a", p: 1);
            SendM(3, "a");

            AssertOutputs("1/1/1", "", "2/2/1", "3/2/2");
        }

        [Test]
        public void EachKeyHasItsOwnPartition()
        {
            Deploy(Nested(OUTER_START, INNER_BY_B), SELECT_M);

            SendM(1, "a", p: 1);
            SendM(2, "b");
            SendM(3, "a");
            SendM(4, "b");
            Send("B", ("K", "a"));
            SendM(5, "b");
            SendM(6, "a");

            AssertOutputs("1/1/1", "2/1/2 2/2/1", "3/1/3 3/2/2", "4/1/4 4/2/3", "", "5/2/4", "6/2/5 6/6/1");
        }

        [Test]
        public void EachOuterPartitionHasItsOwnKeys()
        {
            // outputs here are written "event/outer starter/starter"
            Deploy(
                Nested("initiated by M(P=1) as o terminated by Q(Id=o.Id)", INNER_BY_B),
                "@name('s0') context Ctx select Id, context.CtxOuter.o.Id as outerStarter, " +
                "context.CtxDistinct.m.Id as starter, count(*) as cnt from M;\n",
                columns: new[] { "Id", "outerStarter", "starter" });

            SendM(1, "a", p: 1);
            SendM(2, "a", p: 1);
            SendM(3, "a");
            Send("Q", ("Id", 1));
            SendM(4, "a");

            AssertOutputs("1/1/1", "2/1/1 2/2/2", "3/1/1 3/2/2", "", "4/2/2");
        }

        [Test]
        public void FirstInnerPartitionStartedByALaterEventIsTheOnlyOne([Values] bool outerStartedByOtherType)
        {
            var context = outerStartedByOtherType
                ? Nested("start N as o end Q", INNER_BY_B)
                : Nested(OUTER_START, "initiated by distinct(m.K) M(P=0) as m terminated by B(K=m.K)");

            Deploy(context, SELECT_M);

            if (outerStartedByOtherType) {
                Send("N", ("Id", 1));
            }
            else {
                SendM(1, "a", p: 1);
            }

            SendM(2, "a");
            SendM(3, "a");
            SendM(4, "b");

            AssertOutputs("", "2/2/1", "3/2/2", "4/2/3 4/4/1");
        }

        private static string Nested(
            string outer,
            string inner)
        {
            return "create context Ctx\n" +
                   "  context CtxOuter " + outer + ",\n" +
                   "  context CtxDistinct " + inner + ";\n";
        }

        private void Deploy(
            string context,
            string statements,
            bool staged = false,
            bool prioritized = false,
            string[] columns = null)
        {
            columns ??= new[] { "Id", "starter", "cnt" };

            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(ContextNestedDistinctExceptionHandlerFactory));
            AddEventType(
                configuration,
                "M",
                ("Id", typeof(int)),
                ("K", typeof(string)),
                ("L", typeof(string)),
                ("P", typeof(int)),
                ("G", typeof(string)));
            AddEventType(configuration, "X", ("Id", typeof(int)));
            AddEventType(configuration, "B", ("K", typeof(string)));
            AddEventType(configuration, "N", ("Id", typeof(int)));
            AddEventType(configuration, "Q", ("Id", typeof(int)));

            _runtime = EPRuntimeProvider.GetRuntime("nesteddistinct-" + Guid.NewGuid(), configuration);
            _runtime.EventService.AdvanceTime(0);

            var compiled = EPCompilerProvider.Compiler.Compile(
                "@name('ctx') " + context + statements,
                new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);
            _deploymentId = deployment.DeploymentId;

            foreach (var statement in deployment.Statements) {
                if (statement.Name == "s0") {
                    statement.Events += (
                        sender,
                        args) => {
                        foreach (var row in args.NewEvents) {
                            _current.Add(string.Join("/", columns.Select(column => row.Get(column).ToString())));
                        }
                    };
                }
                else if (statement.Name == "s1") {
                    statement.Events += (
                        sender,
                        args) => {
                        foreach (var row in args.NewEvents) {
                            _current.Add("X" + row.Get("Id"));
                        }
                    };
                }
            }

            if (staged) {
                var stage = _runtime.StageService.GetStage("nesteddistinct-stage");
                stage.Stage(new[] { _deploymentId });
                _events = stage.EventService;
            }
            else {
                _events = _runtime.EventService;
            }
        }

        private static void AddEventType(
            Configuration configuration,
            string name,
            params (string, Type)[] properties)
        {
            var map = new Dictionary<string, object>();
            foreach (var (property, type) in properties) {
                map.Add(property, type);
            }

            configuration.Common.AddEventType(name, map);
        }

        private void SendM(
            int id,
            string k,
            string l = "x",
            int p = 0)
        {
            Send("M", ("Id", id), ("K", k), ("L", l), ("P", p), ("G", "g"));
        }

        private void Send(
            string eventTypeName,
            params (string, object)[] properties)
        {
            var map = new Dictionary<string, object>();
            foreach (var (property, value) in properties) {
                map.Add(property, value);
            }

            _current.Clear();
            _events.SendEventMap(map, eventTypeName);
            _outputs.Add(string.Join(" ", _current.OrderBy(output => output, StringComparer.Ordinal)));
        }

        private void Advance(long milliseconds)
        {
            _events.AdvanceTime(_events.CurrentTime + milliseconds);
        }

        private void AssertOutputs(params string[] expected)
        {
            Assert.That(_outputs, Is.EqualTo(expected), "outputs of each send");
            Assert.That(
                ContextNestedDistinctExceptionHandlerFactory.Errors,
                Is.Empty,
                "exceptions that reached the runtime's exception handler");
        }
    }

    /// <summary>
    /// Records what reaches the runtime's exception handler in the runtimes of
    /// <see cref="TestContextNestedDistinct"/>.
    /// </summary>
    public class ContextNestedDistinctExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public static ConcurrentQueue<Exception> Errors { get; } = new ConcurrentQueue<Exception>();

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => Errors.Enqueue(args.Context?.Exception ?? args.InboundPoolContext?.Exception);
        }
    }
}
