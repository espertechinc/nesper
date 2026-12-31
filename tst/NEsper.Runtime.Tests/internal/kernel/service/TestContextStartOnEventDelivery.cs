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
    /// In a context that starts on an event, an event that matches a statement is delivered even when the
    /// statement's filters change between the match and the processing of the event by the statement.
    /// <para />
    /// The tests control that order with a filter service lock of their own: when the sending thread releases
    /// the read side after matching the event, another thread sends the events that change the filters, and the
    /// sending thread goes on only after those sends have returned.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextStartOnEventDelivery
    {
        private const int OUTER_ONE = 10;
        private const int OUTER_TWO = 20;
        private const string KEY_ONE = "k1";
        private const string KEY_TWO = "k2";

        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

        private const string SIMPLE_CONTEXT =
            "create context Ctx start CtxStartEvent as s end CtxEndEvent;\n";

        private const string NESTED_CONTEXT =
            "create context Ctx " +
            "context CtxOuter initiated by CtxOuterEvent as m terminated by CtxOuterEndEvent(Id=m.Id), " +
            "context CtxInner start CtxStartEvent as s end CtxEndEvent;\n";

        private EPRuntime _runtime;
        private EPEventService _events;
        private FilterReadHold _hold;

        public enum Kind
        {
            OtherType,
            StartingType
        }

        public enum Ending
        {
            AfterTimePeriod,
            Pattern,
            AtTime,
            Never
        }

        [SetUp]
        public void SetUp()
        {
            SupportPendingExceptionHandlerFactory.Handled = new ConcurrentQueue<Exception>();
            _hold = new FilterReadHold();
        }

        [TearDown]
        public void TearDown()
        {
            try {
                _runtime?.Destroy();
            }
            catch (Exception ex) {
                TestContext.Out.WriteLine("destroy failed: " + ex);
            }

            _runtime = null;
            _events = null;
        }

        [Test]
        public void PendingEventIsDeliveredWhenItsPartitionStaysAlive(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind)
        {
            var type = TypeFor(kind);
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT + "@name('s0') context Ctx select a.Id as id from pattern " + PairPattern(type) + ";",
                "s0")["s0"];

            Send(new CtxStartEvent { Id = 100 });
            SendPendingThenPairs(kind);

            AssertNoExceptions();
            Assert.That(Ints(outputs, "id"), Is.EquivalentTo(new[] { 1, 2, 3 }), "ids output");
        }

        [Test]
        public void PendingEventIsDeliveredOnceInTheNextPartitionWhenTheContextRestarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind)
        {
            var type = TypeFor(kind);
            var select = "context Ctx select context.s.Id as startId, Id as id from " + type + ";\n";
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT + "@name('s0') " + select + "@name('s1') " + select,
                "s0",
                "s1");

            Send(new CtxStartEvent { Id = 1 });
            SendPending(Make(kind, 2), new CtxEndEvent(), new CtxStartEvent { Id = 3 });
            Send(Make(kind, 4));

            AssertNoExceptions();
            foreach (var name in new[] { "s0", "s1" }) {
                var seen = outputs[name]
                    .Select(_ => ((int) _.Get("id"), (int) _.Get("startId")))
                    .Where(_ => _.Item1 == 2 || _.Item1 == 4)
                    .ToList();
                Assert.That(seen, Is.EquivalentTo(new[] { (2, 3), (4, 3) }), "(id, startId) output by " + name);
            }
        }

        [Test]
        public void PendingEventIsNotDeliveredWhenTheContextEndedAndDidNotRestart(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT + "@name('s0') context Ctx select Id as id from CtxUEvent;",
                "s0")["s0"];

            Send(new CtxStartEvent { Id = 1 });
            SendPending(new CtxUEvent { Id = 2 }, new CtxEndEvent());
            Send(new CtxStartEvent { Id = 3 });
            Send(new CtxUEvent { Id = 4 });

            AssertNoExceptions();
            Assert.That(Ints(outputs, "id"), Is.EqualTo(new[] { 4 }), "ids output");
        }

        [Test]
        public void PendingStartingEventStartsOnePartitionAndIsDeliveredOnce(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            const string SELECT = "context Ctx select context.s.Id as startId, Id as id from CtxStartEvent;\n";
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT + "@name('s0') " + SELECT + "@name('s1') " + SELECT,
                "s0",
                "s1");

            Send(new CtxStartEvent { Id = 1 });
            SendPending(new CtxStartEvent { Id = 2 }, new CtxEndEvent());
            Send(new CtxStartEvent { Id = 3 });

            AssertNoExceptions();
            foreach (var name in new[] { "s0", "s1" }) {
                var seen = outputs[name]
                    .Select(_ => ((int) _.Get("id"), (int) _.Get("startId")))
                    .Where(_ => _.Item1 != 1)
                    .ToList();
                Assert.That(seen, Is.EqualTo(new[] { (2, 2), (3, 2) }), "(id, startId) output by " + name);
            }
        }

        [Test]
        public void PendingEventIsDeliveredHoweverTheContextEnds(
            [Values(Ending.AfterTimePeriod, Ending.Pattern, Ending.AtTime, Ending.Never)] Ending ending,
            [Values(false, true)] bool prioritized)
        {
            string end;
            switch (ending) {
                case Ending.AfterTimePeriod:
                    end = " end after 1 hour";
                    break;
                case Ending.Pattern:
                    end = " end pattern [CtxEndEvent]";
                    break;
                case Ending.AtTime:
                    end = " end (0, 0, *, *, *)";
                    break;
                default:
                    end = "";
                    break;
            }

            var outputs = Deploy(
                false,
                prioritized,
                "create context Ctx start CtxStartEvent" + end + ";\n" +
                "@name('s0') context Ctx select a.Id as id from pattern " + PairPattern("CtxUEvent") + ";",
                "s0")["s0"];

            Send(new CtxStartEvent { Id = 100 });
            SendPendingThenPairs(Kind.OtherType);

            AssertNoExceptions();
            Assert.That(Ints(outputs, "id"), Is.EquivalentTo(new[] { 1, 2, 3 }), "ids output");
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionThatStaysAlive(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT +
                "@name('s0') context Ctx select context.CtxOuter.m.Id as outerId, a.Id as id from pattern " +
                PairPattern(TypeFor(kind)) + ";",
                "s0")["s0"];

            StartNested();
            SendPendingThenPairs(kind);

            AssertNoExceptions();
            Assert.That(OuterAndId(outputs), Is.EquivalentTo(InBothOuter(1, 2, 3)), "(outerId, id) output");
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionAfterARestart(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT + NestedSelect(TypeFor(kind)),
                "s0")["s0"];

            Send(new CtxOuterEvent { Id = OUTER_ONE });
            Send(new CtxOuterEvent { Id = OUTER_TWO });
            Send(new CtxStartEvent { Id = 1 });
            SendPending(Make(kind, 2), new CtxEndEvent(), new CtxStartEvent { Id = 3 });
            Send(Make(kind, 4));

            AssertNoExceptions();
            Assert.That(
                OuterInnerAndId(outputs).Where(_ => _.Item3 == 2 || _.Item3 == 4).ToList(),
                Is.EquivalentTo(
                    new[] { (OUTER_ONE, 3, 2), (OUTER_TWO, 3, 2), (OUTER_ONE, 3, 4), (OUTER_TWO, 3, 4) }),
                "(outerId, startId, id) output");
        }

        [Test]
        public void PendingEventIsNotDeliveredInNestedPartitionsThatEnded(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT +
                "@name('s0') context Ctx select context.CtxOuter.m.Id as outerId, Id as id from CtxUEvent;",
                "s0")["s0"];

            StartNested();
            SendPending(new CtxUEvent { Id = 2 }, new CtxEndEvent());
            Send(new CtxStartEvent { Id = 3 });
            Send(new CtxUEvent { Id = 4 });

            AssertNoExceptions();
            Assert.That(OuterAndId(outputs), Is.EquivalentTo(InBothOuter(4)), "(outerId, id) output");
        }

        [Test]
        public void PendingStartingEventStartsOneNestedPartitionInEachOuterPartition(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT + NestedSelect("CtxStartEvent"),
                "s0")["s0"];

            Send(new CtxOuterEvent { Id = OUTER_ONE });
            Send(new CtxOuterEvent { Id = OUTER_TWO });
            Send(new CtxStartEvent { Id = 1 });
            SendPending(new CtxStartEvent { Id = 2 }, new CtxEndEvent());
            Send(new CtxStartEvent { Id = 3 });

            AssertNoExceptions();
            Assert.That(
                OuterInnerAndId(outputs).Where(_ => _.Item3 != 1).ToList(),
                Is.EquivalentTo(
                    new[] { (OUTER_ONE, 2, 2), (OUTER_TWO, 2, 2), (OUTER_ONE, 2, 3), (OUTER_TWO, 2, 3) }),
                "(outerId, startId, id) output");
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionWhenOnlyOneChanges(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind,
            [Values(OUTER_ONE, OUTER_TWO)] int changedOuter)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT + EitherPairSelect(TypeFor(kind)),
                "s0")["s0"];

            StartNested();
            SendPending(Make(kind, 1), new CtxVEvent { Id = 50, G = changedOuter });
            Send(Make(kind, 3));
            Send(new CtxZEvent { Id = 1 });
            Send(new CtxZEvent { Id = 3 });

            AssertNoExceptions();
            Assert.That(OuterAndId(outputs), Is.EquivalentTo(InBothOuter(1, 3)), "(outerId, id) output");
        }

        [Test]
        public void PendingEventIsDeliveredOnceInTheRemainingPartitionWhenAnOuterPartitionEnds(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Kind.OtherType, Kind.StartingType)] Kind kind,
            [Values(OUTER_ONE, OUTER_TWO)] int endedOuter)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT +
                "@name('s0') context Ctx select context.CtxOuter.m.Id as outerId, Id as id from " +
                TypeFor(kind) + ";",
                "s0")["s0"];

            StartNested();
            SendPending(Make(kind, 2), new CtxOuterEndEvent { Id = endedOuter });
            Send(Make(kind, 4));

            AssertNoExceptions();
            var remaining = endedOuter == OUTER_ONE ? OUTER_TWO : OUTER_ONE;
            Assert.That(
                OuterAndId(outputs).Where(_ => _.Item2 != 100).ToList(),
                Is.EquivalentTo(new[] { (remaining, 2), (remaining, 4) }),
                "(outerId, id) output");
        }

        [Test]
        public void PendingStartingEventIsDeliveredOnceInARunningAndInAStartingNestedPartition(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT + EitherPairSelect("CtxStartEvent"),
                "s0")["s0"];

            Send(new CtxOuterEvent { Id = OUTER_ONE });
            Send(new CtxStartEvent { Id = 100 });
            Send(new CtxOuterEvent { Id = OUTER_TWO });
            SendPending(new CtxStartEvent { Id = 1 }, new CtxVEvent { Id = 50, G = OUTER_ONE });
            Send(new CtxStartEvent { Id = 3 });
            Send(new CtxZEvent { Id = 1 });
            Send(new CtxZEvent { Id = 3 });

            AssertNoExceptions();
            Assert.That(OuterAndId(outputs), Is.EquivalentTo(InBothOuter(1, 3)), "(outerId, id) output");
        }

        [Test]
        public void PendingEventIsDeliveredWhenNestedInAPartitionedContext(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                "create context Ctx " +
                "context CtxOuter partition by Key from CtxStartEvent, Key from CtxEndEvent, " +
                "Key from CtxUEvent, Key from CtxZEvent, " +
                "context CtxInner start CtxStartEvent end CtxEndEvent;\n" +
                "@name('s0') context Ctx select a.Id as id from pattern " + PairPattern("CtxUEvent") + ";",
                "s0")["s0"];

            Send(new CtxStartEvent { Id = 100, Key = KEY_ONE });
            Send(new CtxStartEvent { Id = 200, Key = KEY_TWO });
            SendPendingThenPairs(Kind.OtherType);

            AssertNoExceptions();
            Assert.That(Ints(outputs, "id"), Is.EquivalentTo(new[] { 1, 2, 3 }), "ids output");
        }

        [Test]
        public void PendingEventIsDeliveredAfterARestartOnlyToTheStatementItWasPendingFor(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT +
                "@name('all') context Ctx select context.s.Id as startId, Seq as seq from CtxUEvent;\n" +
                "@name('own') context Ctx select context.s.Id as startId, Seq as seq " +
                "from CtxUEvent(Id=context.s.Id);\n",
                "all",
                "own");

            Send(new CtxStartEvent { Id = 1 });
            SendPending(new CtxUEvent { Id = 2, Seq = 1 }, new CtxEndEvent(), new CtxStartEvent { Id = 2 });
            Send(new CtxUEvent { Id = 2, Seq = 2 });

            AssertNoExceptions();
            Assert.That(
                outputs["all"].Select(_ => ((int) _.Get("seq"), (int) _.Get("startId"))).ToList(),
                Is.EquivalentTo(new[] { (1, 2), (2, 2) }),
                "(seq, startId) output by the statement the event was pending for");
            Assert.That(
                outputs["own"].Select(_ => ((int) _.Get("seq"), (int) _.Get("startId"))).ToList(),
                Is.EquivalentTo(new[] { (2, 2) }),
                "(seq, startId) output by the statement the event was not pending for");
        }

        [Test]
        public void PendingEventIsDeliveredAfterARestartOnlyInTheNestedPartitionItWasPendingIn(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var outputs = Deploy(
                inStage,
                prioritized,
                NESTED_CONTEXT + NestedSelect("CtxUEvent"),
                "s0")["s0"];

            Send(new CtxOuterEvent { Id = OUTER_ONE });
            Send(new CtxStartEvent { Id = 100 });
            Send(new CtxOuterEvent { Id = OUTER_TWO });
            SendPending(new CtxUEvent { Id = 1 }, new CtxEndEvent(), new CtxStartEvent { Id = 200 });
            Send(new CtxUEvent { Id = 3 });

            AssertNoExceptions();
            Assert.That(
                OuterInnerAndId(outputs),
                Is.EquivalentTo(new[] { (OUTER_ONE, 200, 1), (OUTER_ONE, 200, 3), (OUTER_TWO, 200, 3) }),
                "(outerId, startId, id) output");
        }

        [Test]
        public void PendingEndingEventIsDeliveredOnceInTheNextPartitionWhenTheContextRestarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            const string SELECT = "context Ctx select context.s.Id as startId, Id as id from CtxEndEvent;\n";
            var outputs = Deploy(
                inStage,
                prioritized,
                SIMPLE_CONTEXT + "@name('s0') " + SELECT + "@name('s1') " + SELECT,
                "s0",
                "s1");

            Send(new CtxStartEvent { Id = 1 });
            SendPending(new CtxEndEvent { Id = 2 }, new CtxEndEvent { Id = 3 }, new CtxStartEvent { Id = 4 });

            AssertNoExceptions();
            foreach (var name in new[] { "s0", "s1" }) {
                var seen = outputs[name]
                    .Select(_ => ((int) _.Get("id"), (int) _.Get("startId")))
                    .Where(_ => _.Item1 == 2)
                    .ToList();
                Assert.That(seen, Is.EqualTo(new[] { (2, 4) }), "(id, startId) output by " + name);
            }
        }

        private static string TypeFor(Kind kind)
        {
            return kind == Kind.OtherType ? "CtxUEvent" : "CtxStartEvent";
        }

        private static CtxEvent Make(
            Kind kind,
            int id)
        {
            return kind == Kind.OtherType ? new CtxUEvent { Id = id } : (CtxEvent) new CtxStartEvent { Id = id };
        }

        private static string PairPattern(string type)
        {
            return "[every a=" + type + " -> b=CtxZEvent(Id=a.Id)]";
        }

        private static string NestedSelect(string type)
        {
            return "@name('s0') context Ctx select context.CtxOuter.m.Id as outerId, " +
                   "context.CtxInner.s.Id as startId, Id as id from " + type + ";";
        }

        private static string EitherPairSelect(string type)
        {
            return "@name('s0') context Ctx select context.CtxOuter.m.Id as outerId, coalesce(a.Id, c.Id) as id " +
                   "from pattern [(every a=" + type + " -> b=CtxZEvent(Id=a.Id)) or " +
                   "(every c=CtxVEvent(G=context.CtxOuter.m.Id) -> d=CtxWEvent(Id=c.Id))];";
        }

        /// <summary>Two outer partitions, with the inner context started in both by one event of id 100.</summary>
        private void StartNested()
        {
            Send(new CtxOuterEvent { Id = OUTER_ONE });
            Send(new CtxOuterEvent { Id = OUTER_TWO });
            Send(new CtxStartEvent { Id = 100 });
        }

        /// <summary>
        /// Event 1 is pending while event 2 adds a filter; then event 3, then the second half of each pair.
        /// All events carry the first key.
        /// </summary>
        private void SendPendingThenPairs(Kind kind)
        {
            CtxEvent Keyed(int id)
            {
                var theEvent = Make(kind, id);
                theEvent.Key = KEY_ONE;
                return theEvent;
            }

            SendPending(Keyed(1), Keyed(2));
            Send(Keyed(3));
            for (var id = 1; id <= 3; id++) {
                Send(new CtxZEvent { Id = id, Key = KEY_ONE });
            }
        }

        private IDictionary<string, ConcurrentQueue<EventBean>> Deploy(
            bool inStage,
            bool prioritized,
            string epl,
            params string[] statementNames)
        {
            var configuration = new Configuration();
            var types = new[] {
                typeof(CtxStartEvent), typeof(CtxEndEvent), typeof(CtxUEvent), typeof(CtxVEvent),
                typeof(CtxWEvent), typeof(CtxZEvent), typeof(CtxOuterEvent), typeof(CtxOuterEndEvent)
            };
            foreach (var type in types) {
                configuration.Common.AddEventType(type);
            }

            // the test sets the clock itself, so that no context ends on time
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportPendingExceptionHandlerFactory));

            var lockManager =
                (DefaultReaderWriterLockManager) configuration.Container.Resolve<IReaderWriterLockManager>();
            var hold = _hold;
            lockManager.RegisterCategoryLock(
                typeof(FilterServiceLockCoarse).FullName,
                timeout => new HoldingReaderWriterLock(timeout, hold));

            _runtime = EPRuntimeProvider.GetRuntime("context-start-delivery-" + Guid.NewGuid(), configuration);
            _runtime.EventService.AdvanceTime(
                new DateTimeOffset(2002, 5, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());

            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);

            var outputs = new Dictionary<string, ConcurrentQueue<EventBean>>();
            foreach (var name in statementNames) {
                var received = new ConcurrentQueue<EventBean>();
                outputs[name] = received;
                deployment.Statements
                    .Single(_ => _.Name == name)
                    .AddListener(
                        new DelegateUpdateListener(
                            (
                                sender,
                                args) => {
                                foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                                    received.Enqueue(bean);
                                }
                            }));
            }

            if (inStage) {
                var stage = _runtime.StageService.GetStage("delivery");
                stage.Stage(new List<string> { deployment.DeploymentId });
                _events = stage.EventService;
            }
            else {
                _events = _runtime.EventService;
            }

            return outputs;
        }

        private void Send(CtxEvent theEvent)
        {
            _events.SendEventBean(theEvent, theEvent.GetType().Name);
        }

        /// <summary>
        /// Sends the event and, after it was matched against the filters and before any statement processed it,
        /// sends the other events from a second thread.
        /// </summary>
        private void SendPending(
            CtxEvent pending,
            params CtxEvent[] changes)
        {
            Exception sendFailure = null;
            Exception changeFailure = null;
            var held = false;
            var changesDone = false;

            var sender = new Thread(
                () => {
                    try {
                        _hold.Arm(
                            () => {
                                held = true;
                                var changer = new Thread(
                                    () => {
                                        try {
                                            foreach (var change in changes) {
                                                Send(change);
                                            }
                                        }
                                        catch (Exception ex) {
                                            changeFailure = ex;
                                        }
                                    }) { IsBackground = true };
                                changer.Start();
                                changesDone = changer.Join(Generous);
                            });
                        Send(pending);
                    }
                    catch (Exception ex) {
                        sendFailure = ex;
                    }
                }) { IsBackground = true };
            sender.Start();

            Assert.That(sender.Join(Generous + Generous), Is.True, "the held send did not complete");
            Assert.That(sendFailure, Is.Null, "the held send threw");
            Assert.That(held, Is.True, "the event was not held after it was matched");
            Assert.That(changesDone, Is.True, "the sends made while the event was held did not complete");
            Assert.That(changeFailure, Is.Null, "a send made while the event was held threw");
        }

        private static void AssertNoExceptions()
        {
            Assert.That(
                SupportPendingExceptionHandlerFactory.Handled,
                Is.Empty,
                "exceptions given to the exception handler");
        }

        private static List<int> Ints(
            IEnumerable<EventBean> outputs,
            string property)
        {
            return outputs.Select(_ => (int) _.Get(property)).ToList();
        }

        private static List<(int, int)> OuterAndId(IEnumerable<EventBean> outputs)
        {
            return outputs.Select(_ => ((int) _.Get("outerId"), (int) _.Get("id"))).ToList();
        }

        private static List<(int, int, int)> OuterInnerAndId(IEnumerable<EventBean> outputs)
        {
            return outputs
                .Select(_ => ((int) _.Get("outerId"), (int) _.Get("startId"), (int) _.Get("id")))
                .ToList();
        }

        private static List<(int, int)> InBothOuter(params int[] ids)
        {
            return ids.SelectMany(id => new[] { (OUTER_ONE, id), (OUTER_TWO, id) }).ToList();
        }

        /// <summary>
        /// Runs an action once, on the thread that armed it, when that thread next releases a read lock.
        /// </summary>
        private sealed class FilterReadHold
        {
            private Thread _thread;
            private Action _action;

            public void Arm(Action action)
            {
                _action = action;
                Volatile.Write(ref _thread, Thread.CurrentThread);
            }

            public void ReadReleased()
            {
                if (Volatile.Read(ref _thread) != Thread.CurrentThread) {
                    return;
                }

                Volatile.Write(ref _thread, null);
                _action();
            }
        }

        private sealed class HoldingReaderWriterLock : IReaderWriterLock,
            IReaderWriterLockCommon
        {
            private readonly SlimReaderWriterLock _inner;
            private readonly FilterReadHold _hold;

            public HoldingReaderWriterLock(
                int timeout,
                FilterReadHold hold)
            {
                _inner = new SlimReaderWriterLock(timeout);
                _hold = hold;
                ReadLock = new CommonReadLock(this, timeout);
                WriteLock = new CommonWriteLock(this, timeout);
            }

            public ILockable ReadLock { get; }

            public ILockable WriteLock { get; }

            public IDisposable AcquireReadLock() => ReadLock.Acquire();

            public IDisposable AcquireWriteLock() => _inner.AcquireWriteLock();

            public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration) =>
                _inner.AcquireWriteLock(lockWaitDuration);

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
                _hold.ReadReleased();
            }

            public void ReleaseWriterLock() => _inner.ReleaseWriterLock();
        }
    }

    public class SupportPendingExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public static ConcurrentQueue<Exception> Handled { get; set; } = new ConcurrentQueue<Exception>();

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => Handled.Enqueue(args.Context.Exception);
        }
    }

    public abstract class CtxEvent
    {
        public int Id { get; set; }
        public string Key { get; set; }
    }

    public class CtxStartEvent : CtxEvent
    {
    }

    public class CtxEndEvent : CtxEvent
    {
    }

    public class CtxUEvent : CtxEvent
    {
        public int Seq { get; set; }
    }

    public class CtxVEvent : CtxEvent
    {
        public int G { get; set; }
    }

    public class CtxWEvent : CtxEvent
    {
    }

    public class CtxZEvent : CtxEvent
    {
    }

    public class CtxOuterEvent : CtxEvent
    {
    }

    public class CtxOuterEndEvent : CtxEvent
    {
    }
} // end of namespace
