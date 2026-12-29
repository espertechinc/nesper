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
using System.Linq;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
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
    /// Events that arrive while a context partition is starting on another thread must reach the stateless
    /// statements of that partition.
    /// <para />
    /// Where a test controls the order, the filter service's lock is replaced by one that holds the starting
    /// thread each time it has changed the filters, while another thread sends an event.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestStatelessPartitionStart
    {
        private const string HINT = "@Hint('DISABLE_WHEREEXPR_MOVETO_FILTER') ";
        private const string RECORD = "SupportStartProbe.Matched(Id)";
        private const string START_END = "create context Ctx start StartEventS end StartEventE;\n";
        private const string INITIATED =
            "create context Ctx initiated by StartEventS as s terminated by StartEventE;\n";
        private const string TABLE =
            "create table StartTable (col string);\n" +
            "insert into StartTable select 'x' as col from StartEventD;\n";

        private const int SENDERS = 6;
        private const int STARTS = 3000;

        // only a hang reaches this limit; it is below the default lock timeout
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        // how long the starting thread is held for a send that itself waits for the start
        private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(1);

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();
        private ConcurrentQueue<Exception> _thrown;
        private ConcurrentDictionary<(int, int), int> _outputs;
        private volatile Action _filtersChanged;
        private volatile bool _stop;
        private int _nextId;

        [SetUp]
        public void SetUp()
        {
            _thrown = new ConcurrentQueue<Exception>();
            _outputs = new ConcurrentDictionary<(int, int), int>();
            _filtersChanged = null;
            _stop = false;
            _nextId = 0;
            SupportStartProbe.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _stop = true;
            _filtersChanged = null;
            foreach (var runtime in _runtimes) {
                try {
                    runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }

            _runtimes.Clear();
        }

        [Test]
        public void EventSentDuringTheStartIsDeliveredOnce(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var (deployment, events) = Setup(
                START_END + "@name('s') context Ctx select Id as id from StartEventU(" + RECORD + ");\n",
                inStage,
                prioritized);
            Listen(deployment, "s", row => CountOutput(0, row));

            var held = HeldStart(events, () => SendStarting(events));

            CheckDelivery(events, held);
        }

        public enum ContextKind
        {
            StartPattern,
            StartAfterTime,
            InitiatedByEvent,
            InitiatedByDistinct,
            InitiatedByPattern,
            PartitionBy,
            PartitionByTerminatedBy,
            Hash,
            Nested
        }

        [Test]
        public void EventSentDuringTheStartIsDeliveredOnceInEveryKindOfContext([Values] ContextKind kind)
        {
            string context;
            switch (kind) {
                case ContextKind.StartPattern:
                    context = "start pattern [s=StartEventS] end StartEventE";
                    break;
                case ContextKind.StartAfterTime:
                    context = "start after 10 sec end StartEventE";
                    break;
                case ContextKind.InitiatedByEvent:
                    context = "initiated by StartEventS as s terminated by StartEventE";
                    break;
                case ContextKind.InitiatedByDistinct:
                    context = "initiated by distinct(s.Key) StartEventS as s terminated by StartEventE";
                    break;
                case ContextKind.InitiatedByPattern:
                    context = "initiated by pattern [timer:interval(10 sec)] terminated by StartEventE";
                    break;
                case ContextKind.PartitionBy:
                    context = "partition by Key from StartEventU, Key from StartEventS";
                    break;
                case ContextKind.PartitionByTerminatedBy:
                    context = "partition by Key from StartEventU, Key from StartEventS terminated by StartEventE";
                    break;
                case ContextKind.Hash:
                    context = "coalesce by consistent_hash_crc32(Key) from StartEventU, " +
                              "consistent_hash_crc32(Key) from StartEventS granularity 4";
                    break;
                default:
                    context = "context OuterCtx initiated by StartEventO as o terminated by StartEventOE, " +
                              "context InnerCtx start StartEventS end StartEventE";
                    break;
            }

            var (deployment, events) = Setup(
                "create context Ctx " + context + ";\n" +
                "@name('s') context Ctx select Id as id from StartEventU(" + RECORD + ");\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));
            if (kind == ContextKind.Nested) {
                events.SendEventBean(new StartEventO(), "StartEventO");
            }

            Action start;
            if (kind == ContextKind.StartAfterTime || kind == ContextKind.InitiatedByPattern) {
                start = () => events.AdvanceTime(events.CurrentTime + 10000);
            }
            else {
                start = () => SendStarting(events);
            }

            var held = HeldStart(events, start);

            CheckDelivery(events, held);
        }

        public enum StatementKind
        {
            WhereClause,
            ContainedEvent,
            TableColumn,
            OrderBy,
            Distinct,
            InsertInto,
            Audit
        }

        [Test]
        public void EventSentDuringTheStartIsDeliveredOnceByEveryKindOfStatelessStatement(
            [Values] StatementKind kind)
        {
            const string FROM = " from StartEventU(" + RECORD + ")";
            var prefix = "";
            string statement;
            switch (kind) {
                case StatementKind.WhereClause:
                    statement = HINT + "@name('s') context Ctx select Id as id" + FROM + " where Id >= 0";
                    break;
                case StatementKind.ContainedEvent:
                    statement = "@name('s') context Ctx select EventId as id" + FROM + "[Items]";
                    break;
                case StatementKind.TableColumn:
                    prefix = TABLE;
                    statement = "@name('s') context Ctx select Id as id, StartTable.col as col" + FROM;
                    break;
                case StatementKind.OrderBy:
                    statement = "@name('s') context Ctx select Id as id" + FROM + " order by Id";
                    break;
                case StatementKind.Distinct:
                    statement = "@name('s') context Ctx select distinct Id as id" + FROM;
                    break;
                case StatementKind.InsertInto:
                    statement = "@name('s') context Ctx insert into StartOutput select Id as id" + FROM;
                    break;
                default:
                    statement = "@Audit @name('s') context Ctx select Id as id" + FROM;
                    break;
            }

            var (deployment, events) = Setup(prefix + START_END + statement + ";\n", false, false);
            Listen(deployment, "s", row => CountOutput(0, row));
            events.SendEventBean(new StartEventD(), "StartEventD");

            var held = HeldStart(events, () => SendStarting(events));

            CheckDelivery(events, held);
        }

        public enum Restart
        {
            StartEnd,
            InitiatedTerminated
        }

        [Test]
        public void SendersCauseNoExceptionWhileAContextRestarts([Values] Restart restart)
        {
            var (deployment, events) = Setup(
                (restart == Restart.StartEnd ? START_END : INITIATED) +
                "@name('s') context Ctx select Id as id from StartEventU;\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));

            SendWhileRestarting(events);

            Assert.Multiple(
                () => {
                    CheckNoFailures();
                    Assert.That(_outputs.Count, Is.GreaterThan(0), "events output");
                    Assert.That(_outputs.Count(_ => _.Value != 1), Is.Zero, "events output twice");
                });
        }

        [Test]
        public void RunningPartitionGetsEachEventOnceWhileAnotherStarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var (deployment, events) = Setup(
                INITIATED +
                "@name('s') context Ctx select context.s.Id as startId, Id as id " +
                "from StartEventU(SupportStartProbe.MatchedIn(Id, context.s.Id));\n",
                inStage,
                prioritized);
            Listen(deployment, "s", row => CountOutput((int) row["startId"], row));

            const int RUNNING = 1;
            const int STARTING = 2;
            events.SendEventBean(new StartEventS { Id = RUNNING, Key = "a" }, "StartEventS");

            var held = HeldStart(
                events,
                () => events.SendEventBean(new StartEventS { Id = STARTING, Key = "b" }, "StartEventS"));
            var last = NextId();
            SendU(events, last);

            var all = held.Append(last).ToList();
            var recorded = SupportStartProbe.Pairs.Keys.Where(_ => _.Item1 == STARTING).Select(_ => _.Item2).ToList();

            Assert.Multiple(
                () => {
                    Assert.That(
                        held.Any(
                            id => SupportStartProbe.Pairs.ContainsKey((RUNNING, id)) &&
                                  SupportStartProbe.Pairs.ContainsKey((STARTING, id))),
                        Is.True,
                        "an event sent during the start was matched in both partitions");
                    Assert.That(
                        all.Where(id => Outputs(RUNNING, id) != 1).ToList(),
                        Is.Empty,
                        "events not output exactly once by the running partition");
                    Assert.That(
                        recorded.Where(id => Outputs(STARTING, id) != 1).ToList(),
                        Is.Empty,
                        "events not output exactly once by the new partition");
                    CheckNoFailures();
                });
        }

        [Test]
        public void StartingEventIsDeliveredOnceWhileOtherEventsArrive(
            [Values] Restart context,
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var (deployment, events) = Setup(
                (context == Restart.StartEnd ? START_END : INITIATED) +
                "@name('first') context Ctx select Id as id from StartEventS;\n" +
                "@name('s') context Ctx select Id as id from StartEventU(" + RECORD + ");\n",
                inStage,
                prioritized);
            var starting = new ConcurrentQueue<int>();
            Listen(deployment, "first", row => starting.Enqueue((int) row["id"]));

            const int STARTING = 1000;
            HeldStart(events, () => events.SendEventBean(new StartEventS { Id = STARTING, Key = "k" }, "StartEventS"));

            Assert.That(starting.ToArray(), Is.EqualTo(new[] { STARTING }), "output for the starting event");
        }

        [Test]
        public void RunningPartitionProcessesEventsAtTheSameTime()
        {
            var (deployment, events) = Setup(
                START_END +
                HINT + "@name('s') context Ctx select Id as id from StartEventU where SupportStartProbe.Meet(Id);\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));
            SendStarting(events);

            var first = Run(() => SendU(events, 1));
            var second = Run(() => SendU(events, 2));
            var limit = TimeSpan.FromSeconds(75);
            var returned = first.Join(limit) && second.Join(limit);

            Assert.Multiple(
                () => {
                    Assert.That(
                        SupportStartProbe.MeetTimedOut,
                        Is.False,
                        "two events were not inside the where-clause at the same time within the limit of 30 seconds");
                    Assert.That(returned, Is.True, "both sends returned");
                    Assert.That(Outputs(0, 1), Is.EqualTo(1), "outputs of the first event");
                    Assert.That(Outputs(0, 2), Is.EqualTo(1), "outputs of the second event");
                    CheckNoFailures();
                });
        }

        public enum Window
        {
            SameContextLastEvent,
            SameContextBatch,
            SameContextKeepAll,
            NoContextLastEvent,
            NoContextBatch,
            NoContextKeepAll,
            OtherContextKeepAll
        }

        [Test]
        public void NamedWindowRowIsNotLostWhileAPartitionStarts(
            [Values] Window window,
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            const int EACH = 8;

            var sameContext = window == Window.SameContextLastEvent ||
                              window == Window.SameContextBatch ||
                              window == Window.SameContextKeepAll;
            var otherContext = window == Window.OtherContextKeepAll;
            var batch = window == Window.SameContextBatch || window == Window.NoContextBatch;
            var exactlyOnce = batch || otherContext;
            var view = batch
                ? "#length_batch(1)"
                : window == Window.SameContextLastEvent || window == Window.NoContextLastEvent
                    ? "#lastevent"
                    : "#keepall";
            var prefix = sameContext ? "context Ctx " : otherContext ? "context OtherCtx " : "";

            var module = START_END;
            if (otherContext) {
                module += "create context OtherCtx start @now end StartEventOE;\n";
            }

            module += "@name('w') " + prefix + "create window StartWindow" + view + " as (id int);\n" +
                      prefix + "insert into StartWindow select Id as id from StartEventU;\n";
            if (window == Window.NoContextKeepAll || otherContext) {
                module += prefix + "on StartEventE delete from StartWindow;\n";
            }

            module += "@name('s') context Ctx select id as id from StartWindow(SupportStartProbe.OfOwnInsert(id));\n";

            var (deployment, events) = Setup(module, inStage, prioritized);
            Listen(deployment, "s", row => CountOutput(0, row));
            var windowStatement = deployment.Statements.Single(_ => _.Name == "w");

            var begin = new Barrier(SENDERS + 2);
            var done = new Barrier(SENDERS + 2);
            var sent = new int[SENDERS][];

            void Await(Barrier barrier)
            {
                if (!barrier.SignalAndWait(Generous)) {
                    throw new InvalidOperationException("a thread did not arrive");
                }
            }

            var threads = Enumerable.Range(0, SENDERS)
                .Select(
                    t => Run(
                        () => {
                            for (var i = 0; i < STARTS && !_stop; i++) {
                                Await(begin);
                                foreach (var id in sent[t]) {
                                    SupportStartProbe.CurrentInsert = id;
                                    SendU(events, id);
                                    SupportStartProbe.CurrentInsert = 0;
                                }

                                Await(done);
                            }
                        }))
                .ToList();
            threads.Add(
                Run(
                    () => {
                        for (var i = 0; i < STARTS && !_stop; i++) {
                            Await(begin);
                            Guarded(() => SendStarting(events));
                            Await(done);
                        }
                    }));

            var recordedInAll = 0;
            var lost = 0;
            var startsWithLoss = 0;
            var repeated = 0;
            var notInWindow = 0;
            for (var i = 0; i < STARTS; i++) {
                SupportStartProbe.Ids.Clear();
                _outputs.Clear();
                for (var t = 0; t < SENDERS; t++) {
                    sent[t] = Enumerable.Range(0, EACH).Select(_ => NextId()).ToArray();
                }

                Await(begin);
                Await(done);

                var recorded = SupportStartProbe.Ids.Keys.ToList();
                recordedInAll += recorded.Count;
                var expected = new HashSet<int>(recorded);
                if (!exactlyOnce) {
                    var content = new List<int>();
                    foreach (var bean in windowStatement) {
                        content.Add((int) bean.Get("id"));
                    }

                    expected.UnionWith(content);
                    if (window == Window.NoContextKeepAll) {
                        notInWindow += sent.SelectMany(_ => _).Except(content).Count();
                    }
                }
                else {
                    repeated += recorded.Count(id => Outputs(0, id) > 1);
                }

                var missing = expected.Count(id => Outputs(0, id) == 0);
                lost += missing;
                if (missing > 0) {
                    startsWithLoss++;
                }

                Guarded(() => events.SendEventBean(new StartEventE(), "StartEventE"));
            }

            foreach (var thread in threads) {
                Assert.That(thread.Join(Generous), Is.True, "a thread did not end");
            }

            Assert.Multiple(
                () => {
                    Assert.That(recordedInAll, Is.GreaterThan(0), "rows passed to the statement for their insert");
                    Assert.That(lost, Is.Zero, "rows missing from the output, in " + startsWithLoss + " starts");
                    Assert.That(repeated, Is.Zero, "rows output more than once");
                    Assert.That(notInWindow, Is.Zero, "rows sent that the window did not keep");
                    CheckNoFailures();
                });
        }

        [Test]
        public void RunningPartitionDeliversOrderedEventsFromSeveralSenders()
        {
            const int EVENTS = 20_000;

            var (deployment, events) = Setup(
                START_END + "@name('s') context Ctx select Id as id from StartEventU order by Id;\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));
            SendStarting(events);

            SendFromSeveralThreads(EVENTS, id => SendU(events, id));

            Assert.Multiple(
                () => {
                    CheckNoFailures();
                    Assert.That(
                        Enumerable.Range(1, EVENTS).Count(id => Outputs(0, id) != 1),
                        Is.Zero,
                        "events not output exactly once");
                });
        }

        [Test]
        public void RunningPartitionDeliversNestedContainedEventsFromSeveralSenders()
        {
            const int EVENTS = 300_000;

            var (deployment, events) = Setup(
                START_END +
                "@name('s') context Ctx select EventId as id, Keep as keep from StartEventU[Items][Subs where Keep];\n",
                false,
                false);
            var wrong = 0;
            Listen(
                deployment,
                "s",
                row => {
                    if (!(bool) row["keep"]) {
                        Interlocked.Increment(ref wrong);
                    }

                    CountOutput(0, row);
                });
            SendStarting(events);

            SendFromSeveralThreads(
                EVENTS,
                id => Guarded(() => events.SendEventBean(MakeNested(id), "StartEventU")));

            Assert.Multiple(
                () => {
                    CheckNoFailures();
                    Assert.That(wrong, Is.Zero, "wrong rows");
                    Assert.That(
                        Enumerable.Range(1, EVENTS).Count(id => Outputs(0, id) != 1),
                        Is.Zero,
                        "events that did not give exactly one row");
                });
        }

        public enum TableRead
        {
            SelectClause,
            StreamFilter
        }

        [Test]
        public void TableReadCausesNoExceptionWhileAContextRestarts(
            [Values] Restart restart,
            [Values] TableRead read)
        {
            var statement = read == TableRead.SelectClause
                ? "select Id as id, StartTable.col as col from StartEventU"
                : "select Id as id from StartEventU(StartTable.col = 'x')";
            var (deployment, events) = Setup(
                TABLE +
                (restart == Restart.StartEnd ? START_END : INITIATED) +
                "@name('s') context Ctx " + statement + ";\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));
            events.SendEventBean(new StartEventD(), "StartEventD");

            SendWhileRestarting(events);

            Assert.Multiple(
                () => {
                    CheckNoFailures();
                    Assert.That(_outputs.Count, Is.GreaterThan(0), "events output");
                    Assert.That(_outputs.Count(_ => _.Value != 1), Is.Zero, "events output twice");
                });
        }

        [Test]
        public void EventSentDuringTheStartIsDeliveredOnceWhenTheFilterReadsATable()
        {
            var (deployment, events) = Setup(
                TABLE +
                START_END +
                "@name('s') context Ctx select Id as id from StartEventU(" + RECORD + " and StartTable.col = 'x');\n",
                false,
                false);
            Listen(deployment, "s", row => CountOutput(0, row));
            events.SendEventBean(new StartEventD(), "StartEventD");

            var held = HeldStart(events, () => SendStarting(events));

            CheckDelivery(events, held);
        }

        private (EPDeployment, EPEventService) Setup(
            string module,
            bool inStage,
            bool prioritized)
        {
            var configuration = new Configuration();
            var types = new[] {
                typeof(StartEventU), typeof(StartEventS), typeof(StartEventE), typeof(StartEventO),
                typeof(StartEventOE), typeof(StartEventD)
            };
            foreach (var type in types) {
                configuration.Common.AddEventType(type);
            }

            configuration.Common.AddImportType(typeof(SupportStartProbe));
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportStartExceptionHandlerFactory));

            var manager =
                (DefaultReaderWriterLockManager) configuration.Container.Resolve<IReaderWriterLockManager>();
            manager.RegisterCategoryLock(
                typeof(FilterServiceLockCoarse).FullName,
                timeout => new HoldingLock(timeout, () => _filtersChanged?.Invoke()));

            var runtime = EPRuntimeProvider.GetRuntime("stateless-partition-start-" + Guid.NewGuid(), configuration);
            _runtimes.Add(runtime);
            var compiled = EPCompilerProvider.Compiler.Compile(module, new CompilerArguments(configuration));
            var deployment = runtime.DeploymentService.Deploy(compiled);
            if (!inStage) {
                return (deployment, runtime.EventService);
            }

            var stage = runtime.StageService.GetStage("startstage");
            stage.Stage(new List<string> { deployment.DeploymentId });
            return (deployment, stage.EventService);
        }

        /// <summary>
        /// Runs the start on this thread. Each time the thread has changed the filters it is held while another
        /// thread sends an event. Returns the ids of those events once all their sends have returned.
        /// </summary>
        private List<int> HeldStart(
            EPEventService events,
            Action start)
        {
            var starter = Thread.CurrentThread;
            var ids = new List<int>();
            var senders = new List<Thread>();
            _filtersChanged = () => {
                if (Thread.CurrentThread != starter) {
                    return;
                }

                var id = NextId();
                ids.Add(id);
                var sender = Run(() => SendU(events, id));
                senders.Add(sender);
                sender.Join(HoldLimit);
            };

            try {
                start();
            }
            finally {
                _filtersChanged = null;
            }

            foreach (var sender in senders) {
                Assert.That(sender.Join(Generous), Is.True, "a send made during the start did not return");
            }

            return ids;
        }

        private void CheckDelivery(
            EPEventService events,
            List<int> held)
        {
            var last = NextId();
            SendU(events, last);
            var matched = SupportStartProbe.Ids.Keys.OrderBy(_ => _).ToList();

            Assert.Multiple(
                () => {
                    Assert.That(held.Intersect(matched), Is.Not.Empty, "events sent during the start and matched");
                    Assert.That(matched, Does.Contain(last), "the event sent after the start was matched");
                    Assert.That(
                        matched.Where(id => Outputs(0, id) != 1).ToList(),
                        Is.Empty,
                        "matched events not output exactly once");
                    CheckNoFailures();
                });
        }

        private void CheckNoFailures()
        {
            Assert.That(Summary(_thrown), Is.Empty, "exceptions thrown by a send");
            Assert.That(Summary(SupportStartProbe.Handled), Is.Empty, "exceptions given to the exception handler");
        }

        private static List<string> Summary(IEnumerable<Exception> exceptions)
        {
            return exceptions
                .GroupBy(_ => _.GetType().Name + ": " + _.Message)
                .Select(_ => _.Count() + " x " + _.Key)
                .Take(5)
                .ToList();
        }

        private void SendWhileRestarting(EPEventService events)
        {
            var senders = Enumerable.Range(0, SENDERS)
                .Select(
                    _ => Run(
                        () => {
                            while (!_stop) {
                                SendU(events, NextId());
                                Thread.SpinWait(200);
                            }
                        }))
                .ToList();
            var restarter = Run(
                () => {
                    for (var i = 0; i < STARTS && !_stop; i++) {
                        Guarded(() => SendStarting(events));
                        Guarded(() => events.SendEventBean(new StartEventE(), "StartEventE"));
                    }
                });

            var finished = restarter.Join(TimeSpan.FromSeconds(120));
            _stop = true;
            Assert.That(finished, Is.True, "the context restarts did not complete");
            foreach (var sender in senders) {
                Assert.That(sender.Join(Generous), Is.True, "a sender did not end");
            }
        }

        private void SendFromSeveralThreads(
            int count,
            Action<int> send)
        {
            var senders = Enumerable.Range(0, SENDERS)
                .Select(
                    _ => Run(
                        () => {
                            while (!_stop) {
                                var id = NextId();
                                if (id > count) {
                                    break;
                                }

                                send(id);
                            }
                        }))
                .ToList();
            foreach (var sender in senders) {
                Assert.That(sender.Join(TimeSpan.FromSeconds(120)), Is.True, "the sends did not complete");
            }
        }

        private Thread Run(Action action)
        {
            var thread = new Thread(() => Guarded(action)) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private void Guarded(Action action)
        {
            try {
                action();
            }
            catch (Exception ex) {
                _thrown.Enqueue(ex);
            }
        }

        private int NextId()
        {
            return Interlocked.Increment(ref _nextId);
        }

        private static void SendStarting(EPEventService events)
        {
            events.SendEventBean(new StartEventS { Key = "k" }, "StartEventS");
        }

        /// <summary>Sends one event; an exception of the send is kept for the test to check.</summary>
        private void SendU(
            EPEventService events,
            int id)
        {
            Guarded(
                () => events.SendEventBean(
                    new StartEventU {
                        Id = id,
                        Key = "k",
                        Items = new[] { new StartItem { EventId = id } }
                    },
                    "StartEventU"));
        }

        /// <summary>Three items of three sub-items each, of which one sub-item is to be kept.</summary>
        private static StartEventU MakeNested(int id)
        {
            var keep = id % 9;
            var items = Enumerable.Range(0, 3)
                .Select(
                    i => new StartItem {
                        EventId = id,
                        Subs = Enumerable.Range(0, 3)
                            .Select(j => new StartSub { EventId = id, Keep = i * 3 + j == keep })
                            .ToArray()
                    })
                .ToArray();
            return new StartEventU { Id = id, Key = "k", Items = items };
        }

        private void CountOutput(
            int partition,
            IDictionary<string, object> row)
        {
            _outputs.AddOrUpdate((partition, (int) row["id"]), 1, (_, count) => count + 1);
        }

        private int Outputs(
            int partition,
            int id)
        {
            return _outputs.TryGetValue((partition, id), out var count) ? count : 0;
        }

        /// <summary>
        /// Listens to a statement. The row is read from the underlying map, so that concurrent first reads of a
        /// property by name play no part.
        /// </summary>
        private static void Listen(
            EPDeployment deployment,
            string statementName,
            Action<IDictionary<string, object>> onRow)
        {
            var statement = deployment.Statements.Single(_ => _.Name == statementName);
            statement.AddListener(
                new DelegateUpdateListener(
                    (
                        sender,
                        args) => {
                        foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                            onRow((IDictionary<string, object>) bean.Underlying);
                        }
                    }));
        }

        /// <summary>
        /// A reader-writer lock that calls back once the calling thread has given up its write side.
        /// </summary>
        private sealed class HoldingLock : IReaderWriterLock,
            IReaderWriterLockCommon
        {
            private readonly StripedReaderWriterLock _inner;
            private readonly Action _writeReleased;

            public HoldingLock(
                int timeout,
                Action writeReleased)
            {
                _inner = new StripedReaderWriterLock(timeout);
                _writeReleased = writeReleased;
                ReadLock = new CommonReadLock(this, timeout);
                WriteLock = new CommonWriteLock(this, timeout);
            }

            public ILockable ReadLock { get; }

            public ILockable WriteLock { get; }

            public IDisposable AcquireReadLock() => ReadLock.Acquire();

            public IDisposable AcquireWriteLock() => WriteLock.Acquire();

            public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration) =>
                WriteLock.Acquire((long) lockWaitDuration.TotalMilliseconds);

            public void ReleaseWriteLock() => ReleaseWriterLock();

            public bool IsWriterLockHeld => _inner.IsWriterLockHeld;

#if DEBUG
            public bool Trace { get; set; }
#endif

            public void AcquireReaderLock(long timeout) => _inner.AcquireReaderLock(timeout);

            public void AcquireWriterLock(long timeout) => _inner.AcquireWriterLock(timeout);

            public void ReleaseReaderLock() => _inner.ReleaseReaderLock();

            public void ReleaseWriterLock()
            {
                _inner.ReleaseWriterLock();
                if (!_inner.IsWriterLockHeld) {
                    _writeReleased();
                }
            }
        }
    }

    /// <summary>Static methods that statements call, and what they record.</summary>
    public static class SupportStartProbe
    {
        /// <summary>The id of the row that the calling thread is inserting, or zero.</summary>
        [ThreadStatic]
        public static int CurrentInsert;

        private static CountdownEvent _meeting;

        public static ConcurrentDictionary<int, bool> Ids { get; private set; }

        public static ConcurrentDictionary<(int, int), bool> Pairs { get; private set; }

        public static ConcurrentQueue<Exception> Handled { get; private set; }

        public static bool MeetTimedOut { get; private set; }

        public static void Reset()
        {
            Ids = new ConcurrentDictionary<int, bool>();
            Pairs = new ConcurrentDictionary<(int, int), bool>();
            Handled = new ConcurrentQueue<Exception>();
            MeetTimedOut = false;
            _meeting = new CountdownEvent(2);
        }

        public static bool Matched(int id)
        {
            Ids[id] = true;
            return true;
        }

        public static bool MatchedIn(
            int id,
            int partition)
        {
            Pairs[(partition, id)] = true;
            return true;
        }

        public static bool OfOwnInsert(int id)
        {
            if (CurrentInsert == id) {
                Ids[id] = true;
            }

            return true;
        }

        public static bool Meet(int id)
        {
            var meeting = _meeting;
            meeting.Signal();
            if (!meeting.Wait(TimeSpan.FromSeconds(30))) {
                MeetTimedOut = true;
            }

            return true;
        }
    }

    public class SupportStartExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => SupportStartProbe.Handled.Enqueue(args.Context.Exception);
        }
    }

    public class StartEventU
    {
        public int Id { get; set; }
        public string Key { get; set; }
        public StartItem[] Items { get; set; }
    }

    public class StartItem
    {
        public int EventId { get; set; }
        public StartSub[] Subs { get; set; }
    }

    public class StartSub
    {
        public int EventId { get; set; }
        public bool Keep { get; set; }
    }

    public class StartEventS
    {
        public int Id { get; set; }
        public string Key { get; set; }
    }

    public class StartEventE
    {
        public int Id { get; set; }
    }

    public class StartEventO
    {
        public int Id { get; set; }
    }

    public class StartEventOE
    {
        public int Id { get; set; }
    }

    public class StartEventD
    {
        public int Id { get; set; }
    }
}
