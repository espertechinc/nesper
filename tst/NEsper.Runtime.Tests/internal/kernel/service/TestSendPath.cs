using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.compiler;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.common.client.metric;
using com.espertech.esper.common.@internal.statement.dispatch;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compat.threading.threadlocal;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// What sending an event costs, and what it must keep doing: allocation per event, dispatch log lines,
    /// statement metrics, statement locking and per-thread state, on a runtime and in a stage.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestSendPath
    {
        private const string BEAN = "SupportBean";
        private const string GATE = "sendPathGate";

        private const string NO_MATCH = "select * from SupportBean(IntPrimitive=99)";
        private const string STATELESS = "select * from SupportBean";
        private const string WINDOW_100 = "select avg(IntPrimitive) from SupportBean#length(100)";
        private const string WINDOW_5 = "select avg(IntPrimitive) from SupportBean#length(5)";
        private const string SELF_JOIN =
            "select a.IntPrimitive from SupportBean#lastevent a, SupportBean#lastevent b";

        private const string GATED_COUNT =
            "@Hint('DISABLE_WHEREEXPR_MOVETO_FILTER') " +
            "select count(*) as c from SupportBean#keepall where " + GATE + "(IntPrimitive)";

        private const int WARMUP_SENDS = 100_000;
        private const int BLOCK_SENDS = 10_000;
        private const int BLOCKS = 5;

        // only a hang reaches this
        private static readonly TimeSpan HangLimit = TimeSpan.FromSeconds(30);

        // how long a send that should be held back is given to get through
        private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(500);

        private EPRuntime _runtime;

        [TearDown]
        public void DestroyRuntime()
        {
            SendPathLogSetup.StopRecording();
            SendPathGate.Body = null;
            _runtime?.Destroy();
            _runtime = null;
        }

        // --- allocation per event

        [Test]
        [TestCase(NO_MATCH, false, 72)]
        [TestCase(STATELESS, false, 176)]
        [TestCase(STATELESS, true, 224)]
        [TestCase(WINDOW_100, true, 712)]
        [TestCase(SELF_JOIN, true, 7912)]
        public void SendAllocatesOnlyWhatItNeeds(
            string epl,
            bool withListener,
            int ceiling)
        {
            AssertAllocation(false, epl, withListener, ceiling);
        }

        [Test]
        [TestCase(NO_MATCH, false, 160)]
        [TestCase(STATELESS, false, 264)]
        [TestCase(STATELESS, true, 312)]
        [TestCase(WINDOW_100, true, 800)]
        [TestCase(SELF_JOIN, true, 5984)]
        public void SendInAStageAllocatesOnlyWhatItNeeds(
            string epl,
            bool withListener,
            int ceiling)
        {
            AssertAllocation(true, epl, withListener, ceiling);
        }

        private void AssertAllocation(
            bool staged,
            string epl,
            bool withListener,
            int ceiling)
        {
            var configuration = MakeConfiguration();
            var (statement, events) = Deploy(configuration, epl, staged);
            var invocations = 0L;
            if (withListener) {
                statement.Events += (
                    sender,
                    args) => invocations++;
            }

            var bean = new SupportBean("E1", 1);

            Send(events, bean, WARMUP_SENDS);
            Thread.Sleep(300); // lets tiered compilation finish
            Send(events, bean, WARMUP_SENDS);

            var lowest = double.MaxValue;
            for (var block = 0; block < BLOCKS; block++) {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Send(events, bean, BLOCK_SENDS);
                var after = GC.GetAllocatedBytesForCurrentThread();
                lowest = Math.Min(lowest, (after - before) / (double) BLOCK_SENDS);
            }

            Assert.That(lowest, Is.LessThanOrEqualTo(ceiling), "bytes allocated per event");
            if (withListener) {
                Assert.That(invocations, Is.EqualTo(2L * WARMUP_SENDS + BLOCKS * BLOCK_SENDS), "listener calls");
            }
        }

        private static void Send(
            EPEventService events,
            SupportBean bean,
            int count)
        {
            for (var i = 0; i < count; i++) {
                events.SendEventBean(bean, BEAN);
            }
        }

        // --- dispatch log lines

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void InfoLogStillShowsEachDispatch(bool staged)
        {
            var (statement, events) = Deploy(MakeConfiguration(), STATELESS, staged);
            statement.Events += (
                sender,
                args) => SendPathLogSetup.Mark("listener");

            var record = SendPathLogSetup.StartRecording();
            events.SendEventBean(new SupportBean("E1", 1), BEAN);
            events.SendEventBean(new SupportBean("E2", 2), BEAN);
            var lines = record.ToArray();
            SendPathLogSetup.StopRecording();

            var each = new[] {
                "DispatchFromQueue - starting",
                "listener",
                "DispatchFromQueue - ending"
            };
            Assert.That(lines, Is.EqualTo(each.Concat(each).ToArray()));
        }

        // --- statement metrics

        [Test]
        [TestCase(STATELESS)]
        [TestCase(WINDOW_5)]
        [TestCase(SELF_JOIN)]
        public void StatementMetricsCountEverySend(string epl)
        {
            var configuration = MakeConfiguration();
            configuration.Runtime.MetricsReporting.IsEnableMetricsReporting = true;
            var (statement, events) = Deploy(configuration, epl, false);
            statement.Events += (
                sender,
                args) => {
            };

            for (var i = 0; i < 7; i++) {
                events.SendEventBean(new SupportBean("E" + i, i), BEAN);
            }

            var found = new List<StatementMetric>();
            _runtime.MetricsService.EnumerateStatementGroups(
                group => group.IterateStatements(
                    entry => {
                        if (entry.Metric.StatementName == statement.Name) {
                            found.Add(entry.Metric);
                        }
                    }));

            Assert.That(found, Has.Count.EqualTo(1), "metric entries for the statement");
            var metric = found[0];
            Assert.That(metric.NumInput, Is.EqualTo(7), "input events");
            Assert.That(metric.OutputIStreamCount, Is.EqualTo(7), "insert-stream rows");
            Assert.That(metric.OutputRStreamCount, Is.EqualTo(0), "remove-stream rows");
            Assert.That(metric.PerformanceMetrics.TotalTime, Is.GreaterThan(TimeSpan.Zero), "total time");
        }

        // --- statement locking

        [Test]
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ConcurrentSendsToOneStatementAreCountedOnce(
            bool staged,
            bool fairLock)
        {
            const int threadCount = 8;
            const int sendsPerThread = 5_000;

            var configuration = MakeConfiguration();
            configuration.Runtime.Execution.IsFairlock = fairLock;
            var (statement, events) = Deploy(configuration, "select count(*) as c from SupportBean", staged);

            var counts = new ConcurrentBag<long>();
            statement.Events += (
                sender,
                args) => {
                foreach (var row in args.NewEvents) {
                    counts.Add((long) row.Get("c"));
                }
            };

            var errors = new ConcurrentQueue<Exception>();
            using var start = new ManualResetEventSlim();
            var threads = new Thread[threadCount];
            for (var t = 0; t < threadCount; t++) {
                threads[t] = StartThread(
                    () => {
                        start.Wait();
                        var bean = new SupportBean("E1", 1);
                        for (var i = 0; i < sendsPerThread; i++) {
                            events.SendEventBean(bean, BEAN);
                        }
                    },
                    errors);
            }

            start.Set();
            foreach (var thread in threads) {
                Assert.That(thread.Join(TimeSpan.FromMinutes(3)), Is.True, "a sending thread hangs");
            }

            Assert.That(errors, Is.Empty, "a send threw");
            Assert.That(
                counts.OrderBy(c => c).ToArray(),
                Is.EqualTo(Enumerable.Range(1, threadCount * sendsPerThread).Select(i => (long) i).ToArray()));
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void NestedSendKeepsTheStatementLocked(bool staged)
        {
            var configuration = MakeConfiguration();
            AddGate(configuration, false);
            var (_, events) = Deploy(configuration, GATED_COUNT, staged);

            var errors = new ConcurrentQueue<Exception>();
            using var nestedCompleted = new ManualResetEventSlim();
            using var thirdSending = new ManualResetEventSlim();
            using var firstReturning = new ManualResetEventSlim();
            using var thirdEvaluated = new ManualResetEventSlim();
            var thirdEvaluatedEarly = false;
            var firstSeen = 0;
            Thread third = null;

            SendPathGate.Body = value => {
                if (value == 3) {
                    if (!firstReturning.IsSet) {
                        thirdEvaluatedEarly = true;
                    }

                    thirdEvaluated.Set();
                }
                else if (value == 1 && Interlocked.Exchange(ref firstSeen, 1) == 0) {
                    events.SendEventBean(new SupportBean("E2", 2), BEAN);
                    nestedCompleted.Set();

                    third = StartThread(
                        () => {
                            thirdSending.Set();
                            events.SendEventBean(new SupportBean("E3", 3), BEAN);
                        },
                        errors);
                    thirdSending.Wait(HangLimit);
                    Thread.Sleep(ShortWait);
                    firstReturning.Set();
                }

                return true;
            };

            var first = StartThread(() => events.SendEventBean(new SupportBean("E1", 1), BEAN), errors);

            Assert.That(first.Join(HangLimit), Is.True, "the first send hangs");
            Assert.That(nestedCompleted.IsSet, Is.True, "the nested send did not complete");
            Assert.That(third.Join(HangLimit), Is.True, "the third send hangs");
            Assert.That(errors, Is.Empty, "a send threw");
            Assert.That(thirdEvaluated.IsSet, Is.True, "the third event was never evaluated");
            Assert.That(thirdEvaluatedEarly, Is.False, "the third event got in before the first call returned");
        }

        [Test]
        [TestCase(false, false, false)]
        [TestCase(false, false, true)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        public void StatementLockIsReleasedOnceWhateverEndsItsUse(
            bool enumerator,
            bool staged,
            bool fairLock)
        {
            var configuration = MakeConfiguration();
            configuration.Runtime.Execution.IsFairlock = fairLock;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SendPathExceptionHandlerFactory));
            AddGate(configuration, true);
            SendPathExceptionHandlerFactory.Reset();
            SendPathGate.Body = value => {
                if (value == 13) {
                    throw new EPException("thrown by the test function");
                }

                return true;
            };

            var (statement, events) = Deploy(configuration, GATED_COUNT, staged);

            if (enumerator) {
                AssertEnumeratorReleasesOnce(statement, events);
            }
            else {
                events.SendEventBean(new SupportBean("E13", 13), BEAN);
                Assert.That(SendPathExceptionHandlerFactory.Calls, Is.EqualTo(1), "exception handler calls");
                AssertCompletes(new Sender(events), "the send after the statement threw");
            }
        }

        private static void AssertEnumeratorReleasesOnce(
            EPStatement statement,
            EPEventService events)
        {
            var first = statement.GetSafeEnumerator();
            var firstOpen = true;
            try {
                var held = new Sender(events);
                Assert.That(held.Join(ShortWait), Is.False, "a send got through an open enumerator");

                firstOpen = false;
                first.Dispose();
                AssertCompletes(held, "the send held by the first enumerator");

                Assert.DoesNotThrow(() => first.Dispose(), "disposing a second time");
                AssertCompletes(new Sender(events), "the send after the second dispose");
            }
            finally {
                if (firstOpen) {
                    first.Dispose();
                }
            }

            var second = statement.GetSafeEnumerator();
            var secondOpen = true;
            try {
                var held = new Sender(events);
                Assert.That(held.Join(ShortWait), Is.False, "a send got through the next enumerator");

                secondOpen = false;
                second.Dispose();
                AssertCompletes(held, "the send held by the second enumerator");
                AssertCompletes(new Sender(events), "the send after the second enumerator");
            }
            finally {
                if (secondOpen) {
                    second.Dispose();
                }
            }
        }

        private static void AssertCompletes(
            Sender sender,
            string what)
        {
            Assert.That(sender.Join(HangLimit), Is.True, what + " hangs");
            Assert.That(sender.Errors, Is.Empty, what + " threw");
        }

        // --- per-thread state

        [Test]
        public void PerThreadStateDoesNotUseDataSlots()
        {
            var assemblies = new[] {
                typeof(SystemThreadLocalFactory).Assembly,
                typeof(DispatchService).Assembly,
                typeof(EPRuntimeProvider).Assembly
            };
            Assert.That(
                assemblies.Select(a => a.GetName().Name),
                Is.EquivalentTo(new[] { "NEsper.Compat", "NEsper.Common", "NEsper.Runtime" }));

            const BindingFlags all =
                BindingFlags.Instance |
                BindingFlags.Static |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;

            var fields = assemblies
                .SelectMany(assembly => assembly.GetTypes())
                .SelectMany(type => type.GetFields(all))
                .Where(field => field.FieldType == typeof(LocalDataStoreSlot))
                .Select(field => field.DeclaringType?.FullName + "." + field.Name)
                .ToArray();

            Assert.That(fields, Is.Empty, "fields that hold a data slot");
        }

        // --- support

        private static Configuration MakeConfiguration()
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Common.AddEventType(typeof(SupportBean));
            return configuration;
        }

        private static void AddGate(
            Configuration configuration,
            bool rethrowExceptions)
        {
            configuration.Compiler.AddPlugInSingleRowFunction(
                GATE,
                typeof(SendPathGate),
                nameof(SendPathGate.Check),
                ConfigurationCompilerPlugInSingleRowFunction.ValueCacheEnum.DISABLED,
                ConfigurationCompilerPlugInSingleRowFunction.FilterOptimizableEnum.ENABLED,
                rethrowExceptions);
        }

        /// <summary>
        /// Deploys one statement and returns it with the event service that reaches it: the runtime's, or
        /// that of the stage the deployment was moved to.
        /// </summary>
        private (EPStatement, EPEventService) Deploy(
            Configuration configuration,
            string epl,
            bool staged)
        {
            _runtime = EPRuntimeProvider.GetRuntime("sendpath-" + Guid.NewGuid(), configuration);
            var compiled = EPCompilerProvider.Compiler.Compile(
                "@name('s0') " + epl,
                new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);
            var statement = deployment.Statements[0];
            if (!staged) {
                return (statement, _runtime.EventService);
            }

            var stage = _runtime.StageService.GetStage("sendpath-stage");
            stage.Stage(new[] { deployment.DeploymentId });
            return (statement, stage.EventService);
        }

        private static Thread StartThread(
            Action action,
            ConcurrentQueue<Exception> errors)
        {
            var thread = new Thread(
                () => {
                    try {
                        action();
                    }
                    catch (Exception e) {
                        errors.Enqueue(e);
                    }
                }) {
                IsBackground = true
            };
            thread.Start();
            return thread;
        }

        /// <summary>
        /// One event sent from a thread of its own.
        /// </summary>
        private class Sender
        {
            private readonly Thread _thread;

            public Sender(EPEventService events)
            {
                _thread = StartThread(() => events.SendEventBean(new SupportBean("E1", 1), BEAN), Errors);
            }

            public ConcurrentQueue<Exception> Errors { get; } = new ConcurrentQueue<Exception>();

            public bool Join(TimeSpan limit)
            {
                return _thread.Join(limit);
            }
        }
    }

    /// <summary>
    /// The function that the statements of <see cref="TestSendPath"/> call from inside their where-clause.
    /// </summary>
    public static class SendPathGate
    {
        public static Func<int, bool> Body { get; set; }

        public static bool Check(int value)
        {
            return Body?.Invoke(value) ?? true;
        }
    }

    /// <summary>
    /// Counts the calls of the runtime's exception handler, and swallows the exception.
    /// </summary>
    public class SendPathExceptionHandlerFactory : ExceptionHandlerFactory
    {
        private static int _calls;

        public static int Calls => Volatile.Read(ref _calls);

        public static void Reset()
        {
            Volatile.Write(ref _calls, 0);
        }

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => Interlocked.Increment(ref _calls);
        }
    }
}
