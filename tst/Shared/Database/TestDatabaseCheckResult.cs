///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

namespace com.espertech.esper.testsupport.database
{
    internal sealed class TestDatabaseCheckResult
    {
        private TestDatabaseCheckResult(
            bool isAvailable,
            string message)
        {
            IsAvailable = isAvailable;
            Message = message;
        }

        internal bool IsAvailable { get; }

        /// <summary>Failure message, null when the database is available.</summary>
        internal string Message { get; }

        internal static TestDatabaseCheckResult Available { get; } = new TestDatabaseCheckResult(true, null);

        internal static TestDatabaseCheckResult Unavailable(string message)
        {
            return new TestDatabaseCheckResult(false, message);
        }
    }
} // end of namespace
