///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.client.hook.condition;
using com.espertech.esper.common.client.hook.exception;

using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace com.espertech.esper.common.@internal.settings
{
    [TestFixture]
    public class TestExceptionHandlingService
    {
        private RecordingConditionHandler fakeOne;
        private RecordingConditionHandler fakeTwo;
        private ConditionHandler h1;
        private ConditionHandler h2;

        [SetUp]
        public void SetUp()
        {
            fakeOne = new RecordingConditionHandler();
            fakeTwo = new RecordingConditionHandler();
            h1 = fakeOne.Handle;
            h2 = fakeTwo.Handle;
        }

        private static ExceptionHandlingService MakeService(params ConditionHandler[] conditionHandlers)
        {
            return new ExceptionHandlingService("u", new ExceptionHandler[0], conditionHandlers);
        }

        [Test]
        public void TestConditionHandlersEmpty()
        {
            var service = MakeService();
            var handlers = service.ConditionHandlers;
            ClassicAssert.IsNotNull(handlers);
            ClassicAssert.AreEqual(0, handlers.Count);
        }

        [Test]
        public void TestConditionHandlersOrder()
        {
            var service = MakeService(h1, h2);
            var handlers = service.ConditionHandlers;
            ClassicAssert.AreEqual(2, handlers.Count);
            ClassicAssert.AreEqual(h1, handlers[0]);
            ClassicAssert.AreEqual(h2, handlers[1]);
            ClassicAssert.AreSame(fakeOne, handlers[0].Target);
            ClassicAssert.AreSame(fakeTwo, handlers[1].Target);
        }

        [Test]
        public void TestConditionHandlersSnapshot()
        {
            var service = MakeService(h1, h2);

            var first = service.ConditionHandlers;
            TryMutate(() => first.Clear());
            AssertHandlersExactly(service.ConditionHandlers, h1, h2);

            var second = service.ConditionHandlers;
            var third = new RecordingConditionHandler();
            TryMutate(() => second.Add(third.Handle));
            AssertHandlersExactly(service.ConditionHandlers, h1, h2);
        }

        [Test]
        public void TestHandleConditionReachesEveryHandler()
        {
            var service = MakeService(h1, h2);
            var condition = new ConditionPatternSubexpressionMax(2);

            service.HandleCondition(condition, "dep", "stmt", null);

            foreach (var fake in new[] { fakeOne, fakeTwo }) {
                ClassicAssert.AreEqual(1, fake.Contexts.Count);
                var context = fake.Contexts[0];
                ClassicAssert.AreEqual("u", context.RuntimeURI);
                ClassicAssert.AreEqual("dep", context.DeploymentId);
                ClassicAssert.AreEqual("stmt", context.StatementName);
                ClassicAssert.AreSame(condition, context.EngineCondition);
            }
        }

        [Test]
        public void TestHandleConditionNoHandlers()
        {
            var service = MakeService();
            Assert.DoesNotThrow(
                () => service.HandleCondition(new ConditionPatternSubexpressionMax(2), "dep", "stmt", null));
        }

        private static void TryMutate(Action mutation)
        {
            try {
                mutation.Invoke();
            }
            catch (NotSupportedException) {
                // a read-only snapshot also leaves the service unchanged
            }
        }

        private static void AssertHandlersExactly(
            IList<ConditionHandler> handlers,
            params ConditionHandler[] expected)
        {
            ClassicAssert.AreEqual(expected.Length, handlers.Count);
            for (var i = 0; i < expected.Length; i++) {
                ClassicAssert.AreEqual(expected[i], handlers[i]);
            }
        }

        private class RecordingConditionHandler
        {
            public IList<ConditionHandlerContext> Contexts { get; } = new List<ConditionHandlerContext>();

            public void Handle(ConditionHandlerContext context)
            {
                Contexts.Add(context);
            }
        }
    }
} // end of namespace
