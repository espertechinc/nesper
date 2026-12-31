///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compat;
using com.espertech.esper.compat.concurrency;
using com.espertech.esper.compiler.client;
using com.espertech.esper.regressionlib.framework;
using com.espertech.esper.regressionlib.suite.multithread;
using com.espertech.esper.regressionlib.support.client;
using com.espertech.esper.regressionlib.support.extend.aggfunc;
using com.espertech.esper.runtime.client;

using NUnit.Framework;
using NUnit.Framework.Internal;

namespace com.espertech.esper.runtime.@internal.regression
{
    /// <summary>
    ///     Runs some of the multithread executions of the regression library, to check that they do not fail through
    ///     their own timing and that they report what went wrong on their worker threads.
    /// </summary>
    [TestFixture]
    public class TestMultithreadExecutionReliability : AbstractRuntimeTest
    {
        private const string REFUSAL_MESSAGE = "this runtime accepts no events";

        [Test]
        public void PatternExecutionPassesWhenTheListenerIsAddedLate()
        {
            for (var run = 0; run < 3; run++) {
                var configuration = MakeConfiguration();
                var runtime = MakeRuntime(configuration);
                try {
                    var environment = new TestEnvironment(
                        configuration,
                        runtime,
                        runtime,
                        TimeSpan.FromMilliseconds(50));

                    new MultithreadStmtPattern().Run(environment);

                    Assert.That(environment.Waits, Is.EqualTo(40), "waits after a deployment");
                }
                finally {
                    runtime.Destroy();
                }
            }
        }

        [TestCase(typeof(MultithreadStmtIterate))]
        [TestCase(typeof(MultithreadStmtNamedWindowSubqueryAgg))]
        [TestCase(typeof(MultithreadStmtPattern))]
        public void WorkerExceptionIsInTheFailureOfTheExecution(Type executionType)
        {
            var configuration = MakeConfiguration();
            var runtime = MakeRuntime(configuration);
            try {
                var events = DispatchProxy.Create<EPEventService, RefusingEventService>();
                ((RefusingEventService) (object) events).Target = runtime.EventService;
                var refusing = DispatchProxy.Create<EPRuntime, RuntimeWithEventService>();
                ((RuntimeWithEventService) (object) refusing).Target = runtime;
                ((RuntimeWithEventService) (object) refusing).Events = events;

                var environment = new TestEnvironment(configuration, runtime, refusing, TimeSpan.Zero);
                var execution = (RegressionExecution) Activator.CreateInstance(executionType);

                var failure = FailureOf(() => execution.Run(environment));

                Assert.That(failure, Is.Not.Null, "the execution passed although no event was accepted");
                var text = failure.ToString();
                Assert.That(text, Does.Contain(nameof(SendRefusedByTestException)));
                Assert.That(text, Does.Contain(REFUSAL_MESSAGE));
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        public void WorkerExceptionIsReportedWhenAnotherWorkerReturnsFalse()
        {
            IList<IFuture<object>> futures = new List<IFuture<object>> {
                new CompletedFuture(false),
                new CompletedFuture(new SendRefusedByTestException())
            };

            var failure = FailureOf(() => SupportCompileDeployUtil.AssertFutures(futures));

            Assert.That(failure, Is.Not.Null, "neither worker was reported");
            var text = failure.ToString();
            Assert.That(text, Does.Contain(nameof(SendRefusedByTestException)));
            Assert.That(text, Does.Contain(REFUSAL_MESSAGE));
        }

        /// <summary>
        ///     Returns what the action throws. A failed assertion within it does not fail the running test.
        /// </summary>
        private static Exception FailureOf(Action action)
        {
            using (new TestExecutionContext.IsolatedContext()) {
                try {
                    action();
                    return null;
                }
                catch (Exception ex) {
                    return ex;
                }
            }
        }

        private Configuration MakeConfiguration()
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.AddPlugInAggregationFunctionForge(
                "intListAgg",
                typeof(SupportIntListAggregationForge));
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            return configuration;
        }

        private static EPRuntime MakeRuntime(Configuration configuration)
        {
            return EPRuntimeProvider.GetRuntime(
                $"TestMultithreadExecutionReliability-{Guid.NewGuid():N}",
                configuration);
        }

        public class SendRefusedByTestException : Exception
        {
            public SendRefusedByTestException() : base(REFUSAL_MESSAGE)
            {
            }
        }

        /// <summary>
        ///     The real runtime, except that its event service is the one given.
        /// </summary>
        public class RuntimeWithEventService : DispatchProxy
        {
            public EPRuntime Target { get; set; }
            public EPEventService Events { get; set; }

            protected override object Invoke(
                MethodInfo targetMethod,
                object[] args)
            {
                return targetMethod.Name == "get_EventService"
                    ? Events
                    : targetMethod.Invoke(Target, args);
            }
        }

        /// <summary>
        ///     The real event service, except that sending an event throws.
        /// </summary>
        public class RefusingEventService : DispatchProxy
        {
            public EPEventService Target { get; set; }

            protected override object Invoke(
                MethodInfo targetMethod,
                object[] args)
            {
                if (targetMethod.Name.StartsWith("SendEvent", StringComparison.Ordinal)) {
                    throw new SendRefusedByTestException();
                }

                return targetMethod.Invoke(Target, args);
            }
        }

        /// <summary>
        ///     A regression environment that gives executions the runtime of choice, and that waits and counts after each
        ///     deployment they ask for.
        /// </summary>
        private class TestEnvironment : RegressionEnvironmentBase,
            RegressionEnvironment
        {
            private readonly EPRuntime _runtimeForExecution;
            private readonly TimeSpan _delay;

            public TestEnvironment(
                Configuration configuration,
                EPRuntime runtime,
                EPRuntime runtimeForExecution,
                TimeSpan delay) : base(configuration, runtime)
            {
                _runtimeForExecution = runtimeForExecution;
                _delay = delay;
            }

            public int Waits { get; private set; }

            public override EPCompiler Compiler => EPCompilerProvider.Compiler;

            public new EPRuntime Runtime => _runtimeForExecution;

            public new RegressionEnvironment Deploy(EPCompiled compiled)
            {
                base.Deploy(compiled);
                Wait();
                return this;
            }

            public new RegressionEnvironment Deploy(
                EPCompiled compiled,
                DeploymentOptions options)
            {
                base.Deploy(compiled, options);
                Wait();
                return this;
            }

            private void Wait()
            {
                if (_delay > TimeSpan.Zero) {
                    Thread.Sleep(_delay);
                    Waits++;
                }
            }
        }

        private class CompletedFuture : IFuture<object>
        {
            private readonly object _value;

            public CompletedFuture(object value)
            {
                _value = value;
            }

            public bool HasValue => true;

            public bool Wait(TimeSpan timeOut) => true;

            public object Get() => _value;

            public object GetValue(TimeSpan timeOut) => _value;

            public object GetValue(
                int units,
                TimeUnit timeUnit) => _value;

            public object GetValueOrDefault() => _value;

            public bool Cancel(bool force) => false;
        }
    }
} // end of namespace
