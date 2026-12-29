///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.compiler;
using com.espertech.esper.common.client.context;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.@internal.filtersvcimpl;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Which partitions of an overlapping context one event starts and ends, also when the same event matches
    /// both the start condition and end conditions. A partition is named by the Id of the event that started it.
    /// <para />
    /// A send that keeps starting partitions is stopped for good by parking its thread, so that the test fails
    /// with a count instead of waiting; that runtime is then left as it is.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextOverlapPartitionStart
    {
        private const int RUNAWAY_LIMIT = 20;

        // an M event with this Prev comes after no partition
        private const int NO_PARTITION = -1;

        private const string START = "initiated by M(K='go') as m ";
        private const string END_PREV = "terminated by M(Prev = m.Id)";
        private const string END_LATER = "terminated by M(Id > m.Id)";
        private const string END_B = "terminated by B(Id = m.Id)";
        private const string DISTINCT_ID = "initiated by distinct(m.Id) M(K='go') as m " + END_B;

        // a statement in each partition that can hold the thread which gives it an M event whose Prev is 5
        private const string HOLDING =
            "context Ctx select partitionStartHold(context.m.Id) as x from M(Prev = 5)#length(1);\n";

        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        private readonly List<Harness> _harnesses = new List<Harness>();

        [SetUp]
        public void SetUp()
        {
            SupportPartitionStartExceptionHandlerFactory.Reset();
            SupportPartitionStartHold.OnHold = null;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var h in _harnesses) {
                if (h.Abandoned) {
                    continue;
                }

                try {
                    h.Runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }

            _harnesses.Clear();
        }

        public enum Via
        {
            Runtime,
            Stage,
            RouteThreading
        }

        public enum EndCondition
        {
            PreviousPartition,
            EarlierPartition
        }

        [Test]
        public void EventThatEndsOnePartitionAndStartsAnotherStartsExactlyOne(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] EndCondition endCondition)
        {
            var end = endCondition == EndCondition.PreviousPartition ? END_PREV : END_LATER;
            var h = Make(
                via,
                prioritized,
                START + end,
                "@name('count') context Ctx select context.m.Id as id, count(*) as cnt from P " +
                "output snapshot when terminated;\n");
            h.M(1).Expect(1, 0);
            h.P();

            h.ClearRows();
            h.M(2, after: 1).Expect(1, 1);

            var counts = h.RowsOf("count");
            h.AssertRunning(2);
            Assert.That(counts.Count, Is.EqualTo(1), "rows given when partitions ended");
            Assert.That(counts[0].Id, Is.EqualTo(1), "partition that gave the row");
            Assert.That(counts[0].Count, Is.EqualTo(1L), "events counted by that partition");
        }

        public enum Matched
        {
            OneOfThree,
            AllThree
        }

        [Test]
        public void EventEndsOnlyThePartitionsItMatches(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] Matched matched)
        {
            var end = matched == Matched.OneOfThree ? END_PREV : "terminated by M(Prev = m.Id or Prev = 99)";
            var h = Make(via, prioritized, START + end);
            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(1, 0);
            }

            h.AssertRunning(1, 2, 3);

            if (matched == Matched.OneOfThree) {
                h.M(4, after: 2).Expect(1, 1);
                h.AssertRunning(1, 3, 4);
            }
            else {
                h.M(4, after: 99).Expect(1, 3);
                h.AssertRunning(4);
            }
        }

        public enum Patterns
        {
            End,
            Start,
            Both
        }

        [Test]
        public void EventStartsOnePartitionWhenConditionsArePatterns(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] Patterns patterns)
        {
            var start = patterns == Patterns.End ? START : "initiated by pattern [every m=M(K='go')] ";
            var end = patterns == Patterns.Start ? END_LATER : "terminated by pattern [M(Id > m.Id)]";
            var h = Make(via, prioritized, start + end);
            h.M(1).Expect(1, 0);

            h.M(2).Expect(1, 1);
            h.AssertRunning(2);
        }

        public enum Start
        {
            Filtered,
            Unfiltered,
            Distinct
        }

        public enum OwnEnd
        {
            AnyM,
            SameOrLaterM
        }

        [Test]
        public void EventDoesNotEndThePartitionItStarts(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] Start start,
            [Values] OwnEnd ownEnd)
        {
            var startClause = start switch {
                Start.Filtered => START,
                Start.Unfiltered => "initiated by M as m ",
                _ => "initiated by distinct(m.Id) M(K='go') as m "
            };
            var endClause = ownEnd == OwnEnd.AnyM ? "terminated by M" : "terminated by M(Id >= m.Id)";
            var h = Make(via, prioritized, startClause + endClause);

            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(1, id == 1 ? 0 : 1);
                h.AssertRunning(id);
            }
        }

        [Test]
        public void EachEventOfASeriesReplacesThePartitionBeforeIt(
            [Values] Via via,
            [Values] bool prioritized)
        {
            var h = Make(via, prioritized, START + END_LATER);
            var started = 0;
            var ended = 0;
            for (var id = 1; id <= 100; id++) {
                var outcome = h.M(id);
                outcome.Expect(1, id == 1 ? 0 : 1);
                started += outcome.Started;
                ended += outcome.Ended;
                h.AssertRunning(id);
            }

            Assert.That(started, Is.EqualTo(100), "partitions started in all");
            Assert.That(ended, Is.EqualTo(99), "partitions ended in all");
        }

        public enum StartFilter
        {
            KeyGo,
            None
        }

        [Test]
        public void PendingEventStartsOnePartitionWhenAnotherThreadStartsOne(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] StartFilter startFilter)
        {
            var start = startFilter == StartFilter.KeyGo ? START : "initiated by M as m ";
            var h = Make(via, prioritized, start + END_PREV);
            h.M(1).Expect(1, 0);
            h.M(2).Expect(1, 0);

            var outcome = h.MWhilePending(3, after: 1, other: 20);

            // partition 20, started by the other thread, and partition 3
            outcome.Expect(2, 1);
            h.AssertRunning(2, 3, 20);
        }

        public enum EndOnly
        {
            OneByAnotherType,
            AllByM
        }

        [Test]
        public void EventThatOnlyStartsOrOnlyEndsIsHandledOnce(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] EndOnly endOnly)
        {
            var end = endOnly == EndOnly.OneByAnotherType ? END_B : "terminated by M(K='all')";
            var h = Make(via, prioritized, START + end);
            var partitions = endOnly == EndOnly.OneByAnotherType ? 2 : 3;
            for (var id = 1; id <= partitions; id++) {
                h.M(id).Expect(1, 0);
            }

            if (endOnly == EndOnly.OneByAnotherType) {
                h.B(1).Expect(0, 1);
                h.AssertRunning(2);
            }
            else {
                h.Send("M", new PartitionStartM { Id = 4, K = "all", Prev = NO_PARTITION }).Expect(0, 3);
                h.AssertRunning();
            }
        }

        public enum SentTwice
        {
            EndedByM,
            EndedByAnotherType
        }

        [Test]
        public void SameEventObjectSentTwiceStartsAPartitionEachTime(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] SentTwice variant)
        {
            var byM = variant == SentTwice.EndedByM;
            var h = Make(via, prioritized, START + (byM ? END_PREV : END_B));
            h.M(1).Expect(1, 0);
            var theEvent = new PartitionStartM { Id = 2, K = "go", Prev = 1 };

            h.Send("M", theEvent).Expect(1, byM ? 1 : 0);
            h.Send("M", theEvent).Expect(1, 0);

            h.AssertRunning(byM ? new[] { 2, 2 } : new[] { 1, 2, 2 });
        }

        [Test]
        public void DistinctKeyInUseStartsNoSecondPartition(
            [Values] Via via,
            [Values] bool prioritized)
        {
            var h = Make(via, prioritized, "initiated by distinct(m.K) M(K='go') as m " + END_B);
            h.M(1).Expect(1, 0);

            h.M(2).Expect(0, 0);
            h.B(1).Expect(0, 1);
            h.M(3).Expect(1, 0);

            h.AssertRunning(3);
        }

        public enum InnerEnd
        {
            LaterM,
            AnyM
        }

        [Test]
        public void EventStartsOnePartitionInEachOuterPartition(
            [Values] Via via,
            [Values] bool prioritized,
            [Values] InnerEnd innerEnd)
        {
            var end = innerEnd == InnerEnd.LaterM ? END_LATER : "terminated by M";
            var h = MakeFromContext(
                via,
                prioritized,
                "create context Ctx context ByO initiated by O as o terminated after 1 hour, " +
                "context ByM initiated by M as m " + end + ";\n" +
                "@name('running') context Ctx select context.ByO.o.Id as oid, context.ByM.m.Id as id from P;\n");
            h.Send("O", new PartitionStartO { Id = 100 });
            h.Send("O", new PartitionStartO { Id = 200 });
            h.AssertNoFailure();

            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(2, id == 1 ? 0 : 2);
                var rows = h.Running();
                Assert.That(
                    rows.Select(_ => _.Oid + "/" + _.Id).ToList(),
                    Is.EquivalentTo(new[] { "100/" + id, "200/" + id }),
                    "running partitions, as outer/inner");
            }
        }

        [Test]
        public void EventWhoseDistinctKeyItsOwnEndFreesStartsAtMostOne(
            [Values] Via via,
            [Values] bool prioritized)
        {
            var h = Make(via, prioritized, "initiated by distinct(m.K) M(K='go') as m " + END_PREV);
            h.M(1).Expect(1, 0);

            var outcome = h.M(2, after: 1);

            Assert.That(outcome.Ended, Is.EqualTo(1), "partitions ended");
            Assert.That(outcome.Started, Is.LessThanOrEqualTo(1), "partitions started");
            h.AssertNoFailure();
            h.AssertRunning(outcome.Started == 1 ? new[] { 2 } : Array.Empty<int>());
        }

        [Test]
        public void PartitionWhoseStatementThrowsOnEndDoesNotKeepOthersRunning([Values] Via via)
        {
            var h = Make(
                via,
                false,
                START + "terminated by M(K='all')",
                "@name('throws') context Ctx select partitionStartThrow(context.m.Id) as x, count(*) as cnt from P " +
                "output snapshot when terminated;\n");
            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(1, 0);
            }

            h.Send("M", new PartitionStartM { Id = 4, K = "all", Prev = NO_PARTITION });

            Assert.That(h.Failures, Is.Empty, "failures of the sends");
            Assert.That(
                SupportPartitionStartExceptionHandlerFactory.Handled,
                Is.Not.Empty,
                "exceptions given to the handler");
            var running = h.Running().Select(_ => _.Id).ToList();
            Assert.That(running, Has.None.EqualTo(1), "running partitions");
            Assert.That(running, Has.None.EqualTo(3), "running partitions");
        }

        [Test]
        public void StatementsOfAPartitionDoNotReceiveTheEventThatEndsIt([Values] Via via)
        {
            var h = Make(
                via,
                false,
                START + END_B,
                "@name('filtered') context Ctx select context.m.Id as id from B(Id = context.m.Id);\n" +
                "@name('counted') context Ctx select context.m.Id as id, count(*) as cnt from B " +
                "output snapshot when terminated;\n");
            h.M(1).Expect(1, 0);

            h.ClearRows();
            h.B(1).Expect(0, 1);

            // this is what happens today; a change of it is a change of what statements get
            Assert.That(h.RowsOf("filtered"), Is.Empty, "rows of the statement filtering on the partition's Id");
            var counted = h.RowsOf("counted");
            Assert.That(counted.Count, Is.EqualTo(1), "rows given when the partition ended");
            Assert.That(counted[0].Count, Is.EqualTo(0L), "ending events counted by the partition");
        }

        [Test]
        public void PendingEventOfADistinctContextStartsOnePartitionWhenManyKeysAreUsed(
            [Values(Via.Runtime, Via.Stage)] Via via,
            [Values] bool prioritized)
        {
            var h = Make(via, prioritized, DISTINCT_ID, "@name('holding') " + HOLDING);
            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(1, 0);
            }

            var calls = 0;
            var endedByOther = 0;
            var startedByOther = 0;
            var outcome = h.MHeldInStatements(
                100,
                after: 5,
                (
                    call,
                    partition) => {
                    calls = call;
                    if (call != 1) {
                        return;
                    }

                    if (h.Started != 1) {
                        throw new InvalidOperationException(
                            "the context did not take the event before the statements of the partitions did");
                    }

                    endedByOther = partition == 2 ? 1 : 2;
                    var events = Enumerable.Range(1001, 16)
                        .Select(id => (object) new PartitionStartM { Id = id, K = "go", Prev = NO_PARTITION })
                        .ToList();
                    events.Add(new PartitionStartB { Id = endedByOther });
                    events.Add(new PartitionStartB { Id = 100 });
                    h.SendFromOtherThread(events);
                    startedByOther = h.Started - 1;
                });

            Assert.That(calls, Is.GreaterThan(0), "times the event was held");
            h.AssertNoFailure();
            Assert.That(startedByOther, Is.EqualTo(16), "partitions started by the other thread");
            Assert.That(outcome.Started - startedByOther, Is.EqualTo(1), "partitions started by the held event");
            Assert.That(outcome.Ended, Is.EqualTo(2), "partitions ended");
            Assert.That(outcome.EndedIds, Is.Unique, "each partition ends once");

            var expected = Enumerable.Range(1001, 16).ToList();
            expected.Add(3);
            expected.Add(endedByOther == 1 ? 2 : 1);
            h.AssertRunning(expected.ToArray());
        }

        [Test]
        public void PendingEventOfADistinctContextStartsOnePartitionWhenAStatementComesFirst(
            [Values(Via.Runtime, Via.Stage)] Via via)
        {
            var h = Make(via, true, DISTINCT_ID, "@name('holding') @Priority(5) " + HOLDING);
            for (var id = 1; id <= 3; id++) {
                h.M(id).Expect(1, 0);
            }

            var calls = 0;
            var endedByOther = 0;
            var outcome = h.MHeldInStatements(
                100,
                after: 5,
                (
                    call,
                    partition) => {
                    calls = call;
                    if (call == 1) {
                        if (h.Started != 0) {
                            throw new InvalidOperationException(
                                "the context took the event before the statements of the partitions did");
                        }

                        endedByOther = partition == 2 ? 1 : 2;
                        h.SendFromOtherThread(new object[] { new PartitionStartB { Id = endedByOther } });
                    }
                    else if (h.Started > 0) {
                        h.SendFromOtherThread(new object[] { new PartitionStartB { Id = 100 } });
                    }
                });

            // once in the first partition's statement, and once in the third's after the second had ended
            Assert.That(calls, Is.EqualTo(2), "times the event was held");
            h.AssertNoFailure();
            Assert.That(outcome.Started, Is.EqualTo(1), "partitions started by the held event");
            Assert.That(outcome.Ended, Is.EqualTo(1), "partitions ended");
            h.AssertRunning(3, endedByOther == 1 ? 2 : 1, 100);
        }

        private Harness Make(
            Via via,
            bool prioritized,
            string conditions,
            string moreStatements = "")
        {
            return MakeFromContext(
                via,
                prioritized,
                "create context Ctx " + conditions + ";\n" +
                "@name('running') context Ctx select context.m.Id as id from P;\n" +
                moreStatements);
        }

        private Harness MakeFromContext(
            Via via,
            bool prioritized,
            string epl)
        {
            var configuration = new Configuration();
            configuration.Common.AddEventType("M", typeof(PartitionStartM));
            configuration.Common.AddEventType("P", typeof(PartitionStartP));
            configuration.Common.AddEventType("B", typeof(PartitionStartB));
            configuration.Common.AddEventType("O", typeof(PartitionStartO));
            configuration.Common.AddEventType("S", typeof(PartitionStartS));
            configuration.Compiler.AddPlugInSingleRowFunction(
                new ConfigurationCompilerPlugInSingleRowFunction {
                    Name = "partitionStartThrow",
                    FunctionClassName = typeof(SupportPartitionStartThrow).FullName,
                    FunctionMethodName = nameof(SupportPartitionStartThrow.ThrowForTwo),
                    RethrowExceptions = true
                });
            configuration.Compiler.AddPlugInSingleRowFunction(
                new ConfigurationCompilerPlugInSingleRowFunction {
                    Name = "partitionStartHold",
                    FunctionClassName = typeof(SupportPartitionStartHold).FullName,
                    FunctionMethodName = nameof(SupportPartitionStartHold.Hold),
                    RethrowExceptions = true
                });
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportPartitionStartExceptionHandlerFactory));

            var routeThreading = via == Via.RouteThreading;
            if (routeThreading) {
                configuration.Runtime.Threading.IsThreadPoolRouteExec = true;
                configuration.Runtime.Threading.ThreadPoolRouteExecNumThreads = 1;
                epl += "@name('sentinel') select * from S;\n";
            }

            var h = new Harness(routeThreading);
            var lockManager =
                (DefaultReaderWriterLockManager) configuration.Container.Resolve<IReaderWriterLockManager>();
            // bounds a deadlock, which would otherwise last for the default lock timeout
            lockManager.DefaultLockTimeout = 15000;
            lockManager.RegisterCategoryLock(
                typeof(FilterServiceLockCoarse).FullName,
                timeout => new HookLock(timeout, h.ReadReleased));

            h.Runtime = EPRuntimeProvider.GetRuntime("context-partition-start-" + Guid.NewGuid(), configuration);
            _harnesses.Add(h);
            // 2026-01-01 12:00 UTC
            const long START_TIME = 1767268800000L;
            h.Runtime.EventService.AdvanceTime(START_TIME);

            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var deployment = h.Runtime.DeploymentService.Deploy(compiled);
            foreach (var statement in deployment.Statements) {
                h.Listen(statement);
            }

            h.Runtime.ContextPartitionService.AddContextPartitionStateListener(deployment.DeploymentId, "Ctx", h);

            if (via == Via.Stage) {
                var stage = h.Runtime.StageService.GetStage("stage");
                stage.Stage(new List<string> { deployment.DeploymentId });
                h.Events = stage.EventService;
                h.Events.AdvanceTime(START_TIME);
            }
            else {
                h.Events = h.Runtime.EventService;
            }

            return h;
        }

        private sealed class Row
        {
            public string Statement;
            public int? Id;
            public int? Oid;
            public long? Count;
        }

        /// <summary>The partitions that one send started and ended.</summary>
        private sealed class Outcome
        {
            private readonly Harness _harness;

            public Outcome(
                Harness harness,
                int started,
                IList<int> endedIds)
            {
                _harness = harness;
                Started = started;
                EndedIds = endedIds;
            }

            public int Started { get; }
            public IList<int> EndedIds { get; }
            public int Ended => EndedIds.Count;

            public void Expect(
                int started,
                int ended)
            {
                Assert.Multiple(
                    () => {
                        Assert.That(Started, Is.EqualTo(started), "partitions started");
                        Assert.That(Ended, Is.EqualTo(ended), "partitions ended");
                    });
                Assert.That(EndedIds, Is.Unique, "each partition ends once");
                _harness.AssertNoFailure();
            }
        }

        private sealed class Harness : ContextPartitionStateListener
        {
            private readonly bool _routeThreading;
            private readonly ConcurrentQueue<Row> _rows = new ConcurrentQueue<Row>();
            private readonly ConcurrentQueue<int> _ended = new ConcurrentQueue<int>();
            private readonly ManualResetEventSlim _runaway = new ManualResetEventSlim();
            private volatile Thread _armed;
            private Action _whilePending;
            private int _started;
            private int _limit;
            private int _sentinelsSent;
            private int _sentinelsSeen;

            public Harness(bool routeThreading)
            {
                _routeThreading = routeThreading;
            }

            public EPRuntime Runtime { get; set; }
            public EPEventService Events { get; set; }
            public bool Abandoned { get; private set; }
            public ConcurrentQueue<Exception> Failures { get; } = new ConcurrentQueue<Exception>();

            public void Listen(EPStatement statement)
            {
                var name = statement.Name;
                if (name == "sentinel") {
                    statement.AddListener(
                        new DelegateUpdateListener((sender, args) => Interlocked.Increment(ref _sentinelsSeen)));
                    return;
                }

                statement.AddListener(
                    new DelegateUpdateListener(
                        (
                            sender,
                            args) => {
                            foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                                _rows.Enqueue(
                                    new Row {
                                        Statement = name,
                                        Id = (int?) Get(bean, "id"),
                                        Oid = (int?) Get(bean, "oid"),
                                        Count = (long?) Get(bean, "cnt")
                                    });
                            }
                        }));
            }

            public Outcome M(
                int id,
                int after = NO_PARTITION)
            {
                return Send("M", new PartitionStartM { Id = id, K = "go", Prev = after });
            }

            public Outcome B(int id) => Send("B", new PartitionStartB { Id = id });

            /// <summary>
            /// Sends an M event and, after it was matched against the filters and before its work is processed or
            /// queued, holds it while another thread sends an M event that starts a partition.
            /// </summary>
            public Outcome MWhilePending(
                int id,
                int after,
                int other)
            {
                var held = false;
                _whilePending = () => {
                    held = true;
                    var sender = StartThread(
                        () => {
                            Events.SendEventBean(
                                new PartitionStartM { Id = other, K = "go", Prev = NO_PARTITION },
                                "M");
                            AwaitRouted();
                        });
                    if (!sender.Join(Generous)) {
                        Failures.Enqueue(new TimeoutException("a send while the event was pending did not complete"));
                    }

                    var startedByOther = Volatile.Read(ref _started);
                    if (startedByOther != 1) {
                        Failures.Enqueue(
                            new InvalidOperationException(
                                "partitions started while the event was held: " + startedByOther));
                    }

                    // the limit is for the held event alone
                    Volatile.Write(ref _limit, RUNAWAY_LIMIT + startedByOther);
                };

                var outcome = Send("M", new PartitionStartM { Id = id, K = "go", Prev = after });
                Assert.That(held, Is.True, "the event was held after it was matched");
                return outcome;
            }

            /// <summary>The partitions started since the current send began, by any thread.</summary>
            public int Started => Volatile.Read(ref _started);

            /// <summary>
            /// Sends an M event and calls back, on the sending thread, each time the holding statement of partition
            /// 1, 2 or 3 selects it; the callback gets the number of the call and the partition.
            /// </summary>
            public Outcome MHeldInStatements(
                int id,
                int after,
                Action<int, int> whileHeld)
            {
                var calls = 0;
                SupportPartitionStartHold.OnHold = partition => {
                    if (partition > 3) {
                        return;
                    }

                    try {
                        whileHeld(++calls, partition);
                    }
                    catch (Exception ex) {
                        Failures.Enqueue(ex);
                    }
                };

                try {
                    return M(id, after);
                }
                finally {
                    SupportPartitionStartHold.OnHold = null;
                }
            }

            /// <summary>Sends M and B events, in order, on another thread and waits for them.</summary>
            public void SendFromOtherThread(IEnumerable<object> events)
            {
                var sender = StartThread(
                    () => {
                        foreach (var theEvent in events) {
                            Events.SendEventBean(theEvent, theEvent is PartitionStartB ? "B" : "M");
                        }
                    });
                if (!sender.Join(Generous)) {
                    Failures.Enqueue(new TimeoutException("a send while the event was held did not complete"));
                }
            }

            public Outcome Send(
                string type,
                object theEvent)
            {
                _ended.Clear();
                Volatile.Write(ref _started, 0);
                Volatile.Write(ref _limit, RUNAWAY_LIMIT);

                var sender = StartThread(
                    () => {
                        if (_whilePending != null) {
                            _armed = Thread.CurrentThread;
                        }

                        try {
                            Events.SendEventBean(theEvent, type);
                        }
                        finally {
                            _armed = null;
                        }

                        AwaitRouted();
                    });

                var waited = Stopwatch.StartNew();
                while (!sender.Join(TimeSpan.FromMilliseconds(1))) {
                    if (_runaway.IsSet) {
                        Abandoned = true;
                        Assert.Fail(
                            "one event started more than " + RUNAWAY_LIMIT + " partitions: " +
                            Volatile.Read(ref _started) + " started");
                    }

                    if (waited.Elapsed > TimeSpan.FromSeconds(60)) {
                        Abandoned = true;
                        Assert.Fail("the send did not return; partitions started: " + Volatile.Read(ref _started));
                    }
                }

                _whilePending = null;
                return new Outcome(this, Volatile.Read(ref _started), _ended.ToList());
            }

            /// <summary>Sends a P event and returns one row for each running partition.</summary>
            public IList<Row> Running()
            {
                ClearRows();
                P();
                return RowsOf("running");
            }

            public void P()
            {
                Send("P", new PartitionStartP());
            }

            public void ClearRows()
            {
                _rows.Clear();
            }

            public IList<Row> RowsOf(string statement)
            {
                return _rows.Where(_ => _.Statement == statement).ToList();
            }

            public void AssertRunning(params int[] partitions)
            {
                var actual = Running().Select(_ => _.Id.GetValueOrDefault()).ToList();
                Assert.That(actual, Is.EquivalentTo(partitions), "running partitions");
                AssertNoFailure();
            }

            public void AssertNoFailure()
            {
                Assert.That(Failures, Is.Empty, "failures of the sends");
                Assert.That(
                    SupportPartitionStartExceptionHandlerFactory.Handled,
                    Is.Empty,
                    "exceptions given to the handler");
            }

            public void ReadReleased()
            {
                if (Thread.CurrentThread != _armed) {
                    return;
                }

                // once only, and not for what the action itself does
                _armed = null;
                try {
                    _whilePending();
                }
                catch (Exception ex) {
                    Failures.Enqueue(ex);
                }
            }

            public void OnContextPartitionAllocated(ContextStateEventContextPartitionAllocated @event)
            {
                if (Interlocked.Increment(ref _started) > Volatile.Read(ref _limit)) {
                    _runaway.Set();
                    Thread.Sleep(Timeout.Infinite);
                }
            }

            public void OnContextPartitionDeallocated(ContextStateEventContextPartitionDeallocated @event)
            {
                _ended.Enqueue(@event.Id);
            }

            public void OnContextActivated(ContextStateEventContextActivated @event)
            {
            }

            public void OnContextDeactivated(ContextStateEventContextDeactivated @event)
            {
            }

            public void OnContextStatementAdded(ContextStateEventContextStatementAdded @event)
            {
            }

            public void OnContextStatementRemoved(ContextStateEventContextStatementRemoved @event)
            {
            }

            private Thread StartThread(Action action)
            {
                var thread = new Thread(
                    () => {
                        try {
                            action();
                        }
                        catch (Exception ex) {
                            Failures.Enqueue(ex);
                        }
                    }) { IsBackground = true };
                thread.Start();
                return thread;
            }

            /// <summary>
            /// With route threading, waits until the single route thread has processed everything sent so far.
            /// </summary>
            private void AwaitRouted()
            {
                if (!_routeThreading) {
                    return;
                }

                var mark = Interlocked.Increment(ref _sentinelsSent);
                Events.SendEventBean(new PartitionStartS(), "S");
                var waited = Stopwatch.StartNew();
                while (Volatile.Read(ref _sentinelsSeen) < mark) {
                    if (waited.Elapsed > Generous) {
                        throw new TimeoutException("the route thread did not process the events");
                    }

                    Thread.Yield();
                }
            }

            private static object Get(
                EventBean bean,
                string property)
            {
                return bean.EventType.IsProperty(property) ? bean.Get(property) : null;
            }
        }

        /// <summary>A slim reader-writer lock, which reports each release of its read side.</summary>
        private sealed class HookLock : IReaderWriterLock,
            IReaderWriterLockCommon
        {
            private readonly SlimReaderWriterLock _inner;
            private readonly Action _readReleased;

            public HookLock(
                int timeout,
                Action readReleased)
            {
                _inner = new SlimReaderWriterLock(timeout);
                _readReleased = readReleased;
                ReadLock = new CommonReadLock(this, timeout);
            }

            public ILockable ReadLock { get; }

            public ILockable WriteLock => _inner.WriteLock;

            public IDisposable AcquireReadLock() => ReadLock.Acquire();

            public IDisposable AcquireWriteLock() => _inner.AcquireWriteLock();

            public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration) => _inner.AcquireWriteLock(lockWaitDuration);

            public void EnterWriteLock() => _inner.EnterWriteLock();

            public void ReleaseWriteLock() => _inner.ReleaseWriteLock();

            public bool IsWriterLockHeld => _inner.IsWriterLockHeld;

#if DEBUG
            public bool Trace { get; set; }
#endif

            public void AcquireReaderLock(long timeout) => _inner.AcquireReaderLock(timeout);

            public void AcquireWriterLock(long timeout) => _inner.AcquireWriterLock(timeout);

            public void ReleaseReaderLock()
            {
                _inner.ReleaseReaderLock();
                _readReleased();
            }

            public void ReleaseWriterLock() => _inner.ReleaseWriterLock();
        }
    }

    public class SupportPartitionStartExceptionHandlerFactory : ExceptionHandlerFactory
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

    public static class SupportPartitionStartHold
    {
        public static Action<int> OnHold { get; set; }

        public static int Hold(int partition)
        {
            OnHold?.Invoke(partition);
            return partition;
        }
    }

    public static class SupportPartitionStartThrow
    {
        public static int ThrowForTwo(int partition)
        {
            if (partition == 2) {
                throw new InvalidOperationException("thrown for partition 2");
            }

            return partition;
        }
    }

    public class PartitionStartM
    {
        public int Id { get; set; }
        public string K { get; set; }
        public int Prev { get; set; }
    }

    public class PartitionStartP
    {
        public int Id { get; set; }
    }

    public class PartitionStartB
    {
        public int Id { get; set; }
    }

    public class PartitionStartO
    {
        public int Id { get; set; }
    }

    public class PartitionStartS
    {
        public int Id { get; set; }
    }
}
