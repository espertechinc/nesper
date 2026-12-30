using System;
using System.Collections.Generic;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.compiler;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Aggregations in the measures of a match-recognize: each different one has its own value, and equal
    /// ones are computed once.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestMatchRecognizeMeasureAggregation
    {
        private const string TWO_B = "A B B C";
        private const string SOME_B = "A B+ C";

        private EPRuntime _runtime;

        [TearDown]
        public void DestroyRuntime()
        {
            _runtime?.Destroy();
            _runtime = null;
        }

        [Test]
        [TestCase("sum(B.N+1)", "sum(B.N+2)", TWO_B, -8, -6)]
        [TestCase("sum(B.N+1)", "sum(B.M+1)", TWO_B, -8, 302)]
        [TestCase("sum(B.N*2)", "sum(B.N*3)", TWO_B, -20, -30)]
        [TestCase("max(B.N+1)", "max(B.N+2)", TWO_B, 11, 12)]
        [TestCase(
            "sum(case when B.N>0 then 1 else 0 end)",
            "sum(case when B.N>-100 then 1 else 0 end)",
            TWO_B,
            1,
            2)]
        [TestCase("sum(B.N, B.N>0)", "sum(B.N, B.N>-100)", TWO_B, 10, -10)]
        [TestCase("sum(B.N+A.Id)", "sum(B.N+C.Id)", TWO_B, -10, -6)]
        [TestCase("sum(B.N+1)", "sum(B.N+2)", SOME_B, 11, 12)]
        public void DifferentAggregationsOfTheSameVariableKeepTheirOwnValues(
            string first,
            string second,
            string pattern,
            int expectedFirst,
            int expectedSecond)
        {
            var bValues = pattern == TWO_B ? new[] { (10, 100), (-20, 200) } : new[] { (10, 100) };

            var row = SendOneMatch(MakeConfiguration(), first, second, pattern, bValues);

            Assert.That(
                new[] { Convert.ToInt32(row.Get("x")), Convert.ToInt32(row.Get("y")) },
                Is.EqualTo(new[] { expectedFirst, expectedSecond }));
        }

        [Test]
        public void EqualAggregationsOfTheSameVariableAreComputedOnce()
        {
            var configuration = MakeConfiguration();
            configuration.Compiler.AddPlugInSingleRowFunction(
                "countedValue",
                typeof(MeasureCallCounter),
                nameof(MeasureCallCounter.Pass),
                ConfigurationCompilerPlugInSingleRowFunction.ValueCacheEnum.DISABLED);
            MeasureCallCounter.Reset();

            var row = SendOneMatch(
                configuration,
                "sum(countedValue(B.N+1))",
                "sum(countedValue(B.N+1))",
                TWO_B,
                new[] { (10, 100), (-20, 200) });

            Assert.That(
                new[] { Convert.ToInt32(row.Get("x")), Convert.ToInt32(row.Get("y")) },
                Is.EqualTo(new[] { -8, -8 }));
            Assert.That(MeasureCallCounter.Calls, Is.EqualTo(2), "calls, one for each B event");
        }

        private static Configuration MakeConfiguration()
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Common.AddEventType(
                "Item",
                new Dictionary<string, object> {
                    { "K", typeof(string) },
                    { "Id", typeof(int) },
                    { "N", typeof(int) },
                    { "M", typeof(int) }
                });
            return configuration;
        }

        /// <summary>
        /// Sends A with id 0, the B events and C with id 2, and returns the one output row.
        /// </summary>
        private EventBean SendOneMatch(
            Configuration configuration,
            string first,
            string second,
            string pattern,
            (int, int)[] bValues)
        {
            _runtime = EPRuntimeProvider.GetRuntime("match-measures-" + Guid.NewGuid(), configuration);
            // A and C are told apart from B by a negative M
            var compiled = EPCompilerProvider.Compiler.Compile(
                "@name('s0') select * from Item match_recognize (" +
                $"measures {first} as x, {second} as y" +
                $" pattern ({pattern})" +
                " define A as A.M = -1, B as B.M >= 0, C as C.M = -2)",
                new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);

            var rows = new List<EventBean>();
            deployment.Statements[0].Events += (
                sender,
                args) => rows.AddRange(args.NewEvents);

            Send(0, 0, -1);
            foreach (var (n, m) in bValues) {
                Send(1, n, m);
            }

            Send(2, 0, -2);

            Assert.That(rows, Has.Count.EqualTo(1), "output rows");
            return rows[0];
        }

        private void Send(
            int id,
            int n,
            int m)
        {
            _runtime.EventService.SendEventMap(
                new Dictionary<string, object> {
                    { "K", "k" },
                    { "Id", id },
                    { "N", n },
                    { "M", m }
                },
                "Item");
        }
    }

    /// <summary>
    /// A function that counts how often the statement of <see cref="TestMatchRecognizeMeasureAggregation"/>
    /// calls it.
    /// </summary>
    public static class MeasureCallCounter
    {
        private static int _calls;

        public static int Calls => Volatile.Read(ref _calls);

        public static void Reset()
        {
            Volatile.Write(ref _calls, 0);
        }

        public static int Pass(int value)
        {
            Interlocked.Increment(ref _calls);
            return value;
        }
    }
}
