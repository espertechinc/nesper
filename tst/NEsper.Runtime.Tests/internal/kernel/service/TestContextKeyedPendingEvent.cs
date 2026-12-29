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
using com.espertech.esper.common.client.context;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.client.util;
using com.espertech.esper.runtime.@internal.filtersvcimpl;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Events that are pending while the filters of a statement change, in contexts that are partitioned by key
    /// and terminated, or initiated by distinct events.
    /// <para />
    /// An event is "pending" once it has been matched against the filters and before a statement has processed it.
    /// The test holds the sending thread where it releases the filter service's read lock, and lets another
    /// thread send the events that change the filters, so the order does not depend on timing.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextKeyedPendingEvent
    {
        public enum Form
        {
            Plain,
            Initiated,
            OneItem,
            Distinct
        }

        public enum Ending
        {
            ByEvent,
            AfterTime,
            ByPattern,
            None
        }

        private const string M = "PendingM";
        private const string X = "PendingX";
        private const string U = "PendingU";
        private const string B = "PendingB";
        private const string Z = "PendingZ";
        private const string V = "PendingV";
        private const string W = "PendingW";
        private const string NO_KEY = "PendingNoKey";

        private const int ALL = -1;

        private readonly List<Harness> _harnesses = new List<Harness>();

        [SetUp]
        public void SetUp()
        {
            SupportKeyedPendingExceptionHandlerFactory.Reset();
            SupportKeyedPendingFunction.Next = null;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var harness in _harnesses) {
                harness.Destroy();
            }

            _harnesses.Clear();
        }

        // ------------------------------------------------------------------------------------------------------------
        // contexts that stand alone
        // ------------------------------------------------------------------------------------------------------------

        private static IEnumerable<TestCaseData> StaysAliveCases()
        {
            return Modes(
                false,
                Args(Form.Plain, U),
                Args(Form.Initiated, U),
                Args(Form.Initiated, M),
                Args(Form.Distinct, U),
                Args(Form.Distinct, M),
                Args(Form.Distinct, NO_KEY));
        }

        [TestCaseSource(nameof(StaysAliveCases))]
        public void PendingEventIsDeliveredWhenItsPartitionStaysAlive(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(form, new[] { type, Z })),
                "context Ctx select a.Id as id from pattern [every a=" + type + " -> b=PendingZ(Id=a.Id)]");
            harness.StartPartition(form, type, "a", 100);

            RunPatternSteps(harness, type);

            AssertRows(harness, "s0", new[] { "id" }, "1", "2", "3");
        }

        private static IEnumerable<TestCaseData> EndingCases()
        {
            return new[] {
                new TestCaseData(Form.Plain, Ending.AfterTime),
                new TestCaseData(Form.Plain, Ending.ByPattern),
                new TestCaseData(Form.Initiated, Ending.AfterTime),
                new TestCaseData(Form.Initiated, Ending.ByPattern),
                new TestCaseData(Form.Distinct, Ending.AfterTime),
                new TestCaseData(Form.Distinct, Ending.ByPattern),
                new TestCaseData(Form.Distinct, Ending.None)
            };
        }

        [TestCaseSource(nameof(EndingCases))]
        public void PendingEventIsDeliveredHoweverThePartitionEnds(
            Form form,
            Ending ending)
        {
            var harness = Deploy(
                false,
                false,
                Context(Alone(form, new[] { U, Z }, ending)),
                "context Ctx select a.Id as id from pattern [every a=PendingU -> b=PendingZ(Id=a.Id)]");
            harness.StartPartition(form, U, "a", 100);

            RunPatternSteps(harness, U);

            AssertRows(harness, "s0", new[] { "id" }, "1", "2", "3");
        }

        private static IEnumerable<TestCaseData> DistinctPartitionsCases()
        {
            return Modes(
                false,
                (from type in new[] { U, M }
                    from change in new[] { 0, 1, ALL }
                    select Args(type, change)).ToArray());
        }

        [TestCaseSource(nameof(DistinctPartitionsCases))]
        public void PendingEventIsDeliveredOnceInEachDistinctPartitionThatStaysAlive(
            string type,
            int change,
            bool inStage,
            bool prioritized)
        {
            var harness = DeployDistinctPatterns(inStage, prioritized, type);

            harness.SendPending(Make(type, "a", 1), () => SendChanges(harness, change));
            harness.Send(Make(type, "a", 3));
            harness.Send(Make(Z, "a", 1));
            harness.Send(Make(Z, "a", 3));

            AssertRows(harness, "s0", new[] { "id", "startId" }, "1/100", "1/200", "3/100", "3/200");
        }

        private static IEnumerable<TestCaseData> AnotherPartitionCases()
        {
            return Modes(false, Args(0), Args(1), Args(ALL));
        }

        [TestCaseSource(nameof(AnotherPartitionCases))]
        public void PendingEventThatStartsAnotherDistinctPartitionIsDeliveredOnceInEach(
            int change,
            bool inStage,
            bool prioritized)
        {
            var harness = DeployDistinctPatterns(inStage, prioritized, M);

            harness.SendPending(Make(M, "c", 1), () => SendChanges(harness, change));
            harness.Send(Make(Z, "a", 1));

            AssertRows(harness, "s0", new[] { "id", "startId" }, "1/100", "1/200", "1/1");
        }

        private static IEnumerable<TestCaseData> NextPartitionCases()
        {
            return Modes(
                false,
                Args(Form.Plain, X, false),
                Args(Form.Initiated, X, false),
                Args(Form.Initiated, M, false),
                Args(Form.OneItem, M, false),
                Args(Form.Distinct, X, false),
                Args(Form.Distinct, M, false),
                Args(Form.Distinct, M, true));
        }

        [TestCaseSource(nameof(NextPartitionCases))]
        public void PendingEventIsDeliveredOnceInTheNextPartitionOfItsKey(
            Form form,
            string type,
            bool withCondition,
            bool inStage,
            bool prioritized)
        {
            var from = withCondition ? type + "(Id>0)" : type;
            var select = "context Ctx select Id as id, count(*) as cnt" +
                         (form == Form.Plain ? "" : ", context.m.Id as startId") +
                         " from " + from;
            var types = form == Form.Plain ? new[] { type, V } : new[] { type };
            var harness = Deploy(inStage, prioritized, Context(Alone(form, types)), select, select);
            harness.StartPartition(form, type, "a", 100);

            harness.SendPending(
                Make(type, "a", 1),
                () => {
                    harness.Send(Make(B, "a", 50));
                    harness.Send(Make(form == Form.Plain ? V : M, "a", 300));
                });
            harness.Send(Make(type, "a", 3));

            var columns = new[] { "id", form == Form.Plain ? "cnt" : "startId" };
            var expected = form == Form.Plain ? new[] { "1/1", "3/2" } : new[] { "1/300", "3/300" };
            using (Assert.EnterMultipleScope()) {
                foreach (var statement in new[] { "s0", "s1" }) {
                    Assert.That(
                        harness.RowsFor(statement, new[] { "1", "3" }, columns),
                        Is.EquivalentTo(expected),
                        "outputs of " + statement);
                }

                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> EndedKeyCases()
        {
            return Modes(
                false,
                Args(Form.Initiated, false, "a"),
                Args(Form.Distinct, false, "a"),
                Args(Form.Distinct, true, "a"),
                Args(Form.Distinct, true, "b"));
        }

        [TestCaseSource(nameof(EndedKeyCases))]
        public void PendingEventIsNotDeliveredForAKeyWhosePartitionEnded(
            Form form,
            bool second,
            string ended,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(form, new[] { X })),
                "context Ctx select Id as id, context.m.Id as startId from PendingX");
            harness.Send(Make(M, "a", 100));
            if (second) {
                harness.Send(Make(M, "b", 200));
            }

            harness.Clear();
            harness.SendPending(Make(X, "a", 1), () => harness.Send(Make(B, ended, 50)));
            harness.Send(Make(M, ended, 300));
            harness.Send(Make(X, "a", 2));

            var expected = new List<string> { "2/300" };
            if (second) {
                var survivor = ended == "a" ? "200" : "100";
                expected.Add("1/" + survivor);
                expected.Add("2/" + survivor);
            }

            AssertRows(harness, "s0", new[] { "id", "startId" }, expected.ToArray());
        }

        private static IEnumerable<TestCaseData> StartingEventCases()
        {
            return Modes(
                false,
                Args(Form.Plain, X),
                Args(Form.Initiated, M),
                Args(Form.OneItem, M),
                Args(Form.Distinct, M));
        }

        [TestCaseSource(nameof(StartingEventCases))]
        public void PendingStartingEventStartsOnePartitionAndIsDeliveredOnce(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var select = "context Ctx select Id as id, count(*) as cnt" +
                         (form == Form.Plain ? "" : ", context.m.Id as startId") +
                         " from " + type;
            var types = form == Form.Plain ? new[] { type } : new string[0];
            var harness = Deploy(inStage, prioritized, Context(Alone(form, types)), select, select);
            harness.StartPartition(form, type, "a", 100);
            harness.Clear();

            harness.SendPending(Make(type, "a", 1), () => harness.Send(Make(B, "a", 50)));
            harness.Send(Make(type, "a", 3));

            var columns = form == Form.Plain ? new[] { "id", "cnt" } : new[] { "id", "cnt", "startId" };
            var expected = form == Form.Plain ? new[] { "1/1", "3/2" } : new[] { "1/1/1", "3/2/1" };
            using (Assert.EnterMultipleScope()) {
                Assert.That(harness.Rows("s0", columns), Is.EquivalentTo(expected), "outputs of s0");
                Assert.That(harness.Rows("s1", columns), Is.EquivalentTo(expected), "outputs of s1");
                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> FourModes()
        {
            return Modes(false, Args());
        }

        [TestCaseSource(nameof(FourModes))]
        public void EventThatEndsADistinctPartitionGivesNoException(
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(Form.Distinct, new string[0])),
                "context Ctx select Id as id from PendingB",
                "context Ctx select Id as id from PendingM");
            harness.Send(Make(M, "a", 100));
            harness.Clear();

            harness.Send(Make(B, "a", 1));
            harness.Send(Make(M, "a", 2));

            AssertRows(harness, "s1", new[] { "id" }, "2");
        }

        private static IEnumerable<TestCaseData> OneItemEndingCases()
        {
            return Modes(false, Args(Ending.ByEvent), Args(Ending.AfterTime), Args(Ending.ByPattern));
        }

        [TestCaseSource(nameof(OneItemEndingCases))]
        public void PendingEventIsDeliveredWhenOnlyTheStartingTypeHasAPartitionKey(
            Ending ending,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(Form.OneItem, new string[0], ending)),
                "context Ctx select a.Id as id from pattern [every a=PendingM(P=1) -> b=PendingM(P=2, Id=a.Id)]");
            harness.Send(Make(M, "a", 100));
            harness.Clear();

            harness.SendPending(MakeM("a", 1, 1), () => harness.Send(MakeM("a", 2, 1)));
            harness.Send(MakeM("a", 3, 1));
            for (var id = 1; id <= 3; id++) {
                harness.Send(MakeM("a", id, 2));
            }

            AssertRows(harness, "s0", new[] { "id" }, "1", "2", "3");
        }

        private static IEnumerable<TestCaseData> StatementItWasPendingForCases()
        {
            return Modes(false, Args(Form.Distinct), Args(Form.Initiated));
        }

        [TestCaseSource(nameof(StatementItWasPendingForCases))]
        public void PendingEventIsDeliveredAfterARestartOnlyToTheStatementItWasPendingFor(
            Form form,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(form, new[] { X })),
                "context Ctx select Seq as seq, context.m.Id as startId from PendingX",
                "context Ctx select Seq as seq, context.m.Id as startId from PendingX(Id=context.m.Id)");
            harness.Send(Make(M, "a", 1));
            harness.Clear();

            harness.SendPending(
                new PendingX { K = "a", Id = 2, Seq = 1 },
                () => {
                    harness.Send(Make(B, "a", 50));
                    harness.Send(Make(M, "a", 2));
                });
            harness.Send(new PendingX { K = "a", Id = 2, Seq = 2 });

            var columns = new[] { "seq", "startId" };
            using (Assert.EnterMultipleScope()) {
                Assert.That(harness.Rows("s0", columns), Is.EquivalentTo(new[] { "1/2", "2/2" }), "outputs of s0");
                Assert.That(harness.Rows("s1", columns), Is.EquivalentTo(new[] { "2/2" }), "outputs of s1");
                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> RestartedAndRunningCases()
        {
            return Modes(
                false,
                Args(X, "a"),
                Args(X, "b"),
                Args(M, "a"),
                Args(M, "b"));
        }

        [TestCaseSource(nameof(RestartedAndRunningCases))]
        public void PendingEventIsDeliveredOnceInTheRestartedAndInTheRunningDistinctPartition(
            string type,
            string restarted,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(Form.Distinct, new[] { type })),
                "context Ctx select Id as id, context.m.Id as startId from " + type);
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            harness.Clear();

            harness.SendPending(
                Make(type, restarted, 1),
                () => {
                    harness.Send(Make(B, restarted, 50));
                    harness.Send(Make(M, restarted, 300));
                });
            harness.Send(Make(type, restarted, 3));

            var running = restarted == "a" ? "200" : "100";
            using (Assert.EnterMultipleScope()) {
                Assert.That(
                    harness.RowsFor("s0", new[] { "1", "3" }, "id", "startId"),
                    Is.EquivalentTo(new[] { "1/300", "1/" + running, "3/300", "3/" + running }),
                    "outputs of s0");
                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> DropCases()
        {
            return new[] { new TestCaseData(false), new TestCaseData(true) };
        }

        [TestCaseSource(nameof(DropCases))]
        public void PendingEventOfADropStatementIsDeliveredInTheNextMatchedPartition(bool inStage)
        {
            var harness = Deploy(
                inStage,
                true,
                Context(Alone(Form.Distinct, new[] { X })),
                "@Drop context Ctx select Id as id, context.m.Id as startId from PendingX");
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            harness.Clear();

            harness.SendPending(Make(X, "a", 1), () => harness.Send(Make(B, "a", 50)));

            AssertRows(harness, "s0", new[] { "id", "startId" }, "1/200");
        }

        [TestCaseSource(nameof(FourModes))]
        public void PendingEventIsDeliveredOnceInEachPartitionWhenOneHasJustStarted(
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(Form.Distinct, new[] { X })),
                true,
                DistinctPattern(X));
            harness.Send(Make(M, "a", 100));
            harness.Clear();

            // the event is sent from another thread while the partition of key b is being announced
            var announced = false;
            Exception failure = null;
            harness.OnNextAllocation(
                () => {
                    announced = true;
                    failure = Harness.RunOnOtherThread(
                        () => harness.SendPending(Make(X, "a", 1), () => SendChanges(harness, 1)));
                });
            harness.Send(Make(M, "b", 200));
            Assert.That(announced, Is.True, "the new partition was not announced");
            Assert.That(failure, Is.Null, "the send made while the partition was announced");

            harness.Send(Make(Z, "a", 1));

            AssertRows(harness, "s0", new[] { "id", "startId" }, "1/100", "1/200");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingEventIsDeliveredOnceInEachPartitionOfAStatementAddedLate(bool prioritized)
        {
            // a context starts partitions only once a statement uses it; this one gets no event and keeps its filters
            var harness = Deploy(
                false,
                prioritized,
                "@public " + Context(Alone(Form.Distinct, new[] { X })) + ";\n" +
                "@name('first') context Ctx select Id as id from PendingNoKey");
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            Assert.That(harness.PartitionCount(), Is.EqualTo(2), "partitions running before the late statement");
            harness.DeployLater("@name('s0') " + DistinctPattern(X) + ";\n");

            harness.SendPending(Make(X, "a", 1), () => SendChanges(harness, 1));
            harness.Send(Make(Z, "a", 1));

            AssertRows(harness, "s0", new[] { "id", "startId" }, "1/100", "1/200");
        }

        // ------------------------------------------------------------------------------------------------------------
        // nested contexts, the context form inside
        // ------------------------------------------------------------------------------------------------------------

        private static object[][] NestedPatternForms()
        {
            return new[] {
                Args(Form.Plain, U),
                Args(Form.Initiated, U),
                Args(Form.Initiated, M),
                Args(Form.Distinct, U),
                Args(Form.Distinct, M)
            };
        }

        private static IEnumerable<TestCaseData> NestedStaysAliveCases()
        {
            return Modes(true, NestedPatternForms());
        }

        [TestCaseSource(nameof(NestedStaysAliveCases))]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionThatStaysAlive(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { type, Z }))),
                "context Ctx select a.Id as id, context.OuterCtx.n.Id as outerId " +
                "from pattern [every a=" + type + " -> b=PendingZ(Id=a.Id)]");
            harness.StartOuter(1, 2);
            harness.StartPartition(form, type, "a", 100);

            RunPatternSteps(harness, type);

            AssertRows(harness, "s0", new[] { "id", "outerId" }, "1/1", "1/2", "2/1", "2/2", "3/1", "3/2");
        }

        private static IEnumerable<TestCaseData> NestedOneChangesCases()
        {
            return Modes(
                true,
                (from form in NestedPatternForms()
                    from change in new[] { 1, 2 }
                    select Args(form[0], form[1], change)).ToArray());
        }

        [TestCaseSource(nameof(NestedOneChangesCases))]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionWhenOnlyOneChanges(
            Form form,
            string type,
            int change,
            bool inStage,
            bool prioritized)
        {
            var harness = DeployNestedPattern(inStage, prioritized, form, type);
            harness.StartOuter(1, 2);
            harness.StartPartition(form, type, "a", 100);
            harness.Clear();

            RunNestedChangeSteps(harness, type, change);

            AssertRows(harness, "s0", new[] { "id", "outerId" }, "1/1", "1/2", "3/1", "3/2");
        }

        private static IEnumerable<TestCaseData> NestedNextPartitionCases()
        {
            return Modes(
                true,
                Args(Form.Plain, X),
                Args(Form.Initiated, X),
                Args(Form.Initiated, M),
                Args(Form.OneItem, M),
                Args(Form.Distinct, X),
                Args(Form.Distinct, M));
        }

        [TestCaseSource(nameof(NestedNextPartitionCases))]
        public void PendingEventIsDeliveredOnceInEachNestedPartitionAfterARestart(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var select = "context Ctx select Id as id, count(*) as cnt, context.OuterCtx.n.Id as outerId" +
                         (form == Form.Plain ? "" : ", context.InnerCtx.m.Id as startId") +
                         " from " + type;
            var types = form == Form.Plain ? new[] { type, V } : new[] { type };
            var harness = Deploy(inStage, prioritized, Context(Nested(Alone(form, types))), select);
            harness.StartOuter(1, 2);
            harness.StartPartition(form, type, "a", 100);
            harness.Clear();

            harness.SendPending(
                Make(type, "a", 1),
                () => {
                    harness.Send(Make(B, "a", 50));
                    harness.Send(Make(form == Form.Plain ? V : M, "a", 300));
                });
            harness.Send(Make(type, "a", 3));

            var columns = new[] { "id", "outerId", form == Form.Plain ? "cnt" : "startId" };
            var expected = form == Form.Plain
                ? new[] { "1/1/1", "1/2/1", "3/1/2", "3/2/2" }
                : new[] { "1/1/300", "1/2/300", "3/1/300", "3/2/300" };
            using (Assert.EnterMultipleScope()) {
                Assert.That(
                    harness.RowsFor("s0", new[] { "1", "3" }, columns),
                    Is.EquivalentTo(expected),
                    "outputs of s0");
                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> NestedEndedCases()
        {
            return Modes(true, Args(Form.Initiated), Args(Form.Distinct));
        }

        [TestCaseSource(nameof(NestedEndedCases))]
        public void PendingEventIsNotDeliveredInNestedPartitionsThatEnded(
            Form form,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { X }))),
                "context Ctx select Id as id, context.OuterCtx.n.Id as outerId from PendingX");
            harness.StartOuter(1, 2);
            harness.Send(Make(M, "a", 100));
            harness.Clear();

            harness.SendPending(Make(X, "a", 1), () => harness.Send(Make(B, "a", 50)));
            harness.Send(Make(M, "a", 300));
            harness.Send(Make(X, "a", 3));

            AssertRows(harness, "s0", new[] { "id", "outerId" }, "3/1", "3/2");
        }

        private static IEnumerable<TestCaseData> NestedStartingEventCases()
        {
            return Modes(true, Args(Form.Plain, X), Args(Form.Initiated, M), Args(Form.Distinct, M));
        }

        [TestCaseSource(nameof(NestedStartingEventCases))]
        public void PendingStartingEventStartsOneNestedPartitionInEachOuterPartition(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { type }))),
                "context Ctx select Id as id, count(*) as cnt, context.OuterCtx.n.Id as outerId from " + type);
            harness.StartOuter(1, 2);
            harness.StartPartition(form, type, "a", 100);
            harness.Clear();

            harness.SendPending(Make(type, "a", 1), () => harness.Send(Make(B, "a", 50)));
            harness.Send(Make(type, "a", 3));

            AssertRows(harness, "s0", new[] { "id", "cnt", "outerId" }, "1/1/1", "1/1/2", "3/2/1", "3/2/2");
        }

        private static IEnumerable<TestCaseData> OuterEndsCases()
        {
            return Modes(
                true,
                (from form in new[] {
                        Args(Form.Plain, X),
                        Args(Form.Initiated, X),
                        Args(Form.Initiated, M),
                        Args(Form.Distinct, X),
                        Args(Form.Distinct, M)
                    }
                    from ended in new[] { 1, 2 }
                    select Args(form[0], form[1], ended)).ToArray());
        }

        [TestCaseSource(nameof(OuterEndsCases))]
        public void PendingEventIsDeliveredOnceInTheRemainingPartitionWhenAnOuterPartitionEnds(
            Form form,
            string type,
            int ended,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { type }))),
                "context Ctx select Id as id, context.OuterCtx.n.Id as outerId from " + type);
            harness.StartOuter(1, 2);
            harness.StartPartition(form, type, "a", 100);
            harness.Clear();

            harness.SendPending(Make(type, "a", 1), () => harness.Send(new PendingQ { Id = ended }));
            harness.Send(Make(type, "a", 3));

            var remaining = ended == 1 ? "2" : "1";
            using (Assert.EnterMultipleScope()) {
                Assert.That(
                    harness.RowsFor("s0", new[] { "1", "3" }, "id", "outerId"),
                    Is.EquivalentTo(new[] { "1/" + remaining, "3/" + remaining }),
                    "outputs of s0");
                AssertNoException();
            }
        }

        private static IEnumerable<TestCaseData> RunningAndStartingCases()
        {
            return Modes(true, Args(Form.Plain, X), Args(Form.Initiated, M), Args(Form.Distinct, M));
        }

        [TestCaseSource(nameof(RunningAndStartingCases))]
        public void PendingStartingEventIsDeliveredOnceInARunningAndInAStartingNestedPartition(
            Form form,
            string type,
            bool inStage,
            bool prioritized)
        {
            var harness = DeployNestedPattern(inStage, prioritized, form, type);
            harness.StartOuter(1);
            harness.StartPartition(form, type, "a", 100);
            harness.StartOuter(2);
            harness.Clear();

            RunNestedChangeSteps(harness, type, 1);

            AssertRows(harness, "s0", new[] { "id", "outerId" }, "1/1", "1/2", "3/1", "3/2");
        }

        private static IEnumerable<TestCaseData> SeveralNestedCases()
        {
            return Modes(
                true,
                (from type in new[] { U, M }
                    from change in new[] { 0, 1, 2, 3, ALL }
                    select Args(type, change)).ToArray());
        }

        [TestCaseSource(nameof(SeveralNestedCases))]
        public void PendingEventIsDeliveredOnceInEachOfSeveralNestedDistinctPartitions(
            string type,
            int change,
            bool inStage,
            bool prioritized)
        {
            var harness = DeploySeveralNested(inStage, prioritized, type);

            harness.SendPending(Make(type, "a", 1), () => SendNestedChanges(harness, change));
            harness.Send(Make(type, "a", 3));
            harness.Send(Make(Z, "a", 1));
            harness.Send(Make(Z, "a", 3));

            AssertRows(
                harness,
                "s0",
                new[] { "id", "outerId", "innerKey" },
                "1/1/a",
                "1/1/b",
                "1/2/a",
                "1/2/b",
                "3/1/a",
                "3/1/b",
                "3/2/a",
                "3/2/b");
        }

        private static IEnumerable<TestCaseData> AnotherNestedCases()
        {
            return Modes(true, Args(0), Args(1), Args(2), Args(3), Args(ALL));
        }

        [TestCaseSource(nameof(AnotherNestedCases))]
        public void PendingEventThatStartsAnotherNestedDistinctPartitionIsDeliveredOnceInEach(
            int change,
            bool inStage,
            bool prioritized)
        {
            var harness = DeploySeveralNested(inStage, prioritized, M);

            harness.SendPending(Make(M, "c", 1), () => SendNestedChanges(harness, change));
            harness.Send(Make(Z, "a", 1));

            AssertRows(
                harness,
                "s0",
                new[] { "id", "outerId", "innerKey" },
                "1/1/a",
                "1/1/b",
                "1/1/c",
                "1/2/a",
                "1/2/b",
                "1/2/c");
        }

        private static IEnumerable<TestCaseData> RunOnCases()
        {
            return Modes(true, Args("a"), Args("b"));
        }

        [TestCaseSource(nameof(RunOnCases))]
        public void PendingEventIsDeliveredOnceInTheNestedDistinctPartitionsThatRunOn(
            string ended,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(Form.Distinct, new[] { X }))),
                "context Ctx select Id as id, context.OuterCtx.n.Id as outerId, context.InnerCtx.m.Id as startId " +
                "from PendingX");
            harness.StartOuter(1, 2);
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            harness.Clear();

            harness.SendPending(Make(X, "a", 1), () => harness.Send(Make(B, ended, 50)));
            harness.Send(Make(M, ended, 300));
            harness.Send(Make(X, "a", 2));

            var running = ended == "a" ? "200" : "100";
            AssertRows(
                harness,
                "s0",
                new[] { "id", "outerId", "startId" },
                "1/1/" + running,
                "1/2/" + running,
                "2/1/" + running,
                "2/2/" + running,
                "2/1/300",
                "2/2/300");
        }

        [TestCaseSource(nameof(NestedFourModes))]
        public void EventThatEndsNestedDistinctPartitionsGivesNoException(
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(Form.Distinct, new string[0]))),
                "context Ctx select Id as id from PendingB",
                "context Ctx select Id as id, context.OuterCtx.n.Id as outerId from PendingM");
            harness.StartOuter(1, 2);
            harness.Send(Make(M, "a", 100));
            harness.Clear();

            harness.Send(Make(B, "a", 1));
            harness.Send(Make(M, "a", 2));

            AssertRows(harness, "s1", new[] { "id", "outerId" }, "2/1", "2/2");
        }

        private static IEnumerable<TestCaseData> NestedFourModes()
        {
            return Modes(true, Args());
        }

        private static IEnumerable<TestCaseData> NestedRestartOnlyWherePendingCases()
        {
            return Modes(true, Args(Form.Initiated), Args(Form.Distinct));
        }

        [TestCaseSource(nameof(NestedRestartOnlyWherePendingCases))]
        public void PendingEventIsDeliveredAfterARestartOnlyInTheNestedPartitionItWasPendingIn(
            Form form,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { X }))),
                "context Ctx select Id as id, context.OuterCtx.n.Id as outerId, context.InnerCtx.m.Id as startId " +
                "from PendingX");
            harness.StartOuter(1);
            harness.Send(Make(M, "a", 100));
            harness.StartOuter(2);
            harness.Clear();

            harness.SendPending(
                Make(X, "a", 1),
                () => {
                    harness.Send(Make(B, "a", 50));
                    harness.Send(Make(M, "a", 300));
                });
            harness.Send(Make(X, "a", 3));

            AssertRows(harness, "s0", new[] { "id", "outerId", "startId" }, "1/1/300", "3/1/300", "3/2/300");
        }

        private static IEnumerable<TestCaseData> NestedDropCases()
        {
            return Modes(true, Args(Form.Initiated), Args(Form.Distinct))
                .Where(c => (bool) c.Arguments[2]);
        }

        [TestCaseSource(nameof(NestedDropCases))]
        public void PendingEventOfADropStatementIsNotDeliveredWhereItWasNotPending(
            Form form,
            bool inStage,
            bool prioritized)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { X }))),
                "@Drop context Ctx select Id as id, context.OuterCtx.n.Id as outerId from PendingX");
            harness.StartOuter(1);
            harness.Send(Make(M, "a", 100));
            harness.StartOuter(2);
            harness.Clear();

            harness.SendPending(
                Make(X, "a", 1),
                () => {
                    harness.Send(new PendingQ { Id = 1 });
                    harness.Send(Make(M, "a", 300));
                });
            harness.Send(Make(X, "a", 3));

            AssertRows(harness, "s0", new[] { "id", "outerId" }, "3/2");
        }

        // ------------------------------------------------------------------------------------------------------------
        // partitions that two events start one after the other, standing alone and nested
        // ------------------------------------------------------------------------------------------------------------

        private static IEnumerable<TestCaseData> StartedTwiceCases()
        {
            return new[] { false, true }
                .SelectMany(
                    nested => Modes(
                        nested,
                        Args(Form.Plain, nested),
                        Args(Form.Initiated, nested),
                        Args(Form.OneItem, nested),
                        Args(Form.Distinct, nested)))
                .Where(c => (bool) c.Arguments[3]);
        }

        [TestCaseSource(nameof(StartedTwiceCases))]
        public void PendingEventThatStartsAPartitionIsDeliveredOnceWhenAnotherEventStartsTheNext(
            Form form,
            bool nested,
            bool inStage,
            bool prioritized)
        {
            // the initiated form names a second type, so that it has more partition items than initiating conditions
            var types = form == Form.Initiated ? new[] { M, X } : new[] { M };
            var detail = Alone(form, types, Ending.AfterTime);
            // priorities order the turns: the context, then the statement outside it, then the one inside
            var harness = Deploy(
                inStage,
                prioritized,
                Context(nested ? Nested(detail) : detail),
                "@Priority(-2) context Ctx select Id as id, count(*) as cnt from PendingM",
                "@Priority(-1) select SupportKeyedPendingFunction.Visit(Id) as id from PendingM");
            if (nested) {
                harness.StartOuter(1);
            }

            harness.StartPartition(form, M, "a", 1);
            harness.Clear();

            // while the statement still waits for event 2, its partition ends and event 3 starts the next one
            var visited = false;
            Exception failure = null;
            SupportKeyedPendingFunction.Next = id => {
                if (id != 2 || visited) {
                    return;
                }

                visited = true;
                failure = Harness.RunOnOtherThread(
                    () => {
                        harness.AdvanceOneHour();
                        harness.Send(Make(M, "a", 3));
                    });
            };

            harness.SendPending(Make(M, "a", 2), harness.AdvanceOneHour);

            Assert.That(visited, Is.True, "the statement outside the context did not see the event");
            Assert.That(failure, Is.Null, "the sends made between the turns");
            // each event is the first of its own partition
            AssertRows(harness, "s0", new[] { "id", "cnt" }, "2/1", "3/1");
        }

        // ------------------------------------------------------------------------------------------------------------
        // nested contexts, the context form outside
        // ------------------------------------------------------------------------------------------------------------

        private static IEnumerable<TestCaseData> OuterFormCases()
        {
            return Modes(false, Args(Form.Plain), Args(Form.Initiated), Args(Form.Distinct));
        }

        [TestCaseSource(nameof(OuterFormCases))]
        public void PendingEventIsNotLostWhenTheContextIsTheOuterOne(
            Form form,
            bool inStage,
            bool prioritized)
        {
            var key = form == Form.Distinct ? "context.OuterCtx.m.K" : "context.OuterCtx.key1";
            var harness = Deploy(
                inStage,
                prioritized,
                "create context Ctx context OuterCtx " + Alone(form, new[] { U, Z }) +
                ", context InnerCtx start @now end after 1 hour",
                "context Ctx select a.Id as id, " + key + " as partitionKey " +
                "from pattern [every a=PendingU -> b=PendingZ(Id=a.Id)]");
            harness.StartPartition(form, U, "a", 100);
            harness.StartPartition(form, U, "b", 200);

            RunPatternSteps(harness, U);

            var keys = form == Form.Distinct ? new[] { "a", "b" } : new[] { "a" };
            var expected = (from id in new[] { 1, 2, 3 } from k in keys select id + "/" + k).ToArray();
            using (Assert.EnterMultipleScope()) {
                Assert.That(harness.Rows("s0", "id", "partitionKey"), Is.SupersetOf(expected), "outputs of s0");
                AssertNoException();
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // steps and statements shared by several tests
        // ------------------------------------------------------------------------------------------------------------

        private static void RunPatternSteps(
            Harness harness,
            string type)
        {
            harness.Clear();
            harness.SendPending(Make(type, "a", 1), () => harness.Send(Make(type, "a", 2)));
            harness.Send(Make(type, "a", 3));
            for (var id = 1; id <= 3; id++) {
                harness.Send(Make(Z, "a", id));
            }
        }

        private static void RunNestedChangeSteps(
            Harness harness,
            string type,
            int outerId)
        {
            harness.SendPending(
                Make(type, "a", 1),
                () => harness.Send(new PendingV { K = "a", Id = 50, G = outerId }));
            harness.Send(Make(type, "a", 3));
            harness.Send(Make(Z, "a", 1));
            harness.Send(Make(Z, "a", 3));
        }

        private Harness DeployDistinctPatterns(
            bool inStage,
            bool prioritized,
            string type)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Alone(Form.Distinct, new[] { type })),
                DistinctPattern(type));
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            harness.Clear();
            return harness;
        }

        // a V event adds a filter only in the partition of its key
        private static string DistinctPattern(string type)
        {
            return "context Ctx select a.Id as id, context.m.Id as startId from pattern [" +
                   "(every a=" + type + " -> b=PendingZ(Id=a.Id)) or " +
                   "(every c=PendingV(K=context.m.K) -> d=PendingW(Id=c.Id))]";
        }

        // 0 changes the partition of key a, 1 that of key b, ALL both
        private static void SendChanges(
            Harness harness,
            int change)
        {
            var keys = new[] { "a", "b" };
            for (var i = 0; i < keys.Length; i++) {
                if (change == ALL || change == i) {
                    harness.Send(new PendingV { K = keys[i], Id = 50 });
                }
            }
        }

        private Harness DeployNestedPattern(
            bool inStage,
            bool prioritized,
            Form form,
            string type)
        {
            return Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(form, new[] { type, V, Z, W }))),
                "context Ctx select a.Id as id, context.OuterCtx.n.Id as outerId from pattern [" +
                "(every a=" + type + " -> b=PendingZ(Id=a.Id)) or " +
                "(every c=PendingV(G=context.OuterCtx.n.Id) -> d=PendingW(Id=c.Id))]");
        }

        private Harness DeploySeveralNested(
            bool inStage,
            bool prioritized,
            string type)
        {
            var harness = Deploy(
                inStage,
                prioritized,
                Context(Nested(Alone(Form.Distinct, new[] { type }))),
                "context Ctx select a.Id as id, context.OuterCtx.n.Id as outerId, context.InnerCtx.m.K as innerKey " +
                "from pattern [" +
                "(every a=" + type + " -> b=PendingZ(Id=a.Id)) or " +
                "(every c=PendingV(G=context.OuterCtx.n.Id, K=context.InnerCtx.m.K) -> d=PendingW(Id=c.Id))]");
            harness.StartOuter(1, 2);
            harness.Send(Make(M, "a", 100));
            harness.Send(Make(M, "b", 200));
            harness.Clear();
            return harness;
        }

        // the inner partitions are numbered (1,a), (1,b), (2,a), (2,b); ALL changes each of them
        private static void SendNestedChanges(
            Harness harness,
            int change)
        {
            for (var i = 0; i < 4; i++) {
                if (change == ALL || change == i) {
                    harness.Send(new PendingV { K = i % 2 == 0 ? "a" : "b", Id = 50, G = i / 2 + 1 });
                }
            }
        }

        private static string Context(string detail)
        {
            return "create context Ctx " + detail;
        }

        private static string Nested(string inner)
        {
            return "context OuterCtx initiated by PendingN as n terminated by PendingQ(Id=n.Id), context InnerCtx " + inner;
        }

        private static string Alone(
            Form form,
            string[] types,
            Ending ending = Ending.ByEvent)
        {
            var terminator = form == Form.Distinct ? "PendingB(K=m.K)" : "PendingB";
            string end;
            switch (ending) {
                case Ending.ByEvent:
                    end = " terminated by " + terminator;
                    break;
                case Ending.AfterTime:
                    end = " terminated after 1 hour";
                    break;
                case Ending.ByPattern:
                    end = " terminated by pattern [PendingB(Id<0)]";
                    break;
                default:
                    end = "";
                    break;
            }

            if (form == Form.Distinct) {
                return "initiated by distinct(m.K) PendingM as m" + end;
            }

            var items = new List<string>();
            if (form != Form.Plain) {
                items.Add(M);
            }

            if (form != Form.OneItem) {
                items.AddRange(types.Where(_ => _ != NO_KEY));
                if (ending == Ending.ByEvent) {
                    items.Add(B);
                }
            }

            var partition = "partition by " + string.Join(", ", items.Distinct().Select(_ => "K from " + _));
            return partition + (form == Form.Plain ? "" : " initiated by PendingM as m") + end;
        }

        private static object[] Args(params object[] args)
        {
            return args;
        }

        /// <summary>
        /// Each set of arguments through the runtime's event service and a stage's, without and with prioritized
        /// execution. A context that names more partition items than initiating conditions cannot be moved to a
        /// stage while it stands alone or is the outer one, so it has no stage cases there.
        /// </summary>
        private static IEnumerable<TestCaseData> Modes(
            bool nested,
            params object[][] argumentSets)
        {
            foreach (var arguments in argumentSets) {
                var runtimeOnly = !nested && arguments.Length > 0 && Equals(arguments[0], Form.Initiated);
                foreach (var inStage in new[] { false, true }) {
                    if (inStage && runtimeOnly) {
                        continue;
                    }

                    foreach (var prioritized in new[] { false, true }) {
                        yield return new TestCaseData(arguments.Concat(new object[] { inStage, prioritized }).ToArray());
                    }
                }
            }
        }

        private static PendingM MakeM(
            string key,
            int id,
            int p)
        {
            return new PendingM { K = key, Id = id, P = p };
        }

        private static object Make(
            string type,
            string key,
            int id)
        {
            switch (type) {
                case M:
                    return new PendingM { K = key, Id = id };
                case X:
                    return new PendingX { K = key, Id = id, Seq = id };
                case U:
                    return new PendingU { K = key, Id = id };
                case B:
                    return new PendingB { K = key, Id = id };
                case Z:
                    return new PendingZ { K = key, Id = id };
                case V:
                    return new PendingV { K = key, Id = id };
                case NO_KEY:
                    return new PendingNoKey { Id = id };
                default:
                    throw new ArgumentException("unknown event type " + type);
            }
        }

        private Harness Deploy(
            bool inStage,
            bool prioritized,
            string context,
            params string[] statements)
        {
            return Deploy(inStage, prioritized, context, false, statements);
        }

        private Harness Deploy(
            bool inStage,
            bool prioritized,
            string context,
            bool watchAllocations,
            params string[] statements)
        {
            var harness = new Harness(prioritized);
            _harnesses.Add(harness);

            var module = context + ";\n";
            for (var i = 0; i < statements.Length; i++) {
                module += "@name('s" + i + "') " + statements[i] + ";\n";
            }

            harness.Deploy(module, inStage, watchAllocations);
            return harness;
        }

        private static void AssertRows(
            Harness harness,
            string statement,
            string[] columns,
            params string[] expected)
        {
            using (Assert.EnterMultipleScope()) {
                Assert.That(harness.Rows(statement, columns), Is.EquivalentTo(expected), "outputs of " + statement);
                AssertNoException();
            }
        }

        private static void AssertNoException()
        {
            Assert.That(
                SupportKeyedPendingExceptionHandlerFactory.Handled.Select(_ => _.ToString()).ToArray(),
                Is.Empty,
                "exceptions given to the runtime's exception handler");
        }

        private sealed class Harness
        {
            private static readonly TimeSpan Generous = TimeSpan.FromSeconds(75);

            private readonly Configuration _configuration = new Configuration();
            private readonly ConcurrentDictionary<string, ConcurrentQueue<EventBean>> _outputs =
                new ConcurrentDictionary<string, ConcurrentQueue<EventBean>>();
            private readonly FilterReadHook _hook = new FilterReadHook();
            private readonly EPRuntime _runtime;
            private readonly AllocationListener _allocations = new AllocationListener();
            private EPEventService _events;
            private string _deploymentId;

            public Harness(bool prioritized)
            {
                var types = new[] {
                    typeof(PendingM), typeof(PendingX), typeof(PendingU), typeof(PendingB), typeof(PendingZ),
                    typeof(PendingV), typeof(PendingW), typeof(PendingN), typeof(PendingQ), typeof(PendingNoKey)
                };
                foreach (var type in types) {
                    _configuration.Common.AddEventType(type);
                }

                _configuration.Common.AddImportType(typeof(SupportKeyedPendingFunction));

                _configuration.Runtime.Threading.IsInternalTimerEnabled = false;
                _configuration.Runtime.Execution.IsPrioritized = prioritized;
                _configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportKeyedPendingExceptionHandlerFactory));

                var lockManager = _configuration.Container.Resolve<IReaderWriterLockManager>();
                lockManager.RegisterCategoryLock(
                    typeof(FilterServiceLockCoarse).FullName,
                    timeout => new HookedReaderWriterLock(timeout, _hook));

                _runtime = EPRuntimeProvider.GetRuntime("keyed-pending-" + Guid.NewGuid(), _configuration);
                _runtime.EventService.AdvanceTime(0);
            }

            public void Deploy(
                string module,
                bool inStage,
                bool watchAllocations)
            {
                var compiled = EPCompilerProvider.Compiler.Compile(module, new CompilerArguments(_configuration));
                var deployment = _runtime.DeploymentService.Deploy(compiled);
                Listen(deployment);
                _deploymentId = deployment.DeploymentId;
                if (watchAllocations) {
                    // registered with the context before the deployment can be moved to a stage
                    _runtime.ContextPartitionService.AddContextPartitionStateListener(
                        deployment.DeploymentId,
                        "Ctx",
                        _allocations);
                }

                _events = _runtime.EventService;
                if (inStage) {
                    // moved before any partition starts
                    var stage = _runtime.StageService.GetStage("pending-stage");
                    stage.Stage(new List<string> { deployment.DeploymentId });
                    _events = stage.EventService;
                }
            }

            /// <summary>The number of running partitions of the context of the first deployment.</summary>
            public long PartitionCount()
            {
                return _runtime.ContextPartitionService.GetContextPartitionCount(_deploymentId, "Ctx");
            }

            /// <summary>Deploys statements that use what the first deployment made public, into the runtime.</summary>
            public void DeployLater(string module)
            {
                var arguments = new CompilerArguments(_configuration);
                arguments.Path.Add(_runtime.RuntimePath);
                var compiled = EPCompilerProvider.Compiler.Compile(module, arguments);
                Listen(_runtime.DeploymentService.Deploy(compiled));
            }

            /// <summary>Runs the action once, on the sending thread, when the next context partition is announced.</summary>
            public void OnNextAllocation(Action action)
            {
                _allocations.Next = action;
            }

            private void Listen(EPDeployment deployment)
            {
                foreach (var statement in deployment.Statements) {
                    var queue = _outputs.GetOrAdd(statement.Name, _ => new ConcurrentQueue<EventBean>());
                    statement.AddListener(
                        new DelegateUpdateListener(
                            (
                                sender,
                                args) => {
                                foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                                    queue.Enqueue(bean);
                                }
                            }));
                }
            }

            /// <summary>Advances the time of the event service that the test sends through.</summary>
            public void AdvanceOneHour()
            {
                _events.AdvanceTime(_events.CurrentTime + 60 * 60 * 1000);
            }

            public void Send(object theEvent)
            {
                _events.SendEventBean(theEvent, theEvent.GetType().Name);
            }

            /// <summary>
            /// Sends the event and, once it has been matched and before any statement processes it, runs the
            /// action on another thread and waits for it.
            /// </summary>
            public void SendPending(
                object theEvent,
                Action whilePending)
            {
                var ran = false;
                Exception failure = null;
                _hook.Arm(
                    () => {
                        ran = true;
                        failure = RunOnOtherThread(whilePending);
                    });

                Send(theEvent);

                Assert.That(ran, Is.True, "the event was not held after it was matched");
                Assert.That(failure, Is.Null, "the sends made while the event was pending");
            }

            /// <summary>Runs the action on a new thread, waits for it, and returns what went wrong, if anything.</summary>
            public static Exception RunOnOtherThread(Action action)
            {
                Exception failure = null;
                var other = new Thread(
                    () => {
                        try {
                            action();
                        }
                        catch (Exception ex) {
                            failure = ex;
                        }
                    }) { IsBackground = true };
                other.Start();
                return other.Join(Generous)
                    ? failure
                    : new TimeoutException("the sends made on the other thread did not finish");
            }

            public void StartOuter(params int[] ids)
            {
                foreach (var id in ids) {
                    Send(new PendingN { Id = id });
                }
            }

            /// <summary>Starts a partition for the key: with M, or in the plain form with an event of the type.</summary>
            public void StartPartition(
                Form form,
                string type,
                string key,
                int id)
            {
                Send(Make(form == Form.Plain ? type : M, key, id));
            }

            public void Clear()
            {
                foreach (var queue in _outputs.Values) {
                    while (queue.TryDequeue(out _)) {
                    }
                }
            }

            public string[] Rows(
                string statement,
                params string[] columns)
            {
                return _outputs[statement]
                    .Select(bean => string.Join("/", columns.Select(column => Convert.ToString(bean.Get(column)))))
                    .ToArray();
            }

            /// <summary>The rows of the events with these ids, which leaves out the events that start partitions.</summary>
            public string[] RowsFor(
                string statement,
                string[] ids,
                params string[] columns)
            {
                return _outputs[statement]
                    .Where(bean => ids.Contains(Convert.ToString(bean.Get("id"))))
                    .Select(bean => string.Join("/", columns.Select(column => Convert.ToString(bean.Get(column)))))
                    .ToArray();
            }

            public void Destroy()
            {
                try {
                    _runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }
        }

        private sealed class AllocationListener : ContextPartitionStateListener
        {
            private Action _next;

            public Action Next {
                set => Volatile.Write(ref _next, value);
            }

            public void OnContextPartitionAllocated(ContextStateEventContextPartitionAllocated @event)
            {
                Interlocked.Exchange(ref _next, null)?.Invoke();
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

            public void OnContextPartitionDeallocated(ContextStateEventContextPartitionDeallocated @event)
            {
            }
        }

        /// <summary>Runs an action once, on the arming thread, when that thread next releases a read lock.</summary>
        private sealed class FilterReadHook
        {
            private Action _action;
            private Thread _thread;

            public void Arm(Action action)
            {
                _thread = Thread.CurrentThread;
                Volatile.Write(ref _action, action);
            }

            public void Released()
            {
                var action = Volatile.Read(ref _action);
                if (action == null || Thread.CurrentThread != _thread) {
                    return;
                }

                Volatile.Write(ref _action, null);
                action();
            }
        }

        private sealed class HookedReaderWriterLock : IReaderWriterLock, IReaderWriterLockCommon
        {
            private readonly SlimReaderWriterLock _inner;
            private readonly FilterReadHook _hook;

            public HookedReaderWriterLock(
                int timeout,
                FilterReadHook hook)
            {
                _inner = new SlimReaderWriterLock(timeout);
                _hook = hook;
                ReadLock = new CommonReadLock(this, timeout);
                WriteLock = new CommonWriteLock(this, timeout);
            }

            public ILockable ReadLock { get; }

            public ILockable WriteLock { get; }

            public IDisposable AcquireReadLock()
            {
                return ReadLock.Acquire();
            }

            public IDisposable AcquireWriteLock()
            {
                return _inner.AcquireWriteLock();
            }

            public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration)
            {
                return _inner.AcquireWriteLock(lockWaitDuration);
            }

            public void ReleaseWriteLock()
            {
                _inner.ReleaseWriteLock();
            }

            public bool IsWriterLockHeld => _inner.IsWriterLockHeld;

#if DEBUG
            public bool Trace { get; set; }
#endif

            public void AcquireReaderLock(long timeout)
            {
                _inner.AcquireReaderLock(timeout);
            }

            public void AcquireWriterLock(long timeout)
            {
                _inner.AcquireWriterLock(timeout);
            }

            public void ReleaseReaderLock()
            {
                _inner.ReleaseReaderLock();
                _hook.Released();
            }

            public void ReleaseWriterLock()
            {
                _inner.ReleaseWriterLock();
            }
        }
    }

    public class SupportKeyedPendingExceptionHandlerFactory : ExceptionHandlerFactory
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

    public static class SupportKeyedPendingFunction
    {
        public static Action<int> Next { get; set; }

        public static int Visit(int id)
        {
            Next?.Invoke(id);
            return id;
        }
    }

    public class PendingM
    {
        public string K { get; set; }
        public int Id { get; set; }
        public int P { get; set; }
    }

    public class PendingX
    {
        public string K { get; set; }
        public int Id { get; set; }
        public int Seq { get; set; }
    }

    public class PendingU
    {
        public string K { get; set; }
        public int Id { get; set; }
    }

    public class PendingB
    {
        public string K { get; set; }
        public int Id { get; set; }
    }

    public class PendingZ
    {
        public string K { get; set; }
        public int Id { get; set; }
    }

    public class PendingV
    {
        public string K { get; set; }
        public int Id { get; set; }
        public int G { get; set; }
    }

    public class PendingW
    {
        public string K { get; set; }
        public int Id { get; set; }
    }

    public class PendingN
    {
        public int Id { get; set; }
    }

    public class PendingQ
    {
        public int Id { get; set; }
    }

    public class PendingNoKey
    {
        public int Id { get; set; }
    }
}
