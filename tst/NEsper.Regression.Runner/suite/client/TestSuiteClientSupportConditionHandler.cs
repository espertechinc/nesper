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
using System.Reflection;
using System.Runtime.CompilerServices;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.condition;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.regressionlib.support.client;
using com.espertech.esper.regressionrun.runner;
using com.espertech.esper.regressionrun.suite.core;
using com.espertech.esper.runtime.client;

using NUnit.Framework;
using NUnit.Framework.Legacy;

using SupportBean_A = com.espertech.esper.regressionlib.support.bean.SupportBean_A;
using SupportBean_B = com.espertech.esper.regressionlib.support.bean.SupportBean_B;

namespace com.espertech.esper.regressionrun.suite.client
{
    /// <summary>
    /// The condition handler test support keeps its recorded state per runtime: each runtime's
    /// handler and factory context are found through that runtime, whatever other runtimes exist.
    /// </summary>
    [TestFixture]
    public class TestSuiteClientSupportConditionHandler : AbstractTestContainer
    {
        private const string PATTERN_EPL =
            "@name('s0') select a.Id as a, b.Id as b from pattern [every a=SupportBean_A -[2]> b=SupportBean_B]";

        private const string ROWRECOG_EPL =
            "@name('s0') select * from SupportBean " +
            "match_recognize (" +
            "  partition by TheString " +
            "  measures P1.TheString as c0" +
            "  pattern (P1 P2) " +
            "  define " +
            "    P1 as P1.IntPrimitive = 1," +
            "    P2 as P2.IntPrimitive = 2" +
            ")";

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();

        [TearDown]
        public void DestroyRuntimes()
        {
            foreach (var runtime in _runtimes) {
                try {
                    if (!runtime.IsDestroyed) {
                        runtime.Destroy();
                    }
                }
                catch (Exception) {
                    // best effort cleanup
                }
            }

            _runtimes.Clear();
        }

        [Test]
        public void TestClientSupportConditionHandlerNoStaticState()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.DeclaredOnly;
            var types = new[] {
                typeof(SupportConditionHandlerFactory),
                typeof(SupportConditionHandlerFactory.SupportConditionHandler)
            };

            foreach (var type in types) {
                var staticFields = type.GetFields(flags)
                    .Where(field => !field.IsLiteral)
                    .Where(field => field.GetCustomAttribute<CompilerGeneratedAttribute>() == null)
                    .Select(field => field.Name)
                    .ToList();
                ClassicAssert.IsEmpty(staticFields, "static fields on " + type.Name);

                var staticProperties = type.GetProperties(flags).Select(property => property.Name).ToList();
                ClassicAssert.IsEmpty(staticProperties, "static properties on " + type.Name);
            }
        }

        [Test]
        public void TestClientSupportConditionHandlerHandlerIsPerRuntime()
        {
            var r1 = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, PatternConfiguration());
            var r2 = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, PatternConfiguration());

            var h1 = SupportConditionHandlerFactory.GetSupportHandler(r1);
            var h2 = SupportConditionHandlerFactory.GetSupportHandler(r2);

            ClassicAssert.AreNotSame(h1, h2);
            ClassicAssert.IsNotNull(h1.FactoryContext);
            ClassicAssert.IsNotNull(h2.FactoryContext);
            ClassicAssert.AreEqual(EPRuntimeProvider.DEFAULT_RUNTIME_URI, h1.FactoryContext.RuntimeURI);
            ClassicAssert.AreEqual(EPRuntimeProvider.DEFAULT_RUNTIME_URI, h2.FactoryContext.RuntimeURI);
            ClassicAssert.AreNotSame(h1.FactoryContext, h2.FactoryContext);
            ClassicAssert.AreSame(h1, SupportConditionHandlerFactory.GetSupportHandler(r1));
            ClassicAssert.AreSame(h2, SupportConditionHandlerFactory.GetSupportHandler(r2));
        }

        [Test]
        public void TestClientSupportConditionHandlerConditionGoesToOwnRuntime()
        {
            var config1 = PatternConfiguration();
            var config2 = PatternConfiguration();
            var r1 = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, config1);
            var r2 = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, config2);
            Deploy(r1, config1, PATTERN_EPL);
            Deploy(r2, config2, PATTERN_EPL);

            var h1 = SupportConditionHandlerFactory.GetSupportHandler(r1);
            var h2 = SupportConditionHandlerFactory.GetSupportHandler(r2);
            h1.GetAndResetContexts();
            h2.GetAndResetContexts();

            RaisePatternCondition(r1);
            AssertSinglePatternContext(h1.Contexts, r1.URI);
            ClassicAssert.IsEmpty(h2.Contexts);

            h1.GetAndResetContexts();
            RaisePatternCondition(r2);
            AssertSinglePatternContext(h2.Contexts, r2.URI);
            ClassicAssert.IsEmpty(h1.Contexts);
        }

        [Test]
        public void TestClientSupportConditionHandlerDistinctUris()
        {
            var r1 = NewRuntime(Guid.NewGuid().ToString(), PatternConfiguration());
            var r2 = NewRuntime(Guid.NewGuid().ToString(), PatternConfiguration());

            ClassicAssert.AreEqual(r1.URI, SupportConditionHandlerFactory.GetSupportHandler(r1).FactoryContext.RuntimeURI);
            ClassicAssert.AreEqual(r2.URI, SupportConditionHandlerFactory.GetSupportHandler(r2).FactoryContext.RuntimeURI);
        }

        [Test]
        public void TestClientSupportConditionHandlerNotRegisteredThrows()
        {
            var configuration = SupportConfigFactory.GetConfiguration(Container);
            configuration.Runtime.ConditionHandling.HandlerFactories?.Clear();
            var uri = "chi-unregistered-" + Guid.NewGuid();
            var runtime = NewRuntime(uri, configuration);

            var ex = Assert.Throws<InvalidOperationException>(
                () => SupportConditionHandlerFactory.GetSupportHandler(runtime));
            StringAssert.Contains(uri, ex.Message);
        }

        [Test]
        public void TestClientSupportConditionHandlerReinitialize()
        {
            var configuration = PatternConfiguration();
            var runtime = NewRuntime("chi-reinit-" + Guid.NewGuid(), configuration);
            Deploy(runtime, configuration, PATTERN_EPL);

            var h1 = SupportConditionHandlerFactory.GetSupportHandler(runtime);
            h1.GetAndResetContexts();
            RaisePatternCondition(runtime);
            ClassicAssert.AreEqual(1, h1.Contexts.Count);

            runtime.Initialize();
            var h2 = SupportConditionHandlerFactory.GetSupportHandler(runtime);

            ClassicAssert.AreNotSame(h1, h2);
            ClassicAssert.IsEmpty(h2.Contexts);
            ClassicAssert.AreEqual(runtime.URI, h2.FactoryContext.RuntimeURI);
            ClassicAssert.AreEqual(1, h1.Contexts.Count);
        }

        [Test]
        public void TestClientSupportConditionHandlerDestroyedAndRecreated()
        {
            var provider = new EPRuntimeProvider();
            const string uri = "chi-reuse";

            var configOld = PatternConfiguration();
            var oldRuntime = provider.GetRuntimeInstance(uri, configOld);
            _runtimes.Add(oldRuntime);
            Deploy(oldRuntime, configOld, PATTERN_EPL);
            var oldHandler = SupportConditionHandlerFactory.GetSupportHandler(oldRuntime);
            oldHandler.GetAndResetContexts();
            RaisePatternCondition(oldRuntime);
            ClassicAssert.AreEqual(1, oldHandler.Contexts.Count);
            oldRuntime.Destroy();

            var newRuntime = provider.GetRuntimeInstance(uri, PatternConfiguration());
            _runtimes.Add(newRuntime);
            var newHandler = SupportConditionHandlerFactory.GetSupportHandler(newRuntime);

            ClassicAssert.AreNotSame(oldHandler, newHandler);
            ClassicAssert.IsEmpty(newHandler.Contexts);
            ClassicAssert.AreEqual(uri, newHandler.FactoryContext.RuntimeURI);
        }

        [Test]
        public void TestClientSupportConditionHandlerOrderPatternFirst()
        {
            var patternConfig = PatternConfiguration();
            var rowRecogConfig = RowRecogConfiguration();
            var a = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, patternConfig);
            var b = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, rowRecogConfig);
            AssertEachRuntimeOwnsItsConditions(a, patternConfig, b, rowRecogConfig);
        }

        [Test]
        public void TestClientSupportConditionHandlerOrderRowRecogFirst()
        {
            var rowRecogConfig = RowRecogConfiguration();
            var patternConfig = PatternConfiguration();
            var b = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, rowRecogConfig);
            var a = NewRuntime(EPRuntimeProvider.DEFAULT_RUNTIME_URI, patternConfig);
            AssertEachRuntimeOwnsItsConditions(a, patternConfig, b, rowRecogConfig);
        }

        [Test]
        public void TestClientSupportConditionHandlerFactoryCalledWithContext()
        {
            var byClass = PatternConfiguration();

            var byName = SupportConfigFactory.GetConfiguration(Container);
            ConfigureEventTypes(byName);
            byName.Runtime.ConditionHandling.AddClass(typeof(SupportConditionHandlerFactory).FullName);

            var r1 = NewRuntime("chi-byclass-" + Guid.NewGuid(), byClass);
            var r2 = NewRuntime("chi-byname-" + Guid.NewGuid(), byName);

            foreach (var (runtime, configuration) in new[] { (r1, byClass), (r2, byName) }) {
                var handler = SupportConditionHandlerFactory.GetSupportHandler(runtime);
                ClassicAssert.AreEqual(runtime.URI, handler.FactoryContext.RuntimeURI);

                Deploy(runtime, configuration, PATTERN_EPL);
                handler.GetAndResetContexts();
                RaisePatternCondition(runtime);
                AssertSinglePatternContext(handler.Contexts, runtime.URI);
            }
        }

        private void AssertEachRuntimeOwnsItsConditions(
            EPRuntime patternRuntime,
            Configuration patternConfig,
            EPRuntime rowRecogRuntime,
            Configuration rowRecogConfig)
        {
            Deploy(patternRuntime, patternConfig, PATTERN_EPL);
            Deploy(rowRecogRuntime, rowRecogConfig, ROWRECOG_EPL);

            var patternHandler = SupportConditionHandlerFactory.GetSupportHandler(patternRuntime);
            var rowRecogHandler = SupportConditionHandlerFactory.GetSupportHandler(rowRecogRuntime);
            ClassicAssert.AreNotSame(patternHandler, rowRecogHandler);
            ClassicAssert.AreEqual(patternRuntime.URI, patternHandler.FactoryContext.RuntimeURI);
            ClassicAssert.AreEqual(rowRecogRuntime.URI, rowRecogHandler.FactoryContext.RuntimeURI);
            patternHandler.GetAndResetContexts();
            rowRecogHandler.GetAndResetContexts();

            RaisePatternCondition(patternRuntime);
            RaiseRowRecogCondition(rowRecogRuntime);

            ClassicAssert.IsNotEmpty(patternHandler.Contexts);
            foreach (var context in patternHandler.Contexts) {
                ClassicAssert.IsInstanceOf<ConditionPatternSubexpressionMax>(context.EngineCondition);
                ClassicAssert.AreEqual(patternRuntime.URI, context.RuntimeURI);
            }

            ClassicAssert.IsNotEmpty(rowRecogHandler.Contexts);
            foreach (var context in rowRecogHandler.Contexts) {
                ClassicAssert.IsInstanceOf<ConditionMatchRecognizeStatesMax>(context.EngineCondition);
                ClassicAssert.AreEqual(rowRecogRuntime.URI, context.RuntimeURI);
            }
        }

        private EPRuntime NewRuntime(
            string uri,
            Configuration configuration)
        {
            // a provider per runtime, as each regression session has its own
            var runtime = new EPRuntimeProvider().GetRuntimeInstance(uri, configuration);
            _runtimes.Add(runtime);
            return runtime;
        }

        private Configuration PatternConfiguration()
        {
            var configuration = SupportConfigFactory.GetConfiguration(Container);
            ConfigureEventTypes(configuration);
            configuration.Runtime.ConditionHandling.AddClass(typeof(SupportConditionHandlerFactory));
            return configuration;
        }

        private Configuration RowRecogConfiguration()
        {
            var configuration = SupportConfigFactory.GetConfiguration(Container);
            ConfigureEventTypes(configuration);
            configuration.Runtime.ConditionHandling.AddClass(typeof(SupportConditionHandlerFactory));
            configuration.Runtime.MatchRecognize.MaxStates = 3L;
            configuration.Runtime.MatchRecognize.IsMaxStatesPreventStart = false;
            return configuration;
        }

        private static void ConfigureEventTypes(Configuration configuration)
        {
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Common.AddEventType(typeof(SupportBean_A));
            configuration.Common.AddEventType(typeof(SupportBean_B));
        }

        private static void Deploy(
            EPRuntime runtime,
            Configuration configuration,
            string epl)
        {
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            runtime.DeploymentService.Deploy(compiled);
        }

        private static void RaisePatternCondition(EPRuntime runtime)
        {
            // the third A while two are pending passes the followed-by limit of 2
            runtime.EventService.SendEventBean(new SupportBean_A("A1"), "SupportBean_A");
            runtime.EventService.SendEventBean(new SupportBean_A("A2"), "SupportBean_A");
            runtime.EventService.SendEventBean(new SupportBean_A("A3"), "SupportBean_A");
        }

        private static void RaiseRowRecogCondition(EPRuntime runtime)
        {
            // the fourth partition passes the runtime-wide limit of 3 states
            foreach (var key in new[] { "A", "B", "C", "D" }) {
                runtime.EventService.SendEventBean(new SupportBean(key, 1), "SupportBean");
            }
        }

        private static void AssertSinglePatternContext(
            IList<ConditionHandlerContext> contexts,
            string runtimeUri)
        {
            ClassicAssert.AreEqual(1, contexts.Count);
            var context = contexts[0];
            ClassicAssert.AreEqual(runtimeUri, context.RuntimeURI);
            ClassicAssert.AreEqual("s0", context.StatementName);
            ClassicAssert.IsInstanceOf<ConditionPatternSubexpressionMax>(context.EngineCondition);
            ClassicAssert.AreEqual(2, ((ConditionPatternSubexpressionMax) context.EngineCondition).Max);
        }
    }
} // end of namespace
