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

namespace com.espertech.esper.testsupport.database
{
    /// <summary>Records its calls and returns a fixed set of tables, or throws. Uses no network.</summary>
    internal sealed class FakeTestDatabaseConnector : ITestDatabaseConnector
    {
        private readonly string[] _tables;
        private readonly Exception _failure;

        internal FakeTestDatabaseConnector(params string[] tables)
        {
            _tables = tables;
        }

        internal FakeTestDatabaseConnector(Exception failure)
        {
            _failure = failure;
        }

        internal List<TestDatabaseSettings> CalledSettings { get; } = new List<TestDatabaseSettings>();

        internal List<string[]> CalledTableNames { get; } = new List<string[]>();

        public IReadOnlyCollection<string> FindTables(
            TestDatabaseSettings settings,
            IReadOnlyCollection<string> tableNames)
        {
            CalledSettings.Add(settings);
            CalledTableNames.Add(tableNames.ToArray());
            if (_failure != null) {
                throw _failure;
            }

            return _tables;
        }
    }
} // end of namespace
