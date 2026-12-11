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

using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Builders;
using NUnit.Framework.Internal.Execution;

namespace com.espertech.esper.testsupport.database
{
    [TestFixture]
    [NonParallelizable]
    public class TestRequiresDatabaseAction
    {
        private static readonly List<string> Calls = new List<string>();

        [Test]
        public void EnforceFailsWithTheMessageWhenUnavailable()
        {
            var failure = Assert.Throws<AssertionException>(
                () => RequiresDatabaseAttribute.Enforce(TestDatabaseCheckResult.Unavailable("m")));

            Assert.That(failure.Message, Is.EqualTo("m"));
        }

        [Test]
        public void EnforceDoesNothingWhenAvailable()
        {
            Assert.DoesNotThrow(() => RequiresDatabaseAttribute.Enforce(TestDatabaseCheckResult.Available));
        }

        [Test]
        public void ActionTargetsEachTest()
        {
            Assert.That(new RequiresDatabaseAttribute().Targets, Is.EqualTo(ActionTargets.Test));
        }

        [Test]
        public void PassingClassActionLetsSetUpAndBodyRun()
        {
            var results = RunFixture(typeof(PassingClassAction));

            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].ResultState.Status, Is.EqualTo(TestStatus.Passed));
            Assert.That(Calls, Is.EqualTo(new[] { "setup", "body" }));
        }

        [Test]
        public void FailingClassActionStopsEveryTestBeforeSetUp()
        {
            var results = RunFixture(typeof(FailingClassAction));

            Assert.That(results, Has.Count.EqualTo(2));
            foreach (var result in results) {
                Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Failed));
                Assert.That(result.Message, Is.EqualTo("m"));
            }

            Assert.That(Calls, Is.Empty);
        }

        [Test]
        public void FailingMethodActionStopsTheBody()
        {
            var results = RunFixture(typeof(FailingMethodAction));

            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].ResultState.Status, Is.EqualTo(TestStatus.Failed));
            Assert.That(results[0].Message, Is.EqualTo("m"));
            Assert.That(Calls, Does.Not.Contain("body"));
        }

        // Runs an [Explicit] helper fixture in-process and returns the results of its test cases.
        private static List<ITestResult> RunFixture(Type fixtureType)
        {
            Calls.Clear();

            var suite = new DefaultSuiteBuilder().BuildFrom(new TypeWrapper(fixtureType));
            var filter = TestFilter.FromXml("<filter><class>" + fixtureType.FullName + "</class></filter>");

            ITestResult result;
            using (new TestExecutionContext.IsolatedContext()) {
                var context = new TestExecutionContext {
                    Dispatcher = new MainThreadWorkItemDispatcher()
                };
                var work = WorkItemBuilder.CreateWorkItem(suite, filter, true);
                work.InitializeContext(context);
                work.Execute();
                result = work.Result;
            }

            return Leaves(result).ToList();
        }

        private static IEnumerable<ITestResult> Leaves(ITestResult result)
        {
            if (!result.Test.IsSuite) {
                return new[] { result };
            }

            return result.Children.SelectMany(Leaves);
        }

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
        private sealed class UnavailableActionAttribute : NUnitAttribute, ITestAction
        {
            public ActionTargets Targets => ActionTargets.Test;

            public void BeforeTest(ITest test)
            {
                RequiresDatabaseAttribute.Enforce(TestDatabaseCheckResult.Unavailable("m"));
            }

            public void AfterTest(ITest test)
            {
            }
        }

        [AttributeUsage(AttributeTargets.Class)]
        private sealed class AvailableActionAttribute : NUnitAttribute, ITestAction
        {
            public ActionTargets Targets => ActionTargets.Test;

            public void BeforeTest(ITest test)
            {
                RequiresDatabaseAttribute.Enforce(TestDatabaseCheckResult.Available);
            }

            public void AfterTest(ITest test)
            {
            }
        }

        [TestFixture]
        [Explicit("Run in-process by TestRequiresDatabaseAction")]
        [AvailableAction]
        public class PassingClassAction
        {
            [SetUp]
            public void SetUp() => Calls.Add("setup");

            [Test]
            public void Body() => Calls.Add("body");
        }

        [TestFixture]
        [Explicit("Run in-process by TestRequiresDatabaseAction")]
        [UnavailableAction]
        public class FailingClassAction
        {
            [SetUp]
            public void SetUp() => Calls.Add("setup");

            [Test]
            public void FirstBody() => Calls.Add("body");

            [Test]
            public void SecondBody() => Calls.Add("body");
        }

        [TestFixture]
        [Explicit("Run in-process by TestRequiresDatabaseAction")]
        public class FailingMethodAction
        {
            [SetUp]
            public void SetUp() => Calls.Add("setup");

            [Test]
            [UnavailableAction]
            public void Body() => Calls.Add("body");
        }
    }
} // end of namespace
