using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.common;
using com.espertech.esper.common.client.configuration.compiler;
using com.espertech.esper.common.@internal.compile.stage1.spec;
using com.espertech.esper.common.@internal.epl.script.core;
using com.espertech.esper.common.@internal.settings;
using com.espertech.esper.compat;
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

        [Test]
        [TestCase(
            "sum(case when B.S is null then 1 else 0 end)",
            "sum(case when B.S = null then 1 else 0 end)",
            1,
            0)]
        [TestCase(
            "sum(case when B.S = null then 1 else 0 end)",
            "sum(case when B.S is null then 1 else 0 end)",
            0,
            1)]
        [TestCase(
            "sum(case when B.S is not null then 1 else 0 end)",
            "sum(case when B.S != null then 1 else 0 end)",
            1,
            0)]
        [TestCase(
            "sum(case when B.N in [10:50] then 1 else 0 end)",
            "sum(case when B.N in (10:50] then 1 else 0 end)",
            2,
            1)]
        [TestCase(
            "sum(case when B.N in [0:30] then 1 else 0 end)",
            "sum(case when B.N in [0:30) then 1 else 0 end)",
            2,
            1)]
        [TestCase("sum(B.N, B.N in [10:50])", "sum(B.N, B.N in (10:50])", 40, 30)]
        [TestCase("sum(B.N+?:p1:int)", "sum(B.N+?:p2:int)", 42, 44)]
        [TestCase("sum(B.N+?::int)", "sum(B.N+?::int)", 42, 44)]
        [TestCase("sum(getA(new {a=B.N,b=B.M}))", "sum(getA(new {b=B.N,a=B.M}))", 40, 300)]
        [TestCase("sum(add2(B.N,?::int))", "sum(add2(B.N,?::int))", 42, 44)]
        [TestCase("sum(add2(B.N,?::int))", "max(add2(B.N,?::int))", 42, 32)]
        public void AggregationsThatDifferInsideANodeKeepTheirOwnValues(
            string first,
            string second,
            int expectedFirst,
            int expectedSecond)
        {
            var configuration = MakeConfiguration();
            AddStructReader(configuration);
            var declarations = "";
            if (first.Contains("add2")) {
                configuration.Common.Scripting.AddEngine(typeof(MeasureAddScriptEngine));
                declarations = "expression int js:add2(a,b) [ a+b ] ";
            }

            var rows = Deploy(
                configuration,
                declarations +
                "select * from Item match_recognize (" +
                $"measures {first} as x, {second} as y" +
                $" pattern ({TWO_B})" +
                " define A as A.M = -1, B as B.M >= 0, C as C.M = -2)");

            Send(0, 0, -1);
            Send(1, 10, 100);
            Send(1, 30, 200, "q");
            Send(2, 0, -2);

            Assert.That(rows, Has.Count.EqualTo(1), "output rows");
            Assert.That(
                new[] { Convert.ToInt32(rows[0].Get("x")), Convert.ToInt32(rows[0].Get("y")) },
                Is.EqualTo(new[] { expectedFirst, expectedSecond }));
        }

        [Test]
        [TestCase(
            "sum(case when B.S is null then 1 else 0 end)",
            "sum(case when B.S = null then 1 else 0 end)",
            1,
            0)]
        [TestCase(
            "sum(case when B.N in [10:50] then 1 else 0 end)",
            "sum(case when B.N in (10:50] then 1 else 0 end)",
            2,
            1)]
        [TestCase("sum(B.N+?:p1:int)", "sum(B.N+?:p2:int)", 42, 44)]
        [TestCase("sum(getA(new {a=B.N,b=B.M}))", "sum(getA(new {b=B.N,a=B.M}))", 40, 300)]
        public void AggregationsOfAPlainSelectThatDifferInsideANodeKeepTheirOwnValues(
            string first,
            string second,
            int expectedFirst,
            int expectedSecond)
        {
            var configuration = MakeConfiguration();
            AddStructReader(configuration);

            var rows = Deploy(configuration, $"select {first} as x, {second} as y from Item as B");

            Send(1, 10, 100);
            Send(1, 30, 200, "q");

            Assert.That(rows, Has.Count.EqualTo(2), "output rows");
            Assert.That(
                new[] { Convert.ToInt32(rows[1].Get("x")), Convert.ToInt32(rows[1].Get("y")) },
                Is.EqualTo(new[] { expectedFirst, expectedSecond }));
        }

        [Test]
        public void ARepeatedExpressionWithAnUnnamedParameterIsStillRecognised()
        {
            var ordered = Deploy(
                MakeConfiguration(),
                "select N, sum(M*?::int) as s from Item#length_batch(4)" +
                " group by N order by sum(M*?::int) desc");
            SendBatch();

            Assert.That(
                ordered.Select(row => (Convert.ToInt32(row.Get("N")), Convert.ToInt32(row.Get("s")))),
                Is.EqualTo(new[] { (30, 12), (10, 3) }),
                "ordered by the repeated aggregation");

            DestroyRuntime();

            var rolledUp = Deploy(
                MakeConfiguration(),
                "select grouping(N+?::int) as g, sum(M) as s from Item#length_batch(4)" +
                " group by rollup(N+?::int)");
            SendBatch();

            Assert.That(
                rolledUp.Select(row => (Convert.ToInt32(row.Get("g")), Convert.ToInt32(row.Get("s")))),
                Is.EquivalentTo(new[] { (0, 3), (0, 12), (1, 15) }),
                "grouping of the repeated expression");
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
                    { "M", typeof(int) },
                    { "S", typeof(string) }
                });
            return configuration;
        }

        private static void AddStructReader(Configuration configuration)
        {
            configuration.Compiler.AddPlugInSingleRowFunction(
                "getA",
                typeof(MeasureStructReader),
                nameof(MeasureStructReader.GetA));
        }

        /// <summary>
        /// Gives each substitution parameter that the statement lists its position as the value: 1, 2, ...
        /// </summary>
        private static DeploymentOptions NumberedParameters()
        {
            return new DeploymentOptions().WithStatementSubstitutionParameter(
                context => {
                    var names = context.SubstitutionParameterNames;
                    if (names != null && names.Count > 0) {
                        foreach (var entry in names) {
                            context.SetObject(entry.Key, entry.Value);
                        }

                        return;
                    }

                    var count = context.SubstitutionParameterTypes?.Length ?? 0;
                    for (var index = 1; index <= count; index++) {
                        context.SetObject(index, index);
                    }
                });
        }

        /// <summary>
        /// Compiles and deploys the statement and returns the list that collects its output rows.
        /// </summary>
        private List<EventBean> Deploy(
            Configuration configuration,
            string epl)
        {
            _runtime = EPRuntimeProvider.GetRuntime("match-measures-" + Guid.NewGuid(), configuration);
            var compiled = EPCompilerProvider.Compiler.Compile(
                "@name('s0') " + epl,
                new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled, NumberedParameters());

            var rows = new List<EventBean>();
            deployment.Statements[0].Events += (
                sender,
                args) => rows.AddRange(args.NewEvents);
            return rows;
        }

        private void SendBatch()
        {
            Send(0, 10, 1);
            Send(1, 10, 2);
            Send(2, 30, 4);
            Send(3, 30, 8);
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
            int m,
            string s = null)
        {
            _runtime.EventService.SendEventMap(
                new Dictionary<string, object> {
                    { "K", "k" },
                    { "Id", id },
                    { "N", n },
                    { "M", m },
                    { "S", s }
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

    /// <summary>
    /// A function that reads column <c>a</c> of the value that <c>new {...}</c> builds.
    /// </summary>
    public static class MeasureStructReader
    {
        public static int GetA(object value)
        {
            return Convert.ToInt32(((IDictionary<string, object>) value)["a"]);
        }
    }

    /// <summary>
    /// A script engine whose every script adds its parameters <c>a</c> and <c>b</c>.
    /// </summary>
    public class MeasureAddScriptEngine : ScriptingEngine
    {
        public string Language => "javascript";

        public string LanguagePrefix => "js";

        public void Initialize(
            TypeResolver typeResolver,
            ConfigurationCommonScripting scriptingConfiguration)
        {
        }

        public Func<ScriptArgs, object> Compile(
            ExpressionScriptProvided expressionScript,
            ImportService importService)
        {
            return args => Convert.ToInt32(args.GetParameter("a")) + Convert.ToInt32(args.GetParameter("b"));
        }

        public void Verify(ExpressionScriptProvided script)
        {
        }
    }
}
