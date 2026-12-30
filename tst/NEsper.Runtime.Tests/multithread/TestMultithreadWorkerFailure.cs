using System;
using System.Reflection;
using System.Runtime.ExceptionServices;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.regressionlib.framework;
using com.espertech.esper.regressionlib.suite.multithread;
using com.espertech.esper.regressionlib.support.bean;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.multithread
{
    /// <summary>
    /// When a worker thread of a multithreading execution throws, the failure of the execution says what was thrown.
    /// </summary>
    [TestFixture]
    public class TestMultithreadWorkerFailure : AbstractRuntimeTest
    {
        private const string REFUSAL = "the event was turned away";

        [TestCase(typeof(MultithreadStmtMgmt))]
        [TestCase(typeof(MultithreadContextCountSimple))]
        [TestCase(typeof(MultithreadStmtListenerAddRemove))]
        public void WorkerExceptionIsInTheFailureOfTheExecution(Type executionType)
        {
            var execution = (RegressionExecution) Activator.CreateInstance(executionType);
            var configuration = new Configuration(Container);
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            if (execution is RegressionExecutionWithConfigure configurable) {
                configurable.Configure(configuration);
            }
            else {
                configuration.Common.AddEventType(typeof(SupportMarketDataBean));
                configuration.Common.AddEventType(typeof(SupportBean_S0));
            }

            var runtime = EPRuntimeProvider.GetRuntime(
                "TestMultithreadWorkerFailure-" + Guid.NewGuid(),
                configuration);
            try {
                var environment = new WrappedEnvironment(configuration, RefusingEvents(runtime));

                // Assert.Catch also keeps the failed assertions of the execution out of this test's result
                var failure = Assert.Catch(() => execution.Run(environment));

                var text = failure.ToString();
                Assert.That(text, Does.Contain(nameof(SendRefusedException)));
                Assert.That(text, Does.Contain(REFUSAL));
            }
            finally {
                runtime.Destroy();
            }
        }

        /// <summary>
        /// The given runtime, except that sending an event through its event service throws.
        /// </summary>
        private static EPRuntime RefusingEvents(EPRuntime runtime)
        {
            var eventService = Proxy<EPEventService>(
                (method, args) => {
                    if (method.Name.StartsWith("SendEvent")) {
                        throw new SendRefusedException();
                    }

                    return Forward(runtime.EventService, method, args);
                });
            return Proxy<EPRuntime>(
                (method, args) => method.Name == "get_" + nameof(EPRuntime.EventService)
                    ? eventService
                    : Forward(runtime, method, args));
        }

        private static T Proxy<T>(Func<MethodInfo, object[], object> handler)
            where T : class
        {
            var proxy = DispatchProxy.Create<T, InterfaceProxy>();
            ((InterfaceProxy) (object) proxy).Handler = handler;
            return proxy;
        }

        private static object Forward(
            object target,
            MethodInfo method,
            object[] args)
        {
            try {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException e) {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        public class InterfaceProxy : DispatchProxy
        {
            public Func<MethodInfo, object[], object> Handler { get; set; }

            protected override object Invoke(
                MethodInfo targetMethod,
                object[] args)
            {
                return Handler(targetMethod, args);
            }
        }

        private class WrappedEnvironment : RegressionEnvironmentBase
        {
            public WrappedEnvironment(
                Configuration configuration,
                EPRuntime runtime) : base(configuration, runtime)
            {
            }

            public override EPCompiler Compiler => EPCompilerProvider.Compiler;
        }

        private class SendRefusedException : Exception
        {
            public SendRefusedException() : base(REFUSAL)
            {
            }
        }
    }
}
