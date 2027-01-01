///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Events sent to running partitions of a context statement are all output, with the right values, while
    /// other partitions of the same statement start and end.
    /// <para />
    /// In the load, each of several threads sends events to a partition of its own that stays alive, while other
    /// threads start a partition, send to it and end it, over and over. No event is sent while another thread
    /// starts or ends its partition.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestContextPartitionAggregationConcurrency
    {
        private const int ROUNDS = 10;
        private const int PARTITIONS = 8;
        private const int EVENTS = 5000;
        private const int CHURNERS = 2;
        private const int EXPRESSIONS = 60;

        // event ids: a long-lived partition's events are below the first short-lived id
        private const int ID_STRIDE = 10000;
        private const int SHORT_LIVED_ID = 1000000;
        private const int SHORT_LIVED_NUM = 90000;
        private const int TABLE_VALUE = 1234;

        // only a hang reaches this limit
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(120);

        public enum ContextKind
        {
            InitiatedBy,
            InitiatedByDistinct,
            PartitionBy,
            Nested
        }

        public enum AggregationKind
        {
            GroupBy,
            LeavingWindow,
            WindowOfValues,
            Subqueries
        }

        public enum ReadKind
        {
            Prior,
            Prev,
            Table
        }

        public enum JoinRead
        {
            Prior,
            Prev
        }

        [SetUp]
        public void SetUp()
        {
            SupportPartitionExceptionHandlerFactory.Reset();
        }

        [Test]
        public void EveryEventIsAggregatedAndOutputWhileOtherPartitionsStartAndEnd(
            [Values(
                ContextKind.InitiatedBy,
                ContextKind.InitiatedByDistinct,
                ContextKind.PartitionBy,
                ContextKind.Nested)]
            ContextKind kind)
        {
            string context;
            var filter = "(Key = context.s.Key)";
            switch (kind) {
                case ContextKind.InitiatedBy:
                    context = "create context Ctx initiated by SupportPartitionStart as s " +
                              "terminated by SupportPartitionEnd(Key = s.Key);\n";
                    break;
                case ContextKind.InitiatedByDistinct:
                    context = "create context Ctx initiated by distinct(s.Key) SupportPartitionStart as s " +
                              "terminated by SupportPartitionEnd(Key = s.Key);\n";
                    break;
                case ContextKind.PartitionBy:
                    context = "create context Ctx partition by Key from SupportPartitionItem, " +
                              "Key from SupportPartitionEnd terminated by SupportPartitionEnd;\n";
                    filter = "";
                    break;
                default:
                    context = "create context Ctx " +
                              "context Outer1 start @now end SupportPartitionNever, " +
                              "context Inner1 initiated by SupportPartitionStart as s " +
                              "terminated by SupportPartitionEnd(Key = s.Key);\n";
                    filter = "(Key = context.Inner1.s.Key)";
                    break;
            }

            var epl = context +
                      "@name('s0') context Ctx select Id, " +
                      Columns(i => "count(*) + " + i) +
                      " from SupportPartitionItem" + filter + ";\n";

            RunLoad(
                epl,
                (n, numBase) => Enumerable.Range(0, EXPRESSIONS).Select(i => Single(n + i)).ToArray(),
                startsByEvent: kind == ContextKind.PartitionBy);
        }

        [Test]
        public void EveryKindOfAggregationIsRightWhileOtherPartitionsStartAndEnd(
            [Values(
                AggregationKind.GroupBy,
                AggregationKind.LeavingWindow,
                AggregationKind.WindowOfValues,
                AggregationKind.Subqueries)]
            AggregationKind kind)
        {
            const string FILTER = "SupportPartitionItem(Key = context.s.Key)";
            string select;
            Func<int, int, string[]> expected;
            switch (kind) {
                case AggregationKind.GroupBy:
                    select = Columns(i => "sum(Num + " + i + ")") + " from " + FILTER + " group by Grp";
                    expected = (n, numBase) => {
                        // the group of the n-th event holds every second event up to it
                        long members = (n + 1) / 2;
                        var positions = n % 2 == 1 ? members * members : members * (members + 1);
                        var sum = members * numBase + positions;
                        return Enumerable.Range(0, EXPRESSIONS)
                            .Select(i => Single(sum + i * members))
                            .ToArray();
                    };
                    break;
                case AggregationKind.LeavingWindow:
                    select = Columns(i => "sum(Num + " + i + ")") + " from " + FILTER + "#length(1)";
                    expected = (n, numBase) => Enumerable.Range(0, EXPRESSIONS)
                        .Select(i => Single(numBase + n + i))
                        .ToArray();
                    break;
                case AggregationKind.WindowOfValues:
                    select = Columns(i => "window(Num + " + i + ")") + " from " + FILTER + "#length(2)";
                    expected = (n, numBase) => Enumerable.Range(0, EXPRESSIONS)
                        .Select(
                            i => n == 1
                                ? Single(numBase + n + i)
                                : (numBase + n - 1 + i) + "," + (numBase + n + i))
                        .ToArray();
                    break;
                default:
                    select = Columns(i => "(select sum(Num + " + i + ") from " + FILTER + "#lastevent)") +
                             " from " + FILTER;
                    expected = (n, numBase) => Enumerable.Range(0, EXPRESSIONS)
                        .Select(i => Single(numBase + n + i))
                        .ToArray();
                    break;
            }

            var epl = "create context Ctx initiated by SupportPartitionStart as s " +
                      "terminated by SupportPartitionEnd(Key = s.Key);\n" +
                      "@name('s0') context Ctx select Id, " + select + ";\n";

            RunLoad(epl, expected, startsByEvent: false);
        }

        [Test]
        public void PriorPrevAndTableReadsBesideAnAggregationAreRightWhileOtherPartitionsStartAndEnd(
            [Values(ReadKind.Prior, ReadKind.Prev, ReadKind.Table)]
            ReadKind kind)
        {
            const string FILTER = "SupportPartitionItem(Key = context.s.Key)";
            var declarations = "";
            string columns;
            var from = FILTER;
            switch (kind) {
                case ReadKind.Prior:
                    columns = Columns(i => "prior(1, Num) + " + i);
                    from += "#length(2)";
                    break;
                case ReadKind.Prev:
                    columns = Columns(i => "prev(1, Num) + " + i);
                    from += "#length(2)";
                    break;
                default:
                    declarations = "create table PartitionTable(V int);\n" +
                                   "insert into PartitionTable select Num as V from SupportPartitionFill;\n";
                    columns = Columns(i => "PartitionTable.V + " + i);
                    break;
            }

            var epl = "create context Ctx initiated by SupportPartitionStart as s " +
                      "terminated by SupportPartitionEnd(Key = s.Key);\n" +
                      declarations +
                      "@name('s0') context Ctx select Id, count(*) as c, " + columns + " from " + from + ";\n";

            Func<int, int, string[]> expected = (n, numBase) => {
                var values = Enumerable.Range(0, EXPRESSIONS)
                    .Select(
                        i => {
                            if (kind == ReadKind.Table) {
                                return Single(TABLE_VALUE + i);
                            }

                            return n == 1 ? Single(null) : Single(numBase + n - 1 + i);
                        });
                // count(*) counts the events in the window, which holds two for prior and prev
                var count = kind == ReadKind.Table ? n : Math.Min(n, 2);
                return new[] { Single(count) }.Concat(values).ToArray();
            };

            RunLoad(
                epl,
                expected,
                startsByEvent: false,
                withCount: true,
                beforeLoad: kind == ReadKind.Table
                    ? (Action<EPRuntime>) (runtime => runtime.EventService.SendEventBean(
                        new SupportPartitionFill { Num = TABLE_VALUE },
                        "SupportPartitionFill"))
                    : null);
        }

        [Test]
        public void PartitionsOfAJoinEndWithoutAnExceptionWhenOneStreamUsesPriorOrPrev(
            [Values(JoinRead.Prior, JoinRead.Prev)]
            JoinRead read)
        {
            var function = read == JoinRead.Prior ? "prior" : "prev";
            var epl = "create context Ctx initiated by SupportPartitionStart as s " +
                      "terminated by SupportPartitionEnd(Key = s.Key);\n" +
                      "@name('s0') context Ctx select a.Id as Id, count(*) as c, " + function + "(1, a.Num) as p " +
                      "from SupportPartitionItem(Key = context.s.Key)#length(2) as a, " +
                      "SupportPartitionItem(Key = context.s.Key)#lastevent as b;\n";

            var configuration = MakeConfiguration();
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var runtime = EPRuntimeProvider.GetRuntime("partition-join-" + Guid.NewGuid(), configuration);
            try {
                var statement = runtime.DeploymentService.Deploy(compiled)
                    .Statements.Single(_ => _.Name == "s0");
                var outputs = new List<string>();
                statement.Events += (
                    sender,
                    args) => {
                    foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                        outputs.Add(Text(bean.Get("Id")) + " " + Text(bean.Get("c")) + " " + Text(bean.Get("p")));
                    }
                };

                var thrown = new List<string>();
                var events = runtime.EventService;
                var ids = new[] { 1, 2 };
                foreach (var id in ids) {
                    var key = "k" + id;
                    Guarded(
                        thrown,
                        () => events.SendEventBean(new SupportPartitionStart { Key = key }, "SupportPartitionStart"));
                    Guarded(
                        thrown,
                        () => events.SendEventBean(
                            new SupportPartitionItem { Id = id, Key = key, Num = id },
                            "SupportPartitionItem"));
                    Guarded(
                        thrown,
                        () => events.SendEventBean(new SupportPartitionEnd { Key = key }, "SupportPartitionEnd"));
                }

                var handled = SupportPartitionExceptionHandlerFactory.Handled.Select(Describe).ToList();
                Assert.Multiple(
                    () => {
                        Assert.That(thrown, Is.Empty, "exceptions thrown to the sender");
                        Assert.That(handled, Is.Empty, "exceptions given to the exception handler");
                        Assert.That(
                            outputs,
                            Is.EqualTo(ids.Select(id => id + " 1 null").ToList()),
                            "outputs (id, count, earlier value)");
                    });
            }
            finally {
                runtime.Destroy();
            }
        }

        private static void RunLoad(
            string epl,
            Func<int, int, string[]> expected,
            bool startsByEvent,
            bool withCount = false,
            Action<EPRuntime> beforeLoad = null)
        {
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(MakeConfiguration()));
            var names = Enumerable.Range(0, EXPRESSIONS).Select(i => "e" + i).ToList();
            if (withCount) {
                names.Insert(0, "c");
            }

            // the expected values of each event, by partition and by position in the partition
            var cache = new ConcurrentDictionary<long, string[]>();
            string[] ExpectedFor(int id)
            {
                int numBase, n;
                if (id >= SHORT_LIVED_ID) {
                    numBase = SHORT_LIVED_NUM;
                    n = (id - SHORT_LIVED_ID) % 2 + 1;
                }
                else {
                    numBase = id / ID_STRIDE * ID_STRIDE;
                    n = id % ID_STRIDE;
                }

                return cache.GetOrAdd((long) numBase * ID_STRIDE + n, _ => expected(n, numBase));
            }

            // computed before the load, so that the listeners only compare
            for (var p = 0; p < PARTITIONS; p++) {
                for (var n = 1; n <= EVENTS + 1; n++) {
                    ExpectedFor(p * ID_STRIDE + n);
                }
            }

            ExpectedFor(SHORT_LIVED_ID);
            ExpectedFor(SHORT_LIVED_ID + 1);

            for (var round = 1; round <= ROUNDS; round++) {
                RunRound(round, compiled, names, ExpectedFor, startsByEvent, beforeLoad);
            }
        }

        private static void RunRound(
            int round,
            EPCompiled compiled,
            IList<string> names,
            Func<int, string[]> expectedFor,
            bool startsByEvent,
            Action<EPRuntime> beforeLoad)
        {
            SupportPartitionExceptionHandlerFactory.Reset();
            var runtime = EPRuntimeProvider.GetRuntime("partition-load-" + Guid.NewGuid(), MakeConfiguration());
            var hung = false;
            try {
                var statement = runtime.DeploymentService.Deploy(compiled).Statements.Single(_ => _.Name == "s0");
                var delivered = new ConcurrentDictionary<int, int>();
                var wrong = new ConcurrentQueue<string>();
                statement.Events += (
                    sender,
                    args) => {
                    foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                        try {
                            var id = (int) bean.Get("Id");
                            delivered.AddOrUpdate(id, 1, (_, count) => count + 1);
                            var values = expectedFor(id);
                            for (var i = 0; i < names.Count; i++) {
                                var actual = Text(bean.Get(names[i]));
                                if (actual != values[i]) {
                                    wrong.Enqueue(
                                        "id " + id + " " + names[i] + ": " + actual + " in place of " + values[i]);
                                    break;
                                }
                            }
                        }
                        catch (Exception ex) {
                            wrong.Enqueue("reading an output: " + Describe(ex));
                        }
                    }
                };

                var events = runtime.EventService;
                var sent = new ConcurrentQueue<int>();
                var thrown = new ConcurrentQueue<string>();

                void Send(
                    object @event,
                    string type)
                {
                    try {
                        events.SendEventBean(@event, type);
                    }
                    catch (Exception ex) {
                        thrown.Enqueue(Describe(ex));
                    }
                }

                void Start(string key)
                {
                    if (!startsByEvent) {
                        Send(new SupportPartitionStart { Key = key }, "SupportPartitionStart");
                    }
                }

                void Item(
                    int id,
                    string key,
                    int numBase,
                    int n)
                {
                    sent.Enqueue(id);
                    Send(
                        new SupportPartitionItem { Id = id, Key = key, Num = numBase + n, Grp = "g" + n % 2 },
                        "SupportPartitionItem");
                }

                var shortLived = 0;

                void ShortLived()
                {
                    var number = Interlocked.Increment(ref shortLived) - 1;
                    var key = "s" + number;
                    var id = SHORT_LIVED_ID + 2 * number;
                    Start(key);
                    Item(id, key, SHORT_LIVED_NUM, 1);
                    if (startsByEvent) {
                        Item(id + 1, key, SHORT_LIVED_NUM, 2);
                    }

                    Send(new SupportPartitionEnd { Key = key }, "SupportPartitionEnd");
                }

                beforeLoad?.Invoke(runtime);

                // one partition's whole life on this thread, which reads every output property first
                ShortLived();

                // where the first event starts the partition, it is sent here, before the load
                var first = startsByEvent ? 2 : 1;
                for (var p = 0; p < PARTITIONS; p++) {
                    Start("p" + p);
                    if (startsByEvent) {
                        Item(p * ID_STRIDE + 1, "p" + p, p * ID_STRIDE, 1);
                    }
                }

                using var release = new ManualResetEventSlim();
                var sendersLeft = PARTITIONS;
                var threads = new List<Thread>();
                for (var p = 0; p < PARTITIONS; p++) {
                    var partition = p;
                    threads.Add(
                        new Thread(
                            () => {
                                try {
                                    release.Wait();
                                    for (var n = first; n < first + EVENTS; n++) {
                                        Item(
                                            partition * ID_STRIDE + n,
                                            "p" + partition,
                                            partition * ID_STRIDE,
                                            n);
                                    }
                                }
                                finally {
                                    Interlocked.Decrement(ref sendersLeft);
                                }
                            }));
                }

                for (var c = 0; c < CHURNERS; c++) {
                    threads.Add(
                        new Thread(
                            () => {
                                release.Wait();
                                while (Volatile.Read(ref sendersLeft) > 0) {
                                    ShortLived();
                                }
                            }));
                }

                foreach (var thread in threads) {
                    thread.IsBackground = true;
                    thread.Start();
                }

                release.Set();
                var waited = Stopwatch.StartNew();
                foreach (var thread in threads) {
                    var remaining = Generous - waited.Elapsed;
                    if (!thread.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) {
                        hung = true;
                    }
                }

                var handled = SupportPartitionExceptionHandlerFactory.Handled.ToArray();
                var missing = sent.Where(id => !delivered.ContainsKey(id)).OrderBy(id => id).ToList();
                var repeated = delivered.Where(_ => _.Value != 1).Select(_ => _.Key).OrderBy(id => id).ToList();
                var unsent = delivered.Keys.Except(sent).ToList();

                Assert.Multiple(
                    () => {
                        Assert.That(hung, Is.False, "round " + round + ": the sending threads did not finish");
                        Assert.That(
                            handled.Length,
                            Is.Zero,
                            "round " + round + ": exceptions given to the exception handler, such as " +
                            Summary(handled.Select(Describe)));
                        Assert.That(
                            thrown.Count,
                            Is.Zero,
                            "round " + round + ": sends that threw, such as " + Summary(thrown));
                        Assert.That(
                            missing.Count,
                            Is.Zero,
                            "round " + round + ": events sent and not output, such as ids " +
                            string.Join(", ", missing.Take(10)));
                        Assert.That(
                            repeated.Count + unsent.Count,
                            Is.Zero,
                            "round " + round + ": events output more than once or never sent, such as ids " +
                            string.Join(", ", repeated.Concat(unsent).Take(10)));
                        Assert.That(
                            wrong.Count,
                            Is.Zero,
                            "round " + round + ": outputs with wrong values, such as " + Summary(wrong));
                    });
            }
            finally {
                // threads that hang may hold locks that destroying the runtime would wait for
                if (!hung) {
                    runtime.Destroy();
                }
            }
        }

        private static Configuration MakeConfiguration()
        {
            var configuration = new Configuration();
            var types = new[] {
                typeof(SupportPartitionStart),
                typeof(SupportPartitionItem),
                typeof(SupportPartitionEnd),
                typeof(SupportPartitionNever),
                typeof(SupportPartitionFill)
            };
            foreach (var type in types) {
                configuration.Common.AddEventType(type);
            }

            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportPartitionExceptionHandlerFactory));
            return configuration;
        }

        private static string Columns(Func<int, string> expression)
        {
            return string.Join(", ", Enumerable.Range(0, EXPRESSIONS).Select(i => expression(i) + " as e" + i));
        }

        private static string Single(long? value)
        {
            return value?.ToString() ?? "null";
        }

        private static string Text(object value)
        {
            if (value == null) {
                return "null";
            }

            if (value is IEnumerable values && !(value is string)) {
                return string.Join(",", values.Cast<object>().Select(Text));
            }

            return value.ToString();
        }

        private static void Guarded(
            ICollection<string> thrown,
            Action action)
        {
            try {
                action();
            }
            catch (Exception ex) {
                thrown.Add(Describe(ex));
            }
        }

        /// <summary>The exception and the top of its stack, with those of its causes.</summary>
        private static string Describe(Exception exception)
        {
            var text = new StringBuilder();
            for (var ex = exception; ex != null; ex = ex.InnerException) {
                text.AppendLine(ex.GetType().Name + ": " + ex.Message);
                foreach (var line in (ex.StackTrace ?? "").Split('\n').Take(6)) {
                    text.AppendLine(line.TrimEnd());
                }
            }

            return text.ToString();
        }

        private static string Summary(IEnumerable<string> items)
        {
            return string.Join("\n", items.Distinct().Take(3));
        }
    }

    public class SupportPartitionExceptionHandlerFactory : ExceptionHandlerFactory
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

    public class SupportPartitionStart
    {
        public string Key { get; set; }
    }

    public class SupportPartitionItem
    {
        public int Id { get; set; }
        public string Key { get; set; }
        public int Num { get; set; }
        public string Grp { get; set; }
    }

    public class SupportPartitionEnd
    {
        public string Key { get; set; }
    }

    public class SupportPartitionNever
    {
    }

    public class SupportPartitionFill
    {
        public int Num { get; set; }
    }
}
