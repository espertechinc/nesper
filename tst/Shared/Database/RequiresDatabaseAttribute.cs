///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace com.espertech.esper.testsupport.database
{
    /// <summary>
    /// Fails a test before it runs when the PostgreSQL test database is not available.
    /// A nested fixture does not get it from its containing class.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    internal sealed class RequiresDatabaseAttribute : NUnitAttribute, ITestAction
    {
        public ActionTargets Targets => ActionTargets.Test;

        public void BeforeTest(ITest test)
        {
            Enforce(TestDatabaseProbe.Current);
        }

        public void AfterTest(ITest test)
        {
        }

        internal static void Enforce(TestDatabaseCheckResult result)
        {
            if (!result.IsAvailable) {
                Assert.Fail(result.Message);
            }
        }
    }
} // end of namespace
