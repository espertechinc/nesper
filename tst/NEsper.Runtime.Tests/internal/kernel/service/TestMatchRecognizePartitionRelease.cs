///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// The events of a context partition that has ended are not held by a <c>match_recognize</c> statement that
    /// uses <c>prev</c> and stays deployed.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestMatchRecognizePartitionRelease
    {
        private const int PARTITIONS = 500;

        public enum ContextKind
        {
            InitiatedTerminated,
            PartitionByTerminatedBy,
            Nested
        }

        [Test]
        public void EventsOfAnEndedPartitionAreReleasedWhenPrevIsUsed(
            [Values] ContextKind kind,
            [Values(false, true)] bool keepAll)
        {
            string context;
            string filter;
            switch (kind) {
                case ContextKind.InitiatedTerminated:
                    context = "initiated by PartStart as s terminated by PartEnd(K = s.K)";
                    filter = "(K = context.s.K)";
                    break;
                case ContextKind.PartitionByTerminatedBy:
                    context = "partition by K from PartEvent terminated by PartEnd";
                    filter = "";
                    break;
                default:
                    context = "context OuterCtx start @now end PartOuterEnd, " +
                              "context InnerCtx initiated by PartStart as s terminated by PartEnd(K = s.K)";
                    filter = "(K = context.InnerCtx.s.K)";
                    break;
            }

            var module =
                "create context Ctx " + context + ";\n" +
                "@name('s') context Ctx select * from PartEvent" + filter + (keepAll ? "#keepall" : "") + " " +
                "match_recognize (" +
                "  measures A.Id as a, B.Id as b" +
                "  pattern (A B)" +
                "  define B as prev(B.Id, 1) = B.Id - 1)";

            using (var runtime = new SupportItemRuntime(
                       configuration => {
                           configuration.Common.AddEventType(typeof(PartStart));
                           configuration.Common.AddEventType(typeof(PartEvent));
                           configuration.Common.AddEventType(typeof(PartEnd));
                           configuration.Common.AddEventType(typeof(PartOuterEnd));
                       })) {
                runtime.Deploy(module, _ => null, "a", "b");

                var references = new List<WeakReference>();
                for (var i = 0; i < PARTITIONS; i++) {
                    RunPartition(runtime.Events, "k" + i, references);
                }

                // one more, so that nothing recent still refers to the counted events
                RunPartition(runtime.Events, "last", new List<WeakReference>());

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                Assert.That(runtime.Rows.Count, Is.EqualTo(PARTITIONS + 1), "matches output");
                Assert.That(
                    references.Count(_ => _.IsAlive),
                    Is.LessThanOrEqualTo(10),
                    "events of ended partitions that are still alive");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunPartition(
            EPEventService events,
            string key,
            List<WeakReference> references)
        {
            events.SendEventBean(new PartStart { K = key }, "PartStart");
            for (var id = 1; id <= 2; id++) {
                var partEvent = new PartEvent { K = key, Id = id };
                references.Add(new WeakReference(partEvent));
                events.SendEventBean(partEvent, "PartEvent");
            }

            events.SendEventBean(new PartEnd { K = key }, "PartEnd");
        }
    }

    public class PartStart
    {
        public string K { get; set; }
    }

    public class PartEvent
    {
        public string K { get; set; }
        public int Id { get; set; }
    }

    public class PartEnd
    {
        public string K { get; set; }
    }

    public class PartOuterEnd
    {
    }
}
