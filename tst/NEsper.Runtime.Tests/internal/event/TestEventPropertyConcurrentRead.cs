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
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.@event.bean.core;
using com.espertech.esper.common.@internal.@event.bean.service;
using com.espertech.esper.common.@internal.@event.core;
using com.espertech.esper.common.@internal.@event.eventtypefactory;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.compat;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.regressionlib.support.util;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.@event
{
    /// <summary>
    ///     Several threads read the properties of an event whose type has no property getters yet.
    /// </summary>
    [TestFixture]
    public class TestEventPropertyConcurrentRead : AbstractRuntimeTest
    {
        private const int ROUNDS = 200;
        private const int THREADS = 8;
        private const int COLUMNS = 40;
        private const string TYPE_NAME = "ConcurrentlyReadEvent";

        /// <summary>
        ///     Exists only so that a wrong build fails instead of hanging.
        /// </summary>
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

        private static readonly Type[] NestedClasses = {
            typeof(ConcurrentReadNested0), typeof(ConcurrentReadNested1),
            typeof(ConcurrentReadNested2), typeof(ConcurrentReadNested3),
            typeof(ConcurrentReadNested4), typeof(ConcurrentReadNested5),
            typeof(ConcurrentReadNested6), typeof(ConcurrentReadNested7),
            typeof(ConcurrentReadNested8), typeof(ConcurrentReadNested9),
            typeof(ConcurrentReadNested10), typeof(ConcurrentReadNested11),
            typeof(ConcurrentReadNested12), typeof(ConcurrentReadNested13),
            typeof(ConcurrentReadNested14), typeof(ConcurrentReadNested15)
        };

        [TestCase("map")]
        [TestCase("objectarray")]
        [TestCase("json")]
        [TestCase("bean")]
        public void EveryThreadReadsEveryPropertyOfAFreshEventType(string representation)
        {
            var columns = Enumerable.Range(0, COLUMNS).Select(i => "p" + i).ToArray();
            var values = columns.Select(column => "value of " + column).ToArray();

            IDictionary<string, object> expected;
            string schema;
            Action<EPEventService> send;

            if (representation == "bean") {
                var bean = new ConcurrentReadBean();
                expected = ConcurrentReadBean.ExpectedValues();
                schema = $"create schema {TYPE_NAME} as {typeof(ConcurrentReadBean).FullName}";
                send = events => events.SendEventBean(bean, TYPE_NAME);
            }
            else {
                expected = new Dictionary<string, object>();
                for (var i = 0; i < COLUMNS; i++) {
                    expected.Add(columns[i], values[i]);
                }

                var declaration = string.Join(", ", columns.Select(column => column + " string"));
                schema = $"create {representation} schema {TYPE_NAME}({declaration})";

                if (representation == "map") {
                    var map = new Dictionary<string, object>(expected);
                    send = events => events.SendEventMap(map, TYPE_NAME);
                }
                else if (representation == "objectarray") {
                    var array = values.Cast<object>().ToArray();
                    send = events => events.SendEventObjectArray(array, TYPE_NAME);
                }
                else {
                    var json = "{" + string.Join(",", columns.Select((column, i) => $"\"{column}\":\"{values[i]}\"")) + "}";
                    send = events => events.SendEventJson(json, TYPE_NAME);
                }
            }

            var configuration = new Configuration(Container);
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            var compiled = EPCompilerProvider.Compiler.Compile(
                $"@public @buseventtype {schema};\n@name('s0') select * from {TYPE_NAME};\n",
                new CompilerArguments(configuration));

            var runtime = EPRuntimeProvider.GetRuntime(
                $"TestEventPropertyConcurrentRead-{Guid.NewGuid():N}",
                configuration);
            try {
                var names = expected.Keys.ToArray();
                EventBean received = null;

                AssertEveryRound(
                    () => {
                        runtime.DeploymentService.UndeployAll();
                        var deployment = runtime.DeploymentService.Deploy(compiled);
                        var listener = new SupportMTUpdateListener();
                        deployment.Statements.Single(statement => statement.Name == "s0").AddListener(listener);
                        send(runtime.EventService);
                        received = listener.AssertOneGetNewAndReset();

                        return (
                            _ => {
                                foreach (var name in names) {
                                    var value = received.Get(name);
                                    if (!Equals(expected[name], value)) {
                                        throw new InvalidProgramException(
                                            $"property {name} was read as '{value}' and not '{expected[name]}'");
                                    }
                                }
                            },
                            () => null);
                    });
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        public void EveryThreadGetsTheSameBeanTypeForAClass()
        {
            var copier = Container.Resolve<IObjectCopier>();

            AssertEveryRound(
                () => {
                    var factory = new BeanEventTypeFactoryPrivate(
                        new EventBeanTypedEventFactoryRuntime(null),
                        new EventTypeFactoryImpl(copier),
                        new BeanEventTypeStemService(
                            null,
                            null,
                            PropertyResolutionStyle.CASE_SENSITIVE,
                            AccessorStyle.NATIVE));
                    var types = new BeanEventType[THREADS][];

                    return (
                        thread => {
                            var created = new BeanEventType[NestedClasses.Length];
                            for (var i = 0; i < NestedClasses.Length; i++) {
                                created[i] = factory.GetCreateBeanType(NestedClasses[i], false);
                            }

                            types[thread] = created;
                        },
                        () => {
                            for (var i = 0; i < NestedClasses.Length; i++) {
                                var distinct = types
                                    .Where(created => created != null)
                                    .Select(created => created[i])
                                    .Distinct(ReferenceEqualityComparer.Instance)
                                    .Count();
                                if (distinct > 1) {
                                    return $"threads got {distinct} different event types for one class";
                                }
                            }

                            return null;
                        });
                });
        }

        /// <summary>
        ///     Runs the rounds on a fixed set of threads that are released together in each round.
        /// </summary>
        /// <param name="prepare">
        ///     makes the work of one round: what each thread does, and a check after all threads are done that
        ///     returns null or a description of what is wrong
        /// </param>
        private static void AssertEveryRound(Func<(Action<int>, Func<string>)> prepare)
        {
            var problems = new HashSet<string>();
            var badRounds = 0;
            var roundFailed = 0;
            Action<int> work = null;

            using var barrier = new Barrier(THREADS + 1);
            using var cancellation = new CancellationTokenSource();

            var threads = new Thread[THREADS];
            for (var i = 0; i < THREADS; i++) {
                var thread = i;
                threads[i] = new Thread(
                    () => {
                        try {
                            while (true) {
                                barrier.SignalAndWait(cancellation.Token);
                                try {
                                    work(thread);
                                }
                                catch (Exception ex) {
                                    Interlocked.Exchange(ref roundFailed, 1);
                                    lock (problems) {
                                        problems.Add(ex.GetType().Name + ": " + ex.Message);
                                    }
                                }

                                barrier.SignalAndWait(cancellation.Token);
                            }
                        }
                        catch (OperationCanceledException) {
                            // all rounds are done
                        }
                    }) { IsBackground = true };
                threads[i].Start();
            }

            try {
                for (var round = 0; round < ROUNDS; round++) {
                    var (roundWork, check) = prepare();
                    work = roundWork;
                    roundFailed = 0;

                    Assert.That(barrier.SignalAndWait(Limit), Is.True, "the threads did not start the round");
                    Assert.That(barrier.SignalAndWait(Limit), Is.True, "the threads did not finish the round");

                    var problem = check();
                    if (problem != null) {
                        lock (problems) {
                            problems.Add(problem);
                        }
                    }

                    if (problem != null || roundFailed != 0) {
                        badRounds++;
                    }
                }
            }
            finally {
                cancellation.Cancel();
                foreach (var thread in threads) {
                    thread.Join(Limit);
                }
            }

            Assert.That(
                badRounds,
                Is.Zero,
                () => $"{badRounds} of {ROUNDS} rounds went wrong:\n{string.Join("\n", problems.Take(10))}");
        }
    }

    public class ConcurrentReadBean
    {
        public string TheString => "a string";
        public int IntPrimitive => 1;
        public int? IntBoxed => 2;
        public long LongPrimitive => 3L;
        public long? LongBoxed => 4L;
        public short ShortPrimitive => 5;
        public byte BytePrimitive => 6;
        public bool BoolPrimitive => true;
        public char CharPrimitive => 'c';
        public float FloatPrimitive => 1.5f;
        public double DoublePrimitive => 2.5d;
        public decimal DecimalPrimitive => 3.5m;

        public ConcurrentReadNested0 P0 { get; } = new ConcurrentReadNested0();
        public ConcurrentReadNested1 P1 { get; } = new ConcurrentReadNested1();
        public ConcurrentReadNested2 P2 { get; } = new ConcurrentReadNested2();
        public ConcurrentReadNested3 P3 { get; } = new ConcurrentReadNested3();
        public ConcurrentReadNested4 P4 { get; } = new ConcurrentReadNested4();
        public ConcurrentReadNested5 P5 { get; } = new ConcurrentReadNested5();
        public ConcurrentReadNested6 P6 { get; } = new ConcurrentReadNested6();
        public ConcurrentReadNested7 P7 { get; } = new ConcurrentReadNested7();
        public ConcurrentReadNested8 P8 { get; } = new ConcurrentReadNested8();
        public ConcurrentReadNested9 P9 { get; } = new ConcurrentReadNested9();
        public ConcurrentReadNested10 P10 { get; } = new ConcurrentReadNested10();
        public ConcurrentReadNested11 P11 { get; } = new ConcurrentReadNested11();
        public ConcurrentReadNested12 P12 { get; } = new ConcurrentReadNested12();
        public ConcurrentReadNested13 P13 { get; } = new ConcurrentReadNested13();
        public ConcurrentReadNested14 P14 { get; } = new ConcurrentReadNested14();
        public ConcurrentReadNested15 P15 { get; } = new ConcurrentReadNested15();

        /// <summary>
        ///     The property names to read, simple, dynamic and nested, each with its value.
        /// </summary>
        public static IDictionary<string, object> ExpectedValues()
        {
            var expected = new Dictionary<string, object> {
                { "TheString", "a string" },
                { "IntPrimitive", 1 },
                { "IntBoxed", 2 },
                { "LongPrimitive", 3L },
                { "LongBoxed", 4L },
                { "ShortPrimitive", (short) 5 },
                { "BytePrimitive", (byte) 6 },
                { "BoolPrimitive", true },
                { "CharPrimitive", 'c' },
                { "FloatPrimitive", 1.5f },
                { "DoublePrimitive", 2.5d },
                { "DecimalPrimitive", 3.5m },
                { "TheString?", "a string" },
                { "IntPrimitive?", 1 },
                { "IntBoxed?", 2 },
                { "LongPrimitive?", 3L },
                { "DoublePrimitive?", 2.5d },
                { "BoolPrimitive?", true }
            };

            for (var i = 0; i < 16; i++) {
                expected.Add("P" + i + ".V", i);
            }

            return expected;
        }
    }

    public class ConcurrentReadNested0
    {
        public int V => 0;
    }

    public class ConcurrentReadNested1
    {
        public int V => 1;
    }

    public class ConcurrentReadNested2
    {
        public int V => 2;
    }

    public class ConcurrentReadNested3
    {
        public int V => 3;
    }

    public class ConcurrentReadNested4
    {
        public int V => 4;
    }

    public class ConcurrentReadNested5
    {
        public int V => 5;
    }

    public class ConcurrentReadNested6
    {
        public int V => 6;
    }

    public class ConcurrentReadNested7
    {
        public int V => 7;
    }

    public class ConcurrentReadNested8
    {
        public int V => 8;
    }

    public class ConcurrentReadNested9
    {
        public int V => 9;
    }

    public class ConcurrentReadNested10
    {
        public int V => 10;
    }

    public class ConcurrentReadNested11
    {
        public int V => 11;
    }

    public class ConcurrentReadNested12
    {
        public int V => 12;
    }

    public class ConcurrentReadNested13
    {
        public int V => 13;
    }

    public class ConcurrentReadNested14
    {
        public int V => 14;
    }

    public class ConcurrentReadNested15
    {
        public int V => 15;
    }
} // end of namespace
