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
    /// An event that matches a statement in several context partitions is delivered to the statement exactly
    /// once in each of them, also when the statement's filters change while the event is on its way to it.
    /// <para />
    /// An event is "pending" when it was matched against the filters and the statement has not processed it yet.
    /// The tests hold the sending thread at the point where it releases the read side of the filter service's
    /// lock after the match, and send the events that change the filters from another thread. What a correct
    /// runtime delivers does not depend on timing. The one bounded wait, for a restart that the sender itself
    /// can hold back, limits how long the sender waits each time before it goes on. That test also asserts that
    /// the restart completed within one of these waits.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextOverlapDelivery
    {
        private const string CONTEXT = "create context Ctx initiated by M as m terminated by B(Id = m.Id);\n";

        private const string PATTERN =
            "@name('s0') context Ctx select context.m.Id as p, a.Id as n from pattern [every a=U -> b=Z(Id=a.Id)];\n";

        private const string SELECT_U = "@name('s0') context Ctx select context.m.Id as p, Id as n from U;\n";

        private const string PARTITIONED_PATTERN =
            "@name('s0') context Ctx select context.id as p, b.Id as n from pattern [(every b=Z) or (every a=U -> v=V)];\n";

        // only a hang reaches this limit
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        private readonly List<Harness> _harnesses = new List<Harness>();

        [SetUp]
        public void SetUp()
        {
            SupportOverlapExceptionHandlerFactory.Reset();
            SupportOverlapSelectHook.OnSelect = null;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var harness in _harnesses) {
                try {
                    harness.Runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }

            _harnesses.Clear();
            SupportOverlapSelectHook.OnSelect = null;
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionWhenFiltersChangeInAll(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(2, 3)] int partitions)
        {
            var h = Make(CONTEXT + PATTERN, inStage, prioritized);
            var ids = Enumerable.Range(11, partitions).ToArray();
            foreach (var id in ids) {
                h.M(id);
            }

            RunPatternSteps(h);

            var expected = Names(ids);
            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, expected);
                    AssertDelivered(h, 2, expected);
                    AssertDelivered(h, 3, expected);
                    AssertNoFailure(h);
                });
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionWhenFiltersChangeInOne(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(11, 12)] int changed)
        {
            var h = Make(
                CONTEXT +
                "@name('s0') context Ctx select context.m.Id as p, a.Id as n from pattern " +
                "[(every a=U -> b=Z(Id=a.Id)) or (every c=V(G=context.m.Id) -> d=W(Id=c.Id))];\n",
                inStage,
                prioritized);
            h.M(11);
            h.M(12);

            h.SendPending("U", U(1), () => h.Send("V", new OverlapV { Id = 50, G = changed }));
            h.Send("U", U(3));
            h.Z(1);
            h.Z(3);

            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, Names(11, 12));
                    AssertDelivered(h, 3, Names(11, 12));
                    AssertNoFailure(h);
                });
        }

        public enum Ending
        {
            AfterAnHour,
            ByPattern,
            ByCrontab,
            Never,
            StartedByPattern
        }

        [Test]
        public void PendingEventIsDeliveredOnceHoweverTheContextStartsAndEnds(
            [Values(
                Ending.AfterAnHour,
                Ending.ByPattern,
                Ending.ByCrontab,
                Ending.Never,
                Ending.StartedByPattern)]
            Ending ending)
        {
            string context;
            switch (ending) {
                case Ending.AfterAnHour:
                    context = "create context Ctx initiated by M as m terminated after 1 hour;\n";
                    break;
                case Ending.ByPattern:
                    context = "create context Ctx initiated by M as m terminated by pattern [B];\n";
                    break;
                case Ending.ByCrontab:
                    context = "create context Ctx initiated by M as m terminated by (0, 0, *, *, *);\n";
                    break;
                case Ending.Never:
                    context = "create context Ctx initiated by M as m;\n";
                    break;
                default:
                    context = "create context Ctx initiated by pattern [every m=M] terminated by B(Id = m.Id);\n";
                    break;
            }

            // the clock is set by the test and not advanced, so no end time is reached
            var h = Make(context + PATTERN, false, false);
            h.M(11);
            h.M(12);

            RunPatternSteps(h);

            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, Names(11, 12));
                    AssertDelivered(h, 2, Names(11, 12));
                    AssertDelivered(h, 3, Names(11, 12));
                    AssertNoFailure(h);
                });
        }

        public enum Remaining
        {
            TwoEndingFirst,
            TwoEndingSecond,
            ThreeEndingTwo
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionThatRemains(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Remaining.TwoEndingFirst, Remaining.TwoEndingSecond, Remaining.ThreeEndingTwo)]
            Remaining variant)
        {
            var h = Make(
                CONTEXT + SELECT_U + "@name('s1') context Ctx select context.m.Id as p, Id as n from U;\n",
                inStage,
                prioritized);
            var all = variant == Remaining.ThreeEndingTwo ? new[] { 11, 12, 13 } : new[] { 11, 12 };
            var ended = variant == Remaining.TwoEndingFirst
                ? new[] { 11 }
                : variant == Remaining.TwoEndingSecond
                    ? new[] { 12 }
                    : new[] { 11, 12 };
            foreach (var id in all) {
                h.M(id);
            }

            h.SendPending(
                "U",
                U(1),
                () => {
                    foreach (var id in ended) {
                        h.B(id);
                    }
                });
            h.Send("U", U(3));

            var expected = Names(all.Except(ended).ToArray());
            Assert.Multiple(
                () => {
                    foreach (var statement in new[] { "s0", "s1" }) {
                        AssertDelivered(h, 1, expected, statement: statement);
                        AssertDelivered(h, 3, expected, statement: statement);
                    }

                    AssertNoFailure(h);
                });
        }

        [Test]
        public void PendingEventIsDeliveredOnceWhenPartitionsEndOneAfterAnother(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var h = Make(CONTEXT + SELECT_U, inStage, prioritized);
            for (var id = 11; id <= 14; id++) {
                h.M(id);
            }

            var next = 11;
            h.SendPendingEachTime(
                "U",
                U(1),
                _ => {
                    if (next <= 13) {
                        h.B(next++);
                    }
                });
            while (next <= 13) {
                h.B(next++);
            }

            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, Names(14), Names(12, 13));
                    AssertNoFailure(h);
                });
        }

        [Test]
        public void EventThatEndsOnePartitionIsDeliveredOnceInTheOthers(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(11, 12, 13)] int ended)
        {
            var h = Make(
                CONTEXT + "@name('s0') context Ctx select context.m.Id as p, Id as n from B;\n",
                inStage,
                prioritized);
            h.M(11);
            h.M(12);
            h.M(13);

            h.B(ended);

            Assert.Multiple(
                () => {
                    AssertDelivered(h, ended, Names(new[] { 11, 12, 13 }.Except(new[] { ended }).ToArray()), Names(ended));
                    AssertNoFailure(h);
                });
        }

        public enum Starting
        {
            Pattern,
            EndOneAndStart,
            EndAllAndStart
        }

        [Test]
        public void PendingEventIsDeliveredAtMostOnceInAPartitionThatStarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Starting.Pattern, Starting.EndOneAndStart, Starting.EndAllAndStart)]
            Starting variant)
        {
            string epl;
            switch (variant) {
                case Starting.Pattern:
                    epl = CONTEXT + PATTERN;
                    break;
                case Starting.EndOneAndStart:
                    epl = CONTEXT + SELECT_U;
                    break;
                default:
                    epl = "create context Ctx initiated by M as m terminated by B;\n" + SELECT_U;
                    break;
            }

            var h = Make(epl, inStage, prioritized);
            h.M(11);
            h.M(12);

            h.SendPending(
                "U",
                U(1),
                () => {
                    if (variant == Starting.Pattern) {
                        h.Send("U", U(2));
                    }
                    else {
                        h.B(variant == Starting.EndOneAndStart ? 11 : 0);
                    }

                    h.M(13);
                });
            h.Send("U", U(3));
            if (variant == Starting.Pattern) {
                h.Z(1);
                h.Z(2);
                h.Z(3);
            }

            var remaining = variant == Starting.Pattern
                ? new[] { 11, 12 }
                : variant == Starting.EndOneAndStart
                    ? new[] { 12 }
                    : new int[0];
            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, Names(remaining), Names(13));
                    AssertDelivered(h, 3, Names(remaining.Append(13).ToArray()));
                    AssertNoFailure(h);
                });
        }

        public enum OwnStart
        {
            Pattern,
            EndOne
        }

        [Test]
        public void PendingStartingEventIsDeliveredOnceInThePartitionItStarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(OwnStart.Pattern, OwnStart.EndOne)]
            OwnStart variant)
        {
            var statement = variant == OwnStart.Pattern
                ? "@name('s0') context Ctx select context.m.Id as p, a.Id as n from pattern [every a=M -> b=Z(Id=a.Id)];\n"
                : "@name('s0') context Ctx select context.m.Id as p, Id as n from M;\n";
            var h = Make(CONTEXT + statement, inStage, prioritized);
            h.M(11);
            h.M(12);

            h.SendPending(
                "M",
                new OverlapM { Id = 13 },
                () => {
                    if (variant == OwnStart.Pattern) {
                        h.M(14);
                    }
                    else {
                        h.B(11);
                    }
                });
            if (variant == OwnStart.Pattern) {
                h.Z(13);
            }

            Assert.Multiple(
                () => {
                    if (variant == OwnStart.Pattern) {
                        AssertDelivered(h, 13, Names(11, 12, 13), Names(14));
                    }
                    else {
                        AssertDelivered(h, 13, Names(12, 13));
                    }

                    AssertNoFailure(h);
                });
        }

        public enum Nesting
        {
            OuterOfStartNow,
            OuterOfKeyed,
            OuterOfHash,
            OuterOfInitiated,
            InnerOfStartNow,
            InnerOfKeyed,
            InnerOfInitiated,
            InnerOfDistinct
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionOfANestedContext(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(
                Nesting.OuterOfStartNow,
                Nesting.OuterOfKeyed,
                Nesting.OuterOfHash,
                Nesting.OuterOfInitiated,
                Nesting.InnerOfStartNow,
                Nesting.InnerOfKeyed,
                Nesting.InnerOfInitiated,
                Nesting.InnerOfDistinct)]
            Nesting nesting)
        {
            const string OVERLAP = "initiated by M as m terminated by B(Id = m.Id)";
            const string BY_E = "initiated by E as e terminated after 1 hour";
            string outer;
            string inner;
            switch (nesting) {
                case Nesting.OuterOfStartNow:
                    outer = OVERLAP;
                    inner = "start @now end E";
                    break;
                case Nesting.OuterOfKeyed:
                    outer = OVERLAP;
                    inner = "partition by K from U";
                    break;
                case Nesting.OuterOfHash:
                    outer = OVERLAP;
                    inner = "coalesce by hash_code(K) from U granularity 1 preallocate";
                    break;
                case Nesting.OuterOfInitiated:
                    outer = OVERLAP;
                    inner = BY_E;
                    break;
                case Nesting.InnerOfStartNow:
                    outer = "start @now end E";
                    inner = OVERLAP;
                    break;
                case Nesting.InnerOfKeyed:
                    outer = "partition by K from U";
                    inner = OVERLAP;
                    break;
                case Nesting.InnerOfInitiated:
                    outer = BY_E;
                    inner = OVERLAP;
                    break;
                default:
                    outer = "initiated by distinct(e.Id) E as e terminated after 1 hour";
                    inner = OVERLAP;
                    break;
            }

            var h = Make(
                "create context Ctx context OuterCtx " + outer + ", context InnerCtx " + inner + ";\n" +
                "@name('s0') context Ctx select context.id as p, a.Id as n from pattern [every a=U -> b=Z(Id=a.Id)];\n",
                inStage,
                prioritized);

            var running = 2;
            switch (nesting) {
                case Nesting.InnerOfKeyed:
                    // starts the outer partition; id 100 is never completed
                    h.Send("U", U(100));
                    h.M(11);
                    h.M(12);
                    break;
                case Nesting.OuterOfKeyed:
                    h.M(11);
                    h.M(12);
                    // starts the inner partitions; id 100 is never completed
                    h.Send("U", U(100));
                    break;
                case Nesting.OuterOfInitiated:
                    h.M(11);
                    h.M(12);
                    h.E(1);
                    h.E(2);
                    running = 4;
                    break;
                case Nesting.InnerOfInitiated:
                case Nesting.InnerOfDistinct:
                    h.E(1);
                    h.E(2);
                    h.M(11);
                    h.M(12);
                    running = 4;
                    break;
                default:
                    h.M(11);
                    h.M(12);
                    break;
            }

            RunPatternSteps(h);

            Assert.Multiple(
                () => {
                    for (var id = 1; id <= 3; id++) {
                        var actual = h.Partitions("s0", id);
                        Assert.That(actual.Count, Is.EqualTo(running), "deliveries of event " + id);
                        Assert.That(actual.Distinct().Count(), Is.EqualTo(running), "partitions that got event " + id);
                    }

                    AssertNoFailure(h);
                });
        }

        public enum Restart
        {
            ByAnotherThread,
            ByThePendingEvent
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachOuterPartitionWhenTheInnerContextRestarts(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Restart.ByAnotherThread, Restart.ByThePendingEvent)]
            Restart restart)
        {
            var type = restart == Restart.ByAnotherThread ? "U" : "E";
            var h = Make(
                "create context Ctx context OuterCtx initiated by M as m terminated by B(Id = m.Id), " +
                "context InnerCtx start @now end E;\n" +
                "@name('s0') context Ctx select context.OuterCtx.m.Id as p, Id as n from " + type + ";\n",
                inStage,
                prioritized);
            h.M(11);
            h.M(12);

            int[] sent;
            if (restart == Restart.ByAnotherThread) {
                h.SendPending("U", U(1), () => h.E(50));
                h.Send("U", U(3));
                sent = new[] { 1, 3 };
            }
            else {
                h.E(1);
                h.E(2);
                sent = new[] { 1, 2 };
            }

            Assert.Multiple(
                () => {
                    foreach (var id in sent) {
                        AssertDelivered(h, id, Names(11, 12));
                    }

                    AssertNoFailure(h);
                });
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachMatchingCategory(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var h = Make(
                "create context Ctx group by Id > 0 as g1, group by Id < 10 as g2 from U;\n" +
                "@name('s0') context Ctx select context.label as p, a.Id as n from pattern " +
                "[every a=U(K='a') -> b=U(K='z', Id=a.Id)];\n",
                inStage,
                prioritized,
                typeOfU: typeof(OverlapTextU));

            h.SendPending("U", Text(1, "a"), () => h.Send("U", Text(2, "a")));
            h.Send("U", Text(3, "a"));
            h.Send("U", Text(1, "z"));
            h.Send("U", Text(2, "z"));
            h.Send("U", Text(3, "z"));

            var expected = new[] { "g1", "g2" };
            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, expected);
                    AssertDelivered(h, 2, expected);
                    AssertDelivered(h, 3, expected);
                    AssertNoFailure(h);
                });
        }

        public enum Join
        {
            SelfJoin,
            TwoInterfaces
        }

        [Test]
        public void PendingEventIsJoinedOnceInThePartitionThatRemains(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Join.SelfJoin, Join.TwoInterfaces)]
            Join join)
        {
            var streams = join == Join.SelfJoin
                ? "U#keepall as a, U#keepall as b"
                : "IOne#keepall as a, ITwo#keepall as b";
            var h = Make(
                CONTEXT + "@name('s0') context Ctx select context.m.Id as p, a.Id as x, b.Id as y from " + streams + ";\n",
                inStage,
                prioritized,
                typeOfU: join == Join.SelfJoin ? typeof(OverlapU) : typeof(OverlapJoinU));
            h.M(11);
            h.M(12);

            object pending = join == Join.SelfJoin ? (object) U(1) : new OverlapJoinU { Id = 1 };
            h.SendPending("U", pending, () => h.B(11));

            Assert.Multiple(
                () => {
                    Assert.That(
                        h.Rows.Select(_ => _.P + ":" + _.X + "," + _.Y).ToList(),
                        Is.EqualTo(new[] { "12:1,1" }),
                        "joined rows, as partition:left,right");
                    AssertNoFailure(h);
                });
        }

        [Test]
        public void PendingEventIsCountedOnceInThePartitionThatRemains(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var h = Make(
                CONTEXT + "@name('s0') context Ctx select context.m.Id as p, count(*) as cnt from U;\n",
                inStage,
                prioritized);
            h.M(11);
            h.M(12);

            h.SendPending("U", U(1), () => h.B(11));
            h.Send("U", U(3));

            Assert.Multiple(
                () => {
                    Assert.That(
                        h.Rows.Select(_ => _.P + ":" + _.Count).ToList(),
                        Is.EqualTo(new[] { "12:1", "12:2" }),
                        "counts, as partition:count");
                    AssertNoFailure(h);
                });
        }

        public enum OnlyOne
        {
            OnePartition,
            StandaloneRestart
        }

        [Test]
        public void PendingEventIsStillDeliveredWhereOnlyOnePartitionMatches(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(OnlyOne.OnePartition, OnlyOne.StandaloneRestart)]
            OnlyOne variant)
        {
            if (variant == OnlyOne.OnePartition) {
                var single = Make(CONTEXT + PATTERN, inStage, prioritized);
                single.M(11);

                RunPatternSteps(single);

                Assert.Multiple(
                    () => {
                        AssertDelivered(single, 1, Names(11));
                        AssertDelivered(single, 2, Names(11));
                        AssertDelivered(single, 3, Names(11));
                        AssertNoFailure(single);
                    });
                return;
            }

            var h = Make(
                "create context Ctx start @now end E;\n" +
                "@name('s0') context Ctx select context.id as p, Id as n from U;\n",
                inStage,
                prioritized);
            var first = U(1);

            h.SendPending("U", first, () => h.E(50));
            var afterFirstSend = h.Partitions("s0", 1);
            h.Send("U", U(3));
            var startedWhileFirstPending = h.Partitions("s0", 3);
            h.SendPending("U", first, () => h.E(51));
            var afterBothSends = h.Partitions("s0", 1);

            Assert.Multiple(
                () => {
                    Assert.That(afterFirstSend.Count, Is.EqualTo(1), "deliveries of the first send");
                    Assert.That(startedWhileFirstPending.Count, Is.EqualTo(1), "deliveries of the event sent once");
                    Assert.That(
                        afterFirstSend,
                        Is.EqualTo(startedWhileFirstPending),
                        "the first send reaches the partition that started while it was pending");
                    Assert.That(afterBothSends.Count, Is.EqualTo(2), "deliveries of the event sent twice");
                    // partition ids are not reused after a restart
                    Assert.That(
                        afterBothSends.Distinct().Count(),
                        Is.EqualTo(2),
                        "the second send reaches the partition that started while it was pending");
                    AssertNoFailure(h);
                });
        }

        public enum Partitioning
        {
            Keyed,
            HashPreallocated,
            Hash,
            KeyedInsideHash,
            KeyedInsideKeyed
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionOfAPartitionedContext(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(
                Partitioning.Keyed,
                Partitioning.HashPreallocated,
                Partitioning.Hash,
                Partitioning.KeyedInsideHash,
                Partitioning.KeyedInsideKeyed)]
            Partitioning partitioning)
        {
            var h = Make(PartitionContext(partitioning) + PARTITIONED_PATTERN, inStage, prioritized);

            RunPartitionedSteps(h);

            Assert.Multiple(
                () => {
                    AssertEachOfTwoPartitions(h, 1);
                    AssertEachOfTwoPartitions(h, 2);
                    AssertNoFailure(h);
                });
        }

        public enum Routed
        {
            EventEndsAPartition,
            AnotherThreadEndsAPartition,
            PartitionedContext
        }

        [Test]
        public void PendingEventIsDeliveredOnceInEachPartitionWithRouteThreading(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized,
            [Values(Routed.EventEndsAPartition, Routed.AnotherThreadEndsAPartition, Routed.PartitionedContext)]
            Routed variant)
        {
            string epl;
            switch (variant) {
                case Routed.EventEndsAPartition:
                    epl = CONTEXT + "@name('s0') context Ctx select context.m.Id as p, Id as n from B;\n";
                    break;
                case Routed.AnotherThreadEndsAPartition:
                    epl = CONTEXT + SELECT_U;
                    break;
                default:
                    epl = PartitionContext(Partitioning.Keyed) + PARTITIONED_PATTERN;
                    break;
            }

            var h = Make(epl, inStage, prioritized, routeThreading: true);
            switch (variant) {
                case Routed.EventEndsAPartition:
                    h.M(11);
                    h.M(12);
                    h.M(13);
                    h.B(11);
                    Assert.Multiple(
                        () => {
                            AssertDelivered(h, 11, Names(12, 13), Names(11));
                            AssertNoFailure(h);
                        });
                    break;
                case Routed.AnotherThreadEndsAPartition:
                    h.M(11);
                    h.M(12);
                    h.SendPending("U", U(1), () => h.B(11));
                    Assert.Multiple(
                        () => {
                            AssertDelivered(h, 1, Names(12));
                            AssertNoFailure(h);
                        });
                    break;
                default:
                    RunPartitionedSteps(h);
                    Assert.Multiple(
                        () => {
                            AssertEachOfTwoPartitions(h, 1);
                            AssertEachOfTwoPartitions(h, 2);
                            AssertNoFailure(h);
                        });
                    break;
            }
        }

        [Test]
        public void DropStatementStillReceivesThePendingEventOnce(
            [Values(false, true)] bool inStage,
            [Values(11, 12)] int ended)
        {
            var h = Make(CONTEXT + "@Drop " + SELECT_U, inStage, true);
            h.M(11);
            h.M(12);

            h.SendPending("U", U(1), () => h.B(ended));

            Assert.Multiple(
                () => {
                    AssertDelivered(h, 1, Names(ended == 11 ? 12 : 11));
                    AssertNoFailure(h);
                });
        }

        [Test]
        public void RestartedNewPartitionDoesNotReceiveThePendingEventAgain(
            [Values(false, true)] bool inStage,
            [Values(false, true)] bool prioritized)
        {
            var h = Make(
                "create context Ctx context OuterCtx initiated by M as m terminated by B(Id = m.Id), " +
                "context InnerCtx start @now end E;\n" +
                "@name('s0') context Ctx select context.OuterCtx.m.Id as p, " +
                "overlapOnSelect(context.OuterCtx.m.Id, Id) as n from M;\n",
                inStage,
                prioritized);
            h.M(11);
            h.M(12);

            // While the event is pending, partition 14 starts and the partitions that matched the event end. When a
            // partition that started in that time processes the event, another thread restarts the inner context.
            // The select clause starts that thread, since it runs during the delivery; a listener runs only after
            // the sender has finished processing the event. The restart cannot finish while the sender holds the
            // context's lock, so the select clause does not wait for it. The sender waits where it matches the event
            // again. The waits under the context's lock must stay well below the time that the restart waits for
            // that lock.
            Thread restarter = null;
            var restartedWhilePending = false;
            SupportOverlapSelectHook.OnSelect = (partition, id) => {
                if (restarter == null && id == 13 && (partition == 13 || partition == 14)) {
                    restarter = h.StartElsewhere(() => h.E(50));
                }
            };
            h.SendPendingEachTime(
                "M",
                new OverlapM { Id = 13 },
                release => {
                    if (release == 1) {
                        h.RunElsewhere(
                            () => {
                                h.M(14);
                                h.B(11);
                                h.B(12);
                            });
                    }
                    else if (restarter != null && !restartedWhilePending) {
                        restartedWhilePending = restarter.Join(TimeSpan.FromSeconds(1));
                    }
                },
                runElsewhere: false);

            Assert.That(restarter, Is.Not.Null, "no partition that started while the event was pending received it");
            Assert.That(restarter.Join(Generous), Is.True, "the restart did not complete");
            Assert.That(restartedWhilePending, Is.True, "the restart did not complete while the event was pending");
            Assert.Multiple(
                () => {
                    AssertDelivered(h, 13, Names(13), Names(14));
                    AssertNoFailure(h);
                });
        }

        private static void RunPatternSteps(Harness h)
        {
            h.SendPending("U", U(1), () => h.Send("U", U(2)));
            h.Send("U", U(3));
            h.Z(1);
            h.Z(2);
            h.Z(3);
        }

        private static string PartitionContext(Partitioning partitioning)
        {
            const string HASH = "coalesce by hash_code(K) from U granularity 2";
            switch (partitioning) {
                case Partitioning.Keyed:
                    return "create context Ctx partition by K from U;\n";
                case Partitioning.HashPreallocated:
                    return "create context Ctx " + HASH + " preallocate;\n";
                case Partitioning.Hash:
                    return "create context Ctx " + HASH + ";\n";
                case Partitioning.KeyedInsideHash:
                    return "create context Ctx context OuterCtx " + HASH + " preallocate, " +
                           "context InnerCtx partition by K from U;\n";
                default:
                    return "create context Ctx context OuterCtx partition by K from U, " +
                           "context InnerCtx partition by Id from U;\n";
            }
        }

        private static void RunPartitionedSteps(Harness h)
        {
            var one = new OverlapU { Id = 101, K = 1 };
            var two = new OverlapU { Id = 102, K = 2 };
            h.Send("U", one);
            h.Send("U", two);

            h.SendPending(
                "Z",
                new OverlapZ { Id = 1 },
                () => {
                    h.Send("U", one);
                    h.Send("U", two);
                });
            h.Z(2);
        }

        private static void AssertEachOfTwoPartitions(
            Harness h,
            int id)
        {
            var actual = h.Partitions("s0", id);
            Assert.That(actual.Count, Is.EqualTo(2), "deliveries of event " + id);
            Assert.That(actual.Distinct().Count(), Is.EqualTo(2), "partitions that got event " + id);
        }

        /// <summary>
        /// Each partition of <paramref name="exactlyOnce" /> got the event once, each of
        /// <paramref name="atMostOnce" /> once or not at all, and no other partition got it.
        /// </summary>
        private static void AssertDelivered(
            Harness h,
            int id,
            string[] exactlyOnce,
            string[] atMostOnce = null,
            string statement = "s0")
        {
            var optional = atMostOnce ?? new string[0];
            var actual = h.Partitions(statement, id);
            foreach (var partition in optional) {
                Assert.That(
                    actual.Count(_ => _ == partition),
                    Is.LessThanOrEqualTo(1),
                    "deliveries of event " + id + " in partition " + partition + " to " + statement);
            }

            Assert.That(
                actual.Where(_ => !optional.Contains(_)).ToList(),
                Is.EquivalentTo(exactlyOnce),
                "partitions of " + statement + " that got event " + id + ", one entry for each delivery");
        }

        private static void AssertNoFailure(Harness h)
        {
            Assert.That(h.Failures, Is.Empty, "failures of the sends");
            Assert.That(SupportOverlapExceptionHandlerFactory.Handled, Is.Empty, "exceptions given to the handler");
        }

        private static string[] Names(params int[] partitions)
        {
            return partitions.Select(_ => _.ToString()).ToArray();
        }

        private static OverlapU U(int id)
        {
            return new OverlapU { Id = id, K = 1 };
        }

        private static OverlapTextU Text(
            int id,
            string k)
        {
            return new OverlapTextU { Id = id, K = k };
        }

        private Harness Make(
            string epl,
            bool inStage,
            bool prioritized,
            Type typeOfU = null,
            bool routeThreading = false)
        {
            var configuration = new Configuration();
            configuration.Compiler.AddPlugInSingleRowFunction(
                "overlapOnSelect",
                typeof(SupportOverlapSelectHook).FullName,
                nameof(SupportOverlapSelectHook.Select));
            configuration.Common.AddEventType("M", typeof(OverlapM));
            configuration.Common.AddEventType("B", typeof(OverlapB));
            configuration.Common.AddEventType("Z", typeof(OverlapZ));
            configuration.Common.AddEventType("V", typeof(OverlapV));
            configuration.Common.AddEventType("W", typeof(OverlapW));
            configuration.Common.AddEventType("E", typeof(OverlapE));
            configuration.Common.AddEventType("S", typeof(OverlapS));
            if (typeOfU == typeof(OverlapJoinU)) {
                // registered before U, so that the event reaches the statements on the interfaces
                configuration.Common.AddEventType("IOne", typeof(IOverlapOne));
                configuration.Common.AddEventType("ITwo", typeof(IOverlapTwo));
            }

            configuration.Common.AddEventType("U", typeOfU ?? typeof(OverlapU));

            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.Execution.IsPrioritized = prioritized;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportOverlapExceptionHandlerFactory));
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

            h.Runtime = EPRuntimeProvider.GetRuntime("context-overlap-" + Guid.NewGuid(), configuration);
            _harnesses.Add(h);
            // 2026-01-01 12:00 UTC
            h.Runtime.EventService.AdvanceTime(1767268800000L);

            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var deployment = h.Runtime.DeploymentService.Deploy(compiled);
            foreach (var statement in deployment.Statements) {
                h.Listen(statement);
            }

            if (inStage) {
                var stage = h.Runtime.StageService.GetStage("stage");
                stage.Stage(new List<string> { deployment.DeploymentId });
                h.Events = stage.EventService;
            }
            else {
                h.Events = h.Runtime.EventService;
            }

            return h;
        }

        private sealed class Row
        {
            public string Statement;
            public string P;
            public int? N;
            public object X;
            public object Y;
            public object Count;
        }

        private sealed class Harness
        {
            private readonly bool _routeThreading;
            private readonly ConcurrentQueue<Row> _rows = new ConcurrentQueue<Row>();
            private volatile Thread _armed;
            private Action<int> _onRelease;
            private int _releases;
            private bool _inHook;
            private int _sentinelsSent;
            private int _sentinelsSeen;

            public Harness(bool routeThreading)
            {
                _routeThreading = routeThreading;
            }

            public EPRuntime Runtime { get; set; }
            public EPEventService Events { get; set; }
            public ConcurrentQueue<Exception> Failures { get; } = new ConcurrentQueue<Exception>();
            public IList<Row> Rows => _rows.ToList();

            public IList<string> Partitions(
                string statement,
                int id)
            {
                return _rows.Where(_ => _.Statement == statement && _.N == id).Select(_ => _.P).ToList();
            }

            public void Listen(EPStatement statement)
            {
                var name = statement.Name;
                if (name == "sentinel") {
                    statement.AddListener(
                        new DelegateUpdateListener((sender, args) => Interlocked.Increment(ref _sentinelsSeen)));
                    return;
                }

                if (name != "s0" && name != "s1") {
                    return;
                }

                statement.AddListener(
                    new DelegateUpdateListener(
                        (
                            sender,
                            args) => {
                            foreach (var bean in args.NewEvents ?? new EventBean[0]) {
                                var row = new Row {
                                    Statement = name,
                                    P = Get(bean, "p")?.ToString(),
                                    N = (int?) Get(bean, "n"),
                                    X = Get(bean, "x"),
                                    Y = Get(bean, "y"),
                                    Count = Get(bean, "cnt")
                                };
                                _rows.Enqueue(row);
                            }
                        }));
            }

            public void Send(
                string type,
                object theEvent)
            {
                Events.SendEventBean(theEvent, type);
                AwaitRouted();
            }

            public void M(int id) => Send("M", new OverlapM { Id = id });
            public void B(int id) => Send("B", new OverlapB { Id = id });
            public void Z(int id) => Send("Z", new OverlapZ { Id = id });
            public void E(int id) => Send("E", new OverlapE { Id = id });

            /// <summary>
            /// Sends the event and, while it is pending, runs the action on another thread.
            /// </summary>
            public void SendPending(
                string type,
                object theEvent,
                Action whilePending)
            {
                SendPendingEachTime(
                    type,
                    theEvent,
                    release => {
                        if (release == 1) {
                            whilePending();
                        }
                    });
            }

            /// <summary>
            /// Sends the event and calls the action each time the sending thread has matched an event against the
            /// filters, the first time and every time again, with the number of the match.
            /// </summary>
            public void SendPendingEachTime(
                string type,
                object theEvent,
                Action<int> onMatched,
                bool runElsewhere = true)
            {
                _releases = 0;
                _onRelease = runElsewhere ? release => RunElsewhere(() => onMatched(release)) : onMatched;
                var sender = StartElsewhere(
                    () => {
                        _armed = Thread.CurrentThread;
                        try {
                            Events.SendEventBean(theEvent, type);
                        }
                        finally {
                            _armed = null;
                        }
                    });
                Assert.That(sender.Join(TimeSpan.FromSeconds(90)), Is.True, "the pending send did not complete");
                Assert.That(_releases, Is.GreaterThan(0), "the event was not held after it was matched");
                AwaitRouted();
            }

            public Thread StartElsewhere(Action action)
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

            public void RunElsewhere(Action action)
            {
                if (!StartElsewhere(action).Join(Generous)) {
                    Failures.Enqueue(new TimeoutException("a send while the event was pending did not complete"));
                }
            }

            public void ReadReleased()
            {
                if (Thread.CurrentThread != _armed || _inHook) {
                    return;
                }

                _inHook = true;
                try {
                    _onRelease(++_releases);
                }
                catch (Exception ex) {
                    Failures.Enqueue(ex);
                }
                finally {
                    _inHook = false;
                }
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
                Events.SendEventBean(new OverlapS(), "S");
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

        /// <summary>The default kind of reader-writer lock, which reports each release of its read side.</summary>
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

    public class SupportOverlapExceptionHandlerFactory : ExceptionHandlerFactory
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

    /// <summary>A function for a select clause, which tells the test that a partition processes an event.</summary>
    public static class SupportOverlapSelectHook
    {
        public static Action<int, int> OnSelect { get; set; }

        public static int Select(
            int partition,
            int id)
        {
            OnSelect?.Invoke(partition, id);
            return id;
        }
    }

    public class OverlapM
    {
        public int Id { get; set; }
    }

    public class OverlapB
    {
        public int Id { get; set; }
    }

    public class OverlapU
    {
        public int Id { get; set; }
        public int K { get; set; }
    }

    public class OverlapTextU
    {
        public int Id { get; set; }
        public string K { get; set; }
    }

    public interface IOverlapOne
    {
        int Id { get; }
    }

    public interface IOverlapTwo
    {
        int Id { get; }
    }

    public class OverlapJoinU : IOverlapOne,
        IOverlapTwo
    {
        public int Id { get; set; }
    }

    public class OverlapZ
    {
        public int Id { get; set; }
    }

    public class OverlapV
    {
        public int Id { get; set; }
        public int G { get; set; }
    }

    public class OverlapW
    {
        public int Id { get; set; }
    }

    public class OverlapE
    {
        public int Id { get; set; }
    }

    public class OverlapS
    {
        public int Id { get; set; }
    }
}
