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
    /// Delivery of an event whose statement changes its filters after the event was matched and before the
    /// statement processed it, because the statement's context ends a partition in between.
    /// <para />
    /// The order is controlled through the filter service's lock: each time the sending thread releases the read
    /// side, which it does after matching the event, another thread sends the ending event and the sending thread
    /// waits for that send to finish.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestFilterFaultDelivery
    {
        private const int RESTARTS = 100;

        // only a hang reaches this limit; it is below the default lock timeout
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();
        private ConcurrentQueue<Exception> _failures;
        private volatile Thread _sender;
        private Action _whilePending;
        private int _changes;

        [SetUp]
        public void SetUp()
        {
            _failures = new ConcurrentQueue<Exception>();
            _sender = null;
            _whilePending = null;
            _changes = 0;
            SupportFilterFaultExceptionHandlerFactory.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _sender = null;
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

        public enum Statement
        {
            SelfJoin,
            PrioritizedExecution
        }

        public enum ContextStart
        {
            Pattern,
            Event
        }

        [Test]
        public void EventIsCountedOnceWhenContextRestartsRepeatedlyWhilePending([Values(false, true)] bool inStage)
        {
            AssertCountedOnce(
                MakeConfiguration(),
                "select count(*) as cnt from FilterFaultEvent",
                inStage);
        }

        [Test]
        public void EventIsCountedOnceInSelfJoinOrPrioritizedExecutionWhenContextRestartsRepeatedly(
            [Values(Statement.SelfJoin, Statement.PrioritizedExecution)]
            Statement statement,
            [Values(false, true)] bool inStage)
        {
            var configuration = MakeConfiguration();
            string select;
            if (statement == Statement.SelfJoin) {
                select = "select count(*) as cnt from FilterFaultEvent#keepall as a, FilterFaultEvent#keepall as b";
            }
            else {
                configuration.Runtime.Execution.IsPrioritized = true;
                select = "select count(*) as cnt from FilterFaultEvent";
            }

            AssertCountedOnce(configuration, select, inStage);
        }

        [Test]
        public void EventIsNotDeliveredWhenContextEndedWhilePending(
            [Values(ContextStart.Pattern, ContextStart.Event)]
            ContextStart contextStart,
            [Values(false, true)] bool inStage)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var start = contextStart == ContextStart.Pattern
                ? "pattern [FilterFaultStartEvent]"
                : "FilterFaultStartEvent";
            var deployment = Deploy(
                runtime,
                configuration,
                "create context Gated start " + start + " end FilterFaultEndEvent;\n" +
                "@name('out') context Gated select * from FilterFaultEvent;\n");

            var received = new ConcurrentQueue<object>();
            Listen(deployment, bean => received.Enqueue(bean.Underlying));
            var events = EventsFor(runtime, deployment, inStage);
            Send(events, new FilterFaultStartEvent());

            SendAndChangeWhilePending(events, new FilterFaultEvent(), new FilterFaultEndEvent(), 1);

            Assert.That(Failures(), Is.Empty, "failures of the sends");
            Assert.That(received, Is.Empty, "events delivered after the context ended");
            Assert.That(_changes, Is.EqualTo(1), "times the context ended while the event was pending");

            Send(events, new FilterFaultStartEvent());
            var second = new FilterFaultEvent();
            Send(events, second);

            Assert.That(Failures(), Is.Empty, "failures of the sends");
            Assert.That(received, Is.EqualTo(new object[] { second }), "events delivered after the context started again");
        }

        private void AssertCountedOnce(
            Configuration configuration,
            string select,
            bool inStage)
        {
            var runtime = MakeRuntime(configuration);
            var deployment = Deploy(
                runtime,
                configuration,
                "create context Restart start @now end FilterFaultEndEvent;\n" +
                "@name('out') context Restart " + select + " output snapshot when terminated;\n");

            var outputs = new ConcurrentQueue<long>();
            Listen(deployment, bean => outputs.Enqueue((long) bean.Get("cnt")));
            var events = EventsFor(runtime, deployment, inStage);

            SendAndChangeWhilePending(events, new FilterFaultEvent(), new FilterFaultEndEvent(), RESTARTS);
            Send(events, new FilterFaultEndEvent());

            Assert.That(Failures(), Is.Empty, "failures of the sends");
            Assert.That(outputs.Sum(), Is.EqualTo(1L), "events counted across all partitions");
            Assert.That(_changes, Is.EqualTo(RESTARTS), "restarts while the event was pending");
            Assert.That(outputs.Count, Is.EqualTo(RESTARTS + 1), "outputs, one for each ending event");
            Assert.That(outputs.Last(), Is.EqualTo(1L), "count of the last partition");
        }

        /// <summary>
        /// Sends an event on its own thread. Each time the event has been matched, and at most
        /// <paramref name="times" /> times, another thread sends <paramref name="change" /> before the sending
        /// thread goes on.
        /// </summary>
        private void SendAndChangeWhilePending(
            EPEventService events,
            object theEvent,
            object change,
            int times)
        {
            _whilePending = () => {
                if (_changes >= times) {
                    return;
                }

                if (Run(() => Send(events, change), "a send while the event was pending")) {
                    _changes++;
                }
                else {
                    _sender = null;
                }
            };

            Run(
                () => {
                    _sender = Thread.CurrentThread;
                    try {
                        Send(events, theEvent);
                    }
                    finally {
                        _sender = null;
                    }
                },
                "the send of the pending event");
        }

        /// <summary>Runs an action on a new thread and waits for it; false if it did not finish.</summary>
        private bool Run(
            Action action,
            string what)
        {
            var failures = _failures;
            var thread = new Thread(
                () => {
                    try {
                        action();
                    }
                    catch (Exception ex) {
                        failures.Enqueue(ex);
                    }
                }) { IsBackground = true };
            thread.Start();
            if (thread.Join(Generous)) {
                return true;
            }

            failures.Enqueue(new TimeoutException(what + " did not complete"));
            return false;
        }

        private void Send(
            EPEventService events,
            object theEvent)
        {
            try {
                events.SendEventBean(theEvent, theEvent.GetType().Name);
            }
            catch (Exception ex) {
                _failures.Enqueue(ex);
            }
        }

        /// <summary>Exceptions thrown by the sends, and those the runtime gave to its exception handler.</summary>
        private IList<Exception> Failures()
        {
            return _failures.Concat(SupportFilterFaultExceptionHandlerFactory.Handled).ToList();
        }

        private void AfterReadRelease()
        {
            if (ReferenceEquals(Thread.CurrentThread, _sender)) {
                _whilePending();
            }
        }

        private Configuration MakeConfiguration()
        {
            var configuration = new Configuration();
            configuration.Common.AddEventType(typeof(FilterFaultEvent));
            configuration.Common.AddEventType(typeof(FilterFaultStartEvent));
            configuration.Common.AddEventType(typeof(FilterFaultEndEvent));
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportFilterFaultExceptionHandlerFactory));

            var manager = (DefaultReaderWriterLockManager) configuration.Container.Resolve<IReaderWriterLockManager>();
            manager.RegisterCategoryLock(
                typeof(FilterServiceLockCoarse).FullName,
                timeout => new ReadReleaseLock(timeout, AfterReadRelease));
            return configuration;
        }

        private EPRuntime MakeRuntime(Configuration configuration)
        {
            var runtime = EPRuntimeProvider.GetRuntime("filter-fault-delivery-" + Guid.NewGuid(), configuration);
            _runtimes.Add(runtime);
            return runtime;
        }

        private static EPDeployment Deploy(
            EPRuntime runtime,
            Configuration configuration,
            string epl)
        {
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            return runtime.DeploymentService.Deploy(compiled);
        }

        private static void Listen(
            EPDeployment deployment,
            Action<EventBean> onEvent)
        {
            var statement = deployment.Statements.Single(_ => _.Name == "out");
            statement.AddListener(
                new DelegateUpdateListener(
                    (
                        sender,
                        args) => {
                        foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                            onEvent(bean);
                        }
                    }));
        }

        /// <summary>The runtime's event service, or that of a stage that the deployment is moved to.</summary>
        private static EPEventService EventsFor(
            EPRuntime runtime,
            EPDeployment deployment,
            bool inStage)
        {
            if (!inStage) {
                return runtime.EventService;
            }

            var stage = runtime.StageService.GetStage("filterfaultstage");
            stage.Stage(new List<string> { deployment.DeploymentId });
            return stage.EventService;
        }

        /// <summary>A reader-writer lock that reports each release of its read side, after releasing it.</summary>
        private sealed class ReadReleaseLock : IReaderWriterLock,
            IReaderWriterLockCommon
        {
            private readonly SlimReaderWriterLock _inner;
            private readonly Action _afterReadRelease;

            public ReadReleaseLock(
                int timeout,
                Action afterReadRelease)
            {
                _inner = new SlimReaderWriterLock(timeout);
                _afterReadRelease = afterReadRelease;
                ReadLock = new CommonReadLock(this, timeout);
                WriteLock = new CommonWriteLock(this, timeout);
            }

            public ILockable ReadLock { get; }

            public ILockable WriteLock { get; }

            public IDisposable AcquireReadLock() => ReadLock.Acquire();

            public IDisposable AcquireWriteLock() => _inner.AcquireWriteLock();

            public IDisposable AcquireWriteLock(TimeSpan lockWaitDuration) => _inner.AcquireWriteLock(lockWaitDuration);

            public void ReleaseWriteLock() => _inner.ReleaseWriteLock();

            public bool IsWriterLockHeld => _inner.IsWriterLockHeld;

#if DEBUG
            public bool Trace { get; set; }
#endif

            public void AcquireReaderLock(long timeout) => _inner.AcquireReaderLock(timeout);

            public void AcquireWriterLock(long timeout) => _inner.AcquireWriterLock(timeout);

            public void ReleaseWriterLock() => _inner.ReleaseWriterLock();

            public void ReleaseReaderLock()
            {
                _inner.ReleaseReaderLock();
                _afterReadRelease();
            }
        }
    }

    public class SupportFilterFaultExceptionHandlerFactory : ExceptionHandlerFactory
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

    public class FilterFaultEvent
    {
        public int Id { get; set; }
    }

    public class FilterFaultStartEvent
    {
        public int Id { get; set; }
    }

    public class FilterFaultEndEvent
    {
        public int Id { get; set; }
    }
}
