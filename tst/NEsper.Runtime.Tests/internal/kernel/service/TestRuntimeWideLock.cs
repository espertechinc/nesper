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
using com.espertech.esper.compat;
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
    /// The guarantees of the two runtime-wide reader-writer locks that every send takes: the event-processing
    /// lock and the filter service's lock.
    /// <para />
    /// An event is "held inside a statement" when the where-clause of a statement hinted to keep it out of the
    /// filter waits for a signal, so only the event-processing lock is read. It is "held inside the filters"
    /// when the same clause has no hint, so it runs while the event is matched and both locks are read.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestRuntimeWideLock
    {
        private const string HINT = "@Hint('DISABLE_WHEREEXPR_MOVETO_FILTER') ";
        private const string EVENT_PROC_CATEGORY = "EventProcLock";

        // only a hang reaches this limit; it is below the default lock timeout
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();
        private readonly List<Gate> _gates = new List<Gate>();
        private readonly List<Worker> _workers = new List<Worker>();
        private volatile bool _stop;

        [SetUp]
        public void SetUp()
        {
            _stop = false;
            SupportLockProbe.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _stop = true;
            foreach (var gate in _gates) {
                gate.Release.Set();
            }

            foreach (var worker in _workers) {
                worker.Wait(TimeSpan.FromSeconds(5));
            }

            foreach (var runtime in _runtimes) {
                try {
                    runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }

            _runtimes.Clear();
            _gates.Clear();
            _workers.Clear();
            SupportLockProbe.Reset();
        }

        public enum Registration
        {
            ExactCategories,
            ParentCategory,
            DefaultFactory
        }

        [Test]
        public void RegisteredLockIsUsedInsteadOfTheDefault(
            [Values(Registration.ExactCategories, Registration.ParentCategory, Registration.DefaultFactory)]
            Registration registration)
        {
            var configuration = MakeConfiguration();
            var manager = LockManager(configuration);
            var created = new ConcurrentQueue<IReaderWriterLock>();
            Func<int, IReaderWriterLock> factory = timeout => {
                var rwLock = new SlimReaderWriterLock(timeout);
                created.Enqueue(rwLock);
                return rwLock;
            };

            switch (registration) {
                case Registration.ExactCategories:
                    manager.RegisterCategoryLock(EVENT_PROC_CATEGORY, factory);
                    manager.RegisterCategoryLock(typeof(FilterServiceLockCoarse).FullName, factory);
                    break;
                case Registration.ParentCategory:
                    manager.RegisterCategoryLock(EVENT_PROC_CATEGORY, factory);
                    manager.RegisterCategoryLock("com.espertech.esper.runtime", factory);
                    break;
                default:
                    manager.DefaultLockFactory = factory;
                    break;
            }

            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            SupportLockProbe.On("hold", _ => gate.Pass());
            var delivered = new Counter();
            Listen(
                Deploy(runtime, configuration, "@name('s0') select * from LockEventX(SupportLockProbe.Where('hold', Id));"),
                "s0",
                _ => delivered.Increment());

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();

            var locks = created.Distinct().ToList();
            var refused = new List<IReaderWriterLock>();
            var writer = Start(
                () => {
                    foreach (var rwLock in locks) {
                        try {
                            using (rwLock.WriteLock.Acquire(100)) {
                            }
                        }
                        catch (TimeoutException) {
                            refused.Add(rwLock);
                        }
                    }
                });
            writer.AwaitSuccess("trying the write side of the created locks");
            gate.Release.Set();
            sender.AwaitSuccess("the held send");

            Assert.That(refused.Count, Is.EqualTo(2), "locks of the registered factory that were held");
            Assert.That(
                refused.Any(_ => ReferenceEquals(_, runtime.RuntimeInstanceWideLock)),
                Is.True,
                "the runtime-wide processing lock came from the registered factory");
            Assert.That(delivered.Value, Is.EqualTo(1), "events delivered to the listener");
        }

        public enum Change
        {
            Deploy,
            Undeploy,
            Rollout
        }

        [Test]
        public void DeployUndeployAndRolloutWaitForTheEventInFlight(
            [Values(Change.Deploy, Change.Undeploy, Change.Rollout)]
            Change change)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            SupportLockProbe.On("hold", _ => gate.Pass());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('hold', Id);");

            const string VICTIM = "@name('v') select * from LockEventY;";
            var compiled = Compile(configuration, VICTIM);
            var delivered = new Counter();
            EPDeployment victim = null;
            if (change == Change.Undeploy) {
                victim = runtime.DeploymentService.Deploy(compiled);
                Listen(victim, "v", _ => delivered.Increment());
            }

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();
            var before = runtime.DeploymentService.Deployments.OrderBy(_ => _).ToArray();

            var service = runtime.DeploymentService;
            var timed = new LockStrategyWTimeout(200, TimeUnit.MILLISECONDS);
            Exception failure = null;
            var firstDone = new ManualResetEventSlim();
            var retry = new ManualResetEventSlim();
            EPDeployment added = null;

            var changer = Start(
                () => {
                    try {
                        switch (change) {
                            case Change.Deploy:
                                service.Deploy(
                                    compiled,
                                    new DeploymentOptions { DeploymentLockStrategy = timed });
                                break;
                            case Change.Undeploy:
                                service.Undeploy(
                                    victim.DeploymentId,
                                    new UndeploymentOptions { UndeploymentLockStrategy = timed });
                                break;
                            default:
                                service.Rollout(
                                    new List<EPDeploymentRolloutCompiled> { new EPDeploymentRolloutCompiled(compiled) },
                                    new RolloutOptions { RolloutLockStrategy = timed });
                                break;
                        }
                    }
                    catch (Exception ex) {
                        failure = ex;
                    }

                    firstDone.Set();
                    retry.Wait(Generous);

                    switch (change) {
                        case Change.Deploy:
                            added = service.Deploy(compiled);
                            break;
                        case Change.Undeploy:
                            service.Undeploy(victim.DeploymentId);
                            break;
                        default:
                            var rollout = service.Rollout(
                                new List<EPDeploymentRolloutCompiled> { new EPDeploymentRolloutCompiled(compiled) });
                            added = service.GetDeployment(rollout.Items[0].Deployment.DeploymentId);
                            break;
                    }
                });

            Assert.That(firstDone.Wait(Generous), Is.True, "the timed call did not return");
            Assert.That(
                failure,
                change == Change.Undeploy
                    ? Is.InstanceOf<LockStrategyException>()
                    : Is.InstanceOf<EPDeployLockException>(),
                "outcome of the timed call while an event is in flight");
            Assert.That(
                runtime.DeploymentService.Deployments.OrderBy(_ => _).ToArray(),
                Is.EqualTo(before),
                "deployments after the failed call");

            gate.Release.Set();
            retry.Set();
            sender.AwaitSuccess("the held send");
            changer.AwaitSuccess("the repeated call");

            if (change != Change.Undeploy) {
                Listen(added, "v", _ => delivered.Increment());
            }

            runtime.EventService.SendEventBean(new LockEventY(), "LockEventY");
            Assert.That(
                delivered.Value,
                Is.EqualTo(change == Change.Undeploy ? 0 : 1),
                "output of the changed statement for the next event");
        }

        [Test]
        public void EachEventIsSeenByAllStatementsOfADeploymentOrByNone()
        {
            const int STATEMENTS = 4;
            const int SENDERS = 8;
            const int PAIRS = 20;
            const int CAPACITY = 8_000_000;
            const int ALL_ONCE = 0x1111;

            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var seen = new int[CAPACITY];
            var recorded = 0;
            var module = "";
            for (var s = 0; s < STATEMENTS; s++) {
                var shift = 4 * s;
                SupportLockProbe.On(
                    "m" + s,
                    id => {
                        // later events are still sent and counted, but are no longer checked one by one
                        if (id < CAPACITY) {
                            Interlocked.Add(ref seen[id], 1 << shift);
                        }

                        Interlocked.Increment(ref recorded);
                    });
                module += "@name('m" + s + "') " + HINT +
                          "select * from LockEventM where SupportLockProbe.Where('m" + s + "', Id);\n";
            }

            var compiled = Compile(configuration, module);
            var nextId = 0;
            var senders = Enumerable.Range(0, SENDERS)
                .Select(
                    _ => Start(
                        () => {
                            while (!_stop) {
                                var id = Interlocked.Increment(ref nextId) - 1;
                                runtime.EventService.SendEventBean(new LockEventM { Id = id }, "LockEventM");
                                Thread.SpinWait(500);
                            }
                        }))
                .ToList();

            var deployer = Start(
                () => {
                    for (var i = 0; i < PAIRS; i++) {
                        var mark = Volatile.Read(ref recorded);
                        var deployment = runtime.DeploymentService.Deploy(compiled);
                        var waited = Stopwatch.StartNew();
                        while (Volatile.Read(ref recorded) == mark) {
                            if (waited.Elapsed > Generous) {
                                throw new InvalidOperationException("the deployed module recorded no event");
                            }

                            Thread.Yield();
                        }

                        runtime.DeploymentService.Undeploy(deployment.DeploymentId);
                    }
                });

            var finished = deployer.Wait(TimeSpan.FromSeconds(90));
            _stop = true;
            Assert.That(finished, Is.True, "the deploy and undeploy pairs did not complete");
            deployer.AwaitSuccess("deploy and undeploy");
            foreach (var sender in senders) {
                sender.AwaitSuccess("a sender");
            }

            var sent = Math.Min(Volatile.Read(ref nextId), CAPACITY);
            var partial = 0;
            var complete = 0;
            for (var id = 0; id < sent; id++) {
                if (seen[id] == ALL_ONCE) {
                    complete++;
                }
                else if (seen[id] != 0) {
                    partial++;
                }
            }

            Assert.That(partial, Is.Zero, "events seen by only some statements, or more than once");
            Assert.That(complete, Is.GreaterThan(0), "events seen by the whole module");
        }

        [Test]
        public void NestedSendCompletesWhileADeployWaits([Values(false, true)] bool insideFilters)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            var nested = new Counter();
            var nestedSeenBeforeReturn = -1;
            Exception nestedFailure = null;
            SupportLockProbe.On("y", _ => nested.Increment());
            SupportLockProbe.On(
                "hold",
                _ => {
                    gate.Pass();
                    try {
                        runtime.EventService.SendEventBean(new LockEventY(), "LockEventY");
                        nestedSeenBeforeReturn = nested.Value;
                    }
                    catch (Exception ex) {
                        nestedFailure = ex;
                    }
                });
            Deploy(runtime, configuration, HeldStatement("LockEventX", "hold", insideFilters));
            Deploy(runtime, configuration, HINT + "select * from LockEventY where SupportLockProbe.Where('y', Id);");
            var compiled = Compile(configuration, "select * from LockEventZ;");

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();
            var deployer = Start(() => runtime.DeploymentService.Deploy(compiled));
            AwaitReadRefused(runtime.RuntimeInstanceWideLock);

            gate.Release.Set();
            sender.AwaitSuccess("the held send");
            deployer.AwaitSuccess("the waiting deploy");
            Assert.That(nestedFailure, Is.Null, "the nested send");
            Assert.That(nestedSeenBeforeReturn, Is.EqualTo(1), "the nested event was processed before the first returned");
        }

        [Test]
        public void SendToASecondRuntimeAndBackCompletesWhileDeploysWait([Values(false, true)] bool insideFilters)
        {
            var firstConfiguration = MakeConfiguration();
            var secondConfiguration = MakeConfiguration();
            var first = MakeRuntime(firstConfiguration);
            var second = MakeRuntime(secondConfiguration);
            var gate = NewGate();
            var processed = new ConcurrentDictionary<string, int>();
            var failures = new ConcurrentQueue<Exception>();

            void Guarded(string name, Action action)
            {
                try {
                    action();
                    processed.AddOrUpdate(name, 1, (_, count) => count + 1);
                }
                catch (Exception ex) {
                    failures.Enqueue(ex);
                }
            }

            SupportLockProbe.On(
                "first",
                _ => Guarded("first", () => second.EventService.SendEventBean(new LockEventY(), "LockEventY")));
            SupportLockProbe.On(
                "second",
                _ => Guarded(
                    "second",
                    () => {
                        gate.Pass();
                        first.EventService.SendEventBean(new LockEventZ(), "LockEventZ");
                    }));
            SupportLockProbe.On("back", _ => Guarded("back", () => { }));

            Deploy(first, firstConfiguration, HeldStatement("LockEventX", "first", insideFilters));
            Deploy(first, firstConfiguration, HINT + "select * from LockEventZ where SupportLockProbe.Where('back', Id);");
            Deploy(second, secondConfiguration, HeldStatement("LockEventY", "second", insideFilters));
            var firstCompiled = Compile(firstConfiguration, "select * from LockEventM;");
            var secondCompiled = Compile(secondConfiguration, "select * from LockEventM;");

            var sender = Start(() => first.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();
            var firstDeploy = Start(() => first.DeploymentService.Deploy(firstCompiled));
            var secondDeploy = Start(() => second.DeploymentService.Deploy(secondCompiled));
            AwaitReadRefused(first.RuntimeInstanceWideLock);
            AwaitReadRefused(second.RuntimeInstanceWideLock);

            gate.Release.Set();
            sender.AwaitSuccess("the held send");
            firstDeploy.AwaitSuccess("the deploy on the first runtime");
            secondDeploy.AwaitSuccess("the deploy on the second runtime");

            Assert.That(failures, Is.Empty, "failures of the nested sends");
            Assert.That(processed.Keys, Is.EquivalentTo(new[] { "first", "second", "back" }), "events processed");
            Assert.That(processed.Values, Is.All.EqualTo(1), "times each event was processed");
            AssertWriteAvailable(first.RuntimeInstanceWideLock);
            AssertWriteAvailable(second.RuntimeInstanceWideLock);
        }

        [Test]
        public void UnmatchedListenerCanDeploy()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var compiled = Compile(configuration, "@name('s0') select * from LockEventX;");
            var delivered = new Counter();
            var unmatched = new Counter();
            Exception failure = null;
            runtime.EventService.UnmatchedListener = _ => {
                unmatched.Increment();
                try {
                    Listen(runtime.DeploymentService.Deploy(compiled), "s0", __ => delivered.Increment());
                }
                catch (Exception ex) {
                    failure = ex;
                }
            };

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            sender.AwaitSuccess("the unmatched send");
            Assert.That(failure, Is.Null, "the deploy inside the unmatched listener");
            Assert.That(unmatched.Value, Is.EqualTo(1), "unmatched events");

            Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"))
                .AwaitSuccess("the second send");
            Assert.That(delivered.Value, Is.EqualTo(1), "events received by the new statement");
            AssertWriteAvailable(runtime.RuntimeInstanceWideLock);
        }

        [Test]
        public void WriteLockHolderCanSendEvents()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var processed = new Counter();
            SupportLockProbe.On("x", _ => processed.Increment());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('x', Id);");
            var rwLock = runtime.RuntimeInstanceWideLock;

            var outer = rwLock.AcquireWriteLock();
            var inner = rwLock.AcquireWriteLock();
            Assert.That(rwLock.IsWriterLockHeld, Is.True, "held on the holding thread");
            var heldElsewhere = true;
            Start(() => heldElsewhere = rwLock.IsWriterLockHeld).AwaitSuccess("asking on another thread");
            Assert.That(heldElsewhere, Is.False, "held on another thread");

            runtime.EventService.SendEventBean(new LockEventX(), "LockEventX");
            Assert.That(processed.Value, Is.EqualTo(1), "events processed while the write lock is held");

            // The holder may always read, so the lock is tried from other threads.
            inner.Dispose();
            var readElsewhere = true;
            Start(() => readElsewhere = ReadAvailable(rwLock, 200)).AwaitSuccess("reading on another thread");
            Assert.That(readElsewhere, Is.False, "read after the first release");

            outer.Dispose();
            Start(() => readElsewhere = ReadAvailable(rwLock, 5000)).AwaitSuccess("reading on another thread");
            Assert.That(readElsewhere, Is.True, "read after the second release");
        }

        [Test]
        public void DeployFromInsideEventProcessingFailsAtOnce()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var compiled = Compile(configuration, "select * from LockEventY;");
            Exception thrown = null;
            SupportLockProbe.On(
                "x",
                _ => {
                    try {
                        runtime.DeploymentService.Deploy(compiled);
                    }
                    catch (Exception ex) {
                        thrown = ex;
                    }
                });
            var delivered = new Counter();
            Listen(
                Deploy(
                    runtime,
                    configuration,
                    "@name('s0') " + HINT + "select * from LockEventX where SupportLockProbe.Where('x', Id);"),
                "s0",
                _ => delivered.Increment());

            Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"))
                .AwaitSuccess("the send whose statement deploys");

            Assert.That(thrown, Is.InstanceOf<EPDeployLockException>(), "outcome of the deploy from inside processing");
            Assert.That(thrown.InnerException, Is.Not.Null, "cause of the refused deploy");
            Assert.That(thrown.InnerException, Is.Not.InstanceOf<TimeoutException>(), "cause of the refused deploy");
            Assert.That(delivered.Value, Is.EqualTo(1), "events processed");
            Start(() => runtime.DeploymentService.Deploy(compiled)).AwaitSuccess("a later deploy");
        }

        [Test]
        public void NewReadersWaitBehindAWaitingDeploy()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            var seenByNew = new Counter();
            SupportLockProbe.On("hold", _ => gate.Pass());
            SupportLockProbe.On("new", _ => seenByNew.Increment());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('hold', Id);");
            var compiled = Compile(
                configuration,
                HINT + "select * from LockEventY where SupportLockProbe.Where('new', Id);");

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();
            var deployer = Start(() => runtime.DeploymentService.Deploy(compiled));

            var refused = new ManualResetEventSlim();
            var third = Start(
                () => {
                    var waited = Stopwatch.StartNew();
                    while (waited.Elapsed < Generous) {
                        if (!ReadAvailable(runtime.RuntimeInstanceWideLock, 50)) {
                            refused.Set();
                            break;
                        }

                        Thread.Yield();
                    }

                    runtime.EventService.SendEventBean(new LockEventY(), "LockEventY");
                });

            Assert.That(refused.Wait(Generous), Is.True, "no timed read ran out while the deploy waited");
            Assert.That(third.Wait(TimeSpan.FromMilliseconds(300)), Is.False, "a new sender did not wait for the deploy");

            gate.Release.Set();
            sender.AwaitSuccess("the held send");
            deployer.AwaitSuccess("the deploy");
            third.AwaitSuccess("the third thread");
            Assert.That(seenByNew.Value, Is.EqualTo(1), "the newly deployed statement saw the waiting event");
        }

        [Test]
        public void DeploysCompleteUnderContinuousSending()
        {
            const int SENDERS = 8;
            const int PAIRS = 50;

            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            Deploy(runtime, configuration, "select * from LockEventM;");
            var compiled = Compile(configuration, "select * from LockEventM;");

            var sent = new long[SENDERS];
            var senders = Enumerable.Range(0, SENDERS)
                .Select(
                    index => Start(
                        () => {
                            while (!_stop) {
                                runtime.EventService.SendEventBean(new LockEventM(), "LockEventM");
                                Interlocked.Increment(ref sent[index]);
                            }
                        }))
                .ToList();
            AwaitTrue(
                () => Enumerable.Range(0, SENDERS).All(i => Interlocked.Read(ref sent[i]) > 0),
                "not every sender started");

            var completed = 0;
            var deployer = Start(
                () => {
                    for (var i = 0; i < PAIRS; i++) {
                        var deployment = runtime.DeploymentService.Deploy(compiled);
                        runtime.DeploymentService.Undeploy(deployment.DeploymentId);
                        completed++;
                    }
                });

            var finished = deployer.Wait(TimeSpan.FromSeconds(90));
            var allSending = senders.All(_ => !_.Wait(TimeSpan.Zero));
            _stop = true;
            Assert.That(finished, Is.True, "the deploy and undeploy pairs did not complete");
            deployer.AwaitSuccess("deploy and undeploy");
            Assert.That(completed, Is.EqualTo(PAIRS), "completed pairs");
            Assert.That(allSending, Is.True, "every sender was still sending");
            foreach (var sender in senders) {
                sender.AwaitSuccess("a sender");
            }
        }

        [Test]
        public void TimedOutDeployLeavesTheRuntimeUsable()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            var other = new Counter();
            SupportLockProbe.On("hold", _ => gate.Pass());
            SupportLockProbe.On("y", _ => other.Increment());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('hold', Id);");
            Deploy(runtime, configuration, HINT + "select * from LockEventY where SupportLockProbe.Where('y', Id);");
            var compiled = Compile(configuration, "select * from LockEventZ;");

            var sender = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();

            Exception failure = null;
            Start(
                    () => {
                        try {
                            runtime.DeploymentService.Deploy(
                                compiled,
                                new DeploymentOptions {
                                    DeploymentLockStrategy = new LockStrategyWTimeout(200, TimeUnit.MILLISECONDS)
                                });
                        }
                        catch (Exception ex) {
                            failure = ex;
                        }
                    })
                .AwaitSuccess("the timed deploy");
            Assert.That(failure, Is.InstanceOf<EPDeployLockException>(), "outcome of the timed deploy");

            Start(() => runtime.EventService.SendEventBean(new LockEventY(), "LockEventY"))
                .AwaitSuccess("a send while the first event is still held");
            Assert.That(other.Value, Is.EqualTo(1), "events processed while the first is held");

            gate.Release.Set();
            sender.AwaitSuccess("the held send");
            Start(() => runtime.DeploymentService.Deploy(compiled)).AwaitSuccess("the repeated deploy");
        }

        public enum TimedAcquire
        {
            Disposable,
            Scope
        }

        [Test]
        public void TimedOutReadLeavesTheLockUsable(
            [Values(TimedAcquire.Disposable, TimedAcquire.Scope)]
            TimedAcquire form)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var processed = new Counter();
            SupportLockProbe.On("x", _ => processed.Increment());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('x', Id);");
            var rwLock = runtime.RuntimeInstanceWideLock;

            Exception failure = null;
            var readDone = new ManualResetEventSlim();
            var released = new ManualResetEventSlim();
            var held = rwLock.WriteLock.Acquire();
            var reader = Start(
                () => {
                    try {
                        if (form == TimedAcquire.Disposable) {
                            using (rwLock.ReadLock.Acquire(100)) {
                            }
                        }
                        else {
                            using (rwLock.ReadLock.AcquireScope(100)) {
                            }
                        }
                    }
                    catch (Exception ex) {
                        failure = ex;
                    }

                    readDone.Set();
                    released.Wait(Generous);
                    runtime.EventService.SendEventBean(new LockEventX(), "LockEventX");
                });

            var returned = readDone.Wait(Generous);
            held.Dispose();
            released.Set();
            Assert.That(returned, Is.True, "the timed read did not return");
            Assert.That(failure, Is.InstanceOf<TimeoutException>(), "outcome of the timed read");
            reader.AwaitSuccess("the send after the timed-out read");
            Assert.That(processed.Value, Is.EqualTo(1), "events processed");
            using (rwLock.WriteLock.Acquire((long) Generous.TotalMilliseconds)) {
                Assert.That(rwLock.IsWriterLockHeld, Is.True, "the write lock was taken again");
            }
        }

        [Test]
        public void DefaultLockIsNotThePreviousLock()
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);

            Assert.That(runtime.RuntimeInstanceWideLock, Is.Not.InstanceOf<SlimReaderWriterLock>());
        }

        [Test]
        public void NestedSendCompletesWhileAFilterChangeWaits([Values(false, true)] bool inStage)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            var filterReached = new ManualResetEventSlim();
            var nested = new Counter();
            var output = new Counter();
            Exception nestedFailure = null;
            EPEventService events = null;

            SupportLockProbe.OnFilterValue(() => filterReached.Set());
            SupportLockProbe.On("z", _ => nested.Increment());
            SupportLockProbe.On(
                "hold",
                _ => {
                    gate.Pass();
                    try {
                        events.SendEventBean(new LockEventZ(), "LockEventZ");
                    }
                    catch (Exception ex) {
                        nestedFailure = ex;
                    }
                });

            var deployment = Deploy(
                runtime,
                configuration,
                "select * from LockEventX(SupportLockProbe.Where('hold', Id));\n" +
                "select * from LockEventY;\n" +
                HINT + "select * from LockEventZ where SupportLockProbe.Where('z', Id);\n" +
                "@name('pattern') select * from pattern " +
                "[every a=LockEventA -> b=LockEventB(Key = SupportLockProbe.FilterValue(a.Key))];\n");
            Listen(deployment, "pattern", _ => output.Increment());
            events = EventsFor(runtime, deployment, inStage);

            var held = Start(() => events.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();
            var second = Start(() => events.SendEventBean(new LockEventA { Key = "k1" }, "LockEventA"));
            Assert.That(filterReached.Wait(Generous), Is.True, "the pattern did not reach its second filter");

            var started = 0;
            var completed = 0;
            var stopThird = false;
            var third = Start(
                () => {
                    while (!Volatile.Read(ref stopThird) && !_stop) {
                        Interlocked.Increment(ref started);
                        events.SendEventBean(new LockEventY(), "LockEventY");
                        Interlocked.Increment(ref completed);
                        Thread.Yield();
                    }
                });

            var stuck = false;
            var waited = Stopwatch.StartNew();
            while (!stuck && waited.Elapsed < Generous) {
                var mark = Volatile.Read(ref completed);
                Thread.Sleep(500);
                stuck = Volatile.Read(ref completed) == mark && Volatile.Read(ref started) == mark + 1;
            }

            Volatile.Write(ref stopThird, true);
            gate.Release.Set();
            held.AwaitSuccess("the held send");
            second.AwaitSuccess("the send that changes the filters");
            third.AwaitSuccess("the unrelated sends");

            Assert.That(stuck, Is.True, "new senders did not wait behind the waiting filter change");
            Assert.That(nestedFailure, Is.Null, "the nested send");
            Assert.That(nested.Value, Is.EqualTo(1), "nested events processed");
            events.SendEventBean(new LockEventB { Key = "k1" }, "LockEventB");
            Assert.That(output.Value, Is.EqualTo(1), "pattern outputs");
        }

        [Test]
        public void PatternsAndContextPartitionsAdvanceUnderContinuousSending([Values(false, true)] bool inStage)
        {
            const int NOISE = 8;
            const int PAIR_THREADS = 4;
            const int PAIRS = 50;

            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var deployment = Deploy(
                runtime,
                configuration,
                "create context PerKey partition by Key from LockEventA, Key from LockEventB terminated by LockEventB;\n" +
                "@name('pattern') select a.Key as k from pattern " +
                "[every a=LockEventA -> b=LockEventB(Key = a.Key)];\n" +
                "@name('partition') context PerKey select context.key1 as k, count(*) as cnt " +
                "from LockEventA output snapshot when terminated;\n" +
                "select * from LockEventY;\n");

            var patterns = new ConcurrentDictionary<string, int>();
            var partitions = new ConcurrentDictionary<string, ConcurrentQueue<long>>();
            Listen(
                deployment,
                "pattern",
                bean => patterns.AddOrUpdate((string) bean.Get("k"), 1, (_, count) => count + 1));
            Listen(
                deployment,
                "partition",
                bean => partitions
                    .GetOrAdd((string) bean.Get("k"), _ => new ConcurrentQueue<long>())
                    .Enqueue((long) bean.Get("cnt")));
            var events = EventsFor(runtime, deployment, inStage);

            var noisy = new long[NOISE];
            var noise = Enumerable.Range(0, NOISE)
                .Select(
                    index => Start(
                        () => {
                            while (!_stop) {
                                events.SendEventBean(new LockEventY(), "LockEventY");
                                Interlocked.Increment(ref noisy[index]);
                            }
                        }))
                .ToList();
            AwaitTrue(
                () => Enumerable.Range(0, NOISE).All(i => Interlocked.Read(ref noisy[i]) > 0),
                "not every unrelated sender started");

            var pairs = Enumerable.Range(0, PAIR_THREADS)
                .Select(
                    t => Start(
                        () => {
                            for (var i = 0; i < PAIRS; i++) {
                                var key = "k" + t + "-" + i;
                                events.SendEventBean(new LockEventA { Key = key }, "LockEventA");
                                events.SendEventBean(new LockEventB { Key = key }, "LockEventB");
                            }
                        }))
                .ToList();

            var waited = Stopwatch.StartNew();
            var finished = pairs.All(_ => _.Wait(Remaining(TimeSpan.FromSeconds(90), waited)));
            var allSending = noise.All(_ => !_.Wait(TimeSpan.Zero));
            _stop = true;
            Assert.That(finished, Is.True, "the pairs were not all sent");
            foreach (var pair in pairs) {
                pair.AwaitSuccess("a pair sender");
            }

            Assert.That(allSending, Is.True, "every unrelated sender was still sending");
            foreach (var sender in noise) {
                sender.AwaitSuccess("an unrelated sender");
            }

            var keys = Enumerable.Range(0, PAIR_THREADS)
                .SelectMany(t => Enumerable.Range(0, PAIRS).Select(i => "k" + t + "-" + i))
                .ToList();
            Assert.That(
                keys.Where(k => !patterns.TryGetValue(k, out var count) || count != 1).ToList(),
                Is.Empty,
                "keys without exactly one pattern output");
            Assert.That(
                keys.Where(k => !partitions.TryGetValue(k, out var counts) || counts.Count != 1 || counts.First() != 1)
                    .ToList(),
                Is.Empty,
                "keys without exactly one partition output with count 1");
            Assert.That(patterns.Count, Is.EqualTo(keys.Count), "keys with a pattern output");
            Assert.That(partitions.Count, Is.EqualTo(keys.Count), "keys with a partition output");
        }

        [Test]
        public void EachEventCountsInExactlyOnePartitionWhenAContextRestarts([Values(false, true)] bool inStage)
        {
            const int SENDERS = 8;
            const int EACH = 2000;
            const int ENDS = 200;

            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            var deployment = Deploy(
                runtime,
                configuration,
                "create context Restart start @now end LockEventE;\n" +
                "@name('counts') context Restart select count(*) as cnt from LockEventU output snapshot when terminated;\n");
            var outputs = new ConcurrentQueue<long>();
            Listen(deployment, "counts", bean => outputs.Enqueue((long) bean.Get("cnt")));
            var events = EventsFor(runtime, deployment, inStage);

            var completed = 0;
            var senders = Enumerable.Range(0, SENDERS)
                .Select(
                    _ => Start(
                        () => {
                            for (var i = 0; i < EACH && !_stop; i++) {
                                events.SendEventBean(new LockEventU(), "LockEventU");
                                Interlocked.Increment(ref completed);
                            }
                        }))
                .ToList();

            var ends = Start(
                () => {
                    var mark = 0;
                    for (var i = 0; i < ENDS && !_stop; i++) {
                        var wait = new SpinWait();
                        while (Volatile.Read(ref completed) <= mark &&
                               Volatile.Read(ref completed) < SENDERS * EACH &&
                               !_stop) {
                            wait.SpinOnce();
                        }

                        mark = Volatile.Read(ref completed);
                        events.SendEventBean(new LockEventE(), "LockEventE");
                    }
                });

            var waited = Stopwatch.StartNew();
            var finished = senders.Append(ends).All(_ => _.Wait(Remaining(TimeSpan.FromSeconds(90), waited)));
            Assert.That(finished, Is.True, "the sends did not complete");
            foreach (var sender in senders) {
                sender.AwaitSuccess("a sender");
            }

            ends.AwaitSuccess("the sender of the ending events");
            events.SendEventBean(new LockEventE(), "LockEventE");

            Assert.That(outputs.Count, Is.EqualTo(ENDS + 1), "outputs, one for each ending event");
            Assert.That(outputs.Sum(), Is.EqualTo((long) SENDERS * EACH), "events counted across all partitions");
        }

        [Test]
        public void TimedOutFilterChangeLeavesTheRuntimeUsable()
        {
            var configuration = MakeShortTimeoutConfiguration();
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportLockExceptionHandlerFactory));
            var runtime = MakeRuntime(configuration);
            var gate = NewGate();
            var output = new Counter();
            var other = new Counter();
            SupportLockProbe.On("hold", _ => gate.Pass());
            SupportLockProbe.On("y", _ => other.Increment());
            var deployment = Deploy(
                runtime,
                configuration,
                "select * from LockEventX(SupportLockProbe.Where('hold', Id));\n" +
                HINT + "select * from LockEventY where SupportLockProbe.Where('y', Id);\n" +
                "@name('pattern') select * from pattern " +
                "[every a=LockEventA -> b=LockEventB(Key = SupportLockProbe.FilterValue(a.Key))];\n");
            Listen(deployment, "pattern", _ => output.Increment());

            var held = Start(() => runtime.EventService.SendEventBean(new LockEventX(), "LockEventX"));
            gate.AwaitEntered();

            Start(() => runtime.EventService.SendEventBean(new LockEventA { Key = "k1" }, "LockEventA"))
                .AwaitSuccess("the send whose filter change ran out of time");
            var handled = SupportLockProbe.Handled.ToArray();
            Assert.That(handled.Length, Is.EqualTo(1), "exceptions given to the handler");
            Assert.That(handled[0], Is.InstanceOf<TimeoutException>(), "exception given to the handler");

            Start(() => runtime.EventService.SendEventBean(new LockEventY(), "LockEventY"))
                .AwaitSuccess("a send while the first event is still held");
            Assert.That(other.Value, Is.EqualTo(1), "events processed while the first is held");

            gate.Release.Set();
            held.AwaitSuccess("the held send");

            runtime.EventService.SendEventBean(new LockEventA { Key = "k2" }, "LockEventA");
            runtime.EventService.SendEventBean(new LockEventB { Key = "k2" }, "LockEventB");
            Assert.That(output.Value, Is.EqualTo(1), "pattern outputs for the new pair");
            var compiled = Compile(configuration, "select * from LockEventZ;");
            Start(() => runtime.DeploymentService.Deploy(compiled)).AwaitSuccess("a later deploy");
            Assert.That(SupportLockProbe.Handled.Count, Is.EqualTo(1), "exceptions given to the handler in all");
        }

        [Test]
        public void TimedOutSendLeavesTheRuntimeUsable()
        {
            var configuration = MakeShortTimeoutConfiguration();
            var runtime = MakeRuntime(configuration);
            var processed = new Counter();
            SupportLockProbe.On("x", _ => processed.Increment());
            Deploy(runtime, configuration, HINT + "select * from LockEventX where SupportLockProbe.Where('x', Id);");
            var compiled = Compile(configuration, "select * from LockEventY;");
            var rwLock = runtime.RuntimeInstanceWideLock;

            Exception failure = null;
            var firstDone = new ManualResetEventSlim();
            var released = new ManualResetEventSlim();
            var held = rwLock.WriteLock.Acquire();
            var sender = Start(
                () => {
                    try {
                        runtime.EventService.SendEventBean(new LockEventX(), "LockEventX");
                    }
                    catch (Exception ex) {
                        failure = ex;
                    }

                    firstDone.Set();
                    released.Wait(Generous);
                    runtime.EventService.SendEventBean(new LockEventX(), "LockEventX");
                });

            var returned = firstDone.Wait(Generous);
            held.Dispose();
            released.Set();
            Assert.That(returned, Is.True, "the first send did not return");
            Assert.That(failure, Is.InstanceOf<TimeoutException>(), "outcome of the first send");
            sender.AwaitSuccess("the next send");
            Assert.That(processed.Value, Is.EqualTo(1), "events processed");
            Start(() => runtime.DeploymentService.Deploy(compiled)).AwaitSuccess("a later deploy");
        }

        private static Configuration MakeConfiguration()
        {
            var configuration = new Configuration();
            var types = new[] {
                typeof(LockEventX), typeof(LockEventY), typeof(LockEventZ), typeof(LockEventM),
                typeof(LockEventA), typeof(LockEventB), typeof(LockEventU), typeof(LockEventE)
            };
            foreach (var type in types) {
                configuration.Common.AddEventType(type);
            }

            configuration.Common.AddImportType(typeof(SupportLockProbe));
            return configuration;
        }

        /// <summary>
        /// Lock waits run out after a short time. The internal timer is off, since it takes the same locks.
        /// </summary>
        private static Configuration MakeShortTimeoutConfiguration()
        {
            var configuration = MakeConfiguration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            LockManager(configuration).DefaultLockTimeout = 1000;
            return configuration;
        }

        private static DefaultReaderWriterLockManager LockManager(Configuration configuration)
        {
            return (DefaultReaderWriterLockManager) configuration.Container.Resolve<IReaderWriterLockManager>();
        }

        private EPRuntime MakeRuntime(Configuration configuration)
        {
            var runtime = EPRuntimeProvider.GetRuntime("runtime-wide-lock-" + Guid.NewGuid(), configuration);
            _runtimes.Add(runtime);
            return runtime;
        }

        private static EPCompiled Compile(
            Configuration configuration,
            string epl)
        {
            return EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
        }

        private static EPDeployment Deploy(
            EPRuntime runtime,
            Configuration configuration,
            string epl)
        {
            return runtime.DeploymentService.Deploy(Compile(configuration, epl));
        }

        private static string HeldStatement(
            string eventType,
            string point,
            bool insideFilters)
        {
            var clause = "SupportLockProbe.Where('" + point + "', Id)";
            return insideFilters
                ? "select * from " + eventType + "(" + clause + ");"
                : HINT + "select * from " + eventType + " where " + clause + ";";
        }

        private static void Listen(
            EPDeployment deployment,
            string statementName,
            Action<EventBean> onEvent)
        {
            var statement = deployment.Statements.Single(_ => _.Name == statementName);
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

            var stage = runtime.StageService.GetStage("lockstage");
            stage.Stage(new List<string> { deployment.DeploymentId });
            return stage.EventService;
        }

        private Gate NewGate()
        {
            var gate = new Gate();
            _gates.Add(gate);
            return gate;
        }

        private Worker Start(Action action)
        {
            var worker = new Worker(action);
            _workers.Add(worker);
            return worker;
        }

        private static bool ReadAvailable(
            IReaderWriterLock rwLock,
            long millis)
        {
            try {
                using (rwLock.ReadLock.Acquire(millis)) {
                    return true;
                }
            }
            catch (TimeoutException) {
                return false;
            }
        }

        private static void AwaitReadRefused(IReaderWriterLock rwLock)
        {
            AwaitTrue(() => !ReadAvailable(rwLock, 50), "no timed read ran out behind the waiting deploy");
        }

        private void AssertWriteAvailable(IReaderWriterLock rwLock)
        {
            Start(
                    () => {
                        using (rwLock.WriteLock.Acquire(5000)) {
                        }
                    })
                .AwaitSuccess("taking the write lock on another thread");
        }

        private static void AwaitTrue(
            Func<bool> condition,
            string failure)
        {
            var waited = Stopwatch.StartNew();
            while (!condition()) {
                if (waited.Elapsed > Generous) {
                    Assert.Fail(failure);
                }

                Thread.Yield();
            }
        }

        private static TimeSpan Remaining(
            TimeSpan limit,
            Stopwatch waited)
        {
            var remaining = limit - waited.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        private sealed class Gate
        {
            public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim();
            public ManualResetEventSlim Release { get; } = new ManualResetEventSlim();

            public void Pass()
            {
                Entered.Set();
                // longer than the limit of the test's own waits, so that those fail first
                Release.Wait(TimeSpan.FromSeconds(45));
            }

            public void AwaitEntered()
            {
                Assert.That(Entered.Wait(Generous), Is.True, "the event did not reach the point where it is held");
            }
        }

        private sealed class Worker
        {
            private readonly Thread _thread;
            private Exception _failure;

            public Worker(Action action)
            {
                _thread = new Thread(
                    () => {
                        try {
                            action();
                        }
                        catch (Exception ex) {
                            _failure = ex;
                        }
                    }) { IsBackground = true };
                _thread.Start();
            }

            public bool Wait(TimeSpan limit)
            {
                return _thread.Join(limit);
            }

            public void AwaitSuccess(string what)
            {
                Assert.That(_thread.Join(Generous), Is.True, what + " did not complete");
                Assert.That(_failure, Is.Null, what + " threw");
            }
        }

        private sealed class Counter
        {
            private int _value;
            public int Value => Volatile.Read(ref _value);
            public void Increment() => Interlocked.Increment(ref _value);
        }
    }

    /// <summary>Static methods that statements call, so that a test can act from inside event processing.</summary>
    public static class SupportLockProbe
    {
        private static readonly ConcurrentDictionary<string, Action<int>> Points =
            new ConcurrentDictionary<string, Action<int>>();

        private static Action _onFilterValue;

        public static ConcurrentQueue<Exception> Handled { get; private set; } = new ConcurrentQueue<Exception>();

        public static void Reset()
        {
            Points.Clear();
            _onFilterValue = null;
            Handled = new ConcurrentQueue<Exception>();
        }

        public static void On(
            string point,
            Action<int> action)
        {
            Points[point] = action;
        }

        public static void OnFilterValue(Action action)
        {
            _onFilterValue = action;
        }

        public static bool Where(
            string point,
            int id)
        {
            if (Points.TryGetValue(point, out var action)) {
                action(id);
            }

            return true;
        }

        public static string FilterValue(string key)
        {
            _onFilterValue?.Invoke();
            return key;
        }
    }

    public class SupportLockExceptionHandlerFactory : ExceptionHandlerFactory
    {
        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            return (
                sender,
                args) => SupportLockProbe.Handled.Enqueue(args.Context.Exception);
        }
    }

    public class LockEventX
    {
        public int Id { get; set; }
    }

    public class LockEventY
    {
        public int Id { get; set; }
    }

    public class LockEventZ
    {
        public int Id { get; set; }
    }

    public class LockEventM
    {
        public int Id { get; set; }
    }

    public class LockEventA
    {
        public string Key { get; set; }
    }

    public class LockEventB
    {
        public string Key { get; set; }
    }

    public class LockEventU
    {
        public int Id { get; set; }
    }

    public class LockEventE
    {
        public int Id { get; set; }
    }
}
