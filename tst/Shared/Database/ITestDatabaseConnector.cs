///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;

namespace com.espertech.esper.testsupport.database
{
    internal interface ITestDatabaseConnector
    {
        /// <summary>
        /// Opens a connection and returns which of the tables exist in the current schema.
        /// Throws on any connection or query failure.
        /// </summary>
        IReadOnlyCollection<string> FindTables(
            TestDatabaseSettings settings,
            IReadOnlyCollection<string> tableNames);
    }
} // end of namespace
