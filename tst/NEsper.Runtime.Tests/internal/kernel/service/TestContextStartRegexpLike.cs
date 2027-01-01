using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// The event that starts a context partition reaches the <c>regexp</c> and <c>like</c> filters of the
    /// context's statements, and of the context itself, as it reaches any other filter.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextStartRegexpLike
    {
        private const string REGEXP = "Name regexp 'a.*'";
        private const string LIKE = "Name like 'a%'";

        private const string START_END = "start S end E";
        private const string INITIATED = "initiated by S terminated by E";
        private const string KEYED = "partition by Id from S";
        private const string HASH = "coalesce by consistent_hash_crc32(Id) from S granularity 1000";
        private const string HASH_PREALLOCATED =
            "coalesce by consistent_hash_crc32(Id) from S granularity 4 preallocate";

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();

        [SetUp]
        public void SetUp()
        {
            ContextStartExceptionHandlerFactory.Errors.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var runtime in _runtimes) {
                runtime.Destroy();
            }

            _runtimes.Clear();
        }

        // --- filter forms

        private static readonly string[] FilterStatements = {
            "select Id from S(Name regexp 'a.*')",
            "select Id from S(Name like 'a%')",
            "select Id from S(Name not regexp 'b.*')",
            "select Id from S(Name not like 'b%')",
            "select Id from S(cast(Id,string) regexp '[2-4]')",
            "select Id from S(Id>0 and Name regexp 'a.*')",
            "select Id from S(Name regexp 'a.*' and Name like 'a%')",
            "select Id from S(Name regexp 'a.*' or Id=77)",
            "select Id from S(Name regexp (context.s.Name || '.*'))",
            "select Id from S where Name regexp 'a.*'"
        };

        [Test]
        public void StartingEventReachesARegexpOrLikeFilter(
            [ValueSource(nameof(FilterStatements))] string select,
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            var session = Deploy(
                staged,
                prioritized,
                "start S as s end E",
                "@name('s0') context Ctx " + select);
            var ids = session.Listen("s0", "Id");

            // one name for all, as the filter that is built from the context's property needs
            session.SendS(2, "abc");
            session.SendS(3, "abc");
            session.SendE();
            session.SendS(4, "abc");

            Assert.That(ids, Is.EqualTo(new object[] { 2, 3, 4 }));
            AssertNoErrors();
        }

        // --- context kinds

        private static IEnumerable<(string, string, int[])> ContextKinds()
        {
            var kinds = new (string, int[])[] {
                (INITIATED, new[] { 2, 2, 2, 3, 3, 3, 4 }),
                ("initiated by distinct(s.Id) S as s terminated by E", new[] { 2, 2, 3, 3, 4 }),
                ("start pattern [s=S] @inclusive end E", new[] { 2, 2, 3, 4 }),
                ("initiated by pattern [every s=S] @inclusive terminated by E", new[] { 2, 2, 2, 3, 3, 3, 4 }),
                (KEYED, new[] { 2, 2, 3, 4 }),
                (KEYED + " terminated by E", new[] { 2, 2, 3, 4 }),
                (KEYED + " initiated by S terminated by E", new[] { 2, 2, 3, 4 }),
                (HASH, new[] { 2, 2, 3, 4 })
            };
            foreach (var (context, expected) in kinds) {
                yield return (REGEXP, context, expected);
                yield return (LIKE, context, expected);
            }
        }

        [Test]
        public void StartingEventReachesTheFilterInEveryContextKind(
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            foreach (var (filter, context, expected) in ContextKinds()) {
                var session = Deploy(
                    staged,
                    prioritized,
                    context,
                    "@name('s0') context Ctx select Id from S(" + filter + ")");
                var ids = session.Listen("s0", "Id");

                SendStartsEndAndRestart(session);

                Assert.That(
                    ids,
                    Is.EqualTo(expected.Cast<object>().ToArray()),
                    context + " / " + filter);
                AssertNoErrors();
            }
        }

        // --- nested contexts

        [Test]
        public void StartingEventReachesTheFilterOnceInEachNestedPartition(
            [Values(REGEXP, LIKE)] string filter,
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            var expected = new object[] { 2, 2, 3, 4 };

            // inside an initiated context, with two outer partitions running
            var outer = Deploy(
                staged,
                prioritized,
                "context CtxOuter initiated by K as k terminated by Z, context CtxInner " + START_END,
                "@name('s0') context Ctx select context.CtxOuter.k.Id as OuterId, Id from S(" + filter + ")");
            var rows = new List<(object, object)>();
            outer.Statement("s0").Events += (
                sender,
                args) => {
                foreach (var row in args.NewEvents) {
                    rows.Add((row.Get("OuterId"), row.Get("Id")));
                }
            };

            outer.SendK(100);
            outer.SendK(200);
            SendStartsEndAndRestart(outer);

            foreach (var outerId in new[] { 100, 200 }) {
                Assert.That(
                    rows.Where(row => outerId.Equals(row.Item1)).Select(row => row.Item2).ToArray(),
                    Is.EqualTo(expected),
                    "outer partition " + outerId);
            }

            Assert.That(rows, Has.Count.EqualTo(2 * expected.Length));
            AssertNoErrors();

            var nested = new[] {
                "context CtxOuter group by Id>0 as positive from S, context CtxInner " + START_END,
                "context CtxOuter " + START_END + ", context CtxInner " + KEYED,
                "context CtxOuter " + START_END + ", context CtxInner " + HASH,
                "context CtxOuter " + START_END + ", context CtxInner " + HASH_PREALLOCATED
            };
            foreach (var context in nested) {
                var session = Deploy(
                    staged,
                    prioritized,
                    context,
                    "@name('s0') context Ctx select Id from S(" + filter + ")");
                var ids = session.Listen("s0", "Id");

                SendStartsEndAndRestart(session);

                Assert.That(ids, Is.EqualTo(expected), context);
                AssertNoErrors();
            }
        }

        // --- pattern, data window and subquery

        [Test]
        public void StartingEventReachesAPatternAWindowAndASubquery(
            [Values(START_END, INITIATED, KEYED, HASH)] string context,
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            var session = Deploy(
                staged,
                prioritized,
                context,
                "@name('pattern') context Ctx select a.Id as Id from pattern [every a=S(Name regexp 'a.*')]",
                "@name('window') context Ctx select count(*) as c from S(Name like 'a%')#keepall",
                "@name('subquery') context Ctx " +
                "select (select count(*) from S(Name regexp 'a.*')#keepall) as c from S");
            var pattern = session.Listen("pattern", "Id");
            var window = session.Listen("window", "c");
            var subquery = session.Listen("subquery", "c");

            session.SendS(2, "a2");

            Assert.Multiple(
                () => {
                    Assert.That(pattern, Is.EqualTo(new object[] { 2 }), "pattern");
                    Assert.That(window, Is.EqualTo(new object[] { 1L }), "data window");
                    Assert.That(subquery, Is.EqualTo(new object[] { 1L }), "subquery");
                });
            AssertNoErrors();
        }

        // --- only matching statements

        [Test]
        public void EachStatementGetsTheStartingEventByItsOwnFilter(
            [Values(START_END, INITIATED, KEYED, HASH)] string context,
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            var filters = new[] {
                "Name regexp 'a.*'",
                "Name regexp 'b.*'",
                "Name regexp '.*2'",
                "Name like 'a%'",
                "Name like 'b%'",
                "Id=2"
            };
            var session = Deploy(
                staged,
                prioritized,
                context,
                filters
                    .Select((filter, i) => "@name('s" + i + "') context Ctx select Id from S(" + filter + ")")
                    .ToArray());
            var received = filters.Select((filter, i) => session.Listen("s" + i, "Id")).ToArray();

            session.SendS(2, "a2");

            var once = new object[] { 2 };
            var never = new object[0];
            var expected = new[] { once, never, once, once, never, once };
            Assert.Multiple(
                () => {
                    for (var i = 0; i < filters.Length; i++) {
                        Assert.That(received[i], Is.EqualTo(expected[i]), filters[i]);
                    }
                });
            AssertNoErrors();
        }

        [Test]
        public void EventOfAStartPatternThatIsNotInclusiveIsNotDelivered(
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            var session = Deploy(
                staged,
                prioritized,
                "start pattern [s=S] end E",
                "@name('regexp') context Ctx select Id from S(" + REGEXP + ")",
                "@name('like') context Ctx select Id from S(" + LIKE + ")");
            var regexp = session.Listen("regexp", "Id");
            var like = session.Listen("like", "Id");

            session.SendS(2, "a2");
            session.SendS(3, "a3");

            Assert.That(regexp, Is.EqualTo(new object[] { 3 }), "regexp");
            Assert.That(like, Is.EqualTo(new object[] { 3 }), "like");
            AssertNoErrors();
        }

        // --- the context's own filter

        // {0} stands for the context's own filter
        private static readonly string[] ContextsWithOwnFilter = {
            "partition by Id from S({0})",
            "context CtxOuter start S end E, context CtxInner start S({0}) end E",
            "context CtxOuter start S end E, context CtxInner initiated by S({0}) terminated by E",
            "context CtxOuter start S end E, context CtxInner partition by Id from S({0})",
            "context CtxOuter start S end E, context CtxInner " +
            "coalesce by consistent_hash_crc32(Id) from S({0}) granularity 1000",
            "context CtxOuter start S end E, context CtxInner " +
            "coalesce by consistent_hash_crc32(Id) from S({0}) granularity 4 preallocate"
        };

        [Test]
        public void ContextWithARegexpOrLikeFilterStartsOnTheSameEventsAsWithAnotherFilter(
            [ValueSource(nameof(ContextsWithOwnFilter))] string context,
            [Values(REGEXP, LIKE)] string filter,
            [Values(false, true)] bool staged,
            [Values(false, true)] bool prioritized)
        {
            const string select = "@name('s0') context Ctx select Id from S(Id>0)";
            var other = Deploy(staged, prioritized, string.Format(context, "Id>0"), select);
            var tested = Deploy(staged, prioritized, string.Format(context, filter), select);
            var otherIds = other.Listen("s0", "Id");
            var testedIds = tested.Listen("s0", "Id");

            foreach (var session in new[] { other, tested }) {
                session.SendS(2, "a1");
                session.SendS(2, "a2");
            }

            // only the nested initiated context starts another partition on the second event
            var expected = context.Contains("initiated by")
                ? new object[] { 2, 2, 2 }
                : new object[] { 2, 2 };
            Assert.That(otherIds, Is.EqualTo(expected), "context with the other filter");
            Assert.That(testedIds, Is.EqualTo(otherIds), "context with " + filter);
            AssertNoErrors();
        }

        // --- support

        private static void SendStartsEndAndRestart(Session session)
        {
            session.SendS(2, "a2");
            session.SendS(2, "a2");
            session.SendS(3, "a3");
            session.SendE();
            session.SendS(4, "a4");
        }

        private static void AssertNoErrors()
        {
            Assert.That(ContextStartExceptionHandlerFactory.Errors, Is.Empty, "calls of the exception handler");
        }

        /// <summary>
        /// Deploys the context "Ctx" and its statements as one module in a runtime of its own, and moves
        /// the module to a stage when asked for.
        /// </summary>
        private Session Deploy(
            bool staged,
            bool prioritized,
            string context,
            params string[] statements)
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(ContextStartExceptionHandlerFactory));
            configuration.Common.AddEventType("S", typeof(ContextStartEvent));
            configuration.Common.AddEventType("E", typeof(ContextEndEvent));
            configuration.Common.AddEventType("K", typeof(ContextOuterStartEvent));
            configuration.Common.AddEventType("Z", typeof(ContextOuterEndEvent));

            var runtime = EPRuntimeProvider.GetRuntime("contextstart-" + Guid.NewGuid(), configuration);
            _runtimes.Add(runtime);

            var epl = "create context Ctx " + context + ";\n" + string.Join(";\n", statements) + ";\n";
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var deployment = runtime.DeploymentService.Deploy(compiled);
            if (!staged) {
                return new Session(deployment, runtime.EventService);
            }

            var stage = runtime.StageService.GetStage("contextstart-stage");
            stage.Stage(new[] { deployment.DeploymentId });
            return new Session(deployment, stage.EventService);
        }

        private class Session
        {
            private readonly EPDeployment _deployment;
            private readonly EPEventService _events;

            public Session(
                EPDeployment deployment,
                EPEventService events)
            {
                _deployment = deployment;
                _events = events;
            }

            public EPStatement Statement(string name)
            {
                return _deployment.Statements.Single(statement => statement.Name == name);
            }

            /// <summary>
            /// Returns the list that collects the named column of each row the statement puts out.
            /// </summary>
            public List<object> Listen(
                string name,
                string column)
            {
                var values = new List<object>();
                Statement(name).Events += (
                    sender,
                    args) => {
                    foreach (var row in args.NewEvents) {
                        values.Add(row.Get(column));
                    }
                };
                return values;
            }

            public void SendS(
                int id,
                string name)
            {
                _events.SendEventBean(new ContextStartEvent(id, name), "S");
            }

            public void SendE()
            {
                _events.SendEventBean(new ContextEndEvent(), "E");
            }

            public void SendK(int id)
            {
                _events.SendEventBean(new ContextOuterStartEvent(id), "K");
            }
        }
    }

    public class ContextStartEvent
    {
        public ContextStartEvent(
            int id,
            string name)
        {
            Id = id;
            Name = name;
        }

        public int Id { get; }

        public string Name { get; }
    }

    public class ContextEndEvent
    {
    }

    public class ContextOuterStartEvent
    {
        public ContextOuterStartEvent(int id)
        {
            Id = id;
        }

        public int Id { get; }
    }

    public class ContextOuterEndEvent
    {
    }

    /// <summary>
    /// Records what reaches the runtime's exception handler.
    /// </summary>
    public class ContextStartExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public static ConcurrentQueue<string> Errors { get; } = new ConcurrentQueue<string>();

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => Errors.Enqueue(args.ToString());
        }
    }
}
