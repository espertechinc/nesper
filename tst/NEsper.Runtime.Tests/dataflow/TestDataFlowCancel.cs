using System;
using System.Diagnostics;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.annotation;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.dataflow.annotations;
using com.espertech.esper.common.client.dataflow.core;
using com.espertech.esper.common.client.dataflow.util;
using com.espertech.esper.common.@internal.epl.dataflow.core;
using com.espertech.esper.common.@internal.epl.dataflow.interfaces;
using com.espertech.esper.common.@internal.epl.dataflow.util;
using com.espertech.esper.common.@internal.metrics.audit;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.dataflow
{
    /// <summary>
    /// Cancelling a running data flow: no interrupt of the cancel leaves the data flow's thread or stays behind on
    /// the caller's thread, and the data flow stays cancelled. The time limits only keep a test from hanging, or let
    /// a held step go on.
    /// </summary>
    [TestFixture]
    public class TestDataFlowCancel : AbstractRuntimeTest
    {
        private const int HangLimit = 5000;
        private const int HeldStepLimit = 2000;

        private Configuration _configuration;
        private EPRuntime _runtime;

        public enum RunCase
        {
            SourceEndsAfterTheCancel,
            SourceFailsAfterTheCancel,
            CancelWhileTheOperatorsClose,
            CancelWhileTheSourceWaits,
            CancelWhileTheExceptionHandlerWaits
        }

        [SetUp]
        public void CreateRuntime()
        {
            _configuration = new Configuration(Container);
            _configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            _configuration.Common.AddImportNamespace(typeof(DefaultSupportSourceOp));
            _runtime = EPRuntimeProvider.GetRuntime("TestDataFlowCancel-" + Guid.NewGuid(), _configuration);
        }

        [TearDown]
        public void DestroyRuntime()
        {
            _runtime?.Destroy();
            _runtime = null;
        }

        [Test]
        public void InterruptDuringCompletionDoesNotEscapeTheSourceThread()
        {
            var source = new TestSource {
                OnNext = op => SpinUntil(() => op.Closing),
                OnClose = HoldUntilTheSourceThreadWaitsOrEnds
            };
            var instance = Instantiate(source);

            CancelCaptive(instance, source);
        }

        [Test]
        public void InterruptDuringTheExceptionHandlerDoesNotEscapeTheSourceThread()
        {
            var failure = new SourceFailure();
            var source = new TestSource {
                OnNext = op => {
                    SpinUntil(() => op.Closing);
                    throw failure;
                },
                OnClose = HoldUntilTheSourceThreadWaitsOrEnds
            };
            var handler = new TestHandler(50);
            var instance = Instantiate(source, handler);

            CancelCaptive(instance, source);

            Assert.That(handler.Received, Is.SameAs(failure));
        }

        [TestCase(RunCase.SourceEndsAfterTheCancel)]
        [TestCase(RunCase.SourceFailsAfterTheCancel)]
        [TestCase(RunCase.CancelWhileTheOperatorsClose)]
        [TestCase(RunCase.CancelWhileTheSourceWaits)]
        [TestCase(RunCase.CancelWhileTheExceptionHandlerWaits)]
        public void RunLeavesNoInterruptOnTheCallingThread(RunCase runCase)
        {
            var source = new TestSource();
            var handler = runCase == RunCase.CancelWhileTheExceptionHandlerWaits ? new TestHandler(HangLimit) : null;
            var instance = Instantiate(source, handler);

            var cancelling = false;
            Thread runner = null;
            Thread canceller = null;
            Exception thrown = null;
            Exception later = null;
            Exception cancelFailure = null;
            using var cancelReturned = new ManualResetEventSlim();

            // true once Cancel() has interrupted and is held up by the data flow
            bool CancelIsHeld() => Volatile.Read(ref cancelling) && IsWaiting(canceller);

            Func<bool> timeToCancel;
            switch (runCase) {
                case RunCase.SourceEndsAfterTheCancel:
                    source.OnNext = op => {
                        op.Require(() => op.Closing || CancelIsHeld());
                        op.End();
                    };
                    timeToCancel = () => source.Entered;
                    break;
                case RunCase.SourceFailsAfterTheCancel:
                    source.OnNext = op => {
                        op.Require(() => op.Closing || CancelIsHeld());
                        throw new SourceFailure();
                    };
                    timeToCancel = () => source.Entered;
                    break;
                case RunCase.CancelWhileTheOperatorsClose:
                    source.OnNext = op => op.End();
                    // no wait in here: a wait would take the interrupt
                    source.OnClose = op => op.Require(CancelIsHeld);
                    timeToCancel = () => source.Closing;
                    break;
                case RunCase.CancelWhileTheSourceWaits:
                    source.OnNext = op => {
                        Thread.Sleep(HangLimit);
                        op.End();
                    };
                    timeToCancel = () => source.Entered && IsWaiting(runner);
                    break;
                default:
                    source.OnNext = op => throw new SourceFailure();
                    timeToCancel = () => handler.Entered && IsWaiting(runner);
                    break;
            }

            runner = NewThread(() => {
                try {
                    instance.Run();
                }
                catch (Exception e) {
                    thrown = e;
                }

                try {
                    cancelReturned.Wait(HangLimit);
                    Thread.Sleep(10);
                }
                catch (Exception e) {
                    later = e;
                }
            });
            canceller = NewThread(() => {
                try {
                    SpinUntil(timeToCancel);
                    Volatile.Write(ref cancelling, true);
                    instance.Cancel();
                    cancelReturned.Set();
                }
                catch (Exception e) {
                    cancelFailure = e;
                }
            });

            runner.Start();
            canceller.Start();
            Assert.That(runner.Join(HangLimit * 3), Is.True, "Run() did not end");
            Assert.That(canceller.Join(HangLimit), Is.True, "Cancel() did not return");
            Assert.That(cancelFailure, Is.Null);
            Assert.That(cancelReturned.IsSet, Is.True);

            switch (runCase) {
                case RunCase.SourceFailsAfterTheCancel:
                    Assert.That(thrown, Is.InstanceOf<EPDataFlowExecutionException>());
                    break;
                case RunCase.CancelWhileTheSourceWaits:
                case RunCase.CancelWhileTheExceptionHandlerWaits:
                    Assert.That(thrown, Is.InstanceOf<EPDataFlowCancellationException>());
                    break;
                default:
                    Assert.That(thrown, Is.Null);
                    break;
            }

            Assert.That(later, Is.Null, "the calling thread was interrupted after Run() had ended");
            Assert.That(instance.State, Is.EqualTo(EPDataFlowState.CANCELLED));
            Assert.That(source.OrderNotForced, Is.False, "the order of the test was not forced");
        }

        [Test]
        [NonParallelizable]
        public void CompletionDoesNotOverwriteTheCancelledState()
        {
            var source = new TestSource {
                OnNext = op => {
                    try {
                        Thread.Sleep(HangLimit);
                    }
                    catch (ThreadInterruptedException) {
                        // the operator ends its wait itself
                    }

                    SpinUntil(() => op.Closing);
                },
                OnClose = HoldUntilTheSourceThreadWaitsOrEnds
            };
            var instance = Instantiate(source, null, true);
            var completing = false;
            var cancelHeld = false;

            var previous = AuditPath.AuditCallback;
            try {
                AuditPath.AuditCallback = context => {
                    if (context.Category != AuditEnum.DATAFLOW_TRANSITION || context.RuntimeURI != _runtime.URI) {
                        return;
                    }

                    // the callback runs before the new state is stored
                    if (context.Message.EndsWith("to state " + EPDataFlowState.CANCELLED)) {
                        cancelHeld = true;
                        SpinUntil(() => Volatile.Read(ref completing), HeldStepLimit);
                    }
                    else if (context.Message.EndsWith("to state " + EPDataFlowState.COMPLETE)) {
                        Volatile.Write(ref completing, true);
                        SpinUntil(() => instance.State == EPDataFlowState.CANCELLED, HeldStepLimit);
                    }
                };

                instance.Start();
                Assert.That(SpinUntil(() => source.Entered && instance.State == EPDataFlowState.RUNNING), Is.True);

                instance.Cancel();

                Assert.That(cancelHeld, Is.True, "the audit callback did not see the cancel");
                Assert.That(source.SourceThread.Join(HangLimit), Is.True, "the source thread did not end");
                Assert.That(instance.State, Is.EqualTo(EPDataFlowState.CANCELLED));
            }
            finally {
                AuditPath.AuditCallback = previous;
            }
        }

        [Test]
        public void RunThatFailsAfterItsOperatorCancelledStaysCancelled()
        {
            EPDataFlowInstance instance = null;
            var source = new TestSource {
                OnNext = op => {
                    instance.Cancel();
                    throw new SourceFailure();
                }
            };
            instance = Instantiate(source);

            Exception thrown = null;
            Exception later = null;
            var stateAfterRun = EPDataFlowState.INSTANTIATED;
            var runner = NewThread(() => {
                try {
                    instance.Run();
                }
                catch (Exception e) {
                    thrown = e;
                }

                stateAfterRun = instance.State;

                try {
                    Thread.Sleep(10);
                }
                catch (Exception e) {
                    later = e;
                }
            });
            runner.Start();
            Assert.That(runner.Join(HangLimit), Is.True, "Run() did not end");

            Assert.That(stateAfterRun, Is.EqualTo(EPDataFlowState.CANCELLED));
            Assert.That(thrown, Is.InstanceOf<EPDataFlowExecutionException>());
            Assert.That(later, Is.Null, "the calling thread was interrupted after Run() had ended");
        }

        /// <summary>
        /// Runs the source of a captive data flow on a thread of the test, and cancels it the way Cancel() cancels a
        /// started data flow.
        /// </summary>
        private void CancelCaptive(
            EPDataFlowInstance instance,
            TestSource source)
        {
            var runnable = instance.StartCaptive().Runnables[0];
            runnable.AddCompletionListener(() => ((EPDataFlowInstanceImpl) instance).Completed());

            Exception escaped = null;
            var thread = NewThread(() => {
                try {
                    runnable.Run();
                }
                catch (Exception e) {
                    escaped = e;
                }
            });
            thread.Start();
            Assert.That(SpinUntil(() => source.Entered), Is.True);

            runnable.Shutdown();
            thread.Interrupt();
            instance.Cancel();

            Assert.That(thread.Join(HangLimit), Is.True, "the source thread did not end");
            Assert.That(escaped, Is.Null);
            Assert.That(instance.State, Is.EqualTo(EPDataFlowState.CANCELLED));
            Assert.That(source.OrderNotForced, Is.False, "the order of the test was not forced");
        }

        private EPDataFlowInstance Instantiate(
            TestSource source,
            EPDataFlowExceptionHandler handler = null,
            bool audit = false)
        {
            var epl =
                "@public @buseventtype create schema A(v int);\n" +
                "@name('flow') " + (audit ? "@Audit " : "") + "create dataflow F " +
                "DefaultSupportSourceOp -> s<A> {} " +
                "DefaultSupportCaptureOp(s) {}";
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(_configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);

            var options = new EPDataFlowInstantiationOptions()
                .WithOperatorProvider(new SourceProvider(source));
            if (handler != null) {
                options.WithExceptionHandler(handler);
            }

            return _runtime.DataFlowService.Instantiate(deployment.DeploymentId, "F", options);
        }

        private static void HoldUntilTheSourceThreadWaitsOrEnds(TestSource source)
        {
            var thread = source.SourceThread;
            if (thread != Thread.CurrentThread) {
                source.Require(() => !thread.IsAlive || IsWaiting(thread));
            }
        }

        private static Thread NewThread(ThreadStart start)
        {
            return new Thread(start) { IsBackground = true };
        }

        private static bool IsWaiting(Thread thread)
        {
            return (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
        }

        /// <summary>
        /// Waits for a condition without ever blocking, so that the waiting thread does not look as if it waits and
        /// a pending interrupt stays pending.
        /// </summary>
        private static bool SpinUntil(
            Func<bool> condition,
            int limit = HangLimit)
        {
            var watch = Stopwatch.StartNew();
            while (!condition()) {
                if (watch.ElapsedMilliseconds > limit) {
                    return false;
                }

                Thread.SpinWait(100);
            }

            return true;
        }

        public class TestSource : DataFlowSourceOperator
        {
#pragma warning disable 649
            [DataFlowContext] private EPDataFlowEmitter _emitter;
#pragma warning restore 649

            private volatile Thread _sourceThread;
            private volatile bool _closing;
            private volatile bool _orderNotForced;

            public Action<TestSource> OnNext { get; set; }

            public Action<TestSource> OnClose { get; set; }

            public Thread SourceThread => _sourceThread;

            public bool Entered => _sourceThread != null;

            public bool Closing => _closing;

            // true if a step that forces the order of a test ran into its time limit
            public bool OrderNotForced => _orderNotForced;

            public void Require(Func<bool> condition)
            {
                if (!SpinUntil(condition)) {
                    _orderNotForced = true;
                }
            }

            public void Next()
            {
                _sourceThread = Thread.CurrentThread;
                OnNext(this);
            }

            public void End()
            {
                _emitter.SubmitSignal(new EPDataFlowSignalFinalMarkerImpl());
            }

            public void Open(DataFlowOpOpenContext openContext)
            {
            }

            public void Close(DataFlowOpCloseContext closeContext)
            {
                _closing = true;
                OnClose?.Invoke(this);
            }
        }

        private class SourceProvider : EPDataFlowOperatorProvider
        {
            private readonly TestSource _source;

            public SourceProvider(TestSource source)
            {
                _source = source;
            }

            public object Provide(EPDataFlowOperatorProviderContext context)
            {
                return context.OperatorName == nameof(DefaultSupportSourceOp) ? _source : null;
            }
        }

        private class TestHandler : EPDataFlowExceptionHandler
        {
            private readonly int _sleep;
            private volatile Exception _received;

            public TestHandler(int sleep)
            {
                _sleep = sleep;
            }

            public Exception Received => _received;

            public bool Entered => _received != null;

            public void Handle(EPDataFlowExceptionContext context)
            {
                _received = context.Exception;
                Thread.Sleep(_sleep);
            }
        }

        private class SourceFailure : Exception
        {
            public SourceFailure() : base("the source failed")
            {
            }
        }
    }
}
